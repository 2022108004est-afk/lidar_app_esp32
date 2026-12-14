"""Formato de los datagramas del Puente LiDAR-ESP32.

Única definición compartida por las dos herramientas. Tiene que coincidir con
unity/Assets/Scripts/Protocolo.cs y firmware/src/main.cpp. Ver docs/protocolo.md.
"""

import struct

VERSION = 2

PUERTO_ESP32 = 50000  # escucha el ESP32: sondas y telemetria
PUERTO_APP = 50001  # escucha la app: respuesta de sonda y estado

SONDA = b"LIDR"
RESPUESTA_SONDA = b"ESP3"

N_MOTORES = 6

# Niveles por motor. El teléfono decide; el ESP32 solo genera el ritmo.
NIVEL_APAGADO = 0
NIVEL_AVISO = 1  # 2-3 m: pulsos lentos
NIVEL_CUIDADO = 2  # 1-2 m: pulsos rapidos
NIVEL_PELIGRO = 3  # <1 m: vibracion continua
NIVEL_CAMINO_LIBRE = 4  # modo brujula: por aqui hay espacio

NIVELES = {
    0: "apagado",
    1: "aviso",
    2: "cuidado",
    3: "PELIGRO",
    4: "libre",
}

TAM_TELEMETRIA = 4 + N_MOTORES  # 10
TAM_ESTADO = 12

# Banderas
F_TRACKING_OK = 1 << 0
F_DEPTH_VALIDO = 1 << 1
F_DEGRADADO = 1 << 2

ESTADOS = {
    0: "OK",
    1: "FAILSAFE_TIMEOUT",
    2: "PAQUETE_INVALIDO",
    3: "ACTUADOR_SATURADO",
}

_TELEMETRIA = struct.Struct("<BBH" + "B" * N_MOTORES)
_ESTADO = struct.Struct("<BBHHHI")

assert _TELEMETRIA.size == TAM_TELEMETRIA, _TELEMETRIA.size
assert _ESTADO.size == TAM_ESTADO, _ESTADO.size


def empaquetar_telemetria(seq, banderas, niveles):
    """niveles: iterable de hasta 6 enteros 0-4. Se rellena con 0 (apagado)."""
    n = [int(x) & 0xFF for x in list(niveles)[:N_MOTORES]]
    n += [NIVEL_APAGADO] * (N_MOTORES - len(n))
    return _TELEMETRIA.pack(VERSION, banderas, seq & 0xFFFF, *n)


def desempaquetar_telemetria(datos):
    """Devuelve (seq, banderas, [niveles]) o None si el datagrama no es valido."""
    if len(datos) != TAM_TELEMETRIA:
        return None
    version, banderas, seq, *niveles = _TELEMETRIA.unpack(datos)
    if version != VERSION:
        return None
    return seq, banderas, niveles


def empaquetar_estado(codigo, ultimo_seq, perdidos, fuera_de_orden, uptime_ms):
    return _ESTADO.pack(
        VERSION,
        codigo,
        ultimo_seq & 0xFFFF,
        min(perdidos, 0xFFFF),
        min(fuera_de_orden, 0xFFFF),
        uptime_ms & 0xFFFFFFFF,
    )


def desempaquetar_estado(datos):
    if len(datos) != TAM_ESTADO:
        return None
    version, codigo, ultimo_seq, perdidos, desorden, uptime = _ESTADO.unpack(datos)
    if version != VERSION:
        return None
    return {
        "codigo": ESTADOS.get(codigo, f"?{codigo}"),
        "ultimo_seq": ultimo_seq,
        "perdidos": perdidos,
        "desorden": desorden,
        "uptime_ms": uptime,
    }


def delta_seq(seq, ultimo):
    """Diferencia con signo entre secuencias, tolerando el desborde de 16 bits.

    Es la misma aritmética que hace el firmware: tratar el desborde como un
    salto hacia atrás descartaría un datagrama de cada 65536.
    """
    return ((seq - ultimo + 0x8000) & 0xFFFF) - 0x8000


def arco(niveles):
    """Los niveles como un arco de texto, de oreja izquierda a derecha."""
    simbolo = {0: " . ", 1: " o ", 2: " O ", 3: "[#]", 4: " ~ "}
    return "".join(simbolo.get(n, " ? ") for n in niveles)
