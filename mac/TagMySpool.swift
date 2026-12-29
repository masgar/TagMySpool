// TagMySpool: app macOS per leggere e scrivere tag Bambu tramite ESP32-S3 + RC522
import Combine
import SwiftUI
import Darwin

// MARK: - Porta seriale

struct DeviceError: LocalizedError {
    let errorDescription: String?
    init(_ message: String.LocalizationValue) { errorDescription = String(localized: message) }

    /// Errore inviato dal firmware, che scrive sempre in italiano: qui si traduce
    init(firmware message: String) { errorDescription = Self.translate(message) }

    /// I messaggi del firmware; %@ indica una parte variabile. Vanno tenuti allineati a firmware.ino
    private static let firmwareMessages = [
        "Operazione annullata",
        "Il tag non è un MIFARE Classic 1K",
        "Il tag ha un UID di 7 byte, ne serve uno di 4",
        "Nessun tag rilevato",
        "Segnale troppo debole: sposta leggermente il tag sull'antenna e riprova (settore %@, auth fallite %@, letture fallite %@, riselezioni fallite %@, UID %@)",
        "Immagine incompleta",
        "Immagine non valida: checksum dell'UID errato",
        "Immagine non valida: chiave del settore %@ errata",
        "Immagine non valida: bit di accesso del settore %@ errati",
        "Il tag non è vuoto: usa un tag nuovo",
        "Lettura fallita. Nessuna modifica al tag",
        "Block 0 non scrivibile: il tag ha un UID fisso (serve CUID o FUID). Nessun dato scritto",
        "L'UID non è cambiato come previsto: scrittura interrotta",
        "Scrittura fallita sul settore %@. Riposiziona il tag e ripremi Write (se si ripete, usa un tag nuovo)",
        "Verifica fallita sul settore %@",
        "Comando DATA non valido",
        "Comando sconosciuto",
        "Il tag non si può cancellare: non è stato scritto con TagMySpool o il segnale è debole",
        "Il tag non è riscrivibile (serve un CUID). È rimasto com'era",
        "Contatto perso: rimetti lo stesso tag sul lettore e riprova",
        "Cancellazione interrotta sul settore %@. Riposiziona lo stesso tag e riprova",
        "Sul lettore c'è un altro tag: non è stato modificato",
    ]

    private static func translate(_ message: String) -> String {
        for template in firmwareMessages {
            let pattern = "^" + NSRegularExpression.escapedPattern(for: template)
                .replacingOccurrences(of: "%@", with: "(.+?)") + "$"
            guard let regex = try? NSRegularExpression(pattern: pattern),
                  let match = regex.firstMatch(in: message, range: NSRange(message.startIndex..., in: message))
            else { continue }
            let values = (1..<match.numberOfRanges).map { (message as NSString).substring(with: match.range(at: $0)) }
            return String(format: Bundle.main.localizedString(forKey: template, value: nil, table: nil),
                          arguments: values)
        }
        return message
    }
}

final class SerialPort {
    private let fd: Int32
    private var pending = Data()

    /// Chiave delle preferenze: percorso della porta scelta, vuoto per la ricerca automatica
    static let preferenceKey = "serialPort"

    /// Tutte le porte seriali presenti
    static func available() -> [String] {
        let names = (try? FileManager.default.contentsOfDirectory(atPath: "/dev")) ?? []
        return names.filter { $0.hasPrefix("cu.") }.sorted().map { "/dev/" + $0 }
    }

    static func isUSB(_ path: String) -> Bool { path.hasPrefix("/dev/cu.usb") }

    static func findAutomatic() -> String? {
        available().first { $0.hasPrefix("/dev/cu.usbmodem") }
    }

    init() throws {
        let chosen = UserDefaults.standard.string(forKey: Self.preferenceKey) ?? ""
        if !chosen.isEmpty && !FileManager.default.fileExists(atPath: chosen) {
            throw DeviceError("Porta \(chosen) non trovata: collega l'ESP32 o cambia porta nelle Impostazioni (⌘,)")
        }
        guard let path = chosen.isEmpty ? Self.findAutomatic() : chosen else {
            throw DeviceError("ESP32 non trovato: collega il cavo USB")
        }
        fd = open(path, O_RDWR | O_NOCTTY | O_NONBLOCK)
        guard fd >= 0 else {
            throw DeviceError("Impossibile aprire \(path): chiudi il monitor seriale, se è aperto")
        }
        var options = termios()
        tcgetattr(fd, &options)
        cfmakeraw(&options)
        cfsetspeed(&options, speed_t(B115200))
        options.c_cflag |= tcflag_t(CLOCAL | CREAD)
        tcsetattr(fd, TCSANOW, &options)
        tcflush(fd, TCIOFLUSH)
    }

