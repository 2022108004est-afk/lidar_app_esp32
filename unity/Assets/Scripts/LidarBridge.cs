using System;
using System.Collections;
using Unity.Collections;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;
using UnityEngine.XR.Management;

namespace PuenteLidar
{
    /// <summary>
    /// Une las tres piezas: lee profundidad del LiDAR por AR Foundation,
    /// la reduce con DepthZones y la envía por UDP.
    ///
    /// Colocar en el mismo objeto que la AR Camera, o asignar el
    /// AROcclusionManager a mano en el inspector.
    /// </summary>
    public sealed class LidarBridge : MonoBehaviour
    {
        [Header("AR")]
        [SerializeField] AROcclusionManager _occlusion;
        [SerializeField] ARSession _session;

        [Tooltip("AR Camera. Si se deja vacío se usa Camera.main. De su FOV y " +
                 "su cabeceo dependen las bandas de altura.")]
        [SerializeField] Camera _camara;

        [Header("Reducción")]
        [SerializeField] ZoneGridConfig _grid = ZoneGridConfig.Default;

        [Header("Priorización")]
        [Tooltip("Umbrales de los niveles, histéresis y cuántos motores pueden " +
                 "vibrar a la vez. Es lo que más se ajusta en pruebas reales.")]
        [SerializeField] PrioridadConfig _prioridad = PrioridadConfig.Default;

        [Header("Envío")]
        [Tooltip("Frecuencia de envío. El LiDAR da ~30-60 Hz; 20 alcanza de sobra " +
                 "para mover actuadores y deja margen de red.")]
        [Range(1, 60)] [SerializeField] int _hz = 20;

        DepthZones _reductor;
        Priorizador _prioridad_;
        UdpLink _link;

        readonly byte[] _datagrama = new byte[Protocolo.TamTelemetria];
        ushort[] _zonas;
        byte[] _niveles;
        float[] _depth = Array.Empty<float>();
        byte[]  _conf  = Array.Empty<byte>();

        ushort _seq;
        double _ultimoEnvio = -999;
        double _ultimoReduce = -999;

        // --- Telemetría local, para el HUD -------------------------------
        public int AnchoDepth { get; private set; }
        public int AltoDepth { get; private set; }
        public ushort[] Zonas => _zonas;
        public byte[] NivelesMotor => _niveles;
        public ZoneGridConfig Grid => _grid;
        public bool Conectado => _link != null && _link.Conectado;
        public string Destino => _link?.Esp32?.ToString() ?? "buscando…";
        public ushort Seq => _seq;
        public int EnviadosPorSegundo { get; private set; }
        public string UltimoError { get; private set; } = "";

        /// <summary>
        /// Estado crudo de la cadena de AR, para el HUD. Existe porque desde
        /// afuera del telefono no hay forma de saber en cual de los tres
        /// eslabones se corta: XR sin inicializar, sesion sin arrancar, o
        /// subsistema de oclusion sin profundidad. Los tres dan el mismo
        /// sintoma visible, que es 0x0.
        /// </summary>
        public string Diagnostico
        {
            get
            {
                string xr;
                var inst = XRGeneralSettings.Instance;
                if (inst == null) xr = "XR: Instance=NULL";
                else
                {
                    var mgr = inst.Manager;
                    xr = mgr == null
                        ? "XR: Manager=NULL"
                        : $"XR: loader={mgr.activeLoader?.GetType().Name ?? "ninguno"} " +
                          $"init={mgr.isInitializationComplete}";
                }

                string ses = $"sesion={ARSession.state}";

                string occ;
                if (_occlusion == null) occ = "occ=NULL";
                else
                {
                    var sub = _occlusion.subsystem;
                    occ = $"occ: enabled={_occlusion.enabled} " +
                          $"sub={(sub == null ? "NULL" : (sub.running ? "corriendo" : "parado"))} " +
                          $"modo={_occlusion.currentEnvironmentDepthMode}";
                }

                return xr + " · " + ses + " · " + occ +
                       $" · pitch={CabeceoRad() * Mathf.Rad2Deg:0.0}°";
            }
        }
        public bool TieneEstado => _link != null && _link.TieneEstado;
        public Protocolo.Estado Estado => _link?.UltimoEstado ?? default;

