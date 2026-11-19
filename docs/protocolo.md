# Protocolo Puente LiDAR-ESP32

Contrato entre la app y el firmware. **Cualquier cambio acá obliga a cambiar
las tres implementaciones:**

| Lado | Archivo |
|---|---|
| App (C#) | `unity/Assets/Scripts/Protocolo.cs` |
| Firmware (C++) | `firmware/src/main.cpp` |
| Herramientas (Python) | `tools/protocolo.py` |

Todo es **little-endian** y se escribe byte a byte a propósito, para no
depender del endianness ni del relleno de alineación de ninguna plataforma.

---

## Puertos

| Puerto | Escucha | Recibe |
|---|---|---|
| 50000 | ESP32 | sondas de descubrimiento y telemetría |
| 50001 | app | respuestas de sonda y datagramas de estado |

## Descubrimiento

La IP del ESP32 no está escrita en ningún lado. Con Unity cada recompilación
cuesta una vuelta completa por una máquina en la nube, así que un cambio de red
no puede implicar recompilar.

```
app  --- "LIDR" por difusion a 255.255.255.255:50000 --->  ESP32
app  <--------------- "ESP3" a <ip_app>:50001 ----------   ESP32
```

La app repite la sonda una vez por segundo mientras no conozca al ESP32. El
ESP32 aprende la IP de la app del campo de origen del datagrama. Si la difusión
está bloqueada pero la telemetría llega igual, ambos lados aprenden la IP del
otro del origen del primer datagrama válido.

## Telemetría · app → ESP32 · 28 bytes

| Offset | Bytes | Campo | Tipo | Notas |
|---:|---:|---|---|---|
| 0 | 1 | `version` | uint8 | `0x01` |
| 1 | 1 | `flags` | uint8 | ver abajo |
| 2 | 2 | `seq` | uint16 | contador incremental, con desborde |
| 4 | 24 | `zonas[12]` | uint16[] | distancia en mm; `0xFFFF` = sin dato |
| | **28** | | | |

### Banderas

| Bit | Nombre | Significado |
|---:|---|---|
| 0 | `TRACKING_OK` | la sesión de AR está siguiendo correctamente |
| 1 | `DEPTH_VALIDO` | este datagrama trae una medición real |
| 2 | `DEGRADADO` | hay profundidad pero el tracking no es confiable |

El datagrama se envía **siempre**, incluso sin medición válida: es lo que
mantiene vivo el watchdog y distingue «estoy acá pero no veo» de «me fui».
Cuando `DEPTH_VALIDO` está en cero, las doce zonas valen `0xFFFF`.

### Orden de las zonas

Visto desde la cámara, fila superior primero, de izquierda a derecha:

```
z0   z1   z2   z3     fila superior
z4   z5   z6   z7     fila media
z8   z9  z10  z11     fila inferior
```

### El centinela

`0xFFFF` significa **«el sensor no sabe»**, no «está despejado». Se emite
cuando menos del 5 % de los píxeles de la zona superan el umbral de confianza.
Tratarlo como «lejos» es la vía rápida a que un actuador se mueva hacia un
obstáculo que sí estaba ahí.

Las distancias se **acotan** a `[200, 5000]` mm en lugar de invalidarse: «hay
algo pegado al sensor» es información accionable, y «más lejos que el alcance»
equivale a despejado.

## Estado · ESP32 → app · 12 bytes

| Offset | Bytes | Campo | Tipo |
|---:|---:|---|---|
| 0 | 1 | `version` | uint8 |
| 1 | 1 | `codigo` | uint8 |
| 2 | 2 | `ultimo_seq` | uint16 |
| 4 | 2 | `perdidos` | uint16 |
| 6 | 2 | `fuera_de_orden` | uint16 |
| 8 | 4 | `uptime_ms` | uint32 |
| | **12** | | |

Códigos: `0` OK · `1` failsafe por timeout · `2` paquete inválido ·
`3` actuador saturado. Se envía una vez por segundo.

---

## Las dos reglas que hacen seguro el sistema

UDP no garantiza entrega **ni orden**, y esto mueve cosas físicas. De ahí dos
reglas que el receptor debe cumplir y que están implementadas tanto en el
firmware como en `tools/esp32_falso.py`:

### 1. Descartar lo atrasado

```c
int16_t delta = (int16_t)(seq - ultimoSeq);
if (delta <= 0) { fueraDeOrden++; return; }   // atrasado o repetido
if (delta > 1)  { perdidos += delta - 1; }
ultimoSeq = seq;
```

La resta en complemento a dos maneja el desborde de 65535 a 0 sin ningún caso
especial. Sin esta comprobación, un datagrama retrasado por la red hace que el
actuador retroceda a una lectura vieja: un fallo intermitente, dificilísimo de
reproducir, y que se previene con tres líneas.

### 2. Failsafe por timeout

Cada datagrama válido rearma un temporizador de **200 ms**. Si vence —se cerró
la app, se cayó el WiFi, se bloqueó el teléfono— los actuadores van a posición
neutra. El ESP32 **arranca en failsafe**, así que nunca se mueve antes de
recibir una orden real.

Se prueba con `python3 tools/emulador.py --ip <esp32> --cortes`.
