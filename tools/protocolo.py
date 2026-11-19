"""Formato de los datagramas del Puente LiDAR-ESP32.

Única definición compartida por las dos herramientas. Tiene que coincidir con
unity/Assets/Scripts/Protocolo.cs y firmware/src/main.cpp. Ver docs/protocolo.md.
"""

import struct

VERSION = 1

PUERTO_ESP32 = 50000  # escucha el ESP32: sondas y telemetria
PUERTO_APP = 50001  # escucha la app: respuesta de sonda y estado

SONDA = b"LIDR"
RESPUESTA_SONDA = b"ESP3"

N_ZONAS = 12
SIN_DATO = 0xFFFF

TAM_TELEMETRIA = 4 + 2 * N_ZONAS  # 28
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

# "<" fija little-endian y, de paso, elimina el relleno de alineación que
# struct insertaría con el formato nativo.
_TELEMETRIA = struct.Struct("<BBH" + "H" * N_ZONAS)
_ESTADO = struct.Struct("<BBHHHI")

assert _TELEMETRIA.size == TAM_TELEMETRIA, _TELEMETRIA.size
assert _ESTADO.size == TAM_ESTADO, _ESTADO.size


def empaquetar_telemetria(seq, banderas, zonas):
    """zonas: iterable de hasta 12 enteros en mm. Se rellena con SIN_DATO."""
    z = list(zonas)[:N_ZONAS]
    z += [SIN_DATO] * (N_ZONAS - len(z))
    return _TELEMETRIA.pack(VERSION, banderas, seq & 0xFFFF, *z)


def desempaquetar_telemetria(datos):
    """Devuelve (seq, banderas, [zonas]) o None si el datagrama no es válido."""
    if len(datos) != TAM_TELEMETRIA:
        return None
    version, banderas, seq, *zonas = _TELEMETRIA.unpack(datos)
    if version != VERSION:
        return None
    return seq, banderas, zonas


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


def grilla(zonas, cols=4):
    """Las zonas como una grilla de texto, para mirarlas en la terminal."""
    filas = []
    for i in range(0, len(zonas), cols):
        celdas = [
            "   --" if z == SIN_DATO else f"{z/1000:5.2f}" for z in zonas[i : i + cols]
        ]
        filas.append(" ".join(celdas))
    return "\n".join(filas)
