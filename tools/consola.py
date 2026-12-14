#!/usr/bin/env python3
"""Consola interactiva para manejar los sectores a mano.

Sirve para probar el ESP32 sin teléfono y sin los seis motores: movés un
obstáculo por los sectores con el teclado y mirás qué decide la priorización y
qué hace el LED de la placa.

Corre desde WSL, no desde Windows: Hyper-V tiene reservado el rango de puertos
50000-50059 y el bind al 50001 falla con WinError 10013.

    python3 tools/consola.py --ip 192.168.18.46

Teclas:
    1-6        elegir el sector sobre el que se trabaja
    w / s      acercar / alejar el obstáculo 20 cm
    W / S      lo mismo, de a 1 m
    a          modo automático: ese sector se acerca y se aleja solo
    x          limpiar: todos los sectores lejos
    c          cortar la emisión, para ver entrar el failsafe
    q          salir
"""

import argparse
import math
import os
import select
import socket
import sys
import termios
import time
import tty

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import protocolo as P
from emulador import Priorizador, SECTORES

LEJOS_MM = 3500
MIN_MM = 200
MAX_MM = 5000

ESC = "\033"


def pintar(estado):
    """Redibuja el panel. Se mueve el cursor en lugar de limpiar la pantalla
    entera: limpiar hace parpadear todo el panel veinte veces por segundo."""
    s = estado
    L = []

    L.append("  Consola Puente LiDAR-ESP32        destino " + s["ip"])
    L.append("  " + "-" * 62)

    L.append("  sector   " + "".join(f"{n:>7}" for n in SECTORES))
    L.append("  dist(m)  " + "".join(f"{s['mm'][i]/1000:>7.2f}"
                                     for i in range(P.N_MOTORES)))
    # Etiquetas cortas: los nombres completos miden 7 caracteres justos y se
    # pegan entre columnas.
    CORTO = {0: "-", 1: "aviso", 2: "cuid", 3: "PELIG", 4: "libre"}
    L.append("  nivel    " + "".join(f"{CORTO[v]:>7}" for v in s["niveles"]))
    ARCO = {0: ".", 1: "o", 2: "O", 3: "#", 4: "~"}
    L.append("  arco     " + "".join(f"{ARCO[v]:>7}" for v in s["niveles"]))

    # Marca del sector que se está editando.
    cursor = ["      "] * P.N_MOTORES
    cursor[s["sel"]] = "   ^^ "
    L.append("           " + "".join(f"{c:>7}" for c in cursor))

    peor = max((v for v in s["niveles"] if v != P.NIVEL_CAMINO_LIBRE), default=0)
    L.append("")
    L.append(f"  LED de la placa (resumen de los seis):  {P.NIVELES[peor]}"
             f"   {'(parpadea)' if peor in (1, 2) else ''}")

    L.append("")
    if s["estado"]:
        e = s["estado"]
        L.append(f"  ESP32   {e['codigo']} · seq {e['ultimo_seq']} · "
                 f"perdidos {e['perdidos']} · desorden {e['desorden']} · "
                 f"uptime {e['uptime_ms']//1000} s")
    else:
        L.append("  ESP32   sin respuesta todavía (manda estado 1 vez por segundo)")

    modo = "CORTADA" if s["cortada"] else ("AUTO" if s["auto"] else "manual")
    L.append(f"  envío   {s['hz']} Hz · enviados {s['enviados']} · {modo}")

    L.append("")
    L.append("  1-6 sector   w/s ±20cm   W/S ±1m   a auto   x limpiar"
             "   c cortar   q salir")

    salida = ESC + "[H"
    for linea in L:
        salida += ESC + "[2K" + linea + "\n"
    salida += ESC + "[J"
    sys.stdout.write(salida)
    sys.stdout.flush()


def main():
    ap = argparse.ArgumentParser(description="Consola interactiva del Puente LiDAR")
    ap.add_argument("--ip", required=True, help="IP del ESP32")
    ap.add_argument("--hz", type=int, default=20)
    args = ap.parse_args()

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(("", P.PUERTO_APP))
    sock.setblocking(False)

    prior = Priorizador()
    st = {
        "ip": args.ip,
        "hz": args.hz,
        "mm": [LEJOS_MM] * P.N_MOTORES,
        "niveles": [0] * P.N_MOTORES,
        "sel": 2,                 # arrancar en el centro
        "auto": False,
        "cortada": False,
        "enviados": 0,
        "estado": None,
    }

    periodo = 1.0 / args.hz
    seq = 0
    t0 = time.monotonic()
    t_previo = 0.0

    fd = sys.stdin.fileno()
    viejo = termios.tcgetattr(fd)
    try:
        tty.setcbreak(fd)
        sys.stdout.write(ESC + "[2J" + ESC + "[?25l")     # limpiar, ocultar cursor

        while True:
            ciclo = time.monotonic()
            t = ciclo - t0

            # --- teclado, sin bloquear ---------------------------------
            while select.select([sys.stdin], [], [], 0)[0]:
                k = sys.stdin.read(1)
                if k == "q":
                    return 0
                elif k in "123456":
                    st["sel"] = int(k) - 1
                elif k == "w":
                    st["mm"][st["sel"]] = max(MIN_MM, st["mm"][st["sel"]] - 200)
                elif k == "s":
                    st["mm"][st["sel"]] = min(MAX_MM, st["mm"][st["sel"]] + 200)
                elif k == "W":
                    st["mm"][st["sel"]] = max(MIN_MM, st["mm"][st["sel"]] - 1000)
                elif k == "S":
                    st["mm"][st["sel"]] = min(MAX_MM, st["mm"][st["sel"]] + 1000)
                elif k == "a":
                    st["auto"] = not st["auto"]
                elif k == "x":
                    st["mm"] = [LEJOS_MM] * P.N_MOTORES
                    st["auto"] = False
                elif k == "c":
                    st["cortada"] = not st["cortada"]

            # --- modo automático ---------------------------------------
            if st["auto"]:
                d = 2000 + 1500 * math.cos(t * 0.8)
                st["mm"][st["sel"]] = int(d)

            # --- decidir y emitir --------------------------------------
            st["niveles"] = prior.niveles(st["mm"], t - t_previo)
            t_previo = t

            if not st["cortada"]:
                dg = P.empaquetar_telemetria(
                    seq, P.F_TRACKING_OK | P.F_DEPTH_VALIDO, st["niveles"])
                try:
                    sock.sendto(dg, (args.ip, P.PUERTO_ESP32))
                    st["enviados"] += 1
                    seq = (seq + 1) & 0xFFFF
                except OSError:
                    pass

            # --- recibir el estado que manda el ESP32 ------------------
            while select.select([sock], [], [], 0)[0]:
                try:
                    datos, _ = sock.recvfrom(256)
                except OSError:
                    break
                e = P.desempaquetar_estado(datos)
                if e:
                    st["estado"] = e

            pintar(st)
            time.sleep(max(0.0, periodo - (time.monotonic() - ciclo)))

    except KeyboardInterrupt:
        return 0
    finally:
        termios.tcsetattr(fd, termios.TCSADRAIN, viejo)
        sys.stdout.write(ESC + "[?25h\n")                  # mostrar cursor
        sys.stdout.flush()
        sock.close()


if __name__ == "__main__":
    sys.exit(main())
