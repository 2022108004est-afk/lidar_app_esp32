#!/usr/bin/env python3
"""ESP32 falso: recibe telemetria y la muestra en la terminal.

Replica la logica del firmware -- descubrimiento, control de orden por numero
de secuencia, watchdog de failsafe y reporte de estado -- para poder probar la
app de Unity sin tener la placa delante, y para comparar contra el firmware
real cuando algo no cuadra.

    python3 tools/esp32_falso.py
"""

import argparse
import os
import socket
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import protocolo as P

TIMEOUT_FAILSAFE = 0.300  # igual que TIMEOUT_FAILSAFE_MS en el firmware


def main():
    ap = argparse.ArgumentParser(description="ESP32 falso para el Puente LiDAR-ESP32")
    ap.add_argument("--puerto", type=int, default=P.PUERTO_ESP32)
    ap.add_argument("--crudo", action="store_true",
                   help="una linea por datagrama en lugar del arco refrescado")
    args = ap.parse_args()

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(("", args.puerto))
    sock.settimeout(0.05)

    niveles = [P.NIVEL_APAGADO] * P.N_MOTORES
    banderas = 0
    ultimo_seq = None
    perdidos = desorden = invalidos = recibidos = 0

    ip_app = None
    en_failsafe = True
    ultimo_paquete = time.monotonic()
    ultimo_estado = 0.0
    t0 = time.monotonic()

    print(f"ESP32 falso escuchando en UDP {args.puerto}. Ctrl-C para cortar.",
          flush=True)

    try:
        while True:
            try:
                datos, origen = sock.recvfrom(256)
            except socket.timeout:
                datos = None

            if datos is not None:
                if datos == P.SONDA:
                    ip_app = origen[0]
                    sock.sendto(P.RESPUESTA_SONDA, (ip_app, P.PUERTO_APP))
                    print(f"Sonda de {ip_app}: respondida.", flush=True)

                else:
                    paquete = P.desempaquetar_telemetria(datos)
                    if paquete is None:
                        invalidos += 1
                        print(f"  datagrama invalido: {len(datos)} bytes", flush=True)
                    else:
                        seq, banderas_rx, niveles_rx = paquete
                        aceptar = True

                        if en_failsafe:
                            ultimo_seq = None

                        if ultimo_seq is not None:
                            d = P.delta_seq(seq, ultimo_seq)
                            if d <= 0:
                                desorden += 1
                                aceptar = False
                            elif d > 1:
                                perdidos += d - 1

                        if aceptar:
                            ultimo_seq = seq
                            niveles = niveles_rx
                            banderas = banderas_rx
                            recibidos += 1
                            ultimo_paquete = time.monotonic()
                            if ip_app is None:
                                ip_app = origen[0]
                            if en_failsafe:
                                en_failsafe = False
                                print("Enlace recuperado: fuera de failsafe.", flush=True)

                            if args.crudo:
                                print(f"seq={seq} banderas={banderas:#04x} {P.arco(niveles)}",
                                      flush=True)

            ahora = time.monotonic()

            if not en_failsafe and ahora - ultimo_paquete > TIMEOUT_FAILSAFE:
                en_failsafe = True
                print(f"FAILSAFE: {TIMEOUT_FAILSAFE*1000:.0f} ms sin telemetria.",
                      flush=True)

            if ahora - ultimo_estado >= 1.0:
                ultimo_estado = ahora

                if ip_app:
                    codigo = 1 if en_failsafe else 0
                    sock.sendto(
                        P.empaquetar_estado(
                            codigo, ultimo_seq or 0, perdidos, desorden,
                            int((ahora - t0) * 1000)),
                        (ip_app, P.PUERTO_APP))

                if not args.crudo:
                    flags = []
                    if banderas & P.F_TRACKING_OK:  flags.append("tracking")
                    if banderas & P.F_DEPTH_VALIDO: flags.append("depth")
                    if banderas & P.F_DEGRADADO:    flags.append("degradado")

                    print(f"\n--- rx={recibidos} perdidos={perdidos} "
                          f"desorden={desorden} invalidos={invalidos} "
                          f"| {'FAILSAFE' if en_failsafe else 'activo'} "
                          f"| {' '.join(flags) or 'sin banderas'}")
                    print(P.arco(niveles), flush=True)

    except KeyboardInterrupt:
        print(f"\nFin. rx={recibidos} perdidos={perdidos} desorden={desorden}")
        return 0


if __name__ == "__main__":
    sys.exit(main())
