using System.Net;
using System.Text.RegularExpressions;

namespace Jenga.BlazorUI.Components.IKYS;

internal static partial class TaskApprovalReason
{
    public static string ToPlainText(string? reason)
    {
        if (string.IsNullOrEmpty(reason)) return string.Empty;

        var text = Tag().Replace(reason, match => match.Groups["name"].Value.ToLowerInvariant() switch
        {
            "p" or "div" or "br" or "li" or "tr" or "td" => " ",
            _ => string.Empty
        });
        return Whitespace().Replace(WebUtility.HtmlDecode(text), " ").Trim();
    }

    [GeneratedRegex("""</?(?<name>[A-Za-z][A-Za-z0-9:-]*)(?:\s+(?:[^<>"']|"[^"]*"|'[^']*')*)?\s*/?>""", RegexOptions.NonBacktracking)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
