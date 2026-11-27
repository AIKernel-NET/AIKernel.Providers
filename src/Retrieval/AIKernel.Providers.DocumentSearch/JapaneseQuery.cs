using System.Text;

namespace AIKernel.Providers.DocumentSearch;

internal static class JapaneseQuery
{
    // Natural questions usually contain no spaces between the term and its particles.
    internal static KeywordMatcher? BigramMatcher(string query, int excerptLimit)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        Rune previous = default;
        foreach (var rune in query.EnumerateRunes())
        {
            if (IsJapanese(previous) && IsJapanese(rune) && (IsContent(previous) || IsContent(rune)))
                terms.Add(previous.ToString() + rune);
            previous = rune;
        }
        return terms.Count >= 2 ? new KeywordMatcher(string.Join(" ", terms), excerptLimit) : null;
    }

    private static bool IsContent(Rune r) => r.Value is >= 0x30a1 and <= 0x30fa or >= 0x3400 and <= 0x9fff or >= 0x20000 and <= 0x3134f;
    private static bool IsJapanese(Rune r) => IsContent(r) || r.Value is >= 0x3041 and <= 0x3096;
}
