// Lettore/scrittore di tag Bambu Lab per ESP32-S3 Zero + RC522, comandato via USB.
//
// Comandi (una riga ciascuno):
//   PING                 -> PONG BAMBU-RW 2
//   DATA <n> <32 hex>    -> ACK <n>          (carica il blocco n dell'immagine da scrivere)
//   READ                 -> WAIT, poi UID / BLOCK... / END, oppure EMPTY <uid>
//   WRITE                -> WAIT, PROG <n>..., OK <uid>  (se il tag è già scritto: USED <uid>, poi ERR)
//   ERASE <uid>          -> WAIT, PROG <n>..., OK <uid>  (riporta un tag CUID già scritto allo stato vuoto)
//   CANCEL               -> interrompe l'attesa del tag
// Ogni errore è "ERR <messaggio>".
#include <hal/usb_serial_jtag_ll.h>
#include <SPI.h>
#include <MFRC522.h>
#include <psa/crypto.h>

constexpr uint8_t PIN_SCK = 12, PIN_MOSI = 11, PIN_MISO = 13, PIN_SS = 10, PIN_RST = 9;
constexpr uint32_t CARD_TIMEOUT_MS = 30000;
constexpr uint32_t RETRY_TIMEOUT_MS = 10000;  // senza progressi

MFRC522 rfid(PIN_SS, PIN_RST);

uint8_t image[64][16];
uint64_t loaded = 0;  // un bit per ogni blocco ricevuto

// ---------------------------------------------------------------- chiavi

void hmacSha256(const uint8_t *key, size_t keyLen, const uint8_t *data, size_t dataLen, uint8_t out[32]) {
  psa_key_attributes_t attributes = PSA_KEY_ATTRIBUTES_INIT;
  psa_set_key_type(&attributes, PSA_KEY_TYPE_HMAC);
  psa_set_key_usage_flags(&attributes, PSA_KEY_USAGE_SIGN_MESSAGE);
  psa_set_key_algorithm(&attributes, PSA_ALG_HMAC(PSA_ALG_SHA_256));

  psa_key_id_t id = 0;
  size_t outLen = 0;
  psa_crypto_init();
  psa_import_key(&attributes, key, keyLen, &id);
  psa_mac_compute(id, PSA_ALG_HMAC(PSA_ALG_SHA_256), data, dataLen, out, 32, &outLen);
  psa_destroy_key(id);
}

// HKDF-SHA256: le 16 chiavi A o B (6 byte ciascuna) derivate dall'UID
void deriveKeys(const uint8_t *uid, size_t uidLen, uint8_t keys[16][6], char type = 'A') {
  static const uint8_t salt[16] = {0x9a, 0x75, 0x9c, 0xf2, 0xc4, 0xf7, 0xca, 0xff,
                                   0x22, 0x2c, 0xb9, 0x76, 0x9b, 0x41, 0xbc, 0x96};
  const uint8_t info[7] = {'R', 'F', 'I', 'D', '-', (uint8_t)type, '\0'};

  uint8_t prk[32];
  hmacSha256(salt, sizeof(salt), uid, uidLen, prk);

  uint8_t t[32];
  uint8_t input[32 + sizeof(info) + 1];
  size_t tLen = 0, done = 0;
  uint8_t *out = &keys[0][0];

  for (uint8_t counter = 1; done < 16 * 6; counter++) {
    memcpy(input, t, tLen);
    memcpy(input + tLen, info, sizeof(info));
    input[tLen + sizeof(info)] = counter;
    hmacSha256(prk, sizeof(prk), input, tLen + sizeof(info) + 1, t);
    tLen = sizeof(t);

    size_t n = min(sizeof(t), 16 * 6 - done);
    memcpy(out + done, t, n);
    done += n;
  }
}

// ---------------------------------------------------------------- utilità

void printHex(const uint8_t *data, size_t len) {
  for (size_t i = 0; i < len; i++) Serial.printf("%02X", data[i]);
}

void reply(const char *tag, const uint8_t *data, size_t len) {
  Serial.print(tag);
  Serial.print(' ');
  printHex(data, len);
  Serial.println();
}

bool fail(const String &message) {
  Serial.println("ERR " + message);
  return false;
}

bool cancelRequested() {
  if (!Serial.available()) return false;
  String line = Serial.readStringUntil('\n');
  line.trim();
  return line == "CANCEL";
}

