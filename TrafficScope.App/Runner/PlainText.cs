using System.Text.RegularExpressions;

namespace TrafficScope.Runner;

/// <summary>Messages of the engine in plain words, for the screen only: nothing that is checked or sent goes through here.</summary>
public static partial class PlainText
{
    public static string Of(string text) => JsonError().Replace(text, m =>
        $"{m.Groups["what"].Value.Replace("The edited body", "The body").Replace("The rendered body", "The body")} near line {Next(m, "line")}, position {Next(m, "at")}.")
        .Replace(".; ", "; ");

    /// <summary>Reasons in one line: "a; b", not "a.; b".</summary>
    public static string Join(IEnumerable<string> reasons)
    {
        var all = reasons.Select(r => Of(r).TrimEnd()).ToList();
        for (var i = 0; i < all.Count - 1; i++) all[i] = all[i].TrimEnd('.');
        return string.Join("; ", all);
    }

    static long Next(Match m, string group) => long.Parse(m.Groups[group].Value, System.Globalization.CultureInfo.InvariantCulture) + 1;

    /// <summary>The parser's own message and its counting from zero, up to the dots after it.</summary>
    [GeneratedRegex(@"(?<what>[^.:;\n]*is not valid JSON): [^\n]*?LineNumber: (?<line>\d+) \| BytePositionInLine: (?<at>\d+)\.*")]
    private static partial Regex JsonError();
}
