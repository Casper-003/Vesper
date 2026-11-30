using System.Text.RegularExpressions;

namespace Vesper.Core;

public static partial class ArtistNameSplitter
{
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AC/DC", "K/DA", "22/7", "S/mileage", "M/A/R/R/S",
        "A/B", "P/S", "+/×", "I/O", "L/R", "N/A", "D/A",
        "1/2", "2/2", "3/4", "4/4", "6/8", "9/10",
        "Fate/stay night", "Fate/Zero", "Fate/Grand Order",
        "B/B", "G/E", "R/E", "X/Y", "A/J"
    };

    private static readonly string[] ProtectedWorkPrefixes = ["fate", "steins", "re", "type"];

    [GeneratedRegex(@"\s*[;；、／]\s*|\s+/\s+|\s+[×✕]\s+|\s+(?:feat\.?|ft\.?|featuring|vs\.?)\s+|\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HighConfidenceSeparatorRegex();

    public static IReadOnlyList<string> Split(string? raw)
    {
        string trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0) return [];
        if (ProtectedNames.Contains(trimmed)) return [trimmed];

        var candidates = new List<string>();
        foreach (string chunk in HighConfidenceSeparatorRegex().Split(trimmed))
        {
            string segment = CleanSegment(chunk);
            if (segment.Length == 0) continue;

            if (!segment.Contains('/') || ProtectedNames.Contains(segment))
            {
                candidates.Add(segment);
                continue;
            }

            if (TrySplitTightSlash(segment, out var slashParts))
                candidates.AddRange(slashParts);
            else
                candidates.Add(segment);
        }

        var result = new List<string>(candidates.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string item in candidates)
        {
            if (item.Length > 0 && seen.Add(item))
                result.Add(item);
        }
        return result;
    }

    private static string CleanSegment(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.EndsWith(')') && !trimmed.Contains('('))
            trimmed = trimmed[..^1].TrimEnd();
        if (trimmed.EndsWith(']') && !trimmed.Contains('['))
            trimmed = trimmed[..^1].TrimEnd();
        return trimmed.Trim();
    }

    private static bool TrySplitTightSlash(string segment, out string[] parts)
    {
        parts = segment.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i].Trim();
            if (parts[i].Length == 0) return false;
        }
        if (parts.Length < 2) return false;

        string first = parts[0];
        if (ProtectedWorkPrefixes.Any(prefix => string.Equals(first, prefix, StringComparison.OrdinalIgnoreCase)))
            return false;

        bool anyCjk = false;
        bool allShortUpperAscii = true;
        bool anyMultiWordOrMixedCase = false;

        foreach (string part in parts)
        {
            if (IsDigitsOnly(part)) return false;

            bool partHasCjk = ContainsCjkOrHangulOrKana(part);
            anyCjk |= partHasCjk;

            if (!partHasCjk && part.Length <= 2 && IsAsciiOnly(part))
                return false;

            if (!(IsAsciiOnly(part) && part.Length <= 4 && part.All(ch => !char.IsLetter(ch) || char.IsUpper(ch))))
                allShortUpperAscii = false;

            if (part.Any(char.IsWhiteSpace) || (part.Any(char.IsUpper) && part.Any(char.IsLower)))
                anyMultiWordOrMixedCase = true;
        }

        if (allShortUpperAscii) return false;

        if (anyCjk && parts.All(part => part.Length >= 2))
            return true;

        if (parts.All(part => part.Length >= 4) && anyMultiWordOrMixedCase)
            return true;

        return false;
    }

    private static bool IsDigitsOnly(string value)
    {
        foreach (char c in value)
            if (c is < '0' or > '9') return false;
        return value.Length > 0;
    }

    private static bool IsAsciiOnly(string value)
    {
        foreach (char c in value)
            if (c > 127) return false;
        return true;
    }

    private static bool ContainsCjkOrHangulOrKana(string value)
    {
        foreach (char c in value)
        {
            if (c is >= '\u3040' and <= '\u30FF'
                or >= '\u3400' and <= '\u4DBF'
                or >= '\u4E00' and <= '\u9FFF'
                or >= '\uAC00' and <= '\uD7AF'
                or >= '\uF900' and <= '\uFAFF')
                return true;
        }
        return false;
    }
}