        /// <summary>Antigüedad del último estado del ESP32. Si crece, el otro extremo se calló.</summary>
        public double SegundosDesdeEstado =>
            _link?.SegundosDesdeEstado(Time.realtimeSinceStartupAsDouble) ?? double.PositiveInfinity;

        int _contadorEnvios;
        double _ventanaInicio;

        void Awake()
        {
            if (_occlusion == null) _occlusion = GetComponent<AROcclusionManager>();
            if (_session == null) _session = FindAnyObjectByType<ARSession>();

            _reductor = new DepthZones(_grid);
            _zonas = new ushort[_reductor.ZoneCount];
            for (int i = 0; i < _zonas.Length; i++) _zonas[i] = DepthZones.SinDato;

            _prioridad_ = new Priorizador(Protocolo.NMotores, _prioridad);
            _niveles = new byte[Protocolo.NMotores];

            // La pantalla tiene que quedarse encendida: la sesión de AR muere
            // si el teléfono se bloquea, y con ella el enlace.
            Screen.sleepTimeout = SleepTimeout.NeverSleep;
        }

        /// <summary>
        /// Inicializa XR a mano. El arranque automatico de XR Management no
        /// dispara en este build: el diagnostico en el dispositivo mostraba
        /// init=False con Instance no nula, o sea que InitializeLoaderSync
        /// nunca llego a correr. Sin loader no hay subsistemas, sin
        /// subsistemas ARSession se queda en None, y no hay profundidad.
        ///
        /// Hacerlo explicito tambien deja el fallo visible: si ningun loader
        /// inicializa, se dice, en lugar de terminar en un 0x0 silencioso.
        /// </summary>
        IEnumerator Start()
        {
            var ajustes = XRGeneralSettings.Instance;
            var mgr = ajustes != null ? ajustes.Manager : null;
            if (mgr == null)
            {
                UltimoError = "XR: no hay XRGeneralSettings en el build.";
                yield break;
            }

            if (!mgr.isInitializationComplete)
                yield return mgr.InitializeLoader();

            if (mgr.activeLoader == null)
            {
                UltimoError = "XR: ningun loader pudo inicializarse.";
                yield break;
            }

            mgr.StartSubsystems();

            // ARSession y AROcclusionManager ya hicieron su OnEnable cuando
            // todavia no existian los subsistemas. Reiniciarlos es lo que los
            // hace engancharse a los que acaban de aparecer.
            if (_session != null)
            {
                _session.enabled = false;
                yield return null;
                _session.enabled = true;
            }

            if (_occlusion != null)
            {
                _occlusion.enabled = false;
                yield return null;
                _occlusion.enabled = true;
                _occlusion.requestedEnvironmentDepthMode = EnvironmentDepthMode.Best;
                _occlusion.environmentDepthTemporalSmoothingRequested = true;
            }
        }

        void OnEnable()
        {
            try
            {
                _link = new UdpLink();
            }
            catch (Exception e)
            {
                // El fallo típico aquí es el permiso de red local de iOS.
                UltimoError = "No se pudo abrir el socket: " + e.Message;
                Debug.LogError(UltimoError);
            }

            if (_occlusion != null)
            {
                _occlusion.requestedEnvironmentDepthMode = EnvironmentDepthMode.Best;
                _occlusion.environmentDepthTemporalSmoothingRequested = true;
            }
        }

        void OnDisable()
        {
            _link?.Dispose();
            _link = null;
        }