// Riavvia il lettore alternando il guadagno: al massimo il ricevitore satura con
// alcuni tag, che rispondono solo a un guadagno più basso
void restartReader() {
  static const uint8_t gains[] = {MFRC522::RxGain_23dB, MFRC522::RxGain_33dB, MFRC522::RxGain_max};
  static uint8_t next = 0;
  rfid.PCD_Init();
  rfid.PCD_SetAntennaGain(gains[next++ % 3]);
  delay(10);  // il tag deve alimentarsi dal campo prima di poter rispondere
}

bool waitForCard() {
  Serial.println("WAIT");
  uint32_t start = millis();
  while (millis() - start < CARD_TIMEOUT_MS) {
    if (cancelRequested()) return fail("Operazione annullata");
    uint8_t atqa[2];
    uint8_t size = sizeof(atqa);
    // WakeupA trova anche un tag già appoggiato e messo in HALT
    restartReader();
    if (rfid.PICC_WakeupA(atqa, &size) == MFRC522::STATUS_OK && rfid.PICC_ReadCardSerial()) {
      if (rfid.PICC_GetType(rfid.uid.sak) != MFRC522::PICC_TYPE_MIFARE_1K)
        return fail("Il tag non è un MIFARE Classic 1K");
      if (rfid.uid.size != 4) return fail("Il tag ha un UID di 7 byte, ne serve uno di 4");
      return true;
    }
    delay(100);
  }
  return fail("Nessun tag rilevato");
}

// Riseleziona il tag: necessario dopo un'autenticazione fallita o un cambio di UID
bool reselect() {
  rfid.PCD_StopCrypto1();
  rfid.PICC_HaltA();
  for (uint8_t attempt = 0; attempt < 5; attempt++) {
    uint8_t atqa[2];
    uint8_t size = sizeof(atqa);
    if (rfid.PICC_WakeupA(atqa, &size) == MFRC522::STATUS_OK && rfid.PICC_ReadCardSerial()) return true;
    delay(20);
  }
  return false;
}

uint16_t reselectFails = 0;  // diagnostica

bool auth(uint8_t sector, const uint8_t *keyBytes, byte command = MFRC522::PICC_CMD_MF_AUTH_KEY_A) {
  if (!reselect()) {
    reselectFails++;
    return false;
  }
  MFRC522::MIFARE_Key key;
  memcpy(key.keyByte, keyBytes, 6);
  return rfid.PCD_Authenticate(command, sector * 4, &key, &rfid.uid) ==
         MFRC522::STATUS_OK;
}

bool readBlock(uint8_t block, uint8_t *out) {
  uint8_t buffer[18];
  uint8_t size = sizeof(buffer);
  if (rfid.MIFARE_Read(block, buffer, &size) != MFRC522::STATUS_OK) return false;
  memcpy(out, buffer, 16);
  return true;
}

bool writeBlock(uint8_t block, uint8_t *data) {
  return rfid.MIFARE_Write(block, data, 16) == MFRC522::STATUS_OK;
}

const uint8_t BLANK_KEY[6] = {0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF};
// Bit di accesso dei settori: come nei tag Bambu, e come nei tag vuoti
const uint8_t ACCESS_LOCKED[4] = {0x87, 0x87, 0x87, 0x69};
const uint8_t ACCESS_OPEN[4] = {0xFF, 0x07, 0x80, 0x69};

// ---------------------------------------------------------------- lettura

void doRead() {
  if (!waitForCard()) return;

  uint8_t uid[4];
  memcpy(uid, rfid.uid.uidByte, 4);
  uint8_t keys[16][6];
  deriveKeys(uid, 4, keys);

  // Il segnale può andare e venire: si riprova, conservando i settori già letti
  uint8_t data[5][4][16];
  uint8_t sector = 0;
  uint32_t lastProgress = millis();
  uint16_t authFails = 0, readFails = 0;  // diagnostica
  reselectFails = 0;
  while (sector < 5) {
    if (cancelRequested()) {
      fail("Operazione annullata");
      return;
    }
    if (millis() - lastProgress > RETRY_TIMEOUT_MS) {
      fail("Segnale troppo debole: sposta leggermente il tag sull'antenna e riprova (settore " +
           String(sector) + ", auth fallite " + String(authFails) + ", letture fallite " + String(readFails) +
           ", riselezioni fallite " + String(reselectFails) + ", UID " + String(*(uint32_t *)uid, HEX) + ")");
      return;
    }

    bool ok = auth(sector, keys[sector]) && memcmp(rfid.uid.uidByte, uid, 4) == 0;
    bool authOk = ok;
    for (uint8_t i = 0; ok && i < 3; i++) ok = readBlock(sector * 4 + i, data[sector][i]);

    if (ok) {
      sector++;
      lastProgress = millis();
      continue;
    }
    if (sector == 0 && auth(0, BLANK_KEY)) {
      reply("EMPTY", uid, 4);
      return;
    }
    if (authOk) readFails++;
    else authFails++;
    restartReader();
  }

  reply("UID", uid, 4);
  for (uint8_t s = 0; s < 5; s++) {
    for (uint8_t i = 0; i < 3; i++) {
      Serial.printf("BLOCK %u ", s * 4 + i);
      printHex(data[s][i], 16);
      Serial.println();
    }
  }
  Serial.println("END");
}