    deinit { close(fd) }

    func send(_ line: String) throws {
        let bytes = Array((line + "\n").utf8)
        var sent = 0
        let deadline = Date().addingTimeInterval(2)
        while sent < bytes.count {
            let n = bytes.withUnsafeBytes { write(fd, $0.baseAddress! + sent, bytes.count - sent) }
            if n > 0 { sent += n } else {
                if Date() > deadline { throw DeviceError("L'ESP32 non risponde") }
                usleep(5000)
            }
        }
    }

    /// La prossima riga ricevuta, o nil allo scadere del tempo
    func readLine(timeout: TimeInterval) throws -> String? {
        let deadline = Date().addingTimeInterval(timeout)
        repeat {
            if let end = pending.firstIndex(of: 10) {
                let line = String(decoding: pending[pending.startIndex..<end], as: UTF8.self)
                pending.removeSubrange(pending.startIndex...end)
                return line.trimmingCharacters(in: .whitespacesAndNewlines)
            }
            var poller = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
            if poll(&poller, 1, 100) > 0 {
                var buffer = [UInt8](repeating: 0, count: 512)
                let n = read(fd, &buffer, buffer.count)
                if n > 0 { pending.append(contentsOf: buffer[0..<n]) }
                else if n == 0 || errno != EAGAIN { throw DeviceError("ESP32 scollegato") }
            }
        } while Date() < deadline
        return nil
    }

    /// Legge fino alla prima riga con uno dei prefissi dati, ignorando i messaggi di avvio
    func expect(_ prefixes: [String], timeout: TimeInterval) throws -> String {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            guard let line = try readLine(timeout: 0.2) else { continue }
            if line.hasPrefix("ERR ") { throw DeviceError(firmware: String(line.dropFirst(4))) }
            if prefixes.contains(where: line.hasPrefix) { return line }
        }
        throw DeviceError("L'ESP32 non risponde")
    }

    func handshake() throws {
        for _ in 0..<5 {
            try send("PING")
            if (try? expect(["PONG BAMBU-RW"], timeout: 1)) != nil { return }
        }
        throw DeviceError("L'ESP32 non risponde: è caricato il firmware giusto?")
    }
}

// MARK: - Dati del tag

struct TagInfo {
    var uid: String
    var blocks: [Int: [UInt8]]

    private func text(_ block: Int, _ offset: Int = 0, _ length: Int = 16) -> String {
        guard let data = blocks[block] else { return "" }
        return String(decoding: data[offset..<offset + length].prefix { $0 != 0 }, as: UTF8.self)
    }

    private func u16(_ block: Int, _ offset: Int) -> Int {
        guard let data = blocks[block] else { return 0 }
        return Int(data[offset]) | Int(data[offset + 1]) << 8
    }

    var material: String { text(4).isEmpty ? text(2) : text(4) }
    var variant: String { text(1, 0, 8) }
    var rgba: [UInt8] { Array((blocks[5] ?? [0, 0, 0, 0]).prefix(4)) }
    var colorHex: String { "#" + rgba.prefix(3).map { String(format: "%02X", $0) }.joined() }
    var color: Color {
        Color(red: Double(rgba[0]) / 255, green: Double(rgba[1]) / 255, blue: Double(rgba[2]) / 255)
    }

    /// Le etichette sono chiavi da tradurre
    var rows: [(String, String)] {
        let diameter = (blocks[5].map { data in
            data[8..<12].enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * UInt32($1.offset)) }
        }).map { Float(bitPattern: $0) } ?? 0
        return [
            ("Materiale", material),
            ("Variante", variant),
            ("Colore", colorHex),
            ("Peso", "\(u16(5, 4)) g"),
            ("Lunghezza", "\(u16(14, 4)) m"),
            ("Diametro", String(format: "%.2f mm", locale: .current, diameter)),
            ("Ugello", "\(u16(6, 10))–\(u16(6, 8)) °C"),
            ("Essiccazione", String(localized: "\(u16(6, 0)) °C per \(u16(6, 2)) h")),
            ("Produzione", text(12)),
            ("UID", uid),
        ]
    }
}