        void Update()
        {
            double ahora = Time.realtimeSinceStartupAsDouble;

            _link?.Bombear(ahora);

            if (ahora - _ventanaInicio >= 1.0)
            {
                EnviadosPorSegundo = _contadorEnvios;
                _contadorEnvios = 0;
                _ventanaInicio = ahora;
            }

            if (ahora - _ultimoEnvio < 1.0 / _hz) return;
            _ultimoEnvio = ahora;

            var banderas = Protocolo.Banderas.Ninguna;
            if (_session != null && ARSession.state == ARSessionState.SessionTracking)
                banderas |= Protocolo.Banderas.TrackingOk;

            float dt = (float)(ahora - _ultimoReduce);
            _ultimoReduce = ahora;

            if (LeerProfundidad())
            {
                _reductor.Reduce(_depth, _conf, AnchoDepth, AltoDepth,
                                 CabeceoRad(), FovVerticalRad(), _zonas);
                banderas |= Protocolo.Banderas.DepthValido;
                if (!banderas.HasFlag(Protocolo.Banderas.TrackingOk))
                    banderas |= Protocolo.Banderas.Degradado;

                var n = _prioridad_.Niveles(_zonas, dt);
                Array.Copy(n, _niveles, _niveles.Length);
            }
            else
            {
                // Sin profundidad no se inventan distancias ni niveles. Y se
                // reinicia el suavizado: al volver, el pasado ya no describe
                // lo que hay delante.
                for (int i = 0; i < _zonas.Length; i++) _zonas[i] = DepthZones.SinDato;
                for (int i = 0; i < _niveles.Length; i++) _niveles[i] = 0;
                _prioridad_.Reiniciar();
            }

            // El datagrama se envía SIEMPRE, incluso sin datos válidos. Es lo que
            // mantiene vivo el watchdog del ESP32 y le dice, por las banderas,
            // que estamos acá pero sin medición; distinto de que nos hayamos ido.
            Protocolo.EscribirTelemetria(_datagrama, _seq, banderas, _niveles, _niveles.Length);
            unchecked { _seq++; }

            if (_link != null && _link.EnviarTelemetria(_datagrama, _datagrama.Length))
                _contadorEnvios++;
        }

        /// <summary>
        /// Copia profundidad y confianza a buffers manejados. Devuelve false si
        /// este frame no trae ambas imágenes.
        /// </summary>
        bool LeerProfundidad()
        {
            if (_occlusion == null) return false;

            if (!_occlusion.TryAcquireEnvironmentDepthCpuImage(out var imgDepth))
                return false;

            using (imgDepth)
            {
                if (!_occlusion.TryAcquireEnvironmentDepthConfidenceCpuImage(out var imgConf))
                {
                    // Sin confianza no se puede filtrar, y sin filtrar los datos
                    // no son confiables: preferimos no enviar medición.
                    UltimoError = "Llega profundidad pero no el mapa de confianza.";
                    return false;
                }

                using (imgConf)
                {
                    int w = imgDepth.dimensions.x;
                    int h = imgDepth.dimensions.y;

                    if (imgConf.dimensions.x != w || imgConf.dimensions.y != h)
                    {
                        UltimoError = "Profundidad y confianza no coinciden en tamaño.";
                        return false;
                    }

                    if (imgDepth.format != XRCpuImage.Format.DepthFloat32)
                    {
                        UltimoError = "Formato de profundidad inesperado: " + imgDepth.format;
                        return false;
                    }

                    // ARKit entrega la profundidad en orientacion nativa del
                    // sensor (horizontal, w > h) aunque la app corra en
                    // vertical. Rotarla al copiar alinea los 6 sectores con
                    // izquierda->derecha y la banda de altura con arriba->abajo.
                    int rot = w > h ? RotacionPantallaGrados() : 0;
                    if (rot == 90 || rot == 270)
                    {
                        AnchoDepth = h;
                        AltoDepth = w;
                    }
                    else
                    {
                        AnchoDepth = w;
                        AltoDepth = h;
                    }

                    CopiarFloats(imgDepth.GetPlane(0), w, h, rot, ref _depth);
                    CopiarBytes(imgConf.GetPlane(0), w, h, rot, ref _conf);
                    UltimoError = "";
                    return true;
                }
            }
        }

        // Las dos copias respetan rowStride: no se puede asumir que las filas
        // vengan pegadas, y asumirlo produce una imagen cortada en diagonal.
        /// <summary>
        /// Cabeceo de la cámara respecto de la horizontal, en radianes y
        /// positivo hacia arriba.
        ///
        /// ARKit alinea el mundo con la gravedad, así que la componente Y del
        /// vector hacia adelante basta y no hace falta desenredar ángulos de
        /// Euler, que además saltan en los polos.
        /// </summary>
        float CabeceoRad()
        {
            var cam = _camara != null ? _camara : Camera.main;
            Vector3 adelante = cam != null ? cam.transform.forward : transform.forward;
            return Mathf.Asin(Mathf.Clamp(adelante.y, -1f, 1f));
        }

