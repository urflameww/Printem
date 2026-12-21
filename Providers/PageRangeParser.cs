using Printem.Core;

namespace Printem.Providers;

/// <summary>
/// Parses human-friendly 1-based page range expressions into 0-based page indices.
/// Supports: <c>all</c>, single pages (<c>5</c>), inclusive ranges (<c>18-19</c>),
/// exclusions (<c>!5</c>, <c>!10-12</c>), and combinable keywords (<c>odd</c>, <c>even</c>, <c>reverse</c>).
/// </summary>
public static class PageRangeParser
{
    private enum ParityFilter
    {
        None,
        Odd,
        Even
    }

    public static PageRangeParseResult Parse(string? expr, int totalPages)
    {
        if (totalPages <= 0)
            return Error("Document has no pages.");

        string trimmed = (expr ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return Error("Enter pages (e.g. all, 1-5, !3, odd, reverse).");

        string[] tokens = trimmed.Split(',');
        var explicitIncludes = new List<int>();
        var exclusions = new HashSet<int>();
        bool hasAll = false;
        bool hasReverse = false;
        ParityFilter parity = ParityFilter.None;

        foreach (string rawToken in tokens)
        {
            string tok = rawToken.Trim();
            if (string.IsNullOrEmpty(tok))
                return Error("Trailing or empty comma entry.");

            if (tok.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                hasAll = true;
                continue;
            }

            if (tok.Equals("odd", StringComparison.OrdinalIgnoreCase))
            {
                if (parity == ParityFilter.Even)
                    return Error("Cannot combine 'odd' and 'even' in the same expression.");
                parity = ParityFilter.Odd;
                continue;
            }

            if (tok.Equals("even", StringComparison.OrdinalIgnoreCase))
            {
                if (parity == ParityFilter.Odd)
                    return Error("Cannot combine 'odd' and 'even' in the same expression.");
                parity = ParityFilter.Even;
                continue;
            }

            if (tok.Equals("reverse", StringComparison.OrdinalIgnoreCase))
            {
                hasReverse = true;
                continue;
            }

            bool isExclusion = tok.StartsWith('!');
            string target = isExclusion ? tok[1..].Trim() : tok;
            if (string.IsNullOrEmpty(target))
                return Error($"Incomplete exclusion '{tok}'.");

            if (!TryParseSingleOrRange(target, tok, totalPages, out int startPage, out int endPage, out string? rangeError))
                return Error(rangeError!);

            if (isExclusion)
            {
                for (int p = startPage; p <= endPage; p++)
                    exclusions.Add(p - 1);
            }
            else
            {
                for (int p = startPage; p <= endPage; p++)
                    explicitIncludes.Add(p - 1);
            }
        }

        List<int> working;
        if (hasAll || explicitIncludes.Count == 0)
        {
            working = new List<int>(totalPages);
            for (int i = 0; i < totalPages; i++)
                working.Add(i);
        }
        else
        {
            working = explicitIncludes;
        }

        if (exclusions.Count > 0)
            working.RemoveAll(idx => exclusions.Contains(idx));

        if (parity == ParityFilter.Odd)
            working.RemoveAll(idx => ((idx + 1) & 1) == 0);
        else if (parity == ParityFilter.Even)
            working.RemoveAll(idx => ((idx + 1) & 1) != 0);

        if (hasReverse)
            working.Reverse();

        if (working.Count == 0)
            return Error("No pages match the specified range and filters.");

        return new PageRangeParseResult(working, null);
    }

    private static bool TryParseSingleOrRange(
        string target,
        string originalToken,
        int totalPages,
        out int startPage,
        out int endPage,
        out string? error)
    {
        startPage = 0;
        endPage = 0;
        error = null;

        int dashIdx = target.IndexOf('-');
        if (dashIdx >= 0)
        {
            string[] parts = target.Split('-');
            if (parts.Length != 2)
            {
                error = $"Invalid range '{originalToken}'.";
                return false;
            }

            string left = parts[0].Trim();
            string right = parts[1].Trim();
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
            {
                error = $"Incomplete range '{originalToken}'.";
                return false;
            }

            if (!int.TryParse(left, out startPage) || !int.TryParse(right, out endPage))
            {
                error = $"Non-numeric range '{originalToken}'.";
                return false;
            }

            if (startPage < 1 || endPage < 1)
            {
                error = $"Pages must start at 1 ('{originalToken}').";
                return false;
            }

            if (startPage > endPage)
            {
                error = $"Invalid range '{originalToken}': start > end.";
                return false;
            }

            if (endPage > totalPages)
            {
                error = $"Page {endPage} exceeds total ({totalPages}).";
                return false;
            }

            return true;
        }

        if (!int.TryParse(target, out int pageNum))
        {
            error = $"Invalid page or keyword '{originalToken}'.";
            return false;
        }

        if (pageNum < 1)
        {
            error = $"Pages must start at 1 ('{originalToken}').";
            return false;
        }

        if (pageNum > totalPages)
        {
            error = $"Page {pageNum} exceeds total ({totalPages}).";
            return false;
        }

        startPage = pageNum;
        endPage = pageNum;
        return true;
    }

    private static PageRangeParseResult Error(string message) =>
        new(Array.Empty<int>(), message);
}