// MARK: - Raccolta dei dump

struct Filament: Identifiable, Hashable {
    let material: String
    let color: String
    let url: URL
    var id: String { url.path }

    var image: [UInt8] { [UInt8]((try? Data(contentsOf: url)) ?? Data()) }

    var info: TagInfo? {
        let data = image
        guard data.count == 1024 else { return nil }
        let blocks = Dictionary(uniqueKeysWithValues: (0..<20).map { ($0, Array(data[$0 * 16..<$0 * 16 + 16])) })
        let uid = data.prefix(4).map { String(format: "%02X", $0) }.joined()
        return TagInfo(uid: uid, blocks: blocks)
    }

    /// Resources/dumps/<categoria>/<materiale>/<colore>.bin
    static func loadAll() -> [Filament] {
        guard let root = Bundle.main.resourceURL?.appendingPathComponent("dumps"),
              let files = FileManager.default.enumerator(at: root, includingPropertiesForKeys: nil)
        else { return [] }
        return files.compactMap { $0 as? URL }
            .filter { $0.pathExtension == "bin" }
            .map {
                Filament(material: $0.deletingLastPathComponent().lastPathComponent,
                         color: $0.deletingPathExtension().lastPathComponent, url: $0)
            }
            .sorted { ($0.material, $0.color) < ($1.material, $1.color) }
    }
}

/// Un tag di cui si conosce il contenuto: tutti i dump della raccolta, anche quelli non più usati per scrivere
struct KnownTag {
    let uid: String
    let material: String
    let color: String

    /// Resources/known_tags.tsv, creato da build.py
    static func find(uid: String) -> KnownTag? {
        guard let url = Bundle.main.url(forResource: "known_tags", withExtension: "tsv"),
              let text = try? String(contentsOf: url, encoding: .utf8) else { return nil }
        for line in text.split(separator: "\n") where line.hasPrefix(uid + "\t") {
            let parts = line.split(separator: "\t").map(String.init)
            if parts.count == 3 { return KnownTag(uid: uid, material: parts[1], color: parts[2]) }
        }
        return nil
    }
}

// MARK: - Confronto dei colori

/// Coordinate CIELAB di un colore sRGB (0...1): le distanze seguono la percezione
func lab(_ r: Double, _ g: Double, _ b: Double) -> (Double, Double, Double) {
    func linear(_ v: Double) -> Double { v <= 0.04045 ? v / 12.92 : pow((v + 0.055) / 1.055, 2.4) }
    func f(_ t: Double) -> Double { t > 0.008856 ? cbrt(t) : 7.787 * t + 16.0 / 116 }
    let (lr, lg, lb) = (linear(r), linear(g), linear(b))
    let x = f((0.4124 * lr + 0.3576 * lg + 0.1805 * lb) / 0.95047)
    let y = f(0.2126 * lr + 0.7152 * lg + 0.0722 * lb)
    let z = f((0.0193 * lr + 0.1192 * lg + 0.9505 * lb) / 1.08883)
    return (116 * y - 16, 500 * (x - y), 200 * (y - z))
}

// MARK: - Operazioni

final class CancelFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var value = false
    var isSet: Bool {
        get { lock.withLock { value } }
        set { lock.withLock { value = newValue } }
    }
}

/// Attende la risposta di un'operazione che richiede il tag, gestendo l'annullamento
private func await_(_ port: SerialPort, _ cancel: CancelFlag, _ handle: (String) throws -> Bool) throws {
    var deadline = Date().addingTimeInterval(45)
    var cancelSent = false
    while Date() < deadline {
        if cancel.isSet && !cancelSent {
            try port.send("CANCEL")
            cancelSent = true
        }
        guard let line = try port.readLine(timeout: 0.2) else { continue }
        if line.hasPrefix("ERR ") { throw DeviceError(firmware: String(line.dropFirst(4))) }
        deadline = Date().addingTimeInterval(45)
        if try handle(line) { return }
    }
    throw DeviceError("L'ESP32 non risponde")
}

