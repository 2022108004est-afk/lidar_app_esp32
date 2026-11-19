using System;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace PuenteLidar.EditorTools
{
    /// <summary>
    /// Pruebas de DepthZones sobre datos sintéticos, ejecutables desde el menú
    /// del editor en Windows.
    ///
    /// Existe por una restricción concreta: la realidad aumentada no corre en
    /// simulador y cada compilación para iOS pasa por una máquina en la nube.
    /// Si la lógica de reducción solo se pudiera probar en el teléfono, cada
    /// ajuste de un umbral costaría veinte minutos.
    ///
    /// Menú: PuenteLidar > Probar DepthZones
    /// </summary>
    public static class DepthZonesSelfTest
    {
        const int W = 256, H = 192;   // dimensiones reales del depth de ARKit

        [MenuItem("PuenteLidar/Probar DepthZones")]
        public static void Ejecutar()
        {
            var log = new StringBuilder();
            int fallos = 0, total = 0;

            void Check(string nombre, bool ok, string detalle = "")
            {
                total++;
                if (ok) log.AppendLine($"  OK   {nombre}");
                else { fallos++; log.AppendLine($"  FALLA {nombre} {detalle}"); }
            }

            var cfg = ZoneGridConfig.Default;
            var dz = new DepthZones(cfg);
            var zonas = new ushort[cfg.ZoneCount];

            // 1 — Escena uniforme a 2 m con confianza alta.
            {
                var (d, c) = Escena(2.0f, 2);
                dz.Reduce(d, c, W, H, zonas);
                Check("uniforme a 2 m da 2000 mm en las 12 zonas",
                    TodasIguales(zonas, 2000), $"→ {Mostrar(zonas)}");
            }

            // 2 — Toda la confianza baja: no hay dato, y no se inventa uno.
            {
                var (d, c) = Escena(2.0f, 0);
                dz.Reduce(d, c, W, H, zonas);
                Check("confianza baja en todo el frame da SinDato",
                    TodasIguales(zonas, DepthZones.SinDato), $"→ {Mostrar(zonas)}");
            }

            // 3 — Un 1 % de píxeles erróneos muy cerca. El percentil 10 debe
            //     ignorarlos; el mínimo crudo habría devuelto 300 mm.
            {
                var (d, c) = Escena(2.0f, 2);
                SalpicarFraccion(d, 0.01f, 0.30f);
                dz.Reduce(d, c, W, H, zonas);
                Check("1 % de outliers cercanos no arrastra la zona",
                    TodasIguales(zonas, 2000), $"→ {Mostrar(zonas)}");
            }

            // 4 — Un objeto real que cubre el 20 % de la zona SÍ debe verse.
            //     Es la contracara del test anterior: filtrar outliers no puede
            //     volverse ceguera ante obstáculos legítimos.
            {
                var (d, c) = Escena(2.0f, 2);
                SalpicarFraccion(d, 0.20f, 0.50f);
                dz.Reduce(d, c, W, H, zonas);
                Check("un objeto que cubre el 20 % sí se detecta (500 mm)",
                    TodasIguales(zonas, 500), $"→ {Mostrar(zonas)}");
            }

            // 5 — Acotado por arriba y por abajo.
            {
                var (d, c) = Escena(9.0f, 2);
                dz.Reduce(d, c, W, H, zonas);
                Check("9 m se acota a maxMm", TodasIguales(zonas, (ushort)cfg.maxMm));

                (d, c) = Escena(0.05f, 2);
                dz.Reduce(d, c, W, H, zonas);
                Check("5 cm se acota a minMm", TodasIguales(zonas, (ushort)cfg.minMm));
            }

            // 6 — Gradiente horizontal. Valida el orden de salida: fila superior
            //     de izquierda a derecha, y que las columnas no estén espejadas.
            {
                var (d, c) = Escena(0f, 2);
                for (int y = 0; y < H; y++)
                    for (int x = 0; x < W; x++)
                        d[y * W + x] = 1.0f + 3.0f * x / (W - 1f);

                dz.Reduce(d, c, W, H, zonas);

                bool creceEnColumnas = true;
                for (int f = 0; f < cfg.rows; f++)
                    for (int col = 1; col < cfg.cols; col++)
                        if (zonas[f * cfg.cols + col] <= zonas[f * cfg.cols + col - 1])
                            creceEnColumnas = false;

                bool filasIguales = true;
                for (int f = 1; f < cfg.rows; f++)
                    for (int col = 0; col < cfg.cols; col++)
                        if (zonas[f * cfg.cols + col] != zonas[col])
                            filasIguales = false;

                Check("gradiente horizontal: la distancia crece por columna",
                    creceEnColumnas, $"→ {Mostrar(zonas)}");
                Check("gradiente horizontal: las 3 filas coinciden",
                    filasIguales, $"→ {Mostrar(zonas)}");
            }

            // 7 — Umbral de fracción mínima válida (5 % por defecto).
            {
                var (d, c) = Escena(2.0f, 0);          // todo inválido…
                MarcarFraccionConfiable(c, 0.03f);     // …salvo un 3 %
                dz.Reduce(d, c, W, H, zonas);
                Check("3 % de píxeles válidos queda por debajo del umbral",
                    TodasIguales(zonas, DepthZones.SinDato), $"→ {Mostrar(zonas)}");

                (d, c) = Escena(2.0f, 0);
                MarcarFraccionConfiable(c, 0.30f);
                dz.Reduce(d, c, W, H, zonas);
                Check("30 % de píxeles válidos sí produce dato",
                    TodasIguales(zonas, 2000), $"→ {Mostrar(zonas)}");
            }

            // 8 — Basura numérica: ceros, NaN e infinito no deben romper nada.
            {
                var (d, c) = Escena(2.0f, 2);
                for (int i = 0; i < d.Length; i += 7)  d[i] = 0f;
                for (int i = 1; i < d.Length; i += 11) d[i] = float.NaN;
                for (int i = 2; i < d.Length; i += 13) d[i] = float.PositiveInfinity;

                bool explotó = false;
                try { dz.Reduce(d, c, W, H, zonas); }
                catch (Exception e) { explotó = true; log.AppendLine("  " + e.Message); }

                Check("ceros, NaN e infinitos se descartan sin excepción",
                    !explotó && TodasIguales(zonas, 2000), $"→ {Mostrar(zonas)}");
            }

            // 9 — El datagrama se arma con el tamaño y el orden esperados.
            {
                for (int i = 0; i < zonas.Length; i++) zonas[i] = (ushort)(1000 + i);
                var dg = new byte[Protocolo.TamTelemetria];
                Protocolo.EscribirTelemetria(
                    dg, 0xBEEF, Protocolo.Banderas.TrackingOk | Protocolo.Banderas.DepthValido,
                    zonas, zonas.Length);

                bool ok = dg.Length == 28
                       && dg[0] == 1
                       && dg[1] == 0x03
                       && dg[2] == 0xEF && dg[3] == 0xBE          // seq little-endian
                       && dg[4] == 0xE8 && dg[5] == 0x03          // zona 0 = 1000
                       && (ushort)(dg[26] | (dg[27] << 8)) == 1011; // zona 11

                Check("el datagrama de telemetría respeta el contrato", ok);
            }

            string cab = fallos == 0
                ? $"[PuenteLidar] {total}/{total} pruebas OK"
                : $"[PuenteLidar] {fallos} de {total} pruebas FALLARON";

            if (fallos == 0) Debug.Log(cab + "\n" + log);
            else Debug.LogError(cab + "\n" + log);
        }

        // --- Generadores de escenas sintéticas ---------------------------

        static (float[], byte[]) Escena(float metros, byte confianza)
        {
            var d = new float[W * H];
            var c = new byte[W * H];
            for (int i = 0; i < d.Length; i++) { d[i] = metros; c[i] = confianza; }
            return (d, c);
        }

        /// <summary>Pone a <paramref name="metros"/> una fracción de los píxeles, repartida.</summary>
        static void SalpicarFraccion(float[] d, float fraccion, float metros)
        {
            int paso = Mathf.Max(1, (int)(1f / fraccion));
            for (int i = 0; i < d.Length; i += paso) d[i] = metros;
        }

        static void MarcarFraccionConfiable(byte[] c, float fraccion)
        {
            int paso = Mathf.Max(1, (int)(1f / fraccion));
            for (int i = 0; i < c.Length; i += paso) c[i] = 2;
        }

        static bool TodasIguales(ushort[] z, ushort v)
        {
            foreach (var x in z) if (x != v) return false;
            return true;
        }

        static string Mostrar(ushort[] z)
        {
            var sb = new StringBuilder("[");
            for (int i = 0; i < z.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(z[i] == DepthZones.SinDato ? "--" : z[i].ToString());
            }
            return sb.Append(']').ToString();
        }
    }
}
