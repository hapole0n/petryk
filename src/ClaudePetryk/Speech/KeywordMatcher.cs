using System.Text.RegularExpressions;

namespace ClaudePetryk.Speech;

/// <summary>
/// The benchmark's keyword regex (Matcher.Default in tools/kws-bench/KwsBench/Program.cs), applied to recognized words.
/// Latin: Patrick, Patric, Patrik, Patryk (+ Polish endings), Petrik, Petryk; Cyrillic: Петрик, Патрик, Патрік (+ endings).
/// Rejects patrz, pattern, patriot, Petra, Peter, Петро, Петя, метрика, петрушка, патрон, Петриківка, Patrycja.
/// No \b in front, like the benchmark: a recognizer may glue the name to the previous word.
/// </summary>
internal static partial class KeywordMatcher
{
    public const string Pattern =
        @"p[ae]h?tt?r[iyíeę]{1,2}(?:ck|k|c)(?:a|u|iem|om|em|owi|ie|i)?\b" + "|" +
        @"п[еэаєі]тр[иіыїе]{1,2}к(?:а|у|ом|ові|е|и|ів)?\b";

    [GeneratedRegex(Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex Regex();

    /// <summary>How many times the name occurs in <paramref name="text"/>; allocation-free.</summary>
    public static int Count(ReadOnlySpan<char> text)
    {
        var n = 0;
        foreach (var _ in Regex().EnumerateMatches(text))
            n++;
        return n;
    }

    /// <summary>The <paramref name="index"/>-th occurrence (the matched token only), or null.</summary>
    public static string? Nth(ReadOnlySpan<char> text, int index)
    {
        foreach (var m in Regex().EnumerateMatches(text))
            if (index-- == 0)
                return new string(text.Slice(m.Index, m.Length));
        return null;
    }
}