// ---------------------------------------------------------------- scrittura

// Rifiuta un'immagine che renderebbe il tag inutilizzabile o non leggibile
bool validateImage(uint8_t keys[16][6]) {
  if (loaded != UINT64_MAX) return fail("Immagine incompleta");
  if ((image[0][0] ^ image[0][1] ^ image[0][2] ^ image[0][3]) != image[0][4])
    return fail("Immagine non valida: checksum dell'UID errato");

  deriveKeys(image[0], 4, keys);
  for (uint8_t sector = 0; sector < 16; sector++) {
    const uint8_t *trailer = image[sector * 4 + 3];
    if (memcmp(trailer, keys[sector], 6) != 0)
      return fail("Immagine non valida: chiave del settore " + String(sector) + " errata");

    // i bit di accesso sono memorizzati anche invertiti: se non tornano, il settore si blocca
    uint8_t c1 = trailer[7] >> 4, c2 = trailer[8] & 0x0F, c3 = trailer[8] >> 4;
    if ((trailer[6] & 0x0F) != (~c1 & 0x0F) || (trailer[6] >> 4) != (~c2 & 0x0F) ||
        (trailer[7] & 0x0F) != (~c3 & 0x0F))
      return fail("Immagine non valida: bit di accesso del settore " + String(sector) + " errati");
  }
  return true;
}

bool sectorMatches(uint8_t sector, const uint8_t *key) {
  if (!auth(sector, key)) return false;
  for (uint8_t i = 0; i < 4; i++) {
    uint8_t found[16];
    uint8_t block = sector * 4 + i;
    if (!readBlock(block, found)) return false;
    // nel trailer le chiavi non sono leggibili: si confrontano solo i bit di accesso
    if (i < 3 ? memcmp(found, image[block], 16) != 0 : memcmp(found + 6, image[block] + 6, 4) != 0)
      return false;
  }
  return true;
}

// Il block 0 va per primo: se l'UID non è modificabile ci si ferma senza aver cambiato nulla
bool writeUidBlock() {
  bool sameUid = memcmp(rfid.uid.uidByte, image[0], 4) == 0;
  // Si distingue un tag già scritto da un contatto incerto, riprovando per qualche secondo
  bool blank = false, used = false;
  uint32_t start = millis();
  while (!blank && !used && millis() - start < 3000) {
    blank = auth(0, BLANK_KEY);
    if (blank) break;
    uint8_t keys[16][6];
    deriveKeys(rfid.uid.uidByte, 4, keys);
    used = auth(0, keys[0]);
    if (!used) restartReader();
  }
  if (!blank) {
    if (used && sameUid) return true;  // operazione interrotta in precedenza: si prosegue
    if (used) reply("USED", rfid.uid.uidByte, 4);
    return fail("Il tag non è vuoto: usa un tag nuovo");
  }
  uint8_t current[16];
  if (!readBlock(0, current)) return fail("Lettura fallita. Nessuna modifica al tag");
  if (memcmp(current, image[0], 16) == 0) return true;

  if (!writeBlock(0, image[0]))
    return fail("Block 0 non scrivibile: il tag ha un UID fisso (serve CUID o FUID). Nessun dato scritto");
  if (!reselect() || memcmp(rfid.uid.uidByte, image[0], 4) != 0)
    return fail("L'UID non è cambiato come previsto: scrittura interrotta");
  return true;
}

// Un tentativo su un settore: true se alla fine contiene i dati dell'immagine
bool writeSector(uint8_t sector, const uint8_t *key) {
  // Un settore è scrivibile se vuoto, o se una cancellazione interrotta l'ha lasciato aperto
  uint8_t trailer[16];
  const uint8_t *writeKey = nullptr;
  if (auth(sector, BLANK_KEY)) writeKey = BLANK_KEY;
  else if (auth(sector, key) && readBlock(sector * 4 + 3, trailer) && memcmp(trailer + 6, ACCESS_OPEN, 3) == 0)
    writeKey = key;
  if (writeKey && auth(sector, writeKey)) {
    // blocco 0 già scritto; il trailer per ultimo, perché cambia le chiavi
    for (uint8_t block = sector == 0 ? 1 : sector * 4; block < sector * 4 + 4; block++) {
      if (!writeBlock(block, image[block])) return false;
    }
    return true;
  }
  return sectorMatches(sector, key);
}

