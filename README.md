# Puente LiDAR-ESP32

Una app hecha en Unity lee el escáner LiDAR de un iPhone 15 Pro Max, recorta la
franja que va de 1,05 a 1,50 m de altura, la reduce a 6 sectores en arco de
oreja a oreja y envía por UDP un nivel de alerta por sector. Un ESP32 los
traduce a seis motores de vibración.

Documento de diseño: <https://claude.ai/code/artifact/74223786-ee1c-4134-a1f5-74455de7f7b5>
Contrato de red: [`docs/protocolo.md`](docs/protocolo.md)

**Alcance de este repositorio: software.** Los actuadores y el cableado son
trabajo del compañero de hardware; el punto de contacto son las dos funciones
`aplicarZonas()` e `irANeutro()` en `firmware/src/main.cpp`, y nada más.

---

## Lo que hace falta conseguir

### Para la app (todo corre en Windows)

| Qué | Para qué | Costo |
|---|---|---|
| **Unity Hub** + Unity 6 LTS, con el módulo **iOS Build Support** | escribir y compilar la app | gratis |
| Paquetes **AR Foundation** y **Apple ARKit XR Plugin** | acceso al LiDAR | gratis, vienen con Unity |
| Cuenta en **Codemagic** (o Unity Build Automation) | la máquina macOS que convierte el proyecto en IPA | tier gratuito |
| Cuenta de **GitHub** | Codemagic compila desde un repositorio git | gratis |
| **Sideloadly** (o AltStore) + **Apple Devices** de Microsoft Store | firmar e instalar el IPA por cable | gratis |
| **Apple ID** | firmar la app | gratis |

La cuenta Apple Developer de pago (99 USD/año) **no es necesaria**. Compra dos
cosas: que la firma dure un año en lugar de 7 días, y poder instalar por
TestFlight sin cable. Nada de eso hace falta para que el trabajo funcione, pero
sí reduce el riesgo el día de la presentación.

### Para el firmware

| Qué | Nota |
|---|---|
| **PlatformIO** (extensión de VS Code) o **Arduino IDE** | `firmware/src/main.cpp` es Arduino puro, sirve en los dos |
| Soporte de placas **ESP32 de Espressif** | PlatformIO lo baja solo |
| **Cable USB** para el ESP32 | |

### Hardware

- iPhone 15 Pro Max y su **cable USB-C** (para instalar la app).
- ESP32-C3 mini.
- Una red WiFi de **2.4 GHz** compartida. Para la demo, el **hotspot del
  iPhone**: el WiFi institucional suele tener aislamiento de clientes, que
  bloquea el UDP entre dispositivos sin dar ningún error visible.

---

## Arranque

### Antes que nada: mover el repositorio al lado de Windows

Unity corre en Windows y no trabaja de forma confiable sobre rutas `\\wsl$`.
Conviene que el proyecto viva en el disco de Windows, desde donde WSL igual lo
alcanza:

```bash
mv /home/juanc/lidar_app /mnt/c/Users/juanc/lidar_app
cd /mnt/c/Users/juanc/lidar_app
```

Queda accesible como `C:\Users\juanc\lidar_app` para Unity y como
`/mnt/c/Users/juanc/lidar_app` para git, Python y la terminal.

### Fase 0 — Validar la cadena de compilación

**Esto primero, con una app vacía.** Es el mayor riesgo técnico del trabajo y
se despacha en una tarde. Descubrir que un eslabón falla con un proyecto de
cinco minutos cuesta mucho menos que descubrirlo con el trabajo terminado.

1. Unity Hub → nuevo proyecto 3D → agregar un texto en pantalla.
2. Window → Package Manager → instalar **AR Foundation** y **Apple ARKit XR Plugin**.
3. Project Settings → XR Plug-in Management → iOS → marcar **ARKit**.
4. Player Settings → iOS → completar **Camera Usage Description**, y poner
   Target minimum iOS en 14 o más.
5. Build → sale una carpeta de proyecto Xcode, no un IPA.
6. Subir a GitHub, conectar Codemagic, compilar, bajar el IPA.
7. Sideloadly → instalar en el iPhone → verlo abrir.

Si eso funciona, el resto es programar.

### Fase 1 — Firmware, sin depender de la app

