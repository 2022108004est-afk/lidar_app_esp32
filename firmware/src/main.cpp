// Puente LiDAR-ESP32 — seis motores de vibracion en arco de oreja a oreja.
//
// Recibe por UDP un nivel por motor, ya decidido por el telefono, y genera
// localmente el ritmo de los pulsos. Ver docs/protocolo.md.
//
// El reparto de responsabilidades es deliberado: el telefono decide QUE
// comunicar (que sector, con que urgencia) y el ESP32 decide COMO se siente
// (el ritmo). Generar los pulsos aca y no alla es lo que mantiene la
// vibracion estable aunque un datagrama llegue tarde: el ritmo no depende de
// la red.
//
// Este archivo es Arduino puro: si preferis el IDE de Arduino en lugar de
// PlatformIO, copia el contenido a un .ino junto a config.h.

#include <Arduino.h>
#include <string.h>
#include <WiFi.h>
#include <WiFiUdp.h>
#include "config.h"

// ---------------------------------------------------------------- protocolo

static const uint8_t  VERSION        = 0x02;
static const uint8_t  N_MOTORES      = 6;
static const uint8_t  TAM_TELEMETRIA = 4 + N_MOTORES;  // 10
static const uint8_t  TAM_ESTADO     = 12;

// Niveles que manda la app, uno por motor.
enum Nivel : uint8_t {
  NIV_APAGADO      = 0,
  NIV_AVISO        = 1,   // 2-3 m: pulsos lentos
  NIV_CUIDADO      = 2,   // 1-2 m: pulsos rapidos
  NIV_PELIGRO      = 3,   // <1 m: vibracion continua
  NIV_CAMINO_LIBRE = 4,   // modo brujula: por aqui hay espacio
  NIV_MAX          = 4,
};

static const uint8_t F_TRACKING_OK  = 1 << 0;
static const uint8_t F_DEPTH_VALIDO = 1 << 1;
static const uint8_t F_DEGRADADO    = 1 << 2;

enum Estado : uint8_t {
  EST_OK                = 0,
  EST_FAILSAFE_TIMEOUT  = 1,
  EST_PAQUETE_INVALIDO  = 2,
  EST_ACTUADOR_SATURADO = 3,
};

// ------------------------------------------------------------- actuadores

// ===========================================================================
// AQUI VA EL TRABAJO DEL COMPANERO DE HARDWARE.
//
// Los seis motores van en arco de oreja a oreja. El indice 0 es la oreja
// izquierda y el 5 la derecha, visto desde la persona:
//
//   m0     m1      m2      m3      m4     m5
//   IZQ   DIA-I   CEN-I   CEN-D   DIA-D   DER
//
// Cambiar de motores ERM a LRA, o de seis a ocho, toca PIN_MOTOR y
// INTENSIDAD y nada mas. El protocolo y la app no se enteran.
// ===========================================================================

// Pines por placa: en ESP32 clasico (WROOM) se usan GPIO32/33/25/26/27/14;
// en ESP32-C3 esos GPIO no existen (solo 0..21), asi que usa un respaldo valido.
#ifndef PIN_MOTORES
  #ifdef CONFIG_IDF_TARGET_ESP32C3
    #define PIN_MOTORES { 0, 1, 2, 3, 4, 5 }
  #else
    #define PIN_MOTORES { 32, 33, 25, 26, 27, 14 }
  #endif
#endif

static const uint8_t PIN_MOTOR[N_MOTORES] = PIN_MOTORES;

// Para el log: saber que sector se encendio sin contar posiciones a mano.
static const char* NOMBRE[N_MOTORES] = {
  "IZQ", "DIA-I", "CEN-I", "CEN-D", "DIA-D", "DER"
};

// 20 kHz queda por encima de lo audible: a frecuencias bajas el motor chilla
// y el zumbido molesta mas que la vibracion que se quiere comunicar.
#ifndef PWM_HZ
  #define PWM_HZ 20000
