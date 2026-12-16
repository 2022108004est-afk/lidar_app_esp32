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
import os
import random
import socket
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import protocolo as P


def escena_estatico(t):
    """Todo quieto a 2 m."""
    return [2000] * P.N_MOTORES


def escena_acercarse(t):
    """Un obstaculo al frente que se acerca y se aleja, de 3,5 m a 0,5 m."""
    d = 2000 + 1500 * math.cos(t * 0.6)
    z = [3500] * P.N_MOTORES
    for i in (2, 3):  # los dos sectores frontales
        z[i] = int(d)
    return z


def escena_barrido(t):
    """Un obstaculo a 1,2 m que recorre el arco de oreja a oreja."""
    z = [3000] * P.N_MOTORES
    z[int(t * 1.5) % P.N_MOTORES] = 1200
    return z


def escena_ruido(t):
    """Distancias al azar: para ver que el suavizado y la histeresis sirvan."""
    return [random.randint(400, 3500) for _ in range(P.N_MOTORES)]


SECTORES = ["IZQ", "DIA-I", "CEN-I", "CEN-D", "DIA-D", "DER"]
SEGUNDOS_POR_SECTOR = 6.0


def escena_secuencia(t):
    """Un sector por vez, de izquierda a derecha, recorriendo los tres niveles.

    Sirve para verificar el cableado y el orden: con el LED interno como
    resumen, el log de la placa dice que sector deberia estar activo, asi no
    hay que contar posiciones a mano.

    La aproximacion ocupa el 65 % de la ventana y el resto se queda cerca. Sin
    esa pausa, el nivel "peligro" se cruzaba justo al cambiar de sector y no
    llegaba a verse: la media movil tarda unas decimas en seguir al valor y el
    sector saltaba antes.
    """
    i = int(t / SEGUNDOS_POR_SECTOR) % P.N_MOTORES
    fase = (t % SEGUNDOS_POR_SECTOR) / SEGUNDOS_POR_SECTOR

    if fase < 0.65:
        d = 3400 - (3400 - 700) * (fase / 0.65)   # 3,4 m -> 0,7 m
    else:
        d = 700                                    # se queda en peligro

    z = [3500] * P.N_MOTORES
    z[i] = int(d)
    return z


ESCENAS = {
    "estatico": escena_estatico,
    "secuencia": escena_secuencia,
    "acercarse": escena_acercarse,
    "barrido": escena_barrido,
    "ruido": escena_ruido,
}


# --- Lo que en el trabajo real hace el iPhone -----------------------------
#
# El emulador no manda distancias: manda niveles, igual que la app. Tener la
# decision aqui tambien permite afinarla en segundos, sin recompilar nada.

UMBRAL_ENTRA = {P.NIVEL_PELIGRO: 1000, P.NIVEL_CUIDADO: 2000, P.NIVEL_AVISO: 3000}
UMBRAL_SALE = {P.NIVEL_PELIGRO: 1200, P.NIVEL_CUIDADO: 2200, P.NIVEL_AVISO: 3200}

MAX_ACTIVOS = 2          # "el que gana se lleva casi todo"
ALFA = 0.4               # media movil exponencial


class Priorizador:
    """Suaviza, clasifica con histeresis y deja activos solo los peores."""

    def __init__(self):
        self.suave = None
        self.previo = [0] * P.N_MOTORES
        self.anterior = None

    def _nivel(self, mm, nivel_previo):
        # La histeresis es asimetrica a proposito: entrar a un nivel cuesta
        # menos que salir, asi un obstaculo en el limite no hace titilar el
        # motor entre dos ritmos.
        for niv in (P.NIVEL_PELIGRO, P.NIVEL_CUIDADO, P.NIVEL_AVISO):
            umbral = UMBRAL_SALE[niv] if nivel_previo >= niv else UMBRAL_ENTRA[niv]
            if mm < umbral:
                return niv
        return P.NIVEL_APAGADO

    def niveles(self, zonas, dt):
        if self.suave is None:
            self.suave = list(map(float, zonas))
        else:
            self.suave = [ALFA * z + (1 - ALFA) * s
                          for z, s in zip(zonas, self.suave)]

        # Tiempo hasta el choque: lo que se acerca rapido urge mas que lo que
        # simplemente esta cerca. Una pared al costado a 1 m que no se acerca
        # importa menos que un poste a 2 m al que vamos de frente.
        if self.anterior is None or dt <= 0:
            ttc = [float("inf")] * P.N_MOTORES
        else:
            ttc = []
            for s, a in zip(self.suave, self.anterior):
                vel = (a - s) / dt          # mm/s de acercamiento
                ttc.append(s / vel if vel > 50 else float("inf"))
        self.anterior = list(self.suave)

        crudos = [self._nivel(mm, pv) for mm, pv in zip(self.suave, self.previo)]

        # Orden de peligro: primero el menor tiempo hasta el choque y, a
        # igualdad, el mas cercano.
        candidatos = [i for i in range(P.N_MOTORES) if crudos[i] != P.NIVEL_APAGADO]
        candidatos.sort(key=lambda i: (ttc[i], self.suave[i]))
        ganadores = set(candidatos[:MAX_ACTIVOS])

        salida = [crudos[i] if i in ganadores else P.NIVEL_APAGADO
                  for i in range(P.N_MOTORES)]
        self.previo = salida
        return salida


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
    prior = Priorizador()
    t_previo = 0.0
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
                niveles = prior.niveles(zonas, t - t_previo)
                t_previo = t
                dg = P.empaquetar_telemetria(
                    seq, P.F_TRACKING_OK | P.F_DEPTH_VALIDO, niveles)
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

            if ahora - ultimo_informe >= 0.5:
                ultimo_informe = ahora
                etiqueta = " [CORTE]" if en_corte else ""

                # Distancia por sector y nivel resultante. El ESP32 ya no ve
                # milimetros, asi que este es el unico lugar donde se puede
                # contrastar "que midio" contra "que se decidio".
                dist = " ".join(
                    f"{SECTORES[i]}:{zonas[i]/1000:4.2f}" for i in range(P.N_MOTORES))
                activos = ", ".join(
                    f"{SECTORES[i]}={P.NIVELES[niveles[i]]}"
                    for i in range(P.N_MOTORES) if niveles[i] != P.NIVEL_APAGADO
                ) or "ninguno"

                print(f"{dist}  |{P.arco(niveles)}|  {activos}"
                      f"  (env={enviados} seq={seq}){etiqueta}", flush=True)

            time.sleep(max(0.0, periodo - (time.monotonic() - ahora)))

    except KeyboardInterrupt:
        print(f"\nFin. enviados={enviados} descartados={descartados}")
        return 0


if __name__ == "__main__":
    sys.exit(main())
