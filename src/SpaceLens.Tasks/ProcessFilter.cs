using System.Globalization;

namespace SpaceLens.Tasks;

internal static class ProcessFilter
{
    public static Func<ProcessSample, bool> Parse(string search)
    {
        var predicates = new List<Func<ProcessSample, bool>>();
        var names = new List<string>();
        foreach (var token in search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.StartsWith("pid:", StringComparison.OrdinalIgnoreCase) && int.TryParse(token.AsSpan(4), out int pid))
                predicates.Add(p => p.Pid == pid);
            else if (token.StartsWith("mem:", StringComparison.OrdinalIgnoreCase) && Comparison(token[4..], true) is { } memory)
                predicates.Add(p => memory(p.WorkingSet));
            else if (token.StartsWith("cpu:", StringComparison.OrdinalIgnoreCase) && Comparison(token[4..], false) is { } cpu)
                predicates.Add(p => p.CpuPercent is { } known && cpu(known));
            else names.Add(token);
        }
        string name = string.Join(' ', names);
        return p => (name.Length == 0 || p.Name.Contains(name, StringComparison.OrdinalIgnoreCase) ||
            p.Pid.ToString(CultureInfo.InvariantCulture).Contains(name, StringComparison.Ordinal)) && predicates.TrueForAll(test => test(p));
    }

    private static Func<double, bool>? Comparison(string text, bool memory)
    {
        string op = text.StartsWith(">=") || text.StartsWith("<=") ? text[..2] :
            text.Length > 0 && text[0] is '<' or '>' or '=' ? text[..1] : "";
        text = text[op.Length..];
        int end = 0;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == '.')) end++;
        if (!double.TryParse(text.AsSpan(0, end), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double limit)) return null;
        string unit = text[end..].ToUpperInvariant();
        limit *= memory ? unit switch
        {
            "" or "B" => 1d,
            "K" or "KB" or "KIB" => 1024d,
            "M" or "MB" or "MIB" => 1024d * 1024,
            "G" or "GB" or "GIB" => 1024d * 1024 * 1024,
            "T" or "TB" or "TIB" => 1024d * 1024 * 1024 * 1024,
            _ => double.NaN
        } : unit is "" or "%" ? 1d : double.NaN;
        if (!double.IsFinite(limit)) return null;
        return op switch
        {
            ">" => value => value > limit,
            ">=" => value => value >= limit,
            "<" => value => value < limit,
            "<=" => value => value <= limit,
            _ => value => value == limit
        };
    }
}