#endif
#ifndef PWM_BITS
  #define PWM_BITS 8
#endif

// Intensidad por nivel. La piel distingue mal 70 % de 80 %, asi que los tres
// niveles de alerta van al tope que el motor banca y lo que los diferencia es
// el ritmo. El modo "camino libre" va mas suave a proposito: no avisa de un
// peligro, guia.
//
// El tope no es 255. El ULN2803 cae ~0,9 V en saturacion, asi que de un riel
// de 5 V el motor ve ~4 V. Con motores de 3 V (los de celular o un mando, que
// es lo que se esta usando) eso es 33 % de sobretension si se sostiene, y
// "peligro" es continuo mientras dure la alerta. MOTOR_PWM_MAX limita el duty
// a ~75 % para que el promedio quede en ~3 V. Si el motor es de 5 V, definir
// MOTOR_PWM_MAX en 255 en config.h.
#ifndef MOTOR_PWM_MAX
  #define MOTOR_PWM_MAX 191   // 75 % de 255, para motores de 3 V
#endif

static const uint8_t INTENSIDAD[NIV_MAX + 1] = {
  0, MOTOR_PWM_MAX, MOTOR_PWM_MAX, MOTOR_PWM_MAX,
  (uint8_t)(MOTOR_PWM_MAX * 90 / 255)   // "camino libre" guarda la misma proporcion
};

// Ritmo de cada nivel, en ms encendido / ms apagado. 0 en apagado significa
// continuo.
struct Patron { uint16_t onMs, offMs; };
static const Patron PATRON[NIV_MAX + 1] = {
  {   0,   0 },   // apagado
  { 120, 680 },   // aviso: pulso lento, como el sensor de retroceso lejano
  {  90, 210 },   // cuidado: pulso rapido
  {   1,   0 },   // peligro: continuo
  { 400, 400 },   // camino libre: latido suave y lento, inconfundible
};

static uint8_t  nivel[N_MOTORES];        // lo ultimo que pidio el telefono
static bool     motorEncendido[N_MOTORES];
static uint8_t  motorDuty[N_MOTORES];
static uint32_t motorUltimoMs[N_MOTORES];

// LED de la placa como resumen del arco: muestra el nivel mas urgente de los
// seis, con el mismo ritmo. Existe para poder probar los patrones sin tener
// los seis motores conectados; no reemplaza a ninguna salida.
#ifndef PIN_LED_INTERNO
  #ifdef LED_BUILTIN
    #define PIN_LED_INTERNO LED_BUILTIN
  #elif defined(CONFIG_IDF_TARGET_ESP32C3)
    #define PIN_LED_INTERNO 8     // LED interno habitual en placas ESP32-C3 (evita chocar con GPIO2)
  #else
    #define PIN_LED_INTERNO 2     // GPIO2 en la mayoria de las DevKit clasicas
  #endif
#endif

// Brillo PWM del LED interno: a diferencia de la piel, el ojo si distingue
// intensidad, asi que en banco combina ritmo mas rapido + mayor brillo PWM
// conforme el obstaculo se acerca.
static const uint8_t LED_INTENSIDAD[NIV_MAX + 1] = {
  0,    // apagado (> 3 m)
  50,   // aviso (2-3 m): pulso lento + brillo suave
  140,  // cuidado (1-2 m): pulso rapido + brillo medio
  255,  // peligro (< 1 m): continuo + brillo maximo
  90,   // camino libre: latido suave
};

static bool     ledDisponible = true;
static bool     ledEncendido  = false;
static uint8_t  ledDuty       = 0;
static uint32_t ledUltimoMs   = 0;

static void escribirLedInterno(uint8_t duty) {
  ledDuty = duty;
  if (ledDisponible) ledcWrite(PIN_LED_INTERNO, duty);
}

static void escribirMotor(uint8_t i, uint8_t duty) {
  motorDuty[i] = duty;
  ledcWrite(PIN_MOTOR[i], duty);
}

