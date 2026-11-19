using System;
using System.Net;
using System.Net.Sockets;

namespace PuenteLidar
{
    /// <summary>
    /// Enlace UDP con el ESP32, sobre un único socket vinculado a PuertoApp.
    ///
    /// Mientras no se conozca al ESP32, emite una sonda por difusión una vez
    /// por segundo. La IP del ESP32 NO se escribe en el código a propósito:
    /// con Unity cada recompilación cuesta una vuelta completa por la nube,
    /// así que un cambio de red no puede implicar recompilar.
    /// </summary>
    public sealed class UdpLink : IDisposable
    {
        readonly Socket _socket;
        readonly byte[] _rx = new byte[64];
        EndPoint _remotoTmp = new IPEndPoint(IPAddress.Any, 0);

        IPEndPoint _esp32;
        double _ultimaSonda = -999;

        public bool Conectado => _esp32 != null;
        public IPEndPoint Esp32 => _esp32;

        public Protocolo.Estado UltimoEstado { get; private set; }
        public bool TieneEstado { get; private set; }

        double _ultimoEstadoEn = double.NegativeInfinity;

        /// <summary>Antigüedad del último estado recibido. Infinito si nunca llegó uno.</summary>
        public double SegundosDesdeEstado(double ahora) =>
            TieneEstado ? ahora - _ultimoEstadoEn : double.PositiveInfinity;

        public UdpLink()
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                Blocking = false,
                EnableBroadcast = true,
            };
            // ReuseAddress evita que un reinicio rápido de la app choque con
            // el socket anterior en estado TIME_WAIT.
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _socket.Bind(new IPEndPoint(IPAddress.Any, Protocolo.PuertoApp));
        }

        /// <summary>
        /// Procesa lo que haya llegado y reemite la sonda si hace falta.
        /// Llamar una vez por frame; nunca bloquea.
        /// </summary>
        public void Bombear(double ahora)
        {
            RecibirTodo(ahora);

            if (_esp32 == null && ahora - _ultimaSonda >= 1.0)
            {
                _ultimaSonda = ahora;
                EnviarSonda();
            }
        }

        void RecibirTodo(double ahora)
        {
            // Drenar la cola completa: si procesáramos un solo datagrama por
            // frame, el estado se atrasaría indefinidamente.
            while (true)
            {
                int n;
                try
                {
                    if (_socket.Available <= 0) return;
                    n = _socket.ReceiveFrom(_rx, ref _remotoTmp);
                }
                catch (SocketException)
                {
                    return;
                }
                if (n <= 0) return;

                var origen = (IPEndPoint)_remotoTmp;

                if (n == Protocolo.RespuestaSonda.Length &&
                    _rx[0] == 'E' && _rx[1] == 'S' && _rx[2] == 'P' && _rx[3] == '3')
                {
                    // El ESP32 responde desde su propia IP: de ahí la aprendemos.
                    _esp32 = new IPEndPoint(origen.Address, Protocolo.PuertoEsp32);
                    continue;
                }

                if (Protocolo.LeerEstado(_rx, n, out var estado))
                {
                    UltimoEstado = estado;
                    TieneEstado = true;
                    _ultimoEstadoEn = ahora;
                    // Un estado también sirve como descubrimiento: si llega,
                    // el ESP32 está vivo aunque hubiéramos perdido la sonda.
                    _esp32 ??= new IPEndPoint(origen.Address, Protocolo.PuertoEsp32);
                }
            }
        }

        void EnviarSonda()
        {
            try
            {
                _socket.SendTo(Protocolo.Sonda,
                    new IPEndPoint(IPAddress.Broadcast, Protocolo.PuertoEsp32));
            }
            catch (SocketException)
            {
                // Sin red todavía, o difusión bloqueada. Se reintenta en 1 s.
            }
        }

        /// <summary>Envía telemetría. Devuelve false si todavía no hay destino.</summary>
        public bool EnviarTelemetria(byte[] datagrama, int len)
        {
            if (_esp32 == null) return false;
            try
            {
                _socket.SendTo(datagrama, 0, len, SocketFlags.None, _esp32);
                return true;
            }
            catch (SocketException)
            {
                // Se perdió la ruta: volver a descubrir.
                _esp32 = null;
                return false;
            }
        }

        public void Dispose()
        {
            try { _socket?.Dispose(); } catch { /* cierre best-effort */ }
        }
    }
}
