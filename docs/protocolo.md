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

## Telemetría · app → ESP32 · 10 bytes

| Offset | Bytes | Campo | Tipo | Notas |
|---:|---:|---|---|---|
| 0 | 1 | `version` | uint8 | `0x02` |
| 1 | 1 | `flags` | uint8 | ver abajo |
| 2 | 2 | `seq` | uint16 | contador incremental, con desborde |
| 4 | 6 | `nivel[6]` | uint8[] | un nivel por motor |
| | **10** | | | |

### Banderas

| Bit | Nombre | Significado |
|---:|---|---|
| 0 | `TRACKING_OK` | la sesión de AR está siguiendo correctamente |
| 1 | `DEPTH_VALIDO` | este datagrama trae una medición real |
| 2 | `DEGRADADO` | hay profundidad pero el tracking no es confiable |

El datagrama se envía **siempre**, incluso sin medición válida: es lo que
mantiene vivo el watchdog y distingue «estoy acá pero no veo» de «me fui».
Cuando `DEPTH_VALIDO` está en cero, los seis niveles valen 0.

### Por qué viajan niveles y no distancias

El teléfono decide **qué** comunicar y el ESP32 decide **cómo se siente**. El
ritmo de los pulsos se genera en la placa con `millis()`, así la vibración no
tiembla cuando un datagrama llega tarde: el ritmo no depende de la red.

### Los niveles

| Valor | Nombre | Distancia | Patrón |
|---:|---|---|---|
| 0 | apagado | — | nada |
| 1 | aviso | 2–3 m | pulsos lentos (120 ms on / 680 off) |
| 2 | cuidado | 1–2 m | pulsos rápidos (90 / 210) |
| 3 | peligro | < 1 m | vibración continua |
| 4 | camino libre | — | latido suave (400 / 400), modo brújula |

Los umbrales tienen **histéresis**: se entra a «peligro» a 1000 mm y se sale a
1200. Sin eso, un obstáculo justo en el límite hace saltar el motor entre dos
ritmos y se vuelve ilegible.

La piel distingue mal una intensidad del 70 % de una del 80 %, pero sí
distingue el ritmo. Por eso los tres niveles de alerta van a intensidad plena
y lo que los diferencia es el patrón, como el sensor de retroceso de un auto.
«Camino libre» es la excepción: va más suave porque no avisa de un peligro,
guía.

### Orden de los motores

Arco de oreja a oreja, visto desde la persona:

```
 m0      m1        m2      m3       m4        m5
izq   izq-frente  frente  frente  der-frente  der
```

### Como máximo dos motores a la vez

La app activa solo los uno o dos sectores más peligrosos y apaga el resto. Con
diez obstáculos alrededor, diez motores vibrando son ruido y la persona no
puede saber cuál importa. La prioridad no es la distancia sino el **tiempo
hasta el choque** (distancia dividida por la velocidad de acercamiento): una
pared al costado a 1 m que no se acerca importa menos que un poste a 2 m al
que vamos de frente.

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

## Las tres reglas que hacen seguro el sistema

UDP no garantiza entrega **ni orden**, y esto mueve cosas físicas. De ahí tres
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

Cada datagrama válido rearma un temporizador de **300 ms**. Si vence —se cerró
la app, se cayó el WiFi, se bloqueó el teléfono— los actuadores van a posición
neutra. El ESP32 **arranca en failsafe**, así que nunca se mueve antes de
recibir una orden real.

Se prueba con `python3 tools/emulador.py --ip <esp32> --cortes`.

> El sentinela `0xFFFF` y la grilla de 12 zonas pertenecían a la versión 1
> del protocolo, cuando viajaban distancias. Desde la v2 el ESP32 no ve
> milímetros: la reducción, el suavizado y la decisión de nivel ocurren
> enteros en el teléfono.