// Ripete un'operazione su un settore finché riesce o scade il tempo
bool retry(bool (*operation)(uint8_t, const uint8_t *), uint8_t sector, const uint8_t *key) {
  uint32_t start = millis();
  do {
    if (operation(sector, key)) return true;
    restartReader();
  } while (millis() - start < RETRY_TIMEOUT_MS);
  return false;
}

void doWrite() {
  uint8_t keys[16][6];
  if (!validateImage(keys)) return;
  if (!waitForCard()) return;
  if (!writeUidBlock()) return;

  for (uint8_t sector = 0; sector < 16; sector++) {
    Serial.printf("PROG %u\n", sector);
    if (!retry(writeSector, sector, keys[sector])) {
      fail("Scrittura fallita sul settore " + String(sector) +
           ". Riposiziona il tag e ripremi Write (se si ripete, usa un tag nuovo)");
      return;
    }
  }

  for (uint8_t sector = 0; sector < 16; sector++) {
    if (!retry(sectorMatches, sector, keys[sector])) {
      fail("Verifica fallita sul settore " + String(sector));
      return;
    }
  }
  reply("OK", image[0], 4);
}

// ---------------------------------------------------------------- cancellazione

// Un tag scritto ha i settori bloccati: la chiave A legge soltanto, la chiave B può cambiare solo i bit
// di accesso. Quindi si apre il settore con la B, poi con la A si rimettono le chiavi di fabbrica.
// Ogni passo si può ripetere: una cancellazione interrotta riprende da dove era arrivata.
const uint8_t ZERO_KEY[6] = {0};  // alcuni dump non contengono la chiave B

uint8_t eraseUid[4], eraseA[16][6], eraseB[16][6];

bool authErase(uint8_t sector, const uint8_t *key, byte command = MFRC522::PICC_CMD_MF_AUTH_KEY_A) {
  return auth(sector, key, command) && memcmp(rfid.uid.uidByte, eraseUid, 4) == 0;
}

// Richiede l'autenticazione già fatta
bool writeTrailer(uint8_t sector, const uint8_t *keyA, const uint8_t *access, const uint8_t *keyB) {
  uint8_t trailer[16];
  memcpy(trailer, keyA, 6);
  memcpy(trailer + 6, access, 4);
  memcpy(trailer + 10, keyB, 6);
  return writeBlock(sector * 4 + 3, trailer);
}

// Un tentativo: true se il settore è aperto, cioè scrivibile con la chiave A
bool openSector(uint8_t sector, const uint8_t *) {
  uint8_t trailer[16];
  if (!authErase(sector, eraseA[sector]) || !readBlock(sector * 4 + 3, trailer)) return false;
  if (memcmp(trailer + 6, ACCESS_OPEN, 3) == 0) return true;
  for (const uint8_t *keyB : {(const uint8_t *)eraseB[sector], ZERO_KEY}) {
    if (authErase(sector, keyB, MFRC522::PICC_CMD_MF_AUTH_KEY_B)) {
      writeTrailer(sector, eraseA[sector], ACCESS_OPEN, keyB);
      break;
    }
  }
  return authErase(sector, eraseA[sector]) && readBlock(sector * 4 + 3, trailer) &&
         memcmp(trailer + 6, ACCESS_OPEN, 3) == 0;
}

// Un tentativo: richiude il settore 0 com'era
bool relockFirstSector(uint8_t, const uint8_t *) {
  uint8_t trailer[16];
  if (!authErase(0, eraseA[0]) || !readBlock(3, trailer)) return false;
  if (memcmp(trailer + 6, ACCESS_LOCKED, 3) == 0) return true;
  // a settore aperto la chiave B è leggibile
  uint8_t keyB[6];
  memcpy(keyB, trailer + 10, 6);
  writeTrailer(0, eraseA[0], ACCESS_LOCKED, keyB);
  return authErase(0, eraseA[0]) && readBlock(3, trailer) && memcmp(trailer + 6, ACCESS_LOCKED, 3) == 0;
}

// Riscrive il blocco 0 con il suo stesso contenuto: riesce solo sui tag CUID
bool rewriteFirstBlock(uint8_t, const uint8_t *) {
  uint8_t block[16];
  return authErase(0, eraseA[0]) && readBlock(0, block) && authErase(0, eraseA[0]) && writeBlock(0, block);
}

