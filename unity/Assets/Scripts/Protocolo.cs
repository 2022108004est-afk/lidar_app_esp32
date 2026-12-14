using System;

namespace PuenteLidar
{
    /// <summary>
    /// Formato de los datagramas. Es el contrato con el firmware: cualquier
    /// cambio aquí obliga a cambiar firmware/src/main.cpp y tools/*.py.
    /// Todo little-endian y escrito byte a byte a propósito, para no depender
    /// del endianness de la plataforma.
    ///
    /// Ver docs/protocolo.md.
    /// </summary>
    public static class Protocolo
    {
        public const byte Version = 0x02;

        /// <summary>Puerto donde escucha el ESP32 (sondas y telemetría).</summary>
        public const int PuertoEsp32 = 50000;

        /// <summary>Puerto donde escucha la app (respuestas de sonda y estado).</summary>
        public const int PuertoApp = 50001;

        /// <summary>Sonda de descubrimiento que emite la app por difusión.</summary>
        public static readonly byte[] Sonda = { (byte)'L', (byte)'I', (byte)'D', (byte)'R' };

        /// <summary>Respuesta del ESP32 a una sonda.</summary>
        public static readonly byte[] RespuestaSonda = { (byte)'E', (byte)'S', (byte)'P', (byte)'3' };

        public const int NMotores = 6;
        public const int TamTelemetria = 4 + NMotores;  // 10
        public const int TamEstado = 12;

        /// <summary>
        /// Lo que se le pide a cada motor. El teléfono decide QUÉ comunicar y
        /// el ESP32 decide CÓMO se siente: el ritmo lo genera él con millis(),
        /// así la vibración no tiembla cuando un datagrama llega tarde.
        /// </summary>
        public enum Nivel : byte
        {
            Apagado      = 0,
            Aviso        = 1,   // 2-3 m: pulsos lentos
            Cuidado      = 2,   // 1-2 m: pulsos rápidos
            Peligro      = 3,   // <1 m: vibración continua
            CaminoLibre  = 4,   // modo brújula: por aquí hay espacio
        }

        [Flags]
        public enum Banderas : byte
        {
            Ninguna     = 0,
            TrackingOk  = 1 << 0,
            DepthValido = 1 << 1,
            Degradado   = 1 << 2,
        }

        public enum EstadoEsp32 : byte
        {
            Ok                = 0,
            FailsafePorTimeout = 1,
            PaqueteInvalido   = 2,
            ActuadorSaturado  = 3,
        }

        /// <summary>
        /// Escribe un datagrama de telemetría en <paramref name="dst"/>.
        /// Los motores que falten respecto de NMotores quedan apagados, así el
        /// tamaño es siempre fijo y el firmware no necesita ramificar.
        /// </summary>
        public static void EscribirTelemetria(
            byte[] dst, ushort seq, Banderas banderas, byte[] niveles, int nMotores)
        {
            if (dst == null || dst.Length < TamTelemetria)
                throw new ArgumentException($"dst necesita {TamTelemetria} bytes.");
            if (nMotores > NMotores)
                throw new ArgumentException($"Como máximo {NMotores} motores caben en el datagrama.");

            dst[0] = Version;
            dst[1] = (byte)banderas;
            dst[2] = (byte)(seq & 0xFF);
            dst[3] = (byte)(seq >> 8);

            for (int i = 0; i < NMotores; i++)
            {
                byte v = i < nMotores ? niveles[i] : (byte)Nivel.Apagado;
                dst[4 + i] = v > (byte)Nivel.CaminoLibre ? (byte)Nivel.Apagado : v;
            }
        }

        /// <summary>Datagrama de estado que envía el ESP32. Devuelve false si no es válido.</summary>
        public static bool LeerEstado(byte[] src, int len, out Estado estado)
        {
            estado = default;
            if (len < TamEstado || src[0] != Version) return false;

            estado.codigo       = (EstadoEsp32)src[1];
            estado.ultimoSeq    = (ushort)(src[2] | (src[3] << 8));
            estado.perdidos     = (ushort)(src[4] | (src[5] << 8));
            estado.fueraDeOrden = (ushort)(src[6] | (src[7] << 8));
            estado.uptimeMs     = (uint)(src[8] | (src[9] << 8) | (src[10] << 16) | (src[11] << 24));
            return true;
        }

        public struct Estado
        {
            public EstadoEsp32 codigo;
            public ushort ultimoSeq;
            public ushort perdidos;
            public ushort fueraDeOrden;
            public uint   uptimeMs;
        }
    }
}