static void irANeutro() {
  for (uint8_t i = 0; i < N_MOTORES; i++) {
    nivel[i] = NIV_APAGADO;
    motorEncendido[i] = false;
    escribirMotor(i, 0);
  }
  ledEncendido = false;
  escribirLedInterno(0);
}

// El nivel mas urgente del arco. "Camino libre" no compite con las alertas:
// es un modo distinto, no una urgencia mayor que peligro.
static uint8_t nivelResumen() {
  uint8_t peor = NIV_APAGADO;
  for (uint8_t i = 0; i < N_MOTORES; i++) {
    uint8_t v = nivel[i];
    if (v == NIV_CAMINO_LIBRE) { if (peor == NIV_APAGADO) peor = v; continue; }
    if (v > peor || peor == NIV_CAMINO_LIBRE) peor = v;
  }
  return peor;
}

// Guarda los niveles. No toca los motores: de eso se encarga
// actualizarMotores(), que corre en cada vuelta del loop.
static void aplicarNiveles(const uint8_t* n, uint8_t flags) {
  // Sin medicion valida no se inventa nada. El telefono igual manda el
  // datagrama para mantener vivo el watchdog, y eso es distinto de que se
  // haya ido: por eso aca se apaga, pero NO se entra en failsafe.
  if (!(flags & F_DEPTH_VALIDO)) {
    for (uint8_t i = 0; i < N_MOTORES; i++) nivel[i] = NIV_APAGADO;
    return;
  }

  for (uint8_t i = 0; i < N_MOTORES; i++) {
    nivel[i] = n[i] > NIV_MAX ? (uint8_t)NIV_APAGADO : n[i];
  }
}

// Genera el ritmo. No puede bloquear: un delay() aca frenaria el drenado de
// datagramas y retrasaria el watchdog.
static void actualizarMotores() {
  uint32_t ahora = millis();

  for (uint8_t i = 0; i < N_MOTORES; i++) {
    uint8_t  nv = nivel[i];
    Patron   p  = PATRON[nv];

    if (nv == NIV_APAGADO) {
      if (motorEncendido[i]) { motorEncendido[i] = false; escribirMotor(i, 0); }
      continue;
    }

    if (p.offMs == 0) {                      // continuo
      uint8_t objetivo = INTENSIDAD[nv];
      if (!motorEncendido[i] || motorDuty[i] != objetivo) {
        motorEncendido[i] = true;
        escribirMotor(i, objetivo);
      }
      continue;
    }

    uint16_t espera = motorEncendido[i] ? p.onMs : p.offMs;
    if (ahora - motorUltimoMs[i] >= espera) {
      motorUltimoMs[i]  = ahora;
      motorEncendido[i] = !motorEncendido[i];
      escribirMotor(i, motorEncendido[i] ? INTENSIDAD[nv] : 0);
    }
  }

  // Y el LED de la placa, con el mismo ritmo que el peor de los seis.
  uint8_t  nr = nivelResumen();
  Patron   pl = PATRON[nr];

  if (nr == NIV_APAGADO) {
    if (ledEncendido) { ledEncendido = false; escribirLedInterno(0); }
  } else if (pl.offMs == 0) {
    uint8_t objetivo = LED_INTENSIDAD[nr];
    if (!ledEncendido || ledDuty != objetivo) {
      ledEncendido = true;
      escribirLedInterno(objetivo);
    }
  } else {
    uint16_t espera = ledEncendido ? pl.onMs : pl.offMs;
    if (ahora - ledUltimoMs >= espera) {
      ledUltimoMs  = ahora;
      ledEncendido = !ledEncendido;
      escribirLedInterno(ledEncendido ? LED_INTENSIDAD[nr] : 0);
    }
  }
}