        /// <summary>
        /// Rotacion horaria en grados para pasar el buffer nativo del sensor
        /// trasero de ARKit (LandscapeLeft) a la orientacion actual de pantalla.
        /// </summary>
        static int RotacionPantallaGrados()
        {
            switch (Screen.orientation)
            {
                case ScreenOrientation.Portrait:           return 90;
                case ScreenOrientation.LandscapeRight:     return 180;
                case ScreenOrientation.PortraitUpsideDown: return 270;
                default:                                   return 0;
            }
        }

        /// <summary>
        /// FOV vertical de la cámara en radianes. Se asume que el mapa de
        /// profundidad cubre el mismo campo que la imagen de color, que es
        /// como lo entrega ARKit.
        /// </summary>
        float FovVerticalRad()
        {
            var cam = _camara != null ? _camara : Camera.main;
            float grados = cam != null ? cam.fieldOfView : 60f;
            return grados * Mathf.Deg2Rad;
        }

        static void CopiarFloats(XRCpuImage.Plane plano, int w, int h, int rotGrados, ref float[] dst)
        {
            int n = w * h;
            if (dst.Length < n) dst = new float[n];

            var src = plano.data.Reinterpret<float>(1);
            int stride = plano.rowStride / sizeof(float);

            if (rotGrados == 90)
            {
                // 90° horario: dst(dw=h, dh=w), dst[dy*h + dx] = src[(h-1-dx)*stride + dy]
                for (int dy = 0; dy < w; dy++)
                {
                    int dof = dy * h;
                    for (int dx = 0; dx < h; dx++)
                        dst[dof + dx] = src[(h - 1 - dx) * stride + dy];
                }
            }
            else if (rotGrados == 270)
            {
                // 90° antihorario: dst(dw=h, dh=w), dst[dy*h + dx] = src[dx*stride + (w-1-dy)]
                for (int dy = 0; dy < w; dy++)
                {
                    int dof = dy * h;
                    int sx = w - 1 - dy;
                    for (int dx = 0; dx < h; dx++)
                        dst[dof + dx] = src[dx * stride + sx];
                }
            }
            else if (rotGrados == 180)
            {
                for (int dy = 0; dy < h; dy++)
                {
                    int so = (h - 1 - dy) * stride;
                    int dof = dy * w;
                    for (int dx = 0; dx < w; dx++)
                        dst[dof + dx] = src[so + (w - 1 - dx)];
                }
            }
            else
            {
                for (int y = 0; y < h; y++)
                {
                    int so = y * stride, dof = y * w;
                    for (int x = 0; x < w; x++) dst[dof + x] = src[so + x];
                }
            }
        }

        static void CopiarBytes(XRCpuImage.Plane plano, int w, int h, int rotGrados, ref byte[] dst)
        {
            int n = w * h;
            if (dst.Length < n) dst = new byte[n];

            var src = plano.data;
            int stride = plano.rowStride;

            if (rotGrados == 90)
            {
                for (int dy = 0; dy < w; dy++)
                {
                    int dof = dy * h;
                    for (int dx = 0; dx < h; dx++)
                        dst[dof + dx] = src[(h - 1 - dx) * stride + dy];
                }
            }
            else if (rotGrados == 270)
            {
                for (int dy = 0; dy < w; dy++)
                {
                    int dof = dy * h;
                    int sx = w - 1 - dy;
                    for (int dx = 0; dx < h; dx++)
                        dst[dof + dx] = src[dx * stride + sx];
                }
            }
            else if (rotGrados == 180)
            {
                for (int dy = 0; dy < h; dy++)
                {
                    int so = (h - 1 - dy) * stride;
                    int dof = dy * w;
                    for (int dx = 0; dx < w; dx++)
                        dst[dof + dx] = src[so + (w - 1 - dx)];
                }
            }
            else
            {
                for (int y = 0; y < h; y++)
                {
                    int so = y * stride, dof = y * w;
                    for (int x = 0; x < w; x++) dst[dof + x] = src[so + x];
                }
            }
        }
    }
}