/// Restituisce nil se il tag è vuoto
func readTag(cancel: CancelFlag) throws -> (uid: String, info: TagInfo?) {
    let port = try SerialPort()
    try port.handshake()
    try port.send("READ")

    var uid = ""
    var blocks: [Int: [UInt8]] = [:]
    var empty = false
    try await_(port, cancel) { line in
        let parts = line.split(separator: " ").map(String.init)
        switch parts.first {
        case "UID" where parts.count == 2: uid = parts[1]
        case "EMPTY" where parts.count == 2: uid = parts[1]; empty = true; return true
        case "BLOCK" where parts.count == 3 && parts[2].count == 32:
            let hex = Array(parts[2])
            blocks[Int(parts[1]) ?? -1] = stride(from: 0, to: 32, by: 2).map {
                UInt8(String(hex[$0...$0 + 1]), radix: 16) ?? 0
            }
        case "END": return true
        default: break
        }
        return false
    }
    if empty { return (uid, nil) }
    guard [1, 2, 4, 5, 6, 12, 14].allSatisfy({ blocks[$0] != nil }) else {
        throw DeviceError("Lettura incompleta, riprova")
    }
    return (uid, TagInfo(uid: uid, blocks: blocks))
}

/// Il tag da scrivere contiene già dati
struct UsedTagError: Error { let uid: String }

/// Riporta allo stato vuoto un tag CUID già scritto; il firmware rifiuta un tag con un UID diverso
func eraseTag(uid: String, cancel: CancelFlag, progress: (Double) -> Void) throws {
    let port = try SerialPort()
    try port.handshake()
    try port.send("ERASE \(uid)")
    try await_(port, cancel) { line in
        if line.hasPrefix("PROG "), let step = Double(line.dropFirst(5)) { progress((step + 1) / 17) }
        return line.hasPrefix("OK ")
    }
}

func writeTag(image: [UInt8], cancel: CancelFlag, progress: (Double) -> Void) throws {
    guard image.count == 1024 else { throw DeviceError("Dump non valido") }
    let port = try SerialPort()
    try port.handshake()
    for block in 0..<64 {
        let hex = image[block * 16..<block * 16 + 16].map { String(format: "%02X", $0) }.joined()
        try port.send("DATA \(block) \(hex)")
        _ = try port.expect(["ACK \(block)"], timeout: 2)
    }
    try port.send("WRITE")
    var used: String?
    do {
        try await_(port, cancel) { line in
            if line.hasPrefix("USED ") { used = String(line.dropFirst(5)) }
            if line.hasPrefix("PROG "), let sector = Double(line.dropFirst(5)) { progress((sector + 1) / 17) }
            return line.hasPrefix("OK ")
        }
    } catch {
        if let used { throw UsedTagError(uid: used) }
        throw error
    }
}

// MARK: - Interfaccia

@MainActor
final class Model: ObservableObject {
    let filaments = Filament.loadAll()
    lazy var materials = Array(Set(filaments.map(\.material))).sorted()

    @Published var material = "PLA Basic" {
        didSet {
            guard oldValue != material else { return }
            selection = wanted.flatMap { nearest(to: $0)?.id } ?? ""
        }
    }
    /// Il colore chiesto con il color picker, se usato
    @Published var wanted: Color?
    /// Vuoto finché l'utente non sceglie un colore
    @Published var selection = ""
    @Published var busy = false
    @Published var status = String(localized: "Pronto")
    @Published var isError = false
    @Published var progress: Double?
    @Published var readResult: TagInfo?
    /// Il contenuto del tag già scritto, in attesa che l'utente confermi la sostituzione
    @Published var replacing: KnownTag?
    private var cancel = CancelFlag()

    init() {
        if !materials.contains(material) { material = materials.first ?? "" }
    }

    var colors: [Filament] { filaments.filter { $0.material == material }.sorted { order($0) < order($1) } }

    /// Prima i neutri dal bianco al nero, poi le tinte in ordine di arcobaleno
    private func order(_ filament: Filament) -> (Int, Double) {
        let c = (filament.info?.rgba ?? [0, 0, 0, 0]).map { Double($0) / 255 }
        let color = NSColor(srgbRed: c[0], green: c[1], blue: c[2], alpha: 1)
        if color.saturationComponent < 0.18 || color.brightnessComponent < 0.12 {
            return (0, -color.brightnessComponent)
        }
        return (1, (color.hueComponent + 0.05).truncatingRemainder(dividingBy: 1))
    }
    var selected: Filament? { colors.first { $0.id == selection } }

    func pick(_ color: Color) {
        wanted = color
        selection = nearest(to: color)?.id ?? selection
    }

