using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EstudIA.Study;

/// <summary>Trocea texto largo por frases. El mismo criterio que <c>Chunker</c> del Mac.</summary>
public static partial class Chunker
{
    public static List<string> Chunk(string text, int maxChars)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChars);
        var chunks = new List<string>();
        var current = new StringBuilder();
        foreach (var sentence in Sentences(text))
        {
            // Una frase más larga que el límite se corta a la fuerza.
            foreach (var piece in HardSplit(sentence, maxChars))
            {
                if (current.Length > 0 && current.Length + piece.Length + 1 > maxChars)
                {
                    chunks.Add(current.ToString());
                    current.Clear();
                }
                if (current.Length > 0) current.Append(' ');
                current.Append(piece);
            }
        }
        if (current.Length > 0) chunks.Add(current.ToString());
        return chunks;
    }

    /// <summary>Líneas enteras, en orden, en tandas de como mucho <paramref name="limit"/> caracteres.</summary>
    public static List<List<string>> Pack(IEnumerable<string> lines, int limit)
    {
        var groups = new List<List<string>>();
        var size = 0;
        foreach (var line in lines)
        {
            if (groups.Count == 0 || size + line.Length > limit) { groups.Add([]); size = 0; }
            groups[^1].Add(line);
            size += line.Length + 1;
        }
        return groups;
    }

    public static IEnumerable<string> Sentences(string text) =>
        SentenceEnd().Split(text).Select(s => s.Trim()).Where(s => s.Length > 0);

    private static IEnumerable<string> HardSplit(string s, int maxChars)
    {
        for (var i = 0; i < s.Length; i += maxChars) yield return s.Substring(i, Math.Min(maxChars, s.Length - i));
    }

    [GeneratedRegex(@"(?<=[.!?…])\s+|\n+")]
    private static partial Regex SentenceEnd();
}

/// <summary>Palabras con significado (sin tildes, en minúscula, más de 3 letras), para comparar frases.</summary>
public static class Words
{
    public static HashSet<string> Of(string s)
    {
        var plain = new StringBuilder();
        foreach (var c in s.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            plain.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 3 && !Stopwords.Contains(w)).ToHashSet();
    }

    private static readonly HashSet<string> Stopwords =
    [
        "para", "como", "pero", "esta", "este", "esto", "estos", "estas", "porque", "cuando", "donde",
        "sobre", "entre", "tambien", "desde", "hasta", "tiene", "tienen", "hace", "hacer", "puede",
        "pueden", "cual", "cuales", "segun", "todo", "todos", "todas", "otra", "otro", "otros",
        "bueno", "vale", "entonces", "pues", "cosa", "cosas", "aqui", "ahora", "explica", "dime", "clase",
    ];
}
