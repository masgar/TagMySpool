using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace TagMySpool;

/// Traduzioni, lette dagli stessi file .strings dell'app macOS. Le chiavi sono i testi in italiano.
public static class L10n
{
    private static Dictionary<string, string> table = new();
    private static List<string> firmwareKeys = [];

    static L10n() => Load(CultureInfo.CurrentUICulture);

    public static void Load(CultureInfo culture)
    {
        var languages = Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .Where(n => n.StartsWith("strings/"))
            .Select(n => n["strings/".Length..].Replace(".lproj", "")).ToList();
        // "pt-PT" usa "pt-BR" e "zh-CN" usa "zh-Hans"; per le lingue mancanti si usa l'inglese
        var language = languages.Find(l => l == culture.Name)
            ?? languages.Find(l => l.Split('-')[0] == culture.TwoLetterISOLanguageName) ?? "en";

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"strings/{language}.lproj")!;
        var text = new StreamReader(stream).ReadToEnd();
        var firmware = text.IndexOf("/* Firmware errors */", StringComparison.Ordinal);
        table = new();
        firmwareKeys = [];
        foreach (Match m in Regex.Matches(text, "^\"(.*)\" = \"(.*)\";$", RegexOptions.Multiline))
        {
            var key = m.Groups[1].Value.Replace("\\n", "\n");
            table[key] = m.Groups[2].Value.Replace("\\n", "\n");
            if (m.Index > firmware) firmwareKeys.Add(key);
        }
    }

    /// Traduce una chiave, sostituendo in ordine i segnaposto %@ e %lld
    public static string T(string key, params object[] values)
    {
        var index = 0;
        return Regex.Replace(table.GetValueOrDefault(key, key), "%@|%lld",
            m => index < values.Length ? Convert.ToString(values[index++], CultureInfo.CurrentCulture)! : m.Value)
            .Replace("⌘,", "Ctrl+,");
    }

    /// Il firmware scrive sempre in italiano: qui si traduce il suo messaggio
    public static string Firmware(string message)
    {
        foreach (var key in firmwareKeys)
        {
            var match = Regex.Match(message, "^" + Regex.Escape(key).Replace("%@", "(.+?)") + "$");
            if (match.Success) return T(key, match.Groups.Values.Skip(1).Select(g => (object)g.Value).ToArray());
        }
        return message;
    }
}
