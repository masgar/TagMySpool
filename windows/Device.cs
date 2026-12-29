using System.Globalization;
using System.IO.Ports;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace TagMySpool;

/// Errore da mostrare all'utente, già tradotto
public class DeviceException(string message) : Exception(message);

/// Il collegamento è caduto a porta aperta; il codice di sistema aiuta a capire perché
public sealed class DisconnectedException(Exception? cause = null) : DeviceException(
    L10n.T("ESP32 scollegato") + (cause == null ? "" : $" ({cause.GetType().Name} 0x{cause.HResult:X8})"));

/// Il tag da scrivere contiene già dati
public sealed class UsedTagException(string uid) : Exception
{
    public string Uid => uid;
}

public static class Preferences
{
    private static readonly string File = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TagMySpool", "settings.json");

    /// Porta scelta, vuota per la ricerca automatica
    public static string Port
    {
        get
        {
            try { return JsonSerializer.Deserialize<Dictionary<string, string>>(System.IO.File.ReadAllText(File))!["port"]; }
            catch { return ""; }
        }
        set
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(new Dictionary<string, string> { ["port"] = value }));
        }
    }
}

public static class Ports
{
    public static List<string> Available() => SerialPort.GetPortNames()
        .Where(p => OperatingSystem.IsWindows() || p.StartsWith("/dev/cu."))
        .Distinct().OrderBy(p => p.Length).ThenBy(p => p, StringComparer.Ordinal).ToList();

    /// Le porte dell'ESP32 (USB integrata di Espressif)
    public static List<string> Esp32()
    {
        var available = Available();
        if (!OperatingSystem.IsWindows()) return available.Where(p => p.StartsWith("/dev/cu.usbmodem")).ToList();

        // Il registro elenca anche i dispositivi scollegati: valgono solo le porte presenti ora
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
        foreach (var device in usb?.GetSubKeyNames() ?? [])
        {
            if (!device.StartsWith("VID_303A", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var instances = usb!.OpenSubKey(device);
                foreach (var instance in instances?.GetSubKeyNames() ?? [])
                {
                    using var parameters = instances!.OpenSubKey(instance + @"\Device Parameters");
                    if (parameters?.GetValue("PortName") is string name) found.Add(name);
                }
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException) { }
        }
        return available.Where(found.Contains).ToList();
    }
}

/// Collegamento a byte con l'ESP32
public interface ILink : IDisposable
{
    void Write(byte[] data);
    /// I byte arrivati finora, anche nessuno
    byte[] Read();
}

public sealed class SerialLink : ILink
{
    private readonly SerialPort port;

    /// Con restart riavvia l'ESP32, per sbloccarlo quando non accetta più dati
    public SerialLink(bool restart = false)
    {
        var chosen = Preferences.Port;
        if (chosen != "" && !Ports.Available().Contains(chosen))
            throw new DeviceException(L10n.T("Porta %@ non trovata: collega l'ESP32 o cambia porta nelle Impostazioni (⌘,)", chosen));
        var name = chosen != "" ? chosen : Ports.Esp32().FirstOrDefault()
            ?? throw new DeviceException(L10n.T("ESP32 non trovato: collega il cavo USB"));

        // RTS attivo senza DTR riavvia l'ESP32-S3: di norma resta spento
        port = new SerialPort(name, 115200) { DtrEnable = true, RtsEnable = false, WriteTimeout = 2000 };
        try
        {
            port.Open();
            port.DiscardInBuffer();
            if (restart)
            {
                // Prima la modalità di caricamento del chip, poi il firmware: un riavvio semplice non
                // svuota la coda USB, e un pacchetto rimasto lì blocca tutte le scritture
                port.DtrEnable = true;
                Thread.Sleep(100);
                port.RtsEnable = true;
                port.DtrEnable = false;
                port.RtsEnable = true;  // con usbser le due linee cambiano insieme solo così
                Thread.Sleep(100);
                port.RtsEnable = false;
                Thread.Sleep(700);
                port.RtsEnable = true;
                Thread.Sleep(100);
                port.RtsEnable = false;
                Thread.Sleep(1500);  // avvio del firmware
                port.DtrEnable = true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            port.Dispose();
            throw new DeviceException(L10n.T("Impossibile aprire %@: chiudi il monitor seriale, se è aperto", name));
        }
    }

    public void Write(byte[] data)
    {
        try { port.Write(data, 0, data.Length); }
        catch (TimeoutException) { throw new DeviceException(L10n.T("L'ESP32 non risponde")); }
        catch (Exception e) when (IsDisconnection(e)) { throw new DisconnectedException(e); }
    }

    public byte[] Read()
    {
        try
        {
            var buffer = new byte[port.BytesToRead];
            return buffer.Length == 0 ? buffer : buffer[..port.Read(buffer, 0, buffer.Length)];
        }
        catch (Exception e) when (IsDisconnection(e)) { throw new DisconnectedException(e); }
    }

    private static bool IsDisconnection(Exception e) =>
        e is IOException or InvalidOperationException or UnauthorizedAccessException;

    public void Dispose()
    {
        // La chiusura può fallire se il cavo è già stato staccato
        try { port.Dispose(); } catch (Exception e) when (IsDisconnection(e)) { }
    }
}

/// Protocollo a righe descritto in firmware.ino
public sealed class Device : IDisposable
{
    private const int Attempts = 3;

    /// Riceve il numero del tentativo, dal secondo in poi con riavvio dell'ESP32. Sostituibile nei test
    public static Func<int, ILink> OpenLink { get; set; } = attempt => new SerialLink(restart: attempt > 0);

    private readonly ILink link;
    private readonly List<byte> pending = [];

    private Device(ILink link) => this.link = link;

