using System.Globalization;
using System.IO.Enumeration;

namespace SpaceLens.Core;

// Parse once per query. Scan each directory's path once, regardless of its file count.
internal sealed class FileSearch
{
    private readonly List<Func<string, bool>> paths = [];
    private readonly List<Func<DiskNode, bool>> files = [];

    public FileSearch(string search)
    {
        var now = DateTime.UtcNow.Ticks;
        foreach (var word in Words(search))
        {
            bool negative = word.Length > 1 && word[0] == '-';
            string term = negative ? word[1..] : word;
            if (term.StartsWith("path:", StringComparison.OrdinalIgnoreCase) && term.Length > 5)
            {
                string pattern = term[5..].Replace('/', Path.DirectorySeparatorChar);
                paths.Add(p => Matches(pattern, p) != negative);
            }
            else if (term.StartsWith("age:", StringComparison.OrdinalIgnoreCase)
                && TryComparison(term[4..], true, out var age))
                files.Add(node => node.ModifiedTicks > 0 && age(now - node.ModifiedTicks) != negative);
            else if (TryComparison(term, false, out var size))
                files.Add(node => size(node.Bytes) != negative);
            else
            {
                files.Add(node => Matches(term, node.Name) != negative);
                if (negative) paths.Add(p => !Matches(term, p));
            }
        }
    }

    public bool AcceptsDirectory(NodeStore store, int parent)
    {
        if (paths.Count == 0) return true;
        string path = store.FullPath(parent);
        foreach (var match in paths) if (!match(path)) return false;
        return true;
    }

    public bool AcceptsFile(DiskNode node)
    {
        foreach (var match in files) if (!match(node)) return false;
        return true;
    }

    private static bool Matches(string pattern, string value) => pattern.AsSpan().IndexOfAny('*', '?') >= 0
        ? FileSystemName.MatchesSimpleExpression(pattern, value, ignoreCase: true)
        : value.Contains(pattern, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Words(string search)
    {
        bool quoted = false;
        int start = 0;
        for (int i = 0; i <= search.Length; i++)
        {
            if (i < search.Length && search[i] == '"') quoted = !quoted;
            if (i < search.Length && (quoted || !char.IsWhiteSpace(search[i]))) continue;
            if (i > start)
            {
                string word = search[start..i].Replace("\"", "");
                if (word.Length > 0) yield return word;
            }
            start = i + 1;
        }
    }

    private static bool TryComparison(string term, bool age, out Func<long, bool> predicate)
    {
        predicate = null!;
        if (term.Length < 2 || term[0] is not ('<' or '>')) return false;
        int start = term[1] == '=' ? 2 : 1;
        int end = start;
        while (end < term.Length && (char.IsAsciiDigit(term[end]) || term[end] == '.')) end++;
        if (!decimal.TryParse(term.AsSpan(start, end - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal value))
            return false;
        long unit = (age, term[end..].ToUpperInvariant()) switch
        {
            (true, "H") => TimeSpan.TicksPerHour,
            (true, "D") => TimeSpan.TicksPerDay,
            (true, "W") => 7 * TimeSpan.TicksPerDay,
            (false, "" or "B") => 1,
            (false, "K" or "KB" or "KIB") => 1L << 10,
            (false, "M" or "MB" or "MIB") => 1L << 20,
            (false, "G" or "GB" or "GIB") => 1L << 30,
            (false, "T" or "TB" or "TIB") => 1L << 40,
            _ => 0
        };
        if (unit == 0 || value > long.MaxValue / (decimal)unit) return false;
        decimal boundary = value * unit;
        predicate = term[..start] switch
        {
            ">" => x => x > boundary,
            ">=" => x => x >= boundary,
            "<" => x => x < boundary,
            _ => x => x <= boundary
        };
        return true;
    }
}