    private func nearest(to color: Color) -> Filament? {
        guard let target = NSColor(color).usingColorSpace(.sRGB) else { return nil }
        let t = lab(target.redComponent, target.greenComponent, target.blueComponent)
        func distance(_ filament: Filament) -> Double {
            guard let rgba = filament.info?.rgba else { return .infinity }
            let c = lab(Double(rgba[0]) / 255, Double(rgba[1]) / 255, Double(rgba[2]) / 255)
            return pow(c.0 - t.0, 2) + pow(c.1 - t.1, 2) + pow(c.2 - t.2, 2)
        }
        return colors.map { ($0, distance($0)) }.min { $0.1 < $1.1 }?.0
    }

    /// Il nome commerciale non è sul tag: si ricava dalla raccolta
    func colorName(for tag: TagInfo) -> String? {
        let same = filaments.filter { $0.material == tag.material }
        let match = same.first { $0.info?.variant == tag.variant && $0.info?.rgba == tag.rgba }
            ?? same.first { $0.info?.rgba == tag.rgba }
        return match?.color
    }

    func stop() { cancel.isSet = true }

    private func start(_ message: String) -> CancelFlag {
        busy = true
        isError = false
        status = message
        cancel = CancelFlag()
        return cancel
    }

    private func finish(_ message: String, error: Bool = false) {
        busy = false
        progress = nil
        status = message
        isError = error
    }

    func read() {
        let flag = start(String(localized: "Avvicina il tag al lettore…"))
        readResult = nil
        Task.detached {
            do {
                let result = try readTag(cancel: flag)
                await MainActor.run {
                    self.readResult = result.info
                    self.finish(result.info == nil ? String(localized: "Tag vuoto (UID \(result.uid))")
                                : String(localized: "Tag letto"))
                }
            } catch {
                await MainActor.run { self.finish(error.localizedDescription, error: true) }
            }
        }
    }

    /// Con erasing cancella prima quel tag
    func write(erasing old: KnownTag? = nil) {
        guard let filament = selected else { return }
        let image = filament.image
        let oldUID = old?.uid
        let flag = start(old == nil ? String(localized: "Avvicina il tag vuoto e tienilo fermo…")
                              : String(localized: "Avvicina il tag al lettore…"))
        readResult = nil
        Task.detached {
            do {
                if let oldUID {
                    try eraseTag(uid: oldUID, cancel: flag) { value in
                        Task { @MainActor in
                            guard self.busy else { return }
                            self.progress = value
                            self.status = String(localized: "Cancellazione in corso, non muovere il tag…")
                        }
                    }
                }
                try writeTag(image: image, cancel: flag) { value in
                    Task { @MainActor in
                        guard self.busy else { return }
                        self.progress = value
                        self.status = String(localized: "Scrittura in corso, non muovere il tag…")
                    }
                }
                await MainActor.run {
                    self.finish(String(localized: "Scritto e verificato: \(filament.material) – \(filament.color)"))
                }
            } catch let used as UsedTagError {
                await MainActor.run {
                    // Si sostituiscono solo i tag conosciuti, per non toccare gli originali
                    self.replacing = KnownTag.find(uid: used.uid)
                    self.finish(self.replacing != nil ? String(localized: "Il tag è già scritto")
                        : String(localized: "Il tag contiene dati sconosciuti e potrebbe essere un originale: non è stato modificato"),
                                error: true)
                }
            } catch {
                await MainActor.run { self.finish(error.localizedDescription, error: true) }
            }
        }
    }
}

private let accent = Color(red: 0.33, green: 0.88, blue: 0.75)

extension TagInfo {
    var isTranslucent: Bool { rgba[3] < 255 }
}

/// Bobina vista di fronte, con il filamento del colore indicato
struct Spool: View {
    let color: Color

