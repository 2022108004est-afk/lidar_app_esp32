// Puente LiDAR-ESP32 — receptor de telemetría y control de actuadores.
//
// Recibe por UDP un vector de 12 distancias en milímetros medidas por el LiDAR
// del iPhone, y las traduce a movimiento. Ver docs/protocolo.md.
//
// Este archivo es Arduino puro: si preferís el IDE de Arduino en lugar de
// PlatformIO, copiá el contenido a un .ino junto a config.h.

#include <Arduino.h>
#include <string.h>
#include <WiFi.h>
#include <WiFiUdp.h>
#include "config.h"

// ---------------------------------------------------------------- protocolo

static const uint8_t  VERSION          = 0x01;
static const uint8_t  N_ZONAS          = 12;
static const uint8_t  TAM_TELEMETRIA   = 4 + 2 * N_ZONAS;  // 28
static const uint8_t  TAM_ESTADO       = 12;
static const uint16_t SIN_DATO         = 0xFFFF;

// Banderas que manda la app
static const uint8_t F_TRACKING_OK  = 1 << 0;
static const uint8_t F_DEPTH_VALIDO = 1 << 1;
static const uint8_t F_DEGRADADO    = 1 << 2;

// Códigos de estado que devolvemos
enum Estado : uint8_t {
  EST_OK                 = 0,
  EST_FAILSAFE_TIMEOUT   = 1,
  EST_PAQUETE_INVALIDO   = 2,
  EST_ACTUADOR_SATURADO  = 3,
};

// ------------------------------------------------------------------- estado

WiFiUDP udp;

static uint16_t zonas[N_ZONAS];
static uint8_t  banderas      = 0;
static uint16_t ultimoSeq     = 0;
static bool     huboPrimero   = false;

static uint32_t ultimoPaqueteMs = 0;
static bool     enFailsafe      = true;   // arrancamos seguros
static Estado   estadoActual    = EST_FAILSAFE_TIMEOUT;

static uint16_t cntPerdidos     = 0;
static uint16_t cntFueraDeOrden = 0;
static uint32_t cntInvalidos    = 0;
static uint32_t cntRecibidos    = 0;

static IPAddress ipApp;
static bool      conocemosApp = false;
static uint32_t  ultimoEstadoMs = 0;

static uint8_t  bufRx[64];

// ------------------------------------------------------------- actuadores

// ===========================================================================
// AQUÍ VA EL TRABAJO DEL COMPAÑERO DE HARDWARE.
//
// Todo el mapeo de distancias a movimiento vive en estas dos funciones, y solo
// en estas dos. Esa separación es deliberada: cambiar de servos a motores de
// vibración, o de un actuador a cinco, no toca el protocolo ni la app.
//
// Las zonas llegan en milímetros, en este orden visto desde la cámara:
//
//      z0   z1   z2   z3        fila superior
//      z4   z5   z6   z7        fila media
//      z8   z9  z10  z11        fila inferior
//
// SIN_DATO (0xFFFF) significa "el sensor no sabe", que NO es lo mismo que
// "está despejado". Tratarlos igual es la vía rápida a que el actuador se
// mueva hacia un obstáculo que sí estaba ahí.
// ===========================================================================

static void aplicarZonas(const uint16_t* z, uint8_t flags) {
  // Sin medición válida no se actúa: se mantiene la última posición segura.
  if (!(flags & F_DEPTH_VALIDO)) {
    return;
  }

  // Ejemplo mínimo mientras no haya actuadores definidos: la distancia más
  // cercana de la fila media, ignorando las zonas sin dato.
  uint16_t masCerca = SIN_DATO;
  for (uint8_t i = 4; i < 8; i++) {
    if (z[i] != SIN_DATO && (masCerca == SIN_DATO || z[i] < masCerca)) {
      masCerca = z[i];
    }
  }

  // TODO(hardware): reemplazar por el control real.
  //
  //   servo.write(map(constrain(masCerca, 300, 3000), 300, 3000, 0, 180));
  //   ledcWrite(CANAL_VIBRADOR, masCerca < 800 ? 200 : 0);
  //
  (void)masCerca;
}

static void irANeutro() {
  // TODO(hardware): posición segura de cada actuador.
  //
  //   servo.write(90);
  //   ledcWrite(CANAL_VIBRADOR, 0);
  //   digitalWrite(PIN_BUZZER, LOW);
  //
}

// -------------------------------------------------------------- telemetría

// Devuelve true si el datagrama era telemetría válida y está en orden.
static bool procesarTelemetria(const uint8_t* p, int n) {
  if (n != TAM_TELEMETRIA || p[0] != VERSION) {
    cntInvalidos++;
    estadoActual = EST_PAQUETE_INVALIDO;
    return false;
  }

  uint16_t seq = (uint16_t)(p[2] | (p[3] << 8));

  if (huboPrimero) {
    // Resta en complemento a dos: maneja el desborde de 65535 a 0 sin
    // ningún caso especial.
    int16_t delta = (int16_t)(seq - ultimoSeq);

    if (delta <= 0) {
      // Datagrama atrasado o repetido. UDP no garantiza orden, y aplicarlo
      // haría que el actuador retrocediera a una lectura vieja: un fallo
      // intermitente, dificilísimo de reproducir.
      cntFueraDeOrden++;
      return false;
    }
    if (delta > 1) {
      cntPerdidos += (uint16_t)(delta - 1);
    }
  }

  ultimoSeq   = seq;
  huboPrimero = true;
  banderas    = p[1];

  for (uint8_t i = 0; i < N_ZONAS; i++) {
    zonas[i] = (uint16_t)(p[4 + i * 2] | (p[4 + i * 2 + 1] << 8));
  }

  cntRecibidos++;
  return true;
}

