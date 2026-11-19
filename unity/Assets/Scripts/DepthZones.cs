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
        /// Orden de salida: fila superior de izquierda a derecha, luego la media,
        /// luego la inferior; tal como las ve la cámara.
        /// </summary>
        /// <param name="depthMeters">Profundidad en metros, fila por fila.</param>
        /// <param name="confidence">Confianza 0/1/2, misma geometría que la profundidad.</param>
        public void Reduce(
            float[] depthMeters,
            byte[] confidence,
            int width,
            int height,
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

            // El buffer más grande posible es una celda entera. Crece una vez
            // y después se reutiliza sin asignar.
            int maxCelda = ((width + _cfg.cols - 1) / _cfg.cols)
                         * ((height + _cfg.rows - 1) / _cfg.rows);
            if (_muestras.Length < maxCelda) _muestras = new float[maxCelda];

            for (int fila = 0; fila < _cfg.rows; fila++)
            {
                // División entera repartida: tolera tamaños no divisibles
                // (256x192 sí divide en 4x3, pero no conviene depender de ello).
                int y0 = fila * height / _cfg.rows;
                int y1 = (fila + 1) * height / _cfg.rows;

                for (int col = 0; col < _cfg.cols; col++)
                {
                    int x0 = col * width / _cfg.cols;
                    int x1 = (col + 1) * width / _cfg.cols;

                    outZones[fila * _cfg.cols + col] =
                        ReducirCelda(depthMeters, confidence, width, x0, x1, y0, y1);
                }
            }
        }

        ushort ReducirCelda(
            float[] depth, byte[] conf, int width,
            int x0, int x1, int y0, int y1)
        {
            int total = (x1 - x0) * (y1 - y0);
            int n = 0;

            for (int y = y0; y < y1; y++)
            {
                int fila = y * width;
                for (int x = x0; x < x1; x++)
                {
                    int i = fila + x;

                    if (conf[i] < _cfg.minConfidence) continue;

                    float m = depth[i];
                    // Descarta 0, negativos, NaN e infinitos de una sola vez:
                    // cualquier comparación con NaN es falsa.
                    if (!(m > 0f) || float.IsInfinity(m)) continue;

                    _muestras[n++] = m;
                }
            }

            if (total == 0 || n < Math.Max(1, (int)(total * _cfg.minValidFraction)))
                return SinDato;

            Array.Sort(_muestras, 0, n);

            int idx = (int)MathF.Round(_cfg.percentile * (n - 1));
            if (idx < 0) idx = 0;
            else if (idx >= n) idx = n - 1;

            // Acotar en lugar de invalidar: "hay algo pegado al sensor" es
            // información accionable, y "más lejos que el alcance" equivale
            // a "despejado" para el actuador.
            int mm = (int)MathF.Round(_muestras[idx] * 1000f);
            if (mm < _cfg.minMm) mm = _cfg.minMm;
            else if (mm > _cfg.maxMm) mm = _cfg.maxMm;

            return (ushort)mm;
        }
    }
}
