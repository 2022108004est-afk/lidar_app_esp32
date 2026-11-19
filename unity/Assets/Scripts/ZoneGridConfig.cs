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

        [Tooltip("Fracción mínima de píxeles válidos para que la zona tenga dato. " +
                 "Por debajo se reporta 0xFFFF (sin dato), que no es lo mismo que lejos.")]
        [Range(0f, 1f)] public float minValidFraction;

        [Tooltip("Percentil que representa a la zona. 0.10 conserva 'lo más cercano' " +
                 "pero resiste outliers; el mínimo crudo lo arruina un solo píxel.")]
        [Range(0f, 0.5f)] public float percentile;

        [Tooltip("Distancia mínima en mm. Por debajo el sensor no resuelve.")]
        public int minMm;

        [Tooltip("Distancia máxima en mm. El LiDAR del iPhone rinde hasta ~5 m.")]
        public int maxMm;

        public static ZoneGridConfig Default => new ZoneGridConfig
        {
            cols = 4,
            rows = 3,
            minConfidence = 1,
            minValidFraction = 0.05f,
            percentile = 0.10f,
            minMm = 200,
            maxMm = 5000,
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
        }
    }
}