static void enviarEstado() {
  if (!conocemosApp) return;

  uint8_t  b[TAM_ESTADO];
  uint32_t up = millis();

  b[0]  = VERSION;
  b[1]  = (uint8_t)estadoActual;
  b[2]  = (uint8_t)(ultimoSeq & 0xFF);
  b[3]  = (uint8_t)(ultimoSeq >> 8);
  b[4]  = (uint8_t)(cntPerdidos & 0xFF);
  b[5]  = (uint8_t)(cntPerdidos >> 8);
  b[6]  = (uint8_t)(cntFueraDeOrden & 0xFF);
  b[7]  = (uint8_t)(cntFueraDeOrden >> 8);
  b[8]  = (uint8_t)(up & 0xFF);
  b[9]  = (uint8_t)((up >> 8) & 0xFF);
  b[10] = (uint8_t)((up >> 16) & 0xFF);
  b[11] = (uint8_t)((up >> 24) & 0xFF);

  udp.beginPacket(ipApp, PUERTO_APP);
  udp.write(b, TAM_ESTADO);
  udp.endPacket();
}

// -------------------------------------------------------------------- setup

void setup() {
  Serial.begin(115200);
  delay(300);

  for (uint8_t i = 0; i < N_ZONAS; i++) zonas[i] = SIN_DATO;
  irANeutro();

  Serial.println();
  Serial.println("=== Puente LiDAR-ESP32 ===");
  Serial.printf("Conectando a \"%s\"", WIFI_SSID);

  WiFi.mode(WIFI_STA);
  WiFi.begin(WIFI_SSID, WIFI_PASS);

  uint32_t t0 = millis();
  while (WiFi.status() != WL_CONNECTED && millis() - t0 < 20000) {
    delay(300);
    Serial.print('.');
  }
  Serial.println();

  if (WiFi.status() != WL_CONNECTED) {
    Serial.println("Sin WiFi. Revisá config.h y que la red sea de 2.4 GHz:");
    Serial.println("el ESP32-C3 no ve redes de 5 GHz.");
    return;
  }

  Serial.print("Conectado. IP del ESP32: ");
  Serial.println(WiFi.localIP());

  udp.begin(PUERTO_TELEMETRIA);
  Serial.printf("Escuchando UDP en el puerto %d\n", PUERTO_TELEMETRIA);
  Serial.println("Esperando la sonda de descubrimiento de la app...");

  ultimoPaqueteMs = millis();
}

// --------------------------------------------------------------------- loop

void loop() {
  // 1 — Drenar todo lo que haya llegado. Procesar un solo datagrama por
  //     iteración dejaría crecer la cola y añadiría latencia.
  int n;
  while ((n = udp.parsePacket()) > 0) {
    int leidos = udp.read(bufRx, sizeof(bufRx));
    if (leidos <= 0) continue;

    // Sonda de descubrimiento: así aprendemos la IP de la app sin que nadie
    // tenga que escribir direcciones a mano en ningún lado.
    if (leidos == 4 && memcmp(bufRx, "LIDR", 4) == 0) {
      ipApp = udp.remoteIP();
      conocemosApp = true;

      udp.beginPacket(ipApp, PUERTO_APP);
      udp.write((const uint8_t*)"ESP3", 4);
      udp.endPacket();

      Serial.print("Sonda recibida. App en ");
      Serial.println(ipApp);
      continue;
    }

    if (procesarTelemetria(bufRx, leidos)) {
      ultimoPaqueteMs = millis();

      if (enFailsafe) {
        enFailsafe = false;
        Serial.println("Enlace recuperado: saliendo de failsafe.");
      }
      estadoActual = EST_OK;

      // Si la telemetría llega pero nunca vimos la sonda (por ejemplo la
      // difusión está bloqueada), la IP de origen sirve igual.
      if (!conocemosApp) {
        ipApp = udp.remoteIP();
        conocemosApp = true;
      }

      aplicarZonas(zonas, banderas);
    }
  }

  // 2 — Watchdog. Es la razón por la que este sistema es seguro: el modo de
  //     falla por defecto es detenerse, no seguir con la última orden.
  if (!enFailsafe && millis() - ultimoPaqueteMs > TIMEOUT_FAILSAFE_MS) {
    enFailsafe   = true;
    estadoActual = EST_FAILSAFE_TIMEOUT;
    irANeutro();
    Serial.printf("FAILSAFE: %d ms sin telemetria. Actuadores a neutro.\n",
                  TIMEOUT_FAILSAFE_MS);
  }

  // 3 — Reportar estado una vez por segundo.
  if (millis() - ultimoEstadoMs >= 1000) {
    ultimoEstadoMs = millis();
    enviarEstado();

    Serial.printf(
      "rx=%lu perdidos=%u desorden=%u invalidos=%lu | "
      "z: %5u %5u %5u %5u / %5u %5u %5u %5u / %5u %5u %5u %5u | %s\n",
      (unsigned long)cntRecibidos, cntPerdidos, cntFueraDeOrden,
      (unsigned long)cntInvalidos,
      zonas[0], zonas[1], zonas[2],  zonas[3],
      zonas[4], zonas[5], zonas[6],  zonas[7],
      zonas[8], zonas[9], zonas[10], zonas[11],
      enFailsafe ? "FAILSAFE" : "activo");
  }
}
