using System;
using UnityEngine;

namespace PuenteLidar
{
    /// <summary>
    /// Parámetros de la reducción del mapa de profundidad a zonas.
    /// Es un struct serializable para poder ajustarlo desde el inspector
    /// sin recompilar.
    /// </summary>
    [Serializable]
    public struct ZoneGridConfig
    {
        [Tooltip("Columnas de la grilla. 4 columnas x 3 filas = 12 zonas = 28 bytes.")]
        public int cols;

        [Tooltip("Filas de la grilla.")]
        public int rows;

        [Tooltip("Confianza mínima aceptada. ARKit entrega 0=baja, 1=media, 2=alta. " +
                 "Con 1 se descartan los píxeles donde el sensor no midió bien.")]
        public byte minConfidence;

        [Tooltip("Percentil que representa a la zona. 0.05 conserva 'lo más cercano' " +
                 "pero resiste outliers; el mínimo crudo lo arruina un solo píxel.")]
        [Range(0f, 0.5f)] public float percentile;

        [Tooltip("Piso de la franja útil, en METROS SOBRE EL SUELO. Por debajo " +
                 "están las piernas y el suelo, que el bastón ya cubre.")]
        public float bandLowM;

        [Tooltip("Techo de la franja útil, en metros sobre el suelo. Por encima " +
                 "hay techos y cielo: obstáculos que no lo son.")]
        public float bandHighM;

        [Tooltip("Altura a la que va montado el teléfono sobre el pecho, en metros. " +
                 "Se calibra midiendo con cinta; de esto depende que las bandas " +
                 "caigan donde dicen que caen.")]
        public float cameraHeightM;

        [Tooltip("Muestras válidas mínimas para que una zona tenga dato. Es un " +
                 "conteo absoluto y no una fracción porque, con bandas métricas, " +
                 "cuántos píxeles caen en la banda depende de la geometría.")]
        public int minMuestras;

        [Tooltip("Por debajo de esto el píxel SE DESCARTA, no se acota. Con el teléfono en el pecho, lo que está a menos de 30 cm suele ser la propia ropa o el bastón: acotarlo dejaría los motores en alarma permanente.")]
        public int minMm;

        [Tooltip("Distancia máxima en mm. El LiDAR del iPhone rinde hasta ~5 m.")]
        public int maxMm;

        /// <summary>
        /// Arco periférico de 6 sectores de oreja a oreja, a la altura de la
        /// cabeza.
        ///
        /// Seis y no doce porque los actuadores van sobre la piel: con más
        /// puntos, el tacto deja de distinguir una posición de otra y la
        /// resolución extra se pierde antes de llegar a la persona.
        ///
        /// Una sola fila: la franja de 1,05 a 1,50 m cubre pecho y cabeza
        /// según la estatura, y es lo único que los seis motores pueden
        /// comunicar. Más filas darían datos que la piel no sabe leer.
        ///
        /// La banda se mide en METROS SOBRE EL SUELO, no en fracción de
        /// imagen. La diferencia no es cosmética: una franja fija de píxeles
        /// es un cono, no una losa — a 1 m abarca ±16 cm de alto y a 3 m
        /// ±47 cm — y además barre hacia arriba y abajo cada vez que la
        /// persona se inclina. Con la banda métrica, el cabeceo de la cámara
        /// se compensa y "1,20 m del suelo" siempre es eso.
        /// </summary>
        public static ZoneGridConfig Default => new ZoneGridConfig
        {
            cols = 6,
            rows = 1,
            minConfidence = 1,
            percentile = 0.05f,
            bandLowM = 1.05f,
            bandHighM = 1.50f,
            cameraHeightM = 1.25f,
            minMuestras = 48,
            minMm = 300,
            maxMm = 3000,
        };

        public int ZoneCount => cols * rows;

        public void Validate()
        {
            if (cols <= 0 || rows <= 0)
                throw new ArgumentException("cols y rows deben ser positivos.");
            if (minMm <= 0 || maxMm <= minMm)
                throw new ArgumentException("Se requiere 0 < minMm < maxMm.");
            if (maxMm > 0xFFFE)
                throw new ArgumentException(
                    "maxMm no puede pasar de 65534: 0xFFFF está reservado para 'sin dato'.");
            if (percentile < 0f || percentile > 1f)
                throw new ArgumentException("percentile debe estar en [0, 1].");
            if (bandHighM - bandLowM <= 0f)
                throw new ArgumentException("Se requiere bandLowM < bandHighM.");
            if (cameraHeightM <= 0f)
                throw new ArgumentException("cameraHeightM debe ser positiva.");
            if (minMuestras < 1)
                throw new ArgumentException("minMuestras debe ser al menos 1.");
        }
    }
}