    var body: some View {
        GeometryReader { geometry in
            let side = min(geometry.size.width, geometry.size.height)
            ZStack {
                Circle().fill(Color(white: 0.24))
                Circle().fill(color).padding(side * 0.07)
                ForEach(0..<6, id: \.self) { ring in
                    Circle()
                        .stroke(.black.opacity(0.10), lineWidth: 1)
                        .padding(side * (0.10 + 0.033 * Double(ring)))
                }
                Circle()
                    .fill(AngularGradient(colors: [.white.opacity(0.22), .clear, .black.opacity(0.18), .clear,
                                                   .white.opacity(0.22)], center: .center))
                    .padding(side * 0.07)
                Circle().fill(Color(white: 0.88)).frame(width: side * 0.34)
                ForEach(0..<3, id: \.self) { hole in
                    Circle()
                        .fill(Color(white: 0.55))
                        .frame(width: side * 0.05)
                        .offset(y: -side * 0.115)
                        .rotationEffect(.degrees(Double(hole) * 120))
                }
                Circle().fill(Color(white: 0.12)).frame(width: side * 0.12)
            }
            .frame(width: side, height: side)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
        .aspectRatio(1, contentMode: .fit)
        .shadow(color: color.opacity(0.35), radius: 24, y: 8)
        .animation(.easeInOut(duration: 0.25), value: color)
    }
}

struct SwatchButton: View {
    let filament: Filament
    let selected: Bool
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            Circle()
                .fill(filament.info?.color ?? .gray)
                .overlay(Circle().stroke(.white.opacity(0.18)))
                .overlay {
                    if filament.info?.isTranslucent == true {
                        Image(systemName: "drop.halffull").font(.caption).foregroundStyle(.gray)
                    }
                }
                .padding(4)
                .overlay(Circle().stroke(selected ? accent : .clear, lineWidth: 2.5))
                .frame(width: 38, height: 38)
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .help(filament.color)
        .accessibilityLabel(filament.color)
    }
}

struct ActionButton: View {
    let title: LocalizedStringKey
    let symbol: String
    let prominent: Bool
    let action: () -> Void
    @Environment(\.isEnabled) private var enabled

    var body: some View {
        Button(action: action) {
            Label(title, systemImage: symbol)
                .font(.headline)
                .frame(maxWidth: .infinity)
                .padding(.vertical, 11)
                .foregroundStyle(prominent ? Color.black : Color.primary)
                .background(prominent ? accent : Color.white.opacity(0.09), in: RoundedRectangle(cornerRadius: 11))
                .opacity(enabled ? 1 : 0.4)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }
}

struct ContentView: View {
    @StateObject private var model = Model()
    @State private var confirming = false

    var body: some View {
        HStack(spacing: 0) {
            preview
                .frame(width: 300)
                .background(.black.opacity(0.22))
            controls
                .frame(width: 440)
        }
        .frame(height: 540)
        .background(Color(red: 0.09, green: 0.11, blue: 0.15))
        .preferredColorScheme(.dark)
        .tint(accent)
        .confirmationDialog("Scrivere il tag?", isPresented: $confirming) {
            Button("Scrivi") { model.write() }
            Button("Annulla", role: .cancel) {}
        } message: {
            Text("\(model.material) – \(model.selected?.color ?? "")\nUsa un tag CUID o FUID. Un CUID si può riscrivere, un FUID si scrive una volta sola.")
        }
        .confirmationDialog("Il tag è già scritto", isPresented: Binding(
            get: { model.replacing != nil }, set: { if !$0 { model.replacing = nil } }
        ), presenting: model.replacing) { old in
            Button("Sostituisci", role: .destructive) { model.write(erasing: old) }
            Button("Annulla", role: .cancel) {}
        } message: { old in
            Text("Contiene \(old.material) – \(old.color).\nVuoi cancellarlo e scrivere \(model.material) – \(model.selected?.color ?? "")?")
        }
    }

    // MARK: colonna sinistra

    private var preview: some View {
        let tag = model.readResult
        let shown = tag ?? model.selected?.info
        let name = tag.map { model.colorName(for: $0) ?? String(localized: "Non in raccolta") } ?? model.selected?.color
            ?? String(localized: "Scegli un colore")
        return VStack(spacing: 14) {
            Text(tag == nil ? String(localized: "DA SCRIVERE") : String(localized: "TAG LETTO"))
                .font(.caption.weight(.bold))
                .tracking(2)
                .foregroundStyle(tag == nil ? Color.secondary : accent)
                .opacity(shown == nil ? 0 : 1)
            Spool(color: shown?.color ?? Color(white: 0.32))
                .frame(width: tag == nil ? 210 : 150)
            VStack(spacing: 3) {
                Text(name).font(.title2.weight(.semibold)).multilineTextAlignment(.center)
                Text(shown?.material ?? "").foregroundStyle(.secondary)
                Text(shown?.colorHex ?? "").font(.callout.monospaced()).foregroundStyle(.secondary)
            }
            if let tag {
                Grid(alignment: .leading, horizontalSpacing: 14, verticalSpacing: 5) {
                    ForEach(tag.rows.filter { !["Materiale", "Colore"].contains($0.0) }, id: \.0) { row in
                        GridRow {
                            Text(LocalizedStringKey(row.0)).foregroundStyle(.secondary)
                            Text(row.1).textSelection(.enabled)
                        }
                    }
                }
                .font(.callout)
            }
        }
        .padding(20)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    // MARK: colonna destra

    private var controls: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Picker("Materiale", selection: $model.material) {
                    ForEach(model.materials, id: \.self) { Text($0).tag($0) }
                }
                .labelsHidden()
                .controlSize(.large)
                Spacer()
                Text("Colore preciso").foregroundStyle(.secondary)
                ColorPicker("Scegli un colore", selection: Binding(
                    get: { model.wanted ?? model.selected?.info?.color ?? .white },
                    set: { model.pick($0); model.readResult = nil }
                ), supportsOpacity: false)
                .labelsHidden()
            }

