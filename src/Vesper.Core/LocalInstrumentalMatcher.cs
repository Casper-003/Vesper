using System.Text;

namespace Vesper.Core;

public static class LocalInstrumentalMatcher
{
    private static readonly string[] Suffixes =
    [
        "(instrumental)", "[instrumental]", "（instrumental）", "【instrumental】",
        "(off vocal)", "[off vocal]", "（off vocal）", "【off vocal】",
        "(off-vocal)", "[off-vocal]", "（off-vocal）", "【off-vocal】",
        "(no vocal)", "[no vocal]", "（no vocal）", "【no vocal】",
        "(纯伴奏)", "[纯伴奏]", "（纯伴奏）", "【纯伴奏】",
        "(伴奏)", "[伴奏]", "（伴奏）", "【伴奏】",
        "(karaoke)", "[karaoke]", "（karaoke）", "【karaoke】",
        "(inst)", "[inst]", "（inst）", "【inst】",
        "_instrumental", "-instrumental", "- instrumental", " instrumental",
        "_offvocal", "-offvocal", "- offvocal", " offvocal",
        "_off_vocal", "-off_vocal", " off vocal",
        "_纯伴奏", "-纯伴奏", "- 纯伴奏", " 纯伴奏",
        "_伴奏", "-伴奏", "- 伴奏", " 伴奏",
        "_karaoke", "-karaoke", "- karaoke", " karaoke",
        "_inst", "-inst", "- inst", " inst"
    ];

    public static bool TryExtractBaseStem(string fileNameWithoutExtension, out string baseStem)
    {
        baseStem = string.Empty;
        if (string.IsNullOrWhiteSpace(fileNameWithoutExtension)) return false;

        string trimmed = fileNameWithoutExtension.Trim();
        foreach (string suffix in Suffixes)
        {
            if (trimmed.Length <= suffix.Length) continue;
            if (!trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;

            string candidate = trimmed[..^suffix.Length].TrimEnd(' ', '\t', '_', '-', '·');
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            baseStem = candidate;
            return true;
        }

        return false;
    }

    public static string NormalizeStem(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return string.Empty;
        var builder = new StringBuilder(stem.Length);
        bool lastWasSpace = false;
        foreach (char ch in stem.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace)
                {
                    builder.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                builder.Append(char.ToLowerInvariant(ch));
                lastWasSpace = false;
            }
        }
        return builder.ToString();
    }
}