    /// Apre la porta e verifica il firmware. L'ESP32 può restare bloccato (visto in una VM Parallels:
    /// ogni scrittura scade con ERROR_SEM_TIMEOUT): se non risponde, si riprova riavviandolo
    private static Device Connect(CancellationToken cancel)
    {
        for (var attempt = 0; ; attempt++)
        {
            Device? device = null;
            try
            {
                device = new Device(OpenLink(attempt));
                device.Handshake();
                return device;
            }
            catch (DeviceException)
            {
                device?.Dispose();
                // Se fallisce subito l'apertura (porta assente o occupata) è inutile riprovare
                if ((attempt == 0 && device == null) || attempt == Attempts - 1) throw;
            }
            if (cancel.WaitHandle.WaitOne(500)) throw new DeviceException(L10n.T("Operazione annullata"));
        }
    }

    public void Dispose() => link.Dispose();

    private void Send(string line) => link.Write(Encoding.ASCII.GetBytes(line + "\n"));

    /// La prossima riga ricevuta, o null allo scadere del tempo
    private string? ReadLine(double seconds)
    {
        var deadline = Environment.TickCount64 + (long)(seconds * 1000);
        while (true)
        {
            var end = pending.IndexOf((byte)'\n');
            if (end >= 0)
            {
                var line = Encoding.UTF8.GetString(pending.GetRange(0, end).ToArray()).Trim();
                pending.RemoveRange(0, end + 1);
                return line;
            }
            var data = link.Read();
            if (data.Length > 0) { pending.AddRange(data); continue; }
            if (Environment.TickCount64 >= deadline) return null;
            Thread.Sleep(5);
        }
    }

    private static void ThrowIfError(string line)
    {
        if (line.StartsWith("ERR ")) throw new DeviceException(L10n.Firmware(line[4..]));
    }

    /// Attende la riga indicata, ignorando i messaggi di avvio
    private bool Expect(string prefix, double seconds)
    {
        var deadline = Environment.TickCount64 + (long)(seconds * 1000);
        while (Environment.TickCount64 < deadline)
        {
            if (ReadLine(0.2) is not { } line) continue;
            ThrowIfError(line);
            if (line.StartsWith(prefix)) return true;
        }
        return false;
    }

    private void Handshake()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Send("PING");
            if (Expect("PONG BAMBU-RW", 1)) return;
        }
        throw new DeviceException(L10n.T("L'ESP32 non risponde: è caricato il firmware giusto?"));
    }

    /// Attende la fine di un'operazione che richiede il tag, gestendo l'annullamento
    private void Await(CancellationToken cancel, Func<string, bool> handle)
    {
        const int timeout = 45_000;
        var deadline = Environment.TickCount64 + timeout;
        var cancelSent = false;
        while (Environment.TickCount64 < deadline)
        {
            if (cancel.IsCancellationRequested && !cancelSent)
            {
                Send("CANCEL");
                cancelSent = true;
            }
            if (ReadLine(0.2) is not { } line) continue;
            ThrowIfError(line);
            deadline = Environment.TickCount64 + timeout;
            if (handle(line)) return;
        }
        throw new DeviceException(L10n.T("L'ESP32 non risponde"));
    }

    /// Il tag è null se è vuoto
    public static (string Uid, TagInfo? Tag) ReadTag(CancellationToken cancel)
    {
        using var device = Connect(cancel);
        device.Send("READ");

        var uid = "";
        var empty = false;
        var blocks = new Dictionary<int, byte[]>();
        device.Await(cancel, line =>
        {
            switch (line.Split(' '))
            {
                case ["UID", var value]: uid = value; break;
                case ["EMPTY", var value]: uid = value; empty = true; return true;
                case ["BLOCK", var number, { Length: 32 } hex]
                    when int.TryParse(number, CultureInfo.InvariantCulture, out var block):
                    try { blocks[block] = Convert.FromHexString(hex); }
                    catch (FormatException) { }  // blocco mancante: segnalato sotto
                    break;
                case ["END"]: return true;
            }
            return false;
        });
        if (empty) return (uid, null);
        if (!new[] { 1, 2, 4, 5, 6, 12, 14 }.All(blocks.ContainsKey))
            throw new DeviceException(L10n.T("Lettura incompleta, riprova"));
        return (uid, new TagInfo(uid, blocks));
    }

    /// Riporta allo stato vuoto un tag CUID già scritto; il firmware rifiuta un tag con un UID diverso
    public static void EraseTag(string uid, CancellationToken cancel, Action<double> progress)
    {
        using var device = Connect(cancel);
        device.Send($"ERASE {uid}");
        device.Await(cancel, line =>
        {
            if (line.StartsWith("PROG ") && int.TryParse(line[5..], out var step)) progress((step + 1) / 17.0);
            return line.StartsWith("OK ");
        });
    }

    public static void WriteTag(byte[] image, CancellationToken cancel, Action<double> progress)
    {
        if (image.Length != 1024) throw new DeviceException(L10n.T("Dump non valido"));
        using var device = Connect(cancel);
        for (var block = 0; block < 64; block++)
        {
            device.Send($"DATA {block} {Convert.ToHexString(image, block * 16, 16)}");
            if (!device.Expect($"ACK {block}", 2)) throw new DeviceException(L10n.T("L'ESP32 non risponde"));
        }
        device.Send("WRITE");
        string? used = null;
        try
        {
            device.Await(cancel, line =>
            {
                if (line.StartsWith("USED ")) used = line[5..];
                if (line.StartsWith("PROG ") && int.TryParse(line[5..], out var sector)) progress((sector + 1) / 17.0);
                return line.StartsWith("OK ");
            });
        }
        catch (DeviceException) when (used != null) { throw new UsedTagException(used); }
    }
}
