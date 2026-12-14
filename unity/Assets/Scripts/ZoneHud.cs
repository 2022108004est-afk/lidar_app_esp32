using UnityEngine;

namespace PuenteLidar
{
    /// <summary>
    /// HUD de depuración: dibuja la grilla de zonas con sus distancias y el
    /// estado del enlace. Usa OnGUI porque no requiere armar ningún Canvas:
    /// es para la fase 2, donde el objetivo es ver números, no hacer interfaz.
    /// </summary>
    [RequireComponent(typeof(LidarBridge))]
    public sealed class ZoneHud : MonoBehaviour
    {
        [SerializeField] LidarBridge _puente;
        [SerializeField] int _escala = 2;

        GUIStyle _celda, _texto, _titulo;
        Texture2D _px;

        void Awake()
        {
            if (_puente == null) _puente = GetComponent<LidarBridge>();
            _px = new Texture2D(1, 1);
            _px.SetPixel(0, 0, Color.white);
            _px.Apply();
        }

        void OnDestroy()
        {
            if (_px != null) Destroy(_px);
        }

        void Estilos()
        {
            if (_celda != null) return;

            _celda = new GUIStyle(GUI.skin.box)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 11 * _escala,
                fontStyle = FontStyle.Bold,
            };
            _texto = new GUIStyle(GUI.skin.label) { fontSize = 9 * _escala };
            _titulo = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11 * _escala,
                fontStyle = FontStyle.Bold,
            };
        }

        /// <summary>
        /// Verde lejos, rojo cerca, gris sin dato. El color codifica lo mismo
        /// que el número para poder leer la grilla de un vistazo mientras se
        /// mueve el teléfono.
        /// </summary>
        static Color ColorNivel(byte n)
        {
            switch (n)
            {
                case (byte)Protocolo.Nivel.Peligro:     return new Color(0.85f, 0.15f, 0.15f);
                case (byte)Protocolo.Nivel.Cuidado:     return new Color(0.90f, 0.45f, 0.10f);
                case (byte)Protocolo.Nivel.Aviso:       return new Color(0.85f, 0.75f, 0.15f);
                case (byte)Protocolo.Nivel.CaminoLibre: return new Color(0.20f, 0.55f, 0.85f);
                default:                                return new Color(0.18f, 0.18f, 0.18f);
            }
        }

        static string EtiquetaNivel(byte n)
        {
            switch (n)
            {
                case (byte)Protocolo.Nivel.Peligro:     return "###";
                case (byte)Protocolo.Nivel.Cuidado:     return "||";
                case (byte)Protocolo.Nivel.Aviso:       return "·";
                case (byte)Protocolo.Nivel.CaminoLibre: return "~";
                default:                                return "";
            }
        }

        Color ColorZona(ushort mm)
        {
            if (mm == DepthZones.SinDato) return new Color(0.35f, 0.35f, 0.38f, 0.85f);

            var g = _puente.Grid;
            float t = Mathf.InverseLerp(g.minMm, g.maxMm, mm);
            return Color.Lerp(new Color(0.85f, 0.15f, 0.1f, 0.9f),
                              new Color(0.1f, 0.6f, 0.35f, 0.9f), t);
        }

        void OnGUI()
        {
            if (_puente == null) return;
            Estilos();

            var g = _puente.Grid;
            var zonas = _puente.Zonas;
            if (zonas == null) return;

            int lado = 54 * _escala;
            int margen = 8 * _escala;
            int x0 = margen, y0 = margen + 22 * _escala;

            GUI.Label(new Rect(x0, margen, 600 * _escala, 24 * _escala),
                $"Puente LiDAR · {_puente.AnchoDepth}x{_puente.AltoDepth} · " +
                $"{_puente.EnviadosPorSegundo} env/s · seq {_puente.Seq}", _titulo);

            for (int f = 0; f < g.rows; f++)
            {
                for (int c = 0; c < g.cols; c++)
                {
                    ushort mm = zonas[f * g.cols + c];
                    var r = new Rect(x0 + c * (lado + 2), y0 + f * (lado + 2), lado, lado);

                    var prev = GUI.color;
                    GUI.color = ColorZona(mm);
                    GUI.DrawTexture(r, _px);
                    GUI.color = prev;

                    GUI.Label(r, mm == DepthZones.SinDato ? "—" : $"{mm / 1000f:0.00}", _celda);
                }
            }

            // Debajo de las distancias, lo que de verdad sale por el cable:
            // el nivel de cada motor. Es lo único que recibe el ESP32, así que
            // si el HUD muestra distancias razonables pero la fila de abajo
            // está apagada, el problema está en la priorización y no en el
            // LiDAR.
            var niveles = _puente.NivelesMotor;
            int yArco = y0 + g.rows * (lado + 2) + margen;

            if (niveles != null)
            {
                GUI.Label(new Rect(x0, yArco, 400 * _escala, 20 * _escala),
                    "motores (izquierda → derecha)", _texto);
                yArco += 20 * _escala;

                for (int i = 0; i < niveles.Length; i++)
                {
                    var r = new Rect(x0 + i * (lado + 2), yArco, lado, lado / 2);

                    var prev = GUI.color;
                    GUI.color = ColorNivel(niveles[i]);
                    GUI.DrawTexture(r, _px);
                    GUI.color = prev;

                    GUI.Label(r, EtiquetaNivel(niveles[i]), _celda);
                }
                yArco += lado / 2 + margen;
            }

            int yInfo = yArco;
            GUI.Label(new Rect(x0, yInfo, 700 * _escala, 22 * _escala),
                $"ESP32: {_puente.Destino}", _texto);
            yInfo += 18 * _escala;

            if (_puente.TieneEstado)
            {
                var e = _puente.Estado;
                double edad = _puente.SegundosDesdeEstado;
                GUI.Label(new Rect(x0, yInfo, 700 * _escala, 22 * _escala),
                    $"estado {e.codigo} · perdidos {e.perdidos} · " +
                    $"desorden {e.fueraDeOrden} · hace {edad:0.0}s", _texto);
                yInfo += 18 * _escala;
            }

            // Diagnostico de AR: ocupa dos renglones y es feo, pero mientras la
            // cadena de AR no arranque es la unica ventana al problema.
            GUI.Label(new Rect(x0, yInfo, 1200 * _escala, 22 * _escala),
                _puente.Diagnostico, _texto);
            yInfo += 18 * _escala;

            if (!string.IsNullOrEmpty(_puente.UltimoError))
            {
                var prev = GUI.color;
                GUI.color = new Color(1f, 0.55f, 0.4f);
                GUI.Label(new Rect(x0, yInfo, 900 * _escala, 22 * _escala),
                    _puente.UltimoError, _texto);
                GUI.color = prev;
            }
        }
    }
}
