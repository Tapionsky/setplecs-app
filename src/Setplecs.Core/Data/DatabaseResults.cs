using System.Globalization;
using System.Text;
using Setplecs.Core.Model;

namespace Setplecs.Core.Data;

public sealed record DbColumn(string Name, string Type);

/// <summary>A result set already converted to text (null = NULL). Limited to <see cref="DatabaseSettings.MaxRows"/>.</summary>
public sealed record DbResultSet(IReadOnlyList<DbColumn> Columns, IReadOnlyList<string?[]> Rows, bool Truncated);

/// <summary>Result of running a text (one or several batches).</summary>
public sealed record DbExecution(
    IReadOnlyList<DbResultSet> ResultSets, int RecordsAffected, TimeSpan Elapsed, IReadOnlyList<string> Messages, bool RolledBack)
{
    public string Summary
    {
        get
        {
            var rows = ResultSets.Sum(r => r.Rows.Count);
            var parts = new List<string>();
            if (ResultSets.Count > 0)
                parts.Add(ResultSets.Count == 1 ? L.F($"{rows} row(s)") : L.F($"{ResultSets.Count} results, {rows} row(s)"));
            if (ResultSets.Any(r => r.Truncated)) parts.Add(L.T("results cut"));
            if (RecordsAffected > 0) parts.Add(RolledBack ? L.F($"{RecordsAffected} row(s) affected and rolled back (read-only)") : L.F($"{RecordsAffected} row(s) affected"));
            if (parts.Count == 0) parts.Add(L.T("Statement run"));
            parts.Add($"{Elapsed.TotalMilliseconds:0} ms");
            return string.Join(" · ", parts);
        }
    }
}

public sealed record DbObject(string Schema, string Name, bool IsView)
{
    public string Display => string.IsNullOrEmpty(Schema) ? Name : $"{Schema}.{Name}";
}

public sealed record DbColumnInfo(string Name, string Type, bool Nullable)
{
    public string Display => $"{Name}  {Type}{(Nullable ? "" : " NOT NULL")}";
}

/// <summary>Converts values to text for the table and the export (independent of the culture).</summary>
public static class DbValueFormatter
{
    public const int MaxBinaryPreview = 64;
    public const int MaxTextLength = 32_768;

    public static string? Format(object? v) => v switch
    {
        null or DBNull => null,
        string s => s.Length > MaxTextLength ? s[..MaxTextLength] + "…" : s,
        byte[] b => "0x" + Convert.ToHexString(b.AsSpan(0, Math.Min(b.Length, MaxBinaryPreview))) + (b.Length > MaxBinaryPreview ? $"… ({b.Length} bytes)" : ""),
        DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly t => t.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString(),
    };
}

/// <summary>CSV for Excel in Spanish: “;” separator, UTF-8 with BOM and quotes where needed.</summary>
public static class DbCsv
{
    public static void Write(DbResultSet set, TextWriter w, char separator = ';')
    {
        w.WriteLine(string.Join(separator, set.Columns.Select(c => Quote(c.Name, separator))));
        foreach (var row in set.Rows)
            w.WriteLine(string.Join(separator, row.Select(v => v is null ? "" : Quote(v, separator))));
    }

    public static void WriteFile(DbResultSet set, string path)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Write(set, w);
    }

    private static string Quote(string s, char sep)
    {
        // Excel would interpret a cell starting with =, +, - or @ as a formula: an apostrophe is prepended.
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) s = "'" + s;
        return s.IndexOfAny([sep, '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}