bool isBlank(uint8_t sector, const uint8_t *) { return authErase(sector, BLANK_KEY); }

bool eraseSector(uint8_t sector, const uint8_t *) {
  if (isBlank(sector, nullptr)) return true;
  if (!openSector(sector, nullptr) || !authErase(sector, eraseA[sector])) return false;
  writeTrailer(sector, BLANK_KEY, ACCESS_OPEN, BLANK_KEY);
  return isBlank(sector, nullptr);
}

// L'UID atteso evita di cancellare un tag diverso da quello confermato dall'utente
void doErase(const String &expected) {
  if (!waitForCard()) return;
  memcpy(eraseUid, rfid.uid.uidByte, 4);
  char found[9];
  snprintf(found, sizeof(found), "%02X%02X%02X%02X", eraseUid[0], eraseUid[1], eraseUid[2], eraseUid[3]);
  if (expected != found) {
    fail("Sul lettore c'è un altro tag: non è stato modificato");
    return;
  }
  deriveKeys(eraseUid, 4, eraseA, 'A');
  deriveKeys(eraseUid, 4, eraseB, 'B');

  // Il settore 0 per primo: se il tag non è riscrivibile lo si lascia com'era
  uint32_t start = millis();
  bool blank = false, opened = false;
  while (!blank && !opened && millis() - start < RETRY_TIMEOUT_MS) {
    blank = isBlank(0, nullptr);
    if (!blank) opened = openSector(0, nullptr);
    if (!blank && !opened) restartReader();
  }
  if (!blank && !opened) {
    fail("Il tag non si può cancellare: non è stato scritto con TagMySpool o il segnale è debole");
    return;
  }
  if (!blank && !retry(rewriteFirstBlock, 0, nullptr)) {
    if (retry(relockFirstSector, 0, nullptr))
      fail("Il tag non è riscrivibile (serve un CUID). È rimasto com'era");
    else
      fail("Contatto perso: rimetti lo stesso tag sul lettore e riprova");
    return;
  }

  // Il settore 0 si cancella per ultimo: finché non è vuoto, WRITE sa che il tag non è pronto
  for (uint8_t step = 0; step < 16; step++) {
    uint8_t sector = (step + 1) % 16;
    Serial.printf("PROG %u\n", step);
    if (!retry(eraseSector, sector, nullptr)) {
      fail("Cancellazione interrotta sul settore " + String(sector) + ". Riposiziona lo stesso tag e riprova");
      return;
    }
  }
  reply("OK", eraseUid, 4);
}

// ---------------------------------------------------------------- comandi

void handle(const String &line) {
  if (line == "PING") {
    Serial.println("PONG BAMBU-RW 2");
  } else if (line.startsWith("DATA ")) {
    int space = line.indexOf(' ', 5);
    int block = line.substring(5, space).toInt();
    String hex = line.substring(space + 1);
    if (space < 0 || block < 0 || block > 63 || hex.length() != 32) {
      fail("Comando DATA non valido");
      return;
    }
    if (block == 0) loaded = 0;
    for (uint8_t i = 0; i < 16; i++) {
      char pair[3] = {hex[i * 2], hex[i * 2 + 1], 0};
      image[block][i] = strtoul(pair, nullptr, 16);
    }
    loaded |= 1ULL << block;
    Serial.printf("ACK %d\n", block);
  } else if (line == "READ" || line == "WRITE" || line.startsWith("ERASE ")) {
    if (line == "READ") doRead();
    else if (line == "WRITE") doWrite();
    else doErase(line.substring(6));
    rfid.PICC_HaltA();
    rfid.PCD_StopCrypto1();
  } else if (line.length() > 0 && line != "CANCEL") {
    fail("Comando sconosciuto");
  }
}

void setup() {
  Serial.begin(115200);
  // Serial.begin azzera l'avviso di dati ricevuti senza leggerli: un pacchetto arrivato durante
  // l'avvio bloccherebbe la ricezione, anche dopo un riavvio. Lo si scarta, l'app ripete il PING
  uint8_t stale[64];
  while (usb_serial_jtag_ll_rxfifo_data_available()) usb_serial_jtag_ll_read_rxfifo(stale, sizeof stale);
  Serial.setTimeout(200);
  SPI.begin(PIN_SCK, PIN_MISO, PIN_MOSI, PIN_SS);
  rfid.PCD_Init();
}

void loop() {
  if (!Serial.available()) {
    delay(10);
    return;
  }
  String line = Serial.readStringUntil('\n');
  line.trim();
  handle(line);
}