// Patron de alerta de fallo: tres rafagas cortas en los seis motores a la vez.
//
// Existe porque el silencio es ambiguo. Para una persona que no ve, "no vibra
// nada" tiene que poder distinguirse de "el sistema murio"; si no, va a seguir
// caminando creyendo que el camino esta libre. Es la unica parte del firmware
// que si bloquea, y puede: ya no hay nada que atender.
static void patronDeFallo() {
  for (uint8_t r = 0; r < 3; r++) {
    for (uint8_t i = 0; i < N_MOTORES; i++) escribirMotor(i, MOTOR_PWM_MAX);
    escribirLedInterno(MOTOR_PWM_MAX);
    delay(90);
    for (uint8_t i = 0; i < N_MOTORES; i++) escribirMotor(i, 0);
    escribirLedInterno(0);
    delay(110);
  }
}

// ------------------------------------------------------------------- estado

WiFiUDP udp;

static uint8_t  banderas    = 0;
static uint16_t ultimoSeq   = 0;
static bool     huboPrimero = false;

static uint32_t ultimoPaqueteMs = 0;
static bool     enFailsafe      = true;   // arrancamos seguros
static Estado   estadoActual    = EST_FAILSAFE_TIMEOUT;

static uint16_t cntPerdidos     = 0;
static uint16_t cntFueraDeOrden = 0;
static uint32_t cntInvalidos    = 0;
static uint32_t cntRecibidos    = 0;

static IPAddress ipApp;
static bool      conocemosApp   = false;
static uint32_t  ultimoEstadoMs = 0;

static uint8_t bufRx[64];

// -------------------------------------------------------------- telemetria

