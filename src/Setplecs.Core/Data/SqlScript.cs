using System.Text;
using System.Text.RegularExpressions;
using Setplecs.Core.Model;

namespace Setplecs.Core.Data;

/// <summary>
/// Light analysis of SQL text: splits SQL Server “GO” batches and detects statements that modify data or the server
/// for read-only mode. Ignores comments, strings and quoted identifiers. It is not a complete
/// parser: in read-only mode the query also runs in a transaction that is always rolled back (and that the
/// server marks as read-only in PostgreSQL and MySQL).
/// </summary>
public static partial class SqlScript
{
    private static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "UPSERT", "REPLACE", "DROP", "ALTER", "CREATE", "TRUNCATE", "RENAME",
        "GRANT", "REVOKE", "DENY", "EXEC", "EXECUTE", "CALL", "DO", "BACKUP", "RESTORE", "KILL", "SHUTDOWN", "DBCC",
        "INTO", "COPY", "LOAD", "IMPORT", "VACUUM", "REINDEX", "CLUSTER", "REFRESH", "LOCK", "HANDLER", "INSTALL",
        "UNINSTALL", "FLUSH", "RESET", "PURGE", "OPTIMIZE", "REPAIR", "COMMIT", "SAVEPOINT", "RELEASE", "PREPARE",
        "DEALLOCATE", "LISTEN", "NOTIFY", "SECURITY", "BULK", "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "RECONFIGURE",
        "CHECKPOINT", "WRITETEXT", "UPDATETEXT", "READTEXT", "DISABLE", "ENABLE",
    };

    /// <summary>Functions with the same name as a statement (REPLACE(...), LEFT(...)) do not count.</summary>
    private static readonly HashSet<string> AllowedAsFunction = new(StringComparer.OrdinalIgnoreCase) { "REPLACE", "INSERT" };

    [GeneratedRegex(@"^[ \t]*GO(?:[ \t]+\d+)?[ \t]*(?:--[^\n]*)?\r?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex GoLine();

    /// <summary>Batches to run separately. Only SQL Server uses “GO”; in the other engines the text goes whole.</summary>
    public static IReadOnlyList<string> SplitBatches(string sql, DatabaseEngine engine)
    {
        if (engine != DatabaseEngine.SqlServer) return string.IsNullOrWhiteSpace(sql) ? [] : [sql];
        var batches = new List<string>();
        var masked = Mask(sql);
        var last = 0;
        foreach (Match m in GoLine().Matches(masked))
        {
            batches.Add(sql[last..m.Index]);
            last = m.Index + m.Length;
        }
        batches.Add(sql[last..]);
        return batches.Where(b => !string.IsNullOrWhiteSpace(Mask(b).Replace("\0", ""))).ToList();
    }

    /// <summary>
    /// First word that prevents running the text in read-only mode, or null if it is allowed.
    /// It also blocks switching the session to read-write.
    /// </summary>
    public static string? FirstBlockedKeyword(string sql)
    {
        var tokens = Tokenize(Mask(sql));
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (!Blocked.Contains(t)) continue;
            var nextIsParen = i + 1 < tokens.Count && tokens[i + 1] == "(";
            if (nextIsParen && AllowedAsFunction.Contains(t)) continue;
            return t.ToUpperInvariant();
        }
        var flat = string.Join(' ', tokens).ToUpperInvariant();
        if (flat.Contains("READ WRITE") || flat.Contains("TRANSACTION_READ_ONLY") || flat.Contains("DEFAULT_TRANSACTION_READ_ONLY"))
            return "READ WRITE";
        return null;
    }

    /// <summary>Words and “(” signs outside comments, strings and quoted identifiers.</summary>
    private static List<string> Tokenize(string masked)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        void Flush() { if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); } }
        foreach (var ch in masked)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '@' || ch == '#' || ch == '$') { sb.Append(ch); continue; }
            Flush();
            if (ch == '(') list.Add("(");
        }
        Flush();
        return list;
    }

    /// <summary>
    /// Replaces comments, strings ('...', E'...', $$...$$) and identifiers ("...", [...], `...`) with \0, keeping
    /// the length and the line breaks so that positions match the original text. The backslash is not
    /// treated as an escape (it only is in MySQL): this way a string is never longer than what the server understands.
    /// </summary>
    internal static string Mask(string sql)
    {
        var o = sql.ToCharArray();
        var i = 0;
        void Blank(int from, int to) { for (var k = from; k < to && k < o.Length; k++) if (o[k] is not ('\n' or '\r')) o[k] = '\0'; }
        while (i < sql.Length)
        {
            var c = sql[i];
            var n = i + 1 < sql.Length ? sql[i + 1] : '\0';
            // “--” followed by a space is a comment in all engines (in MySQL only this way). Without a space it is treated as
            // text: when in doubt more text is seen, never less (a statement hidden in a fake comment is detected).
            if (c == '-' && n == '-' && (i + 2 >= sql.Length || char.IsWhiteSpace(sql[i + 2]))) { var e = sql.IndexOf('\n', i); e = e < 0 ? sql.Length : e; Blank(i, e); i = e; continue; }
            if (c == '#' && (i == 0 || sql[i - 1] is '\n' or ' ' or '\t') && n is ' ' or '\t') { var e = sql.IndexOf('\n', i); e = e < 0 ? sql.Length : e; Blank(i, e); i = e; continue; }
            if (c == '/' && n == '*') { var e = sql.IndexOf("*/", i + 2, StringComparison.Ordinal); e = e < 0 ? sql.Length : e + 2; Blank(i, e); i = e; continue; }
            if (c == '$' && TryDollarQuote(sql, i, out var end)) { Blank(i, end); i = end; continue; }
            if (c is '\'' or '"' or '`' or '[')
            {
                var close = c == '[' ? ']' : c;
                var j = i + 1;
                while (j < sql.Length)
                {
                    if (sql[j] == close)
                    {
                        if (j + 1 < sql.Length && sql[j + 1] == close && c != '[') { j += 2; continue; }
                        break;
                    }
                    j++;
                }
                var stop = Math.Min(sql.Length, j + 1);
                Blank(i, stop);
                i = stop;
                continue;
            }
            i++;
        }
        return new string(o);
    }

    private static bool TryDollarQuote(string sql, int i, out int end)
    {
        end = i;
        var j = i + 1;
        while (j < sql.Length && (char.IsLetterOrDigit(sql[j]) || sql[j] == '_')) j++;
        if (j >= sql.Length || sql[j] != '$') return false;
        var tag = sql[i..(j + 1)];
        var close = sql.IndexOf(tag, j + 1, StringComparison.Ordinal);
        end = close < 0 ? sql.Length : close + tag.Length;
        return true;
    }
}
