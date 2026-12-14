using System;

namespace PuenteLidar
{
    /// <summary>
    /// Traduce distancias por sector al nivel de cada motor.
    ///
    /// Es la parte del sistema que decide QUÉ se le comunica a la persona. El
    /// ESP32 decide cómo se siente —genera el ritmo de los pulsos—, pero la
    /// política vive acá.
    ///
    /// Como <see cref="DepthZones"/>, no conoce Unity ni la red: entra un
    /// arreglo de milímetros y un delta de tiempo, sale un arreglo de niveles.
    /// Esa pureza es lo que permite probar la lógica en el editor en un
    /// segundo, en lugar de veinte minutos por vuelta a la nube.
    ///
    /// El algoritmo está validado contra la implementación de referencia en
    /// tools/emulador.py: las dos tienen que dar lo mismo.
    /// </summary>
    public sealed class Priorizador
    {
        readonly PrioridadConfig _cfg;
        readonly int _n;

        float[] _suave;
        float[] _anterior;
        readonly byte[] _previo;
        readonly byte[] _salida;
        readonly float[] _ttc;
        readonly int[] _orden;

        public Priorizador(int nMotores, PrioridadConfig cfg)
        {
            cfg.Validate();
            _cfg = cfg;
            _n = nMotores;

            _previo = new byte[_n];
            _salida = new byte[_n];
            _ttc    = new float[_n];
            _orden  = new int[_n];
        }

        /// <summary>
        /// Devuelve el nivel de cada motor. El arreglo es interno y se
        /// reutiliza: no asignar por frame es intencional.
        /// </summary>
        /// <param name="mm">Distancia por sector, en mm. SinDato se trata aparte.</param>
        /// <param name="dt">Segundos desde la llamada anterior.</param>
        public byte[] Niveles(ushort[] mm, float dt)
        {
            if (mm == null) throw new ArgumentNullException(nameof(mm));
            if (mm.Length < _n) throw new ArgumentException($"Se esperaban {_n} sectores.");

            // --- 1. Suavizado temporal -----------------------------------
            // Sin esto los niveles titilan: el percentil de una zona salta
            // decenas de milímetros entre frames y la piel lo nota.
            if (_suave == null)
            {
                _suave = new float[_n];
                for (int i = 0; i < _n; i++) _suave[i] = Distancia(mm[i]);
            }
            else
            {
                for (int i = 0; i < _n; i++)
                    _suave[i] = _cfg.alfa * Distancia(mm[i]) + (1f - _cfg.alfa) * _suave[i];
            }

            // --- 2. Tiempo hasta el choque -------------------------------
            // Lo que se acerca rápido urge más que lo que simplemente está
            // cerca: una pared al costado a 1 m que no se acerca importa menos
            // que un poste a 2 m al que vamos de frente.
            if (_anterior == null || dt <= 0f)
            {
                for (int i = 0; i < _n; i++) _ttc[i] = float.PositiveInfinity;
                _anterior = new float[_n];
            }
            else
            {
                for (int i = 0; i < _n; i++)
                {
                    float vel = (_anterior[i] - _suave[i]) / dt;   // mm/s acercándose
                    _ttc[i] = vel > _cfg.velMinimaMmS
                        ? _suave[i] / vel
                        : float.PositiveInfinity;
                }
            }
            Array.Copy(_suave, _anterior, _n);

            // --- 3. Clasificar con histéresis ----------------------------
            for (int i = 0; i < _n; i++)
                _salida[i] = Clasificar(_suave[i], _previo[i]);

            // --- 4. "El que gana se lleva casi todo" ---------------------
            // Con diez obstáculos alrededor, diez motores vibrando son ruido.
            // Solo sobreviven los más peligrosos; el resto se apaga.
            int activos = 0;
            for (int i = 0; i < _n; i++)
                if (_salida[i] != (byte)Protocolo.Nivel.Apagado) _orden[activos++] = i;

            if (activos > _cfg.maxActivos)
            {
                // Inserción: con seis elementos es más rápido que ordenar de
                // verdad, y no asigna.
                for (int a = 1; a < activos; a++)
                {
                    int v = _orden[a], b = a - 1;
                    while (b >= 0 && MasPeligroso(v, _orden[b])) { _orden[b + 1] = _orden[b]; b--; }
                    _orden[b + 1] = v;
                }
                for (int a = _cfg.maxActivos; a < activos; a++)
                    _salida[_orden[a]] = (byte)Protocolo.Nivel.Apagado;
            }

            Array.Copy(_salida, _previo, _n);
            return _salida;
        }