            ScrollView {
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 38), spacing: 8)], spacing: 8) {
                    ForEach(model.colors) { filament in
                        SwatchButton(filament: filament, selected: filament.id == model.selection) {
                            model.selection = filament.id
                            model.wanted = nil
                            model.readResult = nil
                        }
                    }
                }
                .padding(2)
            }

            if let wanted = model.wanted {
                HStack(spacing: 8) {
                    Circle().fill(wanted).frame(width: 14, height: 14)
                    Text("Più vicino disponibile: \(model.selected?.color ?? "")")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                }
            }

            statusBar

            HStack(spacing: 10) {
                ActionButton(title: "Read", symbol: "wave.3.right", prominent: false) { model.read() }
                    .disabled(model.busy)
                ActionButton(title: "Write", symbol: "square.and.pencil",
                             prominent: model.selected != nil) { confirming = true }
                    .disabled(model.busy || model.selected == nil)
            }
        }
        .padding(20)
    }

    private var statusBar: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                if model.busy {
                    ProgressView().controlSize(.small)
                } else {
                    Image(systemName: model.isError ? "exclamationmark.triangle.fill" : "checkmark.circle.fill")
                        .foregroundStyle(model.isError ? .orange : accent)
                }
                Text(model.status).fixedSize(horizontal: false, vertical: true)
                Spacer()
                if model.busy {
                    Button("Annulla") { model.stop() }
                }
            }
            if let progress = model.progress { ProgressView(value: progress) }
        }
        .padding(12)
        .background(.white.opacity(0.05), in: RoundedRectangle(cornerRadius: 10))
    }
}

struct SettingsView: View {
    @AppStorage(SerialPort.preferenceKey) private var port = ""
    @State private var ports = SerialPort.available()
    private let refresh = Timer.publish(every: 1, on: .main, in: .common).autoconnect()

    var body: some View {
        let usb = ports.filter(SerialPort.isUSB)
        let others = ports.filter { !SerialPort.isUSB($0) }
        Form {
            Picker("Porta seriale", selection: $port) {
                Text("Automatica").tag("")
                if !port.isEmpty && !ports.contains(port) {
                    Text("\(name(port)) (non collegata)").tag(port)
                }
                if !usb.isEmpty {
                    Section("USB") { ForEach(usb, id: \.self) { Text(name($0)).tag($0) } }
                }
                if !others.isEmpty {
                    Section("Altre") { ForEach(others, id: \.self) { Text(name($0)).tag($0) } }
                }
            }
            Text(hint)
                .font(.callout)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(20)
        .frame(width: 440)
        .onAppear { update() }
        .onReceive(refresh) { _ in update() }
    }

    private var hint: String {
        if !port.isEmpty { return String(localized: "Il nome può cambiare se sposti il cavo su un'altra porta USB.") }
        return SerialPort.findAutomatic().map { String(localized: "Verrà usata \(name($0)).") }
            ?? String(localized: "Nessuna porta usbmodem collegata.")
    }

    private func update() {
        let current = SerialPort.available()
        if current != ports { ports = current }
    }

    private func name(_ path: String) -> String { String(path.dropFirst("/dev/cu.".count)) }
}

@main
struct TagMySpoolApp: App {
    var body: some Scene {
        Window("TagMySpool", id: "main") { ContentView() }
            .windowResizability(.contentSize)
        Settings { SettingsView() }
    }
}
