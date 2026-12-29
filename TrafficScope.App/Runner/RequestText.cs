using System.Text;
using TrafficScope.Core.Runner;

namespace TrafficScope.Runner;

/// <summary>A rendered request as text for the screen. Takes the masked copy only, so no secret can be shown.</summary>
public static class RequestText
{
    const int MaxChars = 60_000;

    public static string Of(RedactedRequest safe)
    {
        var sb = new StringBuilder().Append(safe.Method).Append(' ').Append(safe.Url).Append('\n');
        foreach (var h in safe.Headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append('\n');
        if (safe.Body.Length > 0) sb.Append('\n').Append(safe.Body);
        // only the display is cut; what would be sent is not
        return sb.Length <= MaxChars ? sb.ToString() : sb.ToString(0, MaxChars) + $"\n… ({sb.Length - MaxChars:N0} more characters, not shown here)";
    }
}