static bool procesarTelemetria(const uint8_t* p, int n) {
  if (n != TAM_TELEMETRIA || p[0] != VERSION) {
    cntInvalidos++;
    estadoActual = EST_PAQUETE_INVALIDO;
    return false;
  }

  uint16_t seq = (uint16_t)(p[2] | (p[3] << 8));

  // Resincronizar al volver de un corte. Si la app se reinicio, su contador
  // arranca de cero mientras nosotros guardamos el ultimo de antes, y la
  // regla de descartar atrasados rechazaria todo hasta que el contador nuevo
  // alcance al viejo: a 20 Hz, hasta 55 minutos de silencio. Detectado
  // probando con el emulador, donde costaba 39 segundos.
  //
  // Solo se hace saliendo de failsafe. Dentro de un enlace sano, un salto
  // hacia atras del contador es un datagrama atrasado y hay que descartarlo.
  if (enFailsafe) huboPrimero = false;

  if (huboPrimero) {
    // Resta en complemento a dos: maneja el desborde de 65535 a 0 sin
    // ningun caso especial.
    int16_t delta = (int16_t)(seq - ultimoSeq);

    if (delta <= 0) {
      // Datagrama atrasado o repetido. UDP no garantiza orden, y aplicarlo
      // haria que el motor volviera a una lectura vieja: un fallo
      // intermitente, dificilisimo de reproducir.
      cntFueraDeOrden++;
      return false;
    }
    if (delta > 1) cntPerdidos += (uint16_t)(delta - 1);
  }

  ultimoSeq   = seq;
  huboPrimero = true;
  banderas    = p[1];

  aplicarNiveles(p + 4, banderas);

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

#ifndef WIFI_MODO_AP
  #define WIFI_MODO_AP 0
#endif
#ifndef AP_SSID
  #define AP_SSID "PuenteLiDAR"
#endif
#ifndef AP_PASS
  #define AP_PASS "12345678"
#endif

// -------------------------------------------------------------------- setup

void setup() {
  Serial.begin(115200);
  delay(300);

  for (uint8_t i = 0; i < N_MOTORES; i++) {
    ledcAttach(PIN_MOTOR[i], PWM_HZ, PWM_BITS);
    if (PIN_MOTOR[i] == PIN_LED_INTERNO) ledDisponible = false;
  }
  if (ledDisponible) ledcAttach(PIN_LED_INTERNO, PWM_HZ, PWM_BITS);
  irANeutro();

  Serial.println();
  Serial.println("=== Puente LiDAR-ESP32 · 6 motores ===");

#if WIFI_MODO_AP
  // Punto de acceso dedicado en 2.4 GHz: cero aislamiento de clientes, sin
  // depender de routers ni del hotspot del iPhone.
  WiFi.mode(WIFI_AP);
  WiFi.softAP(AP_SSID, AP_PASS);
  delay(100);
  Serial.printf("Modo AP activo. Red: \"%s\" · Clave: \"%s\" · IP: ",
                AP_SSID, AP_PASS);
  Serial.println(WiFi.softAPIP());
#else
  // Diagnostico de WiFi antes de intentar conectar. Existe porque "Sin WiFi"
  // no dice POR QUE: si la red no aparece en este listado, es alcance o
  // banda, no la contrasena. Si aparece con cifrado WPA3, el ESP32 clasico
  // no lo soporta (solo WPA/WPA2).
  WiFi.mode(WIFI_STA);
  Serial.println("Buscando redes...");
  int redes = WiFi.scanNetworks();
  bool vistaRed = false;
  for (int i = 0; i < redes; i++) {
    bool esLaNuestra = WiFi.SSID(i) == WIFI_SSID;
    if (esLaNuestra) vistaRed = true;
    Serial.printf("  %s%-24s  rssi=%4ld dBm  %s\n",
                  esLaNuestra ? "-> " : "   ",
                  WiFi.SSID(i).c_str(), (long)WiFi.RSSI(i),
                  WiFi.encryptionType(i) == WIFI_AUTH_OPEN ? "abierta" : "cifrada");
  }
  if (!vistaRed) {
    Serial.printf("\"%s\" no aparecio en el escaneo: fuera de alcance, "
                  "o esta en 5 GHz y por eso el ESP32 no la ve.\n", WIFI_SSID);
  }
  WiFi.scanDelete();

  // Reintenta indefinidamente en lugar de rendirse.
  bool conectado = false;
  while (!conectado) {
    Serial.printf("Conectando a \"%s\"", WIFI_SSID);
    if (strlen(WIFI_PASS) > 0) WiFi.begin(WIFI_SSID, WIFI_PASS);
    else WiFi.begin(WIFI_SSID);

    uint32_t t0 = millis();
    while (WiFi.status() != WL_CONNECTED && millis() - t0 < 20000) {
      delay(300);
      Serial.print('.');
    }
    Serial.println();

    if (WiFi.status() == WL_CONNECTED) {
      conectado = true;
    } else {
      Serial.printf("WiFi.status() = %d "
                    "(0 idle, 1 sin SSID, 3 conectado, 4 clave incorrecta, "
                    "5/6 desconectado). Reintentando...\n", WiFi.status());
    }
  }

  Serial.print("Conectado. IP del ESP32: ");
  Serial.print(WiFi.localIP());
  Serial.print(" · Gateway: ");
  Serial.println(WiFi.gatewayIP());
#endif

  udp.begin(PUERTO_TELEMETRIA);
  Serial.printf("Escuchando UDP en el puerto %d\n", PUERTO_TELEMETRIA);
  Serial.println("Esperando la app...");

  ultimoPaqueteMs = millis();
}

// --------------------------------------------------------------------- loop

void loop() {
  // 1 — Drenar todo lo que haya llegado. Procesar un solo datagrama por
  //     iteracion dejaria crecer la cola y anadiria latencia.
  int n;
  while ((n = udp.parsePacket()) > 0) {
    int leidos = udp.read(bufRx, sizeof(bufRx));
    if (leidos <= 0) continue;

    // Sonda de descubrimiento: asi aprendemos la IP de la app sin que nadie
    // tenga que escribir direcciones a mano en ningun lado.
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

      // Si la telemetria llega pero nunca vimos la sonda (por ejemplo la
      // difusion esta bloqueada), la IP de origen sirve igual.
      if (!conocemosApp) {
        ipApp = udp.remoteIP();
        conocemosApp = true;
      }
    }
  }

  // 2 — Watchdog. Es la razon por la que este sistema es seguro: el modo de
  //     falla por defecto es avisar y detenerse, no seguir con la ultima orden.
  if (!enFailsafe && millis() - ultimoPaqueteMs > TIMEOUT_FAILSAFE_MS) {
    enFailsafe   = true;
    estadoActual = EST_FAILSAFE_TIMEOUT;

    Serial.printf("FAILSAFE: %d ms sin telemetria. Alerta y motores a cero.\n",
                  TIMEOUT_FAILSAFE_MS);

    irANeutro();
    patronDeFallo();      // que la persona SEPA que el sistema dejo de ver
    irANeutro();

    // El patron bloqueo ~600 ms: sin esto, el watchdog volveria a dispararse
    // de inmediato y la alerta se repetiria en bucle.
    ultimoPaqueteMs = millis();
  }

  // 3 — Generar el ritmo de los motores.
  actualizarMotores();

  // 4 — Reportar estado una vez por segundo.
  if (millis() - ultimoEstadoMs >= 1000) {
    ultimoEstadoMs = millis();
    enviarEstado();

    if (enFailsafe) {
#if WIFI_MODO_AP
      if (WiFi.softAPgetStationNum() > 0) {
        IPAddress ap = WiFi.softAPIP();
        IPAddress bcast(ap[0], ap[1], ap[2], 255);
        udp.beginPacket(bcast, PUERTO_APP);
        udp.write((const uint8_t*)"ESP3", 4);
        udp.endPacket();

        // Anuncio unicast a las primeras IPs DHCP del SoftAP (192.168.4.2..5)
        // para descubrimiento instantaneo incluso si iOS filtra broadcast.
        for (uint8_t host = 2; host <= 5; host++) {
          IPAddress dst(ap[0], ap[1], ap[2], host);
          udp.beginPacket(dst, PUERTO_APP);
          udp.write((const uint8_t*)"ESP3", 4);
          udp.endPacket();
        }
      }
#else
      IPAddress gw = WiFi.gatewayIP();
      if (gw != IPAddress(0, 0, 0, 0)) {
        udp.beginPacket(gw, PUERTO_APP);
        udp.write((const uint8_t*)"ESP3", 4);
        udp.endPacket();
      }
      udp.beginPacket(IPAddress(255, 255, 255, 255), PUERTO_APP);
      udp.write((const uint8_t*)"ESP3", 4);
      udp.endPacket();
#endif
    }

    static const char* SIMBOLO[NIV_MAX + 1] = { " . ", " o ", " O ", "[#]", " ~ " };
    Serial.printf("rx=%lu perdidos=%u desorden=%u invalidos=%lu | ",
                  (unsigned long)cntRecibidos, cntPerdidos, cntFueraDeOrden,
                  (unsigned long)cntInvalidos);
    for (uint8_t i = 0; i < N_MOTORES; i++) Serial.print(SIMBOLO[nivel[i]]);
    Serial.printf(" | led=%s", SIMBOLO[nivelResumen()]);

    // Nombrar los sectores activos: con seis posiciones, contar a mano en la
    // terminal es justo donde se cuelan los errores de diagnostico.
    Serial.print(" | ");
    bool alguno = false;
    for (uint8_t i = 0; i < N_MOTORES; i++) {
      if (nivel[i] == NIV_APAGADO) continue;
      if (alguno) Serial.print(",");
      Serial.printf("%s=%u", NOMBRE[i], nivel[i]);
      alguno = true;
    }
    if (!alguno) Serial.print("sin sectores activos");

#if WIFI_MODO_AP
    Serial.printf(" | clientes=%u | %s\n",
                  WiFi.softAPgetStationNum(),
                  enFailsafe ? "FAILSAFE" : "activo");
#else
    Serial.printf(" | %s\n", enFailsafe ? "FAILSAFE" : "activo");
#endif
  }
}
