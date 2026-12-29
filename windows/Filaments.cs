using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Text;
using Avalonia.Media;

namespace TagMySpool;

public sealed class TagInfo(string uid, IReadOnlyDictionary<int, byte[]> blocks)
{
    private string Text(int block, int length = 16) =>
        Encoding.UTF8.GetString(blocks[block].Take(length).TakeWhile(b => b != 0).ToArray());

    private int U16(int block, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(blocks[block].AsSpan(offset));

    public string Material => Text(4) is { Length: > 0 } detailed ? detailed : Text(2);
    public string Variant => Text(1, 8);
    public Color Rgba => Color.FromArgb(blocks[5][3], blocks[5][0], blocks[5][1], blocks[5][2]);
    public Color Color => Color.FromRgb(Rgba.R, Rgba.G, Rgba.B);
    public string ColorHex => $"#{Rgba.R:X2}{Rgba.G:X2}{Rgba.B:X2}";
    public bool IsTranslucent => Rgba.A < 255;

    /// Etichette già tradotte e valori
    public IEnumerable<(string Label, string Value)> Rows =>
    [
        (L10n.T("Variante"), Variant),
        (L10n.T("Peso"), $"{U16(5, 4)} g"),
        (L10n.T("Lunghezza"), $"{U16(14, 4)} m"),
        (L10n.T("Diametro"), BinaryPrimitives.ReadSingleLittleEndian(blocks[5].AsSpan(8))
            .ToString("0.00", CultureInfo.CurrentCulture) + " mm"),
        (L10n.T("Ugello"), $"{U16(6, 10)}–{U16(6, 8)} °C"),
        (L10n.T("Essiccazione"), L10n.T("%lld °C per %lld h", U16(6, 0), U16(6, 2))),
        (L10n.T("Produzione"), Text(12)),
        (L10n.T("UID"), uid),
    ];
}

/// Un tag di cui si conosce il contenuto: tutti i dump della raccolta, anche quelli non più usati per scrivere
public sealed record KnownTag(string Uid, string Material, string Name)
{
    public static KnownTag? Find(string uid)
    {
        using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("known_tags.tsv")!);
        while (reader.ReadLine() is { } line)
            if (line.Split('\t') is [var found, var material, var name] && found == uid) return new(uid, material, name);
        return null;
    }
}

public sealed class Filament
{
    public required string Material { get; init; }
    public required string Name { get; init; }
    public required byte[] Image { get; init; }
    public required TagInfo Info { get; init; }

    /// Risorse dumps/<categoria>/<materiale>/<colore>.bin
    public static List<Filament> LoadAll()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var result = new List<Filament>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith("dumps/")))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            var image = new byte[stream.Length];
            stream.ReadExactly(image);
            if (image.Length != 1024) continue;
            var parts = resource.Split('/');
            var blocks = Enumerable.Range(0, 20).ToDictionary(b => b, b => image[(b * 16)..(b * 16 + 16)]);
            result.Add(new Filament
            {
                Material = parts[^2],
                Name = parts[^1][..^".bin".Length],
                Image = image,
                Info = new TagInfo(Convert.ToHexString(image, 0, 4), blocks),
            });
        }
        return result.OrderBy(f => f.Material, StringComparer.Ordinal).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
    }

    /// Prima i neutri dal bianco al nero, poi le tinte in ordine di arcobaleno
    public (int, double) SortKey
    {
        get
        {
            var hsv = Info.Color.ToHsv();
            return hsv.S < 0.18 || hsv.V < 0.12 ? (0, -hsv.V) : (1, (hsv.H / 360 + 0.05) % 1);
        }
    }

    /// Distanza percettiva (al quadrato) nello spazio CIELAB
    public double DistanceTo(Color color)
    {
        var (a, b) = (Lab(Info.Color), Lab(color));
        return Math.Pow(a.L - b.L, 2) + Math.Pow(a.A - b.A, 2) + Math.Pow(a.B - b.B, 2);
    }

    private static (double L, double A, double B) Lab(Color color)
    {
        static double Linear(byte c)
        {
            var v = c / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116;
        var (r, g, b) = (Linear(color.R), Linear(color.G), Linear(color.B));
        var x = F((0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.95047);
        var y = F(0.2126 * r + 0.7152 * g + 0.0722 * b);
        var z = F((0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.08883);
        return (116 * y - 16, 500 * (x - y), 200 * (y - z));
    }
}
