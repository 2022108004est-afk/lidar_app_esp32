using System;

namespace PuenteLidar
{
    /// <summary>
    /// Reduce un mapa de profundidad a un vector de distancias por zona.
    ///
    /// Esta clase es deliberadamente una FUNCIÓN PURA: no conoce AR Foundation,
    /// ni la red, ni Unity. Recibe arreglos y devuelve enteros. Eso permite
    /// probarla en el editor sobre Windows con datos sintéticos, en segundos,
    /// sin compilar para iOS ni conectar el teléfono.
    ///
    /// No asignar memoria por frame es intencional: los buffers se reutilizan.
    /// </summary>
    public sealed class DepthZones
    {
        /// <summary>Centinela para "la zona no tiene dato suficiente".</summary>
        public const ushort SinDato = 0xFFFF;

        readonly ZoneGridConfig _cfg;
        float[] _muestras = Array.Empty<float>();

        public ZoneGridConfig Config => _cfg;
        public int ZoneCount => _cfg.ZoneCount;

        public DepthZones(ZoneGridConfig cfg)
        {
            cfg.Validate();
            _cfg = cfg;
        }

        /// <summary>
        /// Reduce un frame completo. <paramref name="outZones"/> se sobrescribe
        /// y debe tener al menos ZoneCount elementos.
        ///
        /// Orden de salida: fila por fila de arriba hacia abajo, y dentro de
        /// cada fila de izquierda a derecha, tal como las ve la cámara. Con la
        /// configuración por defecto (6x1) eso es un solo arco horizontal.
        ///
        /// Solo se mira la franja vertical [bandTop, bandBottom]. El resto del
        /// mapa ni se recorre.
        /// </summary>
        /// <param name="depthMeters">Profundidad en metros, fila por fila.</param>
        /// <param name="confidence">Confianza 0/1/2, misma geometría que la profundidad.</param>
        /// <param name="pitchRad">
        /// Cabeceo de la cámara respecto de la horizontal, en radianes y
        /// positivo hacia arriba. ARKit alinea el mundo con la gravedad, así
        /// que sale del transform. Es lo que hace que la banda no se mueva
        /// cuando la persona se inclina.
        /// </param>
        /// <param name="vFovRad">Campo de visión vertical de la cámara, en radianes.</param>
        public void Reduce(
            float[] depthMeters,
            byte[] confidence,
            int width,
            int height,
            float pitchRad,
            float vFovRad,
            ushort[] outZones)
        {
            if (depthMeters == null) throw new ArgumentNullException(nameof(depthMeters));
            if (confidence == null) throw new ArgumentNullException(nameof(confidence));
            if (outZones == null) throw new ArgumentNullException(nameof(outZones));
            if (width <= 0 || height <= 0)
                throw new ArgumentException("Dimensiones inválidas.");
            if (depthMeters.Length < width * height || confidence.Length < width * height)
                throw new ArgumentException("Los arreglos no cubren width*height.");
            if (outZones.Length < _cfg.ZoneCount)
                throw new ArgumentException($"outZones necesita {_cfg.ZoneCount} elementos.");

            // El buffer más grande posible es una columna entera: con bandas
            // métricas, cuántos píxeles de la columna caen en la banda depende
            // de la geometría, así que no hay una celda de tamaño fijo.
            int maxCelda = ((width + _cfg.cols - 1) / _cfg.cols) * height;
            if (_muestras.Length < maxCelda) _muestras = new float[maxCelda];

            // tan(vfov/2) convierte la fila del píxel en un ángulo de
            // elevación respecto del eje de la cámara.
            float tanMitadV = MathF.Tan(vFovRad * 0.5f);
            float altoBanda = (_cfg.bandHighM - _cfg.bandLowM) / _cfg.rows;

            for (int fila = 0; fila < _cfg.rows; fila++)
            {
                float yBajo = _cfg.bandLowM + fila * altoBanda;
                float yAlto = yBajo + altoBanda;

                for (int col = 0; col < _cfg.cols; col++)
                {
                    int x0 = col * width / _cfg.cols;
                    int x1 = (col + 1) * width / _cfg.cols;

                    outZones[fila * _cfg.cols + col] = ReducirCelda(
                        depthMeters, confidence, width, height,
                        x0, x1, yBajo, yAlto, pitchRad, tanMitadV);
                }
            }
        }

        ushort ReducirCelda(
            float[] depth, byte[] conf, int width, int height,
            int x0, int x1, float yBajo, float yAlto,
            float pitchRad, float tanMitadV)
        {
            int n = 0;

            for (int y = 0; y < height; y++)
            {
                // Elevación del píxel respecto del eje óptico. y=0 es la fila
                // de arriba, de ahí el signo.
                float t = 1f - 2f * (y + 0.5f) / height;
                float elev = MathF.Atan(t * tanMitadV);
                float senTotal = MathF.Sin(pitchRad + elev);

                int fila = y * width;
                for (int x = x0; x < x1; x++)
                {
                    int i = fila + x;

                    if (conf[i] < _cfg.minConfidence) continue;

                    float m = depth[i];
                    // Descarta 0, negativos, NaN e infinitos de una sola vez:
                    // cualquier comparación con NaN es falsa.
                    if (!(m > 0f) || float.IsInfinity(m)) continue;

                    // Lo que está pegado al sensor se descarta, no se acota:
                    // con el teléfono en el pecho casi siempre es la propia
                    // ropa o el bastón, y acotarlo dejaría los motores en
                    // alarma permanente.
                    if (m * 1000f < _cfg.minMm) continue;

                    // Altura real sobre el suelo del punto medido.
                    float altura = _cfg.cameraHeightM + m * senTotal;
                    if (altura < yBajo || altura >= yAlto) continue;

                    _muestras[n++] = m;
                }
            }

            if (n < _cfg.minMuestras)
                return SinDato;

            Array.Sort(_muestras, 0, n);

            int idx = (int)MathF.Round(_cfg.percentile * (n - 1));
            if (idx < 0) idx = 0;
            else if (idx >= n) idx = n - 1;

            // Por arriba se acota en lugar de descartar: "más lejos que el
            // alcance" equivale a despejado, y descartarlo reportaría SIN_DATO
            // —"no sé"— en un pasillo vacío, que el ESP32 trata distinto y con
            // razón.
            int mm = (int)MathF.Round(_muestras[idx] * 1000f);
            if (mm > _cfg.maxMm) mm = _cfg.maxMm;

            return (ushort)mm;
        }
    }
}