El firmware se prueba completo con un iPhone falso, así que esta fase y todo el
trabajo de hardware pueden avanzar en paralelo mientras la app no exista.

```bash
cp firmware/src/config.h.ejemplo firmware/src/config.h
# editar config.h con el SSID y la contrasena

cd firmware
pio run -e esp32c3 -t upload      # o -e lolin_c3_mini / -e xiao_esp32c3
pio device monitor
```

El monitor imprime la IP del ESP32. Desde otra terminal:

```bash
# Obstaculo que se acerca y se aleja
python3 tools/emulador.py --descubrir --escena acercarse

# Red mala: 20 % de perdida y 10 % de datagramas desordenados
python3 tools/emulador.py --ip <ip-del-esp32> --perdida 0.2 --desorden 0.1

# Cortar la emision para ver entrar el failsafe
python3 tools/emulador.py --ip <ip-del-esp32> --cortes
```

Escenas disponibles: `estatico`, `acercarse`, `barrido`, `ruido`.

### Fase 2 — App, sin depender del ESP32

1. Copiar `unity/Assets/` dentro del `Assets/` del proyecto de Unity.
2. **Probar la lógica sin teléfono**: menú `PuenteLidar > Probar DepthZones`.
   Son 25 pruebas sobre datos sintéticos y corren en el editor, en Windows, en
   un segundo. Acá se ajustan los umbrales, no en el teléfono.
3. En la escena: AR Session, XR Origin con AR Camera. Agregar
   **AROcclusionManager** a la AR Camera, y `LidarBridge` + `ZoneHud` a un
   objeto cualquiera, con el AROcclusionManager asignado en el inspector.
4. Compilar, instalar, apuntar el teléfono a una pared. El HUD muestra la
   grilla con distancias en metros.

Para probar el envío sin tener la placa delante, un ESP32 falso en la PC:

```bash
python3 tools/esp32_falso.py
```

Imprime la grilla que recibe, cuenta pérdidas y desorden, y aplica el mismo
failsafe de 200 ms que el firmware real.

### Fase 3 — Unir los dos lados

Con el ESP32 y el iPhone en la misma red, la app descubre la placa sola. Si no
se encuentran, el orden de diagnóstico es: ¿misma red de 2.4 GHz? ¿aceptó iOS
el permiso de red local? ¿hay aislamiento de clientes en el WiFi?

---

## Estructura

```
unity/Assets/
  Scripts/
    ZoneGridConfig.cs   parametros de la reduccion y de la banda de altura
    DepthZones.cs       FUNCION PURA: profundidad -> 6 distancias
    Priorizador.cs      FUNCION PURA: distancias -> nivel por motor
    Protocolo.cs        formato de los datagramas
    UdpLink.cs          socket, descubrimiento, envio y estado
    LidarBridge.cs      AR Foundation -> reduccion -> red
    ZoneHud.cs          HUD de depuracion en pantalla
  Editor/
    IosPostProcess.cs   inyecta el permiso de red local en Info.plist
    DepthZonesSelfTest.cs  25 pruebas, menu PuenteLidar

firmware/
  platformio.ini        tres entornos de placa
  src/config.h.ejemplo  credenciales y timeout (copiar a config.h)
  src/main.cpp          receptor UDP, orden, failsafe, patrones de vibracion

tools/
  protocolo.py          definicion compartida del formato
  emulador.py           iPhone falso: valida el firmware
  esp32_falso.py        ESP32 falso: valida la app

docs/protocolo.md       el contrato entre las tres implementaciones
```

## Dos decisiones que conviene no deshacer

**`DepthZones` y `Priorizador` no conocen Unity, ni AR Foundation, ni la red.**
Entra un arreglo de profundidad y uno de confianza, sale un nivel por motor. Esa pureza es
lo único que permite probar la lógica en Windows en un segundo, en lugar de
veinte minutos por vuelta a la nube. Si algún día necesita el `Time.deltaTime`
o un socket, es señal de que la responsabilidad va en otra clase.

**El failsafe está desde la primera versión del firmware, no al final.** Esto
mueve cosas físicas sobre un transporte que no garantiza entrega ni orden. El
modo de falla por defecto tiene que ser detenerse.