        /// <summary>Reinicia el suavizado. Al recuperar el tracking, el pasado no sirve.</summary>
        public void Reiniciar()
        {
            _suave = null;
            _anterior = null;
            Array.Clear(_previo, 0, _n);
        }

        /// <summary>
        /// "Sin dato" no es "despejado". Se trata como el peor caso conocido
        /// —el límite del alcance— y nunca como vía libre: tratarlo como lejos
        /// es la vía rápida a que un motor calle frente a un obstáculo real.
        /// </summary>
        float Distancia(ushort v) => v == DepthZones.SinDato ? _cfg.alcanceMm : v;

        bool MasPeligroso(int a, int b)
        {
            if (_ttc[a] != _ttc[b]) return _ttc[a] < _ttc[b];
            return _suave[a] < _suave[b];
        }

        /// <summary>
        /// La histéresis es asimétrica a propósito: entrar a un nivel cuesta
        /// menos que salir. Sin eso, un obstáculo justo en el umbral hace que
        /// el motor salte entre dos ritmos y se vuelve ilegible.
        /// </summary>
        byte Clasificar(float mm, byte nivelPrevio)
        {
            if (mm < Umbral(_cfg.peligroMm, _cfg.peligroSaleMm, nivelPrevio, Protocolo.Nivel.Peligro))
                return (byte)Protocolo.Nivel.Peligro;
            if (mm < Umbral(_cfg.cuidadoMm, _cfg.cuidadoSaleMm, nivelPrevio, Protocolo.Nivel.Cuidado))
                return (byte)Protocolo.Nivel.Cuidado;
            if (mm < Umbral(_cfg.avisoMm, _cfg.avisoSaleMm, nivelPrevio, Protocolo.Nivel.Aviso))
                return (byte)Protocolo.Nivel.Aviso;
            return (byte)Protocolo.Nivel.Apagado;
        }

        static float Umbral(float entra, float sale, byte nivelPrevio, Protocolo.Nivel nivel)
            => nivelPrevio >= (byte)nivel ? sale : entra;
    }

    /// <summary>Umbrales y constantes de la priorización. Ajustables desde el inspector.</summary>
    [Serializable]
    public struct PrioridadConfig
    {
        [UnityEngine.Tooltip("Entra a 'peligro' por debajo de esto (mm).")]
        public float peligroMm;
        [UnityEngine.Tooltip("Sale de 'peligro' por encima de esto. Mayor que el de entrada: es la histéresis.")]
        public float peligroSaleMm;

        public float cuidadoMm;
        public float cuidadoSaleMm;

        public float avisoMm;
        public float avisoSaleMm;

        [UnityEngine.Tooltip("Peso del valor nuevo en la media móvil. Más alto responde antes pero tiembla más.")]
        [UnityEngine.Range(0.05f, 1f)] public float alfa;

        [UnityEngine.Tooltip("Motores activos a la vez como máximo. Con más, la persona deja de distinguir cuál importa.")]
        public int maxActivos;

        [UnityEngine.Tooltip("Por debajo de esta velocidad de acercamiento (mm/s) no se calcula tiempo al choque: " +
                             "es ruido de medición, no un obstáculo que venga.")]
        public float velMinimaMmS;

        [UnityEngine.Tooltip("Distancia que se asume cuando una zona no tiene dato.")]
        public float alcanceMm;

        public static PrioridadConfig Default => new PrioridadConfig
        {
            peligroMm     = 1000f, peligroSaleMm = 1200f,
            cuidadoMm     = 2000f, cuidadoSaleMm = 2200f,
            avisoMm       = 3000f, avisoSaleMm   = 3200f,
            alfa          = 0.4f,
            maxActivos    = 2,
            velMinimaMmS  = 50f,
            alcanceMm     = 3000f,
        };

        public void Validate()
        {
            if (maxActivos < 1)
                throw new ArgumentException("maxActivos debe ser al menos 1.");
            if (alfa <= 0f || alfa > 1f)
                throw new ArgumentException("alfa debe estar en (0, 1].");
            if (peligroSaleMm < peligroMm || cuidadoSaleMm < cuidadoMm || avisoSaleMm < avisoMm)
                throw new ArgumentException(
                    "Los umbrales de salida deben ser mayores que los de entrada, o no hay histéresis.");
            if (!(peligroMm < cuidadoMm && cuidadoMm < avisoMm))
                throw new ArgumentException("Se requiere peligroMm < cuidadoMm < avisoMm.");
        }
    }
}
