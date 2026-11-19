#!/usr/bin/env python3
"""iPhone falso: emite telemetria sintetica por UDP.

Sirve para validar el firmware y todo el hardware sin que la app exista. Es lo
que permite que el trabajo de hardware avance en paralelo al de software, en
lugar de esperar a que la cadena de compilacion de iOS este resuelta.

Ejemplos:
    # Descubrir el ESP32 en la red y mandarle un obstaculo que se acerca
    python3 tools/emulador.py --descubrir --escena acercarse

    # Apuntar a una IP concreta, simulando una red mala
    python3 tools/emulador.py --ip 192.168.1.42 --perdida 0.2 --desorden 0.1

    # Probar el failsafe: corta la emision 2 s cada 5 s
    python3 tools/emulador.py --ip 192.168.1.42 --cortes
"""

import argparse
import math
import random
import socket
import sys
import time

sys.path.insert(0, __file__.rsplit("/", 1)[0])
import protocolo as P


def escena_estatico(t):
    """Pared plana a 2 m, con una zona sin dato para ejercitar el centinela."""
    z = [2000] * P.N_ZONAS
    z[3] = P.SIN_DATO
    return z


def escena_acercarse(t):
    """Un obstaculo central que se acerca de 4 m a 0.3 m y vuelve, cada 6 s."""
    fase = (t % 6.0) / 6.0
    d = 4000 - 3700 * (1 - abs(2 * fase - 1))
    z = [3500] * P.N_ZONAS
    for i in (5, 6):  # zonas centrales de la fila media
        z[i] = int(d)
    return z


def escena_barrido(t):
    """Un obstaculo a 0.8 m que barre las columnas de izquierda a derecha."""
    col = int((t % 4.0) / 4.0 * 4) % 4
    z = [3000] * P.N_ZONAS
    for fila in range(3):
        z[fila * 4 + col] = 800
    return z


def escena_ruido(t):
    """Todo aleatorio: busca que el firmware no asuma continuidad."""
    return [
        P.SIN_DATO if random.random() < 0.15 else random.randint(200, 5000)
        for _ in range(P.N_ZONAS)
    ]


ESCENAS = {
    "estatico": escena_estatico,
    "acercarse": escena_acercarse,
    "barrido": escena_barrido,
    "ruido": escena_ruido,
}


def main():
    ap = argparse.ArgumentParser(description="iPhone falso para el Puente LiDAR-ESP32")
    g = ap.add_mutually_exclusive_group(required=True)
    g.add_argument("--ip", help="IP del ESP32")
    g.add_argument("--descubrir", action="store_true",
                   help="buscar el ESP32 por difusion antes de emitir")
    ap.add_argument("--escena", choices=sorted(ESCENAS), default="acercarse")
    ap.add_argument("--hz", type=float, default=20.0)
    ap.add_argument("--perdida", type=float, default=0.0,
                   help="fraccion de datagramas a descartar (0-1)")
    ap.add_argument("--desorden", type=float, default=0.0,
                   help="probabilidad de retrasar un datagrama un ciclo (0-1)")
    ap.add_argument("--cortes", action="store_true",
                   help="dejar de emitir 2 s cada 5 s, para ver el failsafe")
    args = ap.parse_args()

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(("", P.PUERTO_APP))
    sock.settimeout(0.0)

    destino = args.ip

    if args.descubrir:
        print("Buscando el ESP32 por difusion...", flush=True)
        sock.settimeout(1.0)
        for intento in range(15):
            sock.sendto(P.SONDA, ("255.255.255.255", P.PUERTO_ESP32))
            try:
                datos, origen = sock.recvfrom(64)
            except socket.timeout:
                print(f"  sin respuesta ({intento + 1}/15)", flush=True)
                continue
            if datos == P.RESPUESTA_SONDA:
                destino = origen[0]
                print(f"Encontrado en {destino}", flush=True)
                break
        if destino is None:
            print("No respondio nadie. Revisa que esten en la misma red y que\n"
                  "no haya aislamiento de clientes en el WiFi.", file=sys.stderr)
            return 1
        sock.settimeout(0.0)

    escena = ESCENAS[args.escena]
    periodo = 1.0 / args.hz
    seq = 0
    enviados = descartados = 0
    retenido = None
    t0 = time.monotonic()
    ultimo_informe = t0

    print(f"Emitiendo '{args.escena}' a {destino}:{P.PUERTO_ESP32} "
          f"a {args.hz:g} Hz. Ctrl-C para cortar.", flush=True)

    try:
        while True:
            ahora = time.monotonic()
            t = ahora - t0

            # Ventana de corte: el ESP32 debe entrar en failsafe a los 200 ms.
            en_corte = args.cortes and (t % 5.0) >= 3.0

            if not en_corte:
                zonas = escena(t)
                dg = P.empaquetar_telemetria(
                    seq, P.F_TRACKING_OK | P.F_DEPTH_VALIDO, zonas)
                seq = (seq + 1) & 0xFFFF

                # El desorden se simula reteniendo un datagrama un ciclo y
                # soltandolo DESPUES del siguiente, que es exactamente el caso
                # que el receptor debe descartar por numero de secuencia.
                a_enviar = []
                if retenido is None and random.random() < args.desorden:
                    retenido = dg
                else:
                    a_enviar.append(dg)
                    if retenido is not None:
                        a_enviar.append(retenido)
                        retenido = None

                for d in a_enviar:
                    if random.random() < args.perdida:
                        descartados += 1
                        continue
                    sock.sendto(d, (destino, P.PUERTO_ESP32))
                    enviados += 1

            # Leer el estado que devuelve el ESP32.
            while True:
                try:
                    datos, _ = sock.recvfrom(64)
                except (socket.timeout, BlockingIOError):
                    break
                est = P.desempaquetar_estado(datos)
                if est:
                    print(f"  <- estado {est['codigo']} seq={est['ultimo_seq']} "
                          f"perdidos={est['perdidos']} desorden={est['desorden']}",
                          flush=True)

            if ahora - ultimo_informe >= 2.0:
                ultimo_informe = ahora
                etiqueta = " [CORTE]" if en_corte else ""
                print(f"-> enviados={enviados} descartados={descartados}"
                      f" seq={seq}{etiqueta}", flush=True)

            time.sleep(max(0.0, periodo - (time.monotonic() - ahora)))

    except KeyboardInterrupt:
        print(f"\nFin. enviados={enviados} descartados={descartados}")
        return 0


if __name__ == "__main__":
    sys.exit(main())
