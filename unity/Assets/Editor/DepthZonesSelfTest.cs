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
        const float FOV = 60f * Mathf.Deg2Rad;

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
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check($"uniforme a 2 m da 2000 mm en las {cfg.ZoneCount} zonas",
                    TodasIguales(zonas, 2000), $"→ {Mostrar(zonas)}");
            }

            // 2 — Toda la confianza baja: no hay dato, y no se inventa uno.
            {
                var (d, c) = Escena(2.0f, 0);
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check("confianza baja en todo el frame da SinDato",
                    TodasIguales(zonas, DepthZones.SinDato), $"→ {Mostrar(zonas)}");
            }

            // 3 — Píxeles erróneos muy cerca. El percentil debe ignorarlos; el
            //     mínimo crudo habría devuelto 300 mm.
            //
            //     La fracción es 0,2 % y no 1 % por una razón geométrica que
            //     aparece con las bandas métricas: un punto a 0,3 m cae dentro
            //     de la banda en casi toda la altura de la imagen, mientras que
            //     uno a 2 m solo entra en ~21 % de las filas. El ruido cercano
            //     queda sobrerrepresentado: un 1 % de los píxeles se vuelve
            //     ~4,6 % de las muestras, y desborda el percentil 5.
            {
                var (d, c) = Escena(2.0f, 2);
                SalpicarFraccion(d, 0.002f, 0.30f);
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check("1 % de outliers cercanos no arrastra la zona",
                    TodasIguales(zonas, 2000), $"→ {Mostrar(zonas)}");
            }

            // 4 — Un objeto real que cubre el 20 % de la zona SÍ debe verse.
            //     Es la contracara del test anterior: filtrar outliers no puede
            //     volverse ceguera ante obstáculos legítimos.
            {
                var (d, c) = Escena(2.0f, 2);
                SalpicarFraccion(d, 0.20f, 0.50f);
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check("un objeto que cubre el 20 % sí se detecta (500 mm)",
                    TodasIguales(zonas, 500), $"→ {Mostrar(zonas)}");
            }

            // 5 — Acotado por arriba y por abajo.
            {
                var (d, c) = Escena(9.0f, 2);
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check("9 m se acota a maxMm", TodasIguales(zonas, (ushort)cfg.maxMm));

                (d, c) = Escena(0.05f, 2);
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check("5 cm se descarta: queda SinDato, no se acota",
                    TodasIguales(zonas, DepthZones.SinDato), $"→ {Mostrar(zonas)}");
            }

            // 6 — Gradiente horizontal. Valida el orden de salida: fila superior
            //     de izquierda a derecha, y que las columnas no estén espejadas.
            {
                var (d, c) = Escena(0f, 2);
                for (int y = 0; y < H; y++)
                    for (int x = 0; x < W; x++)
                        // Hasta 2,8 m: con 4 m las dos últimas columnas se
                        // acotarían a maxMm y dejarían de crecer.
                        d[y * W + x] = 1.0f + 1.8f * x / (W - 1f);

                dz.Reduce(d, c, W, H, 0f, FOV, zonas);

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
                Check("gradiente horizontal: todas las filas coinciden",
                    filasIguales, $"→ {Mostrar(zonas)}");
            }

            // 6b — Bandas métricas. Es la razón de ser del cambio: la franja
            //      se define en metros sobre el suelo, no en píxeles.
            {
                // Pared plana a 2 m: la altura de cada punto es
                // camara + 2*tan(elevacion), y la profundidad por el rayo
                // es 2/cos(elevacion).
                var (d, c) = EscenaPared(2.0f);
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check("pared a 2 m dentro de la banda: ~2000 mm",
                    CercaDe(zonas, 2000, 60), $"→ {Mostrar(zonas)}");

                // Lo mismo, pero el obstáculo cercano vive SOLO por encima de
                // la banda (ramas, toldos). No debe mover nada.
                (d, c) = EscenaPared(4.0f);
                PonerATodaAltura(d, cfg, 1.70f, 3.00f, 0.5f);
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check("un obstáculo a 1,70-3,00 m de altura se ignora (queda el fondo)",
                    CercaDe(zonas, 3000, 10), $"→ {Mostrar(zonas)}");

                // Y por debajo: suelo y piernas, que cubre el bastón.
                (d, c) = EscenaPared(4.0f);
                PonerATodaAltura(d, cfg, 0.00f, 0.95f, 0.5f);
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check("el suelo, por debajo de 0,95 m, se ignora (queda el fondo)",
                    CercaDe(zonas, 3000, 10), $"→ {Mostrar(zonas)}");

                // Dentro sí, o el recorte estaría de más.
                (d, c) = EscenaPared(4.0f);
                PonerATodaAltura(d, cfg, 1.10f, 1.45f, 0.8f);
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check("dentro de la banda sí se detecta (800 mm)",
                    CercaDe(zonas, 800, 60), $"→ {Mostrar(zonas)}");
            }

            // 6c — Invarianza al cabeceo. Si esto falla, la banda métrica no
            //      sirve de nada: bastaría con recortar píxeles. Inclinando la
            //      cámara 10 grados, el mismo obstáculo a la misma altura real
            //      tiene que seguir detectándose igual.
            {
                foreach (float gr in new[] { -10f, 0f, 10f })
                {
                    float pitch = gr * Mathf.Deg2Rad;
                    var (d, c) = EscenaParedInclinada(4.0f, pitch);
                    PonerATodaAlturaInclinada(d, cfg, 1.10f, 1.45f, 0.8f, pitch);
                    dz.Reduce(d, c, W, H, pitch, FOV, zonas);
                    Check($"con la cámara a {gr:0} grados sigue detectando 800 mm",
                        CercaDe(zonas, 800, 80), $"→ {Mostrar(zonas)}");
                }
            }

            // 7 — Umbral de muestras mínimas (48 por defecto). Con la escena a
            //     2 m, la banda de 1,05-1,50 m abarca ~21 % de las filas, o sea
            //     unos 1700 píxeles por zona: el 1 % deja ~17 muestras y el
            //     30 % deja ~500.
            {
                var (d, c) = Escena(2.0f, 0);          // todo inválido…
                MarcarFraccionConfiable(c, 0.01f);     // …salvo un 1 %
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
                Check("muy pocas muestras válidas dan SinDato, no una distancia",
                    TodasIguales(zonas, DepthZones.SinDato), $"→ {Mostrar(zonas)}");

                (d, c) = Escena(2.0f, 0);
                MarcarFraccionConfiable(c, 0.30f);
                dz.Reduce(d, c, W, H, 0f, FOV, zonas);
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
                try { dz.Reduce(d, c, W, H, 0f, FOV, zonas); }
                catch (Exception e) { explotó = true; log.AppendLine("  " + e.Message); }

                Check("ceros, NaN e infinitos se descartan sin excepción",
                    !explotó && TodasIguales(zonas, 2000), $"→ {Mostrar(zonas)}");
            }

            // 9 — El datagrama se arma con el tamaño y el orden esperados.
            {
                var niveles = new byte[Protocolo.NMotores];
                for (int i = 0; i < niveles.Length; i++) niveles[i] = (byte)(i % 5);

                var dg = new byte[Protocolo.TamTelemetria];
                Protocolo.EscribirTelemetria(
                    dg, 0xBEEF, Protocolo.Banderas.TrackingOk | Protocolo.Banderas.DepthValido,
                    niveles, niveles.Length);

                bool ok = dg.Length == 10
                       && dg[0] == 0x02                       // version
                       && dg[1] == 0x03                       // tracking + depth
                       && dg[2] == 0xEF && dg[3] == 0xBE;     // seq little-endian
                for (int i = 0; i < Protocolo.NMotores; i++)
                    if (dg[4 + i] != niveles[i]) ok = false;

                Check("el datagrama de telemetría respeta el contrato", ok);
            }

            // 10 — Priorizador: histéresis. Es lo que evita que un obstáculo
            //      justo en el umbral haga saltar el motor entre dos ritmos.
            {
                var pr = new Priorizador(Protocolo.NMotores, PrioridadConfig.Default);
                var mm = new ushort[Protocolo.NMotores];
                for (int i = 0; i < mm.Length; i++) mm[i] = 3000;

                byte[] n = null;
                mm[0] = 1100;                       // entre los umbrales 1000 y 1200
                for (int k = 0; k < 60; k++) n = pr.Niveles(mm, 0.05f);
                bool llegando = n[0] == (byte)Protocolo.Nivel.Cuidado;

                mm[0] = 950;                        // cruza hacia peligro
                for (int k = 0; k < 60; k++) n = pr.Niveles(mm, 0.05f);
                bool enPeligro = n[0] == (byte)Protocolo.Nivel.Peligro;

                mm[0] = 1100;                       // vuelve al MISMO 1100
                for (int k = 0; k < 60; k++) n = pr.Niveles(mm, 0.05f);
                bool siguePeligro = n[0] == (byte)Protocolo.Nivel.Peligro;

                Check("1100 mm llegando desde lejos es 'cuidado'", llegando,
                    $"→ nivel {n[0]}");
                Check("950 mm entra en 'peligro'", enPeligro);
                Check("1100 mm volviendo sigue en 'peligro' (histéresis)", siguePeligro);
            }

            // 11 — Priorizador: "el que gana se lleva casi todo". Con diez
            //      obstáculos alrededor, diez motores vibrando son ruido.
            {
                var pr = new Priorizador(Protocolo.NMotores, PrioridadConfig.Default);
                var mm = new ushort[] { 900, 950, 1000, 1100, 1200, 1300 };

                byte[] n = null;
                for (int k = 0; k < 60; k++) n = pr.Niveles(mm, 0.05f);

                int activos = 0;
                foreach (var v in n) if (v != 0) activos++;

                Check("con seis obstáculos solo vibran dos motores",
                    activos == PrioridadConfig.Default.maxActivos, $"→ activos={activos}");
                Check("los que vibran son los dos más cercanos",
                    n[0] != 0 && n[1] != 0, $"→ {string.Join(",", n)}");
            }

            // 12 — Priorizador: SinDato no es vía libre. Tratarlo como "lejos"
            //      es la vía rápida a que un motor calle frente a un obstáculo
            //      que el sensor no supo medir.
            {
                var pr = new Priorizador(Protocolo.NMotores, PrioridadConfig.Default);
                var mm = new ushort[Protocolo.NMotores];
                for (int i = 0; i < mm.Length; i++) mm[i] = DepthZones.SinDato;

                byte[] n = null;
                for (int k = 0; k < 60; k++) n = pr.Niveles(mm, 0.05f);

                bool sinFalsaAlarma = true;
                foreach (var v in n)
                    if (v == (byte)Protocolo.Nivel.Peligro ||
                        v == (byte)Protocolo.Nivel.Cuidado) sinFalsaAlarma = false;

                Check("SinDato no dispara peligro ni cuidado", sinFalsaAlarma,
                    $"→ {string.Join(",", n)}");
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

        /// <summary>Elevación del centro de la fila y respecto del eje óptico.</summary>
        static float Elev(int y)
        {
            float t = 1f - 2f * (y + 0.5f) / H;
            return Mathf.Atan(t * Mathf.Tan(FOV * 0.5f));
        }

        /// <summary>Pared vertical plana a <paramref name="dist"/> metros, cámara horizontal.</summary>
        static (float[], byte[]) EscenaPared(float dist) => EscenaParedInclinada(dist, 0f);

        /// <summary>Lo mismo, con la cámara cabeceada <paramref name="pitch"/> radianes.</summary>
        static (float[], byte[]) EscenaParedInclinada(float dist, float pitch)
        {
            var d = new float[W * H];
            var c = new byte[W * H];
            for (int y = 0; y < H; y++)
            {
                // Distancia por el rayo hasta un plano vertical frontal.
                float cos = Mathf.Cos(pitch + Elev(y));
                float r = cos > 0.05f ? dist / cos : dist * 20f;
                for (int x = 0; x < W; x++) { d[y * W + x] = r; c[y * W + x] = 2; }
            }
            return (d, c);
        }

        /// <summary>Pone a <paramref name="metros"/> los píxeles cuya altura real cae en [bajo, alto].</summary>
        static void PonerATodaAltura(
            float[] d, ZoneGridConfig cfg, float bajo, float alto, float metros)
            => PonerATodaAlturaInclinada(d, cfg, bajo, alto, metros, 0f);

        static void PonerATodaAlturaInclinada(
            float[] d, ZoneGridConfig cfg, float bajo, float alto, float metros, float pitch)
        {
            for (int y = 0; y < H; y++)
            {
                float sen = Mathf.Sin(pitch + Elev(y));
                float altura = cfg.cameraHeightM + metros * sen;
                if (altura < bajo || altura > alto) continue;
                for (int x = 0; x < W; x++) d[y * W + x] = metros;
            }
        }

        static bool CercaDe(ushort[] z, int esperado, int tolerancia)
        {
            foreach (var x in z)
                if (x == DepthZones.SinDato || Mathf.Abs(x - esperado) > tolerancia)
                    return false;
            return true;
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
