using System.Text;
using System.Text.RegularExpressions;

namespace VirtualOffice.Api;

/// <summary>Build only a bounded GitHub review comment, never an approval, a command,
/// or a copy of the provider's native conversation. This is a conservative output
/// guard, not a claim that every possible secret can be discovered.</summary>
internal static class EngineeringPrReviewComment
{
    private static readonly Regex PrivateData = new(
        @"(?ix)(https?://|www\.|[a-z]:[\\/]|\\\\|/users/|/home/|bearer\s+|\b(token|password|secret|credential|api[_ -]?key)\s*[:=]|sk-[a-z0-9_-]{12,}|\b(gh[pousr]_|github_pat_))",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static string? Build(EngineeringPrReviewView review)
    {
        // The immutable service-side author/reviewer identities, never model prose, select which
        // employee is named. Keep the historical Steve comment byte-for-byte unchanged.
        var heading = (review.AuthorId, review.ReviewerId) switch
        {
            (RuntimeBindings.VictorEmployee, RuntimeBindings.ClaudeEmployee) => "### Steve · Tech Lead (Virtual Office)",
            (RuntimeBindings.VictorEmployee, RuntimeBindings.FoxyEmployee) => "### Foxy · Developer / Peer Reviewer (Virtual Office)",
            (RuntimeBindings.FoxyEmployee, RuntimeBindings.VictorEmployee) => "### Victor · Developer / Peer Reviewer (Virtual Office)",
            _ => null
        };
        if (heading is null || review.Status != "verdict_ready" || review.RunId is not { Length: 32 } run ||
            run.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            review.CommitSha is not { Length: 40 } commit || commit.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            review.PrNumber <= 0 || review.Decision is not ("approve" or "changes_requested") ||
            !Safe(review.Summary, 1200) || review.Findings is null || review.Findings.Length > 8 ||
            (review.Decision == "approve") != (review.Findings.Length == 0) ||
            review.Findings.Any(f => !Safe(f, 1000))) return null;

        var body = new StringBuilder()
            .AppendLine(heading)
            .AppendLine("**Техническое решение:** " + (review.Decision == "approve" ? "замечаний к этой ревизии нет" : "требуются доработки"))
            .AppendLine()
            .AppendLine("Ревизия: `" + commit + "`")
            .AppendLine()
            .AppendLine(Escape(review.Summary!));
        if (review.Findings.Length > 0)
        {
            body.AppendLine().AppendLine("**Замечания:**");
            foreach (var finding in review.Findings) body.AppendLine("- " + Escape(finding));
        }
        body.AppendLine().AppendLine("Комментарий технического ревью, не формальное одобрение GitHub. Слияние не выполнялось.")
            .Append("<!-- virtual-office-review:").Append(run).Append(" -->");
        var result = body.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
        return result.Length <= 6000 && EngineeringDocumentGateway.TryDocumentBytes(result, out _, out _) ? result : null;
    }

    private static bool Safe(string? text, int limit)
    {
        if (text is null || text.Length > limit || !EngineeringDocumentGateway.TryDocumentBytes(text, out _, out _) ||
            text.Contains('@') || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))) return false;
        try { return !PrivateData.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static string Escape(string text)
    {
        // One text paragraph, no mentions, HTML, links, images, tables or directives.
        var singleLine = Regex.Replace(text, @"\s+", " ").Trim();
        var result = new StringBuilder(singleLine.Length);
        foreach (var c in singleLine)
        {
            if (c is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '(' or ')' or '#' or '+' or '-' or '!' or '|' or '~')
                result.Append('\\');
            if (c == '<') result.Append("&lt;");
            else if (c == '>') result.Append("&gt;");
            else if (c == '&') result.Append("&amp;");
            else result.Append(c);
        }
        return result.ToString();
    }
}
