using System.Text;
using Setplecs.Core.Inventory;
using Setplecs.Core.Model;
using Setplecs.Core.Persistence;

namespace Setplecs.Core.Portability;

public enum ImportStatus { Valid, Skipped, Duplicate }

/// <summary>Candidate row. Never contains passwords: secret columns or fields are discarded when reading.</summary>
public sealed class ImportCandidate
{
    public int Line { get; init; }
    public string Source { get; init; } = "";
    public string? SpaceName { get; set; }
    public string? SiteName { get; set; }
    /// <summary>Folder path within the space (“Office/Firewalls”); missing ones are created.</summary>
    public string? FolderPath { get; set; }
    /// <summary>Operating system given in the file (stored as chosen by hand).</summary>
    public string? OsName { get; set; }
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public Protocol Protocol { get; set; } = Protocol.Ssh;
    public int Port { get; set; }
    public string? UserName { get; set; }
    public string? Domain { get; set; }
    public string? Environment { get; set; }
    public string? Alias { get; set; }
    public string? Notes { get; set; }
    public string? KeyPath { get; set; }
    public List<string> Tags { get; set; } = [];

    public ImportStatus Status { get; set; } = ImportStatus.Valid;
    public string? Reason { get; set; }
    /// <summary>Equivalent existing profile (same space, host, port and protocol).</summary>
    public Guid? ExistingProfileId { get; set; }
    public Guid? ExistingAssetId { get; set; }
    public bool CreatesSpace { get; set; }
}

public sealed class ImportParseResult
{
    public string Format { get; init; } = "";
    public string? EncodingName { get; set; }
    public char? Delimiter { get; set; }
    public List<string> Columns { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<ImportCandidate> Candidates { get; } = [];
}

public enum DuplicateAction { Skip, Update }

public sealed record ImportSummary(int Created, int Updated, int Skipped, int SpacesCreated);

public static class Importers
{
    // ───────────── encoding detection ─────────────

    public static string DecodeText(byte[] bytes, out string encodingName)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) { encodingName = "UTF-8 (BOM)"; return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3); }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { encodingName = "UTF-16 LE"; return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2); }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { encodingName = "UTF-16 BE"; return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2); }
        // Windows .rdp files are often UTF-16 LE without an explicit BOM in some generators: heuristic based on alternating zeros.
        if (bytes.Length >= 4 && bytes[1] == 0 && bytes[3] == 0 && bytes[0] != 0) { encodingName = L.T("UTF-16 LE (no BOM)"); return Encoding.Unicode.GetString(bytes); }
        try
        {
            var strict = new UTF8Encoding(false, true);
            var s = strict.GetString(bytes);
            encodingName = "UTF-8";
            return s;
        }
        catch (DecoderFallbackException)
        {
            // Old Windows spreadsheets: Western ANSI. Latin-1 covers á, é, ñ… (not €/“” from 0x80–0x9F).
            encodingName = L.T("Western ANSI (ISO-8859-1)");
            return Encoding.Latin1.GetString(bytes);
        }
    }

    // ───────────── CSV ─────────────

    private static readonly Dictionary<string, string> ColumnSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cliente"] = "space", ["client"] = "space", ["customer"] = "space", ["espacio"] = "space", ["empresa"] = "space", ["space"] = "space",
        ["sede"] = "site", ["site"] = "site", ["ubicacion"] = "site", ["ubicación"] = "site", ["location"] = "site",
        ["carpeta"] = "folder", ["folder"] = "folder", ["grupo"] = "folder", ["group"] = "folder",
        ["sistema"] = "os", ["sistema operativo"] = "os", ["so"] = "os", ["system"] = "os", ["os"] = "os", ["operating system"] = "os",
        ["nombre"] = "name", ["name"] = "name", ["equipo"] = "name", ["activo"] = "name", ["asset"] = "name", ["hostname alias"] = "name",
        ["host"] = "host", ["ip"] = "host", ["hostname"] = "host", ["direccion"] = "host", ["dirección"] = "host", ["address"] = "host", ["direccion ip"] = "host", ["dirección ip"] = "host",
        ["protocolo"] = "protocol", ["protocol"] = "protocol", ["tipo"] = "protocol",
        ["puerto"] = "port", ["port"] = "port",
        ["usuario"] = "user", ["user"] = "user", ["username"] = "user", ["login"] = "user",
        ["dominio"] = "domain", ["domain"] = "domain",
        ["entorno"] = "environment", ["environment"] = "environment", ["env"] = "environment",
        ["etiquetas"] = "tags", ["tags"] = "tags",
        ["alias"] = "alias",
        ["notas"] = "notes", ["notes"] = "notes", ["descripcion"] = "notes", ["descripción"] = "notes",
        ["ruta"] = "path", ["path"] = "path",
    };

    private static readonly string[] SecretColumns = ["password", "contraseña", "contrasena", "clave", "pass", "pwd", "secret", "secreto", "token", "passphrase"];

    public static ImportParseResult ParseCsv(byte[] bytes, string sourceName)
    {
        var text = DecodeText(bytes, out var enc);
        var result = new ImportParseResult { Format = "CSV", EncodingName = enc };
        var lines = SplitCsvRecords(text);
        if (lines.Count == 0) { result.Warnings.Add(L.T("The file is empty.")); return result; }
        var delim = DetectDelimiter(lines[0].Raw);
        result.Delimiter = delim;
        var header = ParseCsvLine(lines[0].Raw, delim);
        var map = new Dictionary<int, string>();
        for (var i = 0; i < header.Count; i++)
        {
            var h = header[i].Trim().Trim('"');
            result.Columns.Add(h);
            if (SecretColumns.Any(s => h.Contains(s, StringComparison.OrdinalIgnoreCase)) && !ColumnSynonyms.ContainsKey(h))
            {
                result.Warnings.Add(L.F($"Column “{h}” ignored: Setplecs does not import passwords or secrets."));
                continue;
            }
            if (ColumnSynonyms.TryGetValue(h, out var key)) map[i] = key;
            else if (h.Length > 0) result.Warnings.Add(L.F($"Column “{h}” not recognized: it is ignored."));
        }
        if (!map.ContainsValue("host"))
        {
            result.Warnings.Add(L.T("The host/IP column was not found. Minimum columns: customer, site, name, host, protocol, port, user and environment."));
            return result;
        }
        for (var li = 1; li < lines.Count; li++)
        {
            var raw = lines[li].Raw;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var cells = ParseCsvLine(raw, delim);
            string? Get(string k) { var idx = map.FirstOrDefault(m => m.Value == k).Key; return map.ContainsValue(k) && idx < cells.Count ? NullIfEmpty(cells[idx]) : null; }
            var c = new ImportCandidate { Line = lines[li].Line, Source = sourceName };
            c.SpaceName = Get("space");
            c.SiteName = Get("site");
            if (Get("folder") is { } folder)
            {
                try
                {
                    var parts = folder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(InventoryStore.ValidateFolderName).ToList();
                    if (parts.Count > InventoryStore.MaxFolderDepth) throw new ArgumentException(L.F($"more than {InventoryStore.MaxFolderDepth} levels"));
                    c.FolderPath = parts.Count == 0 ? null : string.Join('/', parts);
                }
                catch (ArgumentException ex)
                {
                    result.Warnings.Add(L.F($"Line {lines[li].Line}: invalid folder “{folder}” ({ex.Message.TrimEnd('.')}); the device will go to the space root."));
                }
            }
            c.OsName = Inventory.OsDetection.Normalize(Get("os"));
            c.Host = Get("host") ?? "";
            c.Name = Get("name") ?? c.Host;
            c.UserName = Get("user");
            c.Domain = Get("domain");
            c.Environment = Get("environment");
            c.Alias = Get("alias");
            c.Notes = Get("notes");
            if (Get("tags") is { } tags) c.Tags = tags.Split([',', '|', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var proto = Get("protocol");
            if (proto is null) c.Protocol = Protocol.Ssh;
            else if (ParseProtocol(proto) is { } p) c.Protocol = p;
            else { c.Status = ImportStatus.Skipped; c.Reason = L.F($"Protocol “{proto}” not supported (SSH, SFTP, RDP or HTTPS)."); }
            var portText = Get("port");
            if (portText is null) c.Port = ConnectionProfile.DefaultPort(c.Protocol);
            else if (EndpointValidator.ValidatePort(portText, out var port) is { } perr) { c.Status = ImportStatus.Skipped; c.Reason ??= perr; }
            else c.Port = port;
            if (c.UserName is { } u && u.Contains('\\') && c.Domain is null) { var parts = u.Split('\\', 2); c.Domain = parts[0]; c.UserName = parts[1]; }
            ValidateCommon(c);
            result.Candidates.Add(c);
        }
        return result;
    }

    private static string? NullIfEmpty(string s) { s = s.Trim(); return s.Length == 0 ? null : s; }

    public static Protocol? ParseProtocol(string s) => s.Trim().ToLowerInvariant() switch
    {
        "ssh" => Protocol.Ssh,
        "sftp" => Protocol.Sftp,
        "rdp" or "ms-rdp" or "escritorio remoto" or "remote desktop" => Protocol.Rdp,
        "https" or "web" or "http" => Protocol.Https,
        _ => null,
    };

    private static char DetectDelimiter(string header)
    {
        char[] options = [';', ',', '\t', '|'];
        return options.OrderByDescending(d => ParseCsvLine(header, d).Count).First();
    }

    private readonly record struct CsvRecord(int Line, string Raw);

    /// <summary>Splits into records, respecting line breaks inside quotes.</summary>
    private static List<CsvRecord> SplitCsvRecords(string text)
    {
        var list = new List<CsvRecord>();
        var sb = new StringBuilder();
        var inQuotes = false;
        var line = 1; var start = 1;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '"') inQuotes = !inQuotes;
            if ((ch == '\n' || ch == '\r') && !inQuotes)
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                list.Add(new CsvRecord(start, sb.ToString()));
                sb.Clear();
                line++; start = line;
                continue;
            }
            if (ch == '\n') line++;
            sb.Append(ch);
        }
        if (sb.Length > 0) list.Add(new CsvRecord(start, sb.ToString()));
        return list;
    }

    public static List<string> ParseCsvLine(string line, char delim)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        var q = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (q)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (ch == '"') q = false;
                else sb.Append(ch);
            }
            else if (ch == '"') q = true;
            else if (ch == delim) { cells.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        cells.Add(sb.ToString());
        return cells;
    }

    // ───────────── .rdp ─────────────

    public static ImportParseResult ParseRdp(byte[] bytes, string fileName)
    {
        var text = DecodeText(bytes, out var enc);
        var r = new ImportParseResult { Format = "RDP", EncodingName = enc };
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var l = raw.Trim('\r', ' ', '\0');
            var parts = l.Split(':', 3);
            if (parts.Length != 3) continue;
            var key = parts[0].Trim();
            if (key.StartsWith("password", StringComparison.OrdinalIgnoreCase))
            {
                r.Warnings.Add(L.F($"“{key}” ignored: Setplecs does not import passwords from .rdp files."));
                continue;
            }
            values[key] = parts[2].Trim();
        }
        var c = new ImportCandidate { Line = 1, Source = fileName, Protocol = Protocol.Rdp, Name = Path.GetFileNameWithoutExtension(fileName) };
        var addr = values.GetValueOrDefault("full address") ?? values.GetValueOrDefault("alternate full address") ?? "";
        var port = values.TryGetValue("server port", out var sp) && int.TryParse(sp, out var spn) ? spn : 3389;
        (c.Host, var explicitPort) = SplitHostPort(addr);
        c.Port = explicitPort ?? port;
        if (values.TryGetValue("username", out var user) && user.Length > 0)
        {
            if (user.Contains('\\')) { var p = user.Split('\\', 2); c.Domain = p[0]; c.UserName = p[1]; }
            else c.UserName = user;
        }
        if (values.TryGetValue("domain", out var dom) && dom.Length > 0) c.Domain ??= dom;
        if (values.TryGetValue("gatewayhostname", out var gw) && gw.Length > 0 && values.GetValueOrDefault("gatewayusagemethod") is "1" or "2")
            r.Warnings.Add(L.F($"The file uses RD Gateway ({gw}); the direct connection is imported, because the gateway is not supported yet."));
        if (values.TryGetValue("alternate shell", out var alt) && alt.Length > 0)
            r.Warnings.Add(L.T("“alternate shell” ignored: startup programs are not imported."));
        if (values.TryGetValue("remoteapplicationprogram", out var app) && app.Length > 0)
            r.Warnings.Add(L.T("RemoteApp ignored: it is imported as a full desktop."));
        if (values.TryGetValue("redirectclipboard", out var clip)) c.Notes = null; // redirection preferences are taken from the safe defaults
        ValidateCommon(c);
        r.Candidates.Add(c);
        return r;
    }

    private static (string Host, int? Port) SplitHostPort(string addr)
    {
        addr = addr.Trim();
        if (addr.StartsWith('['))
        {
            var end = addr.IndexOf(']');
            if (end > 0)
            {
                var h = addr[1..end];
                if (end + 2 < addr.Length && addr[end + 1] == ':' && int.TryParse(addr[(end + 2)..], out var p6)) return (h, p6);
                return (h, null);
            }
        }
        var colon = addr.LastIndexOf(':');
        if (colon > 0 && addr.IndexOf(':') == colon && int.TryParse(addr[(colon + 1)..], out var p)) return (addr[..colon], p);
        return (addr, null);
    }

    // ───────────── OpenSSH config (subset) ─────────────

    /// <summary>
    /// Documented subset: Host (alias without wildcards), HostName, Port, User, IdentityFile.
    /// Ignored with a warning: ProxyCommand, ProxyJump, LocalCommand, PermitLocalCommand, RemoteCommand, Match, Include
    /// and any other directive. Nothing is ever executed.
    /// </summary>
    public static ImportParseResult ParseOpenSshConfig(byte[] bytes, string fileName)
    {
        var text = DecodeText(bytes, out var enc);
        var r = new ImportParseResult { Format = "OpenSSH config", EncodingName = enc };
        var ignoredReported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<(string Alias, int Line)>? current = null;
        Dictionary<string, string>? opts = null;
        var inMatch = false;

        void Flush()
        {
            if (current is null || opts is null) return;
            foreach (var (alias, line) in current)
            {
                var c = new ImportCandidate { Line = line, Source = fileName, Protocol = Protocol.Ssh, Name = alias };
                if (alias.IndexOfAny(['*', '?', '!']) >= 0)
                {
                    c.Host = alias; c.Status = ImportStatus.Skipped; c.Reason = L.T("Wildcard pattern: it is not a specific device.");
                    r.Candidates.Add(c);
                    continue;
                }
                c.Host = opts.GetValueOrDefault("hostname") ?? alias;
                c.Port = opts.TryGetValue("port", out var ps) && int.TryParse(ps, out var pn) ? pn : 22;
                c.UserName = opts.GetValueOrDefault("user");
                if (opts.GetValueOrDefault("identityfile") is { } idf)
                {
                    c.KeyPath = NormalizeImportedKeyPath(idf, out var keyWarning);
                    if (keyWarning != null) r.Warnings.Add(L.F($"“{alias}” (line {line}): {keyWarning}"));
                }
                if (c.Host.Contains('%')) { c.Status = ImportStatus.Skipped; c.Reason = L.T("HostName with tokens (%h, %n…) not supported."); }
                ValidateCommon(c);
                r.Candidates.Add(c);
            }
        }

        var lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var l = raw.Trim('\r', ' ', '\t');
            if (l.Length == 0 || l.StartsWith('#')) continue;
            var (key, value) = SplitDirective(l);
            switch (key.ToLowerInvariant())
            {
                case "host":
                    Flush();
                    inMatch = false;
                    current = value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(a => (a.Trim('"'), lineNo)).ToList();
                    opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    break;
                case "match":
                    Flush();
                    current = null; opts = null; inMatch = true;
                    if (ignoredReported.Add("match")) r.Warnings.Add(L.T("“Match” blocks ignored."));
                    break;
                case "hostname" or "port" or "user" or "identityfile":
                    if (opts != null && !inMatch && !opts.ContainsKey(key)) opts[key.ToLowerInvariant()] = value.Trim('"'); // first occurrence wins, as in OpenSSH
                    break;
                case "proxycommand" or "proxyjump" or "localcommand" or "permitlocalcommand" or "remotecommand" or "include" or "knownhostscommand":
                    if (ignoredReported.Add(key)) r.Warnings.Add(L.F($"“{key}” ignored: Setplecs does not run imported shell directives{(key.Equals("proxyjump", StringComparison.OrdinalIgnoreCase) ? L.T(" (SSH bastion hosts are not supported yet)") : "")}."));
                    break;
                default:
                    if (ignoredReported.Add(key)) r.Warnings.Add(L.F($"“{key}” is not part of the supported subset: it is ignored."));
                    break;
            }
        }
        Flush();
        return r;
    }

    /// <summary>
    /// Imported key path: expands “~” to the user's profile and only accepts absolute local paths.
    /// Rejected: UNC paths (opening them would authenticate the user over SMB against another machine), device paths,
    /// relative paths and those with OpenSSH tokens (%d, %u…). Returns null with a warning if rejected.
    /// </summary>
    public static string? NormalizeImportedKeyPath(string raw, out string? warning)
    {
        warning = null;
        var p = raw.Trim().Trim('"');
        if (p.Length == 0) return null;
        if (p == "~" || p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
            p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), p.Length > 2 ? p[2..] : "");
        p = p.Replace('/', Path.DirectorySeparatorChar);
        string? reason = null;
        if (p.Contains('%')) reason = L.T("contains unsupported OpenSSH tokens");
        else if (p.StartsWith(@"\\", StringComparison.Ordinal) || raw.Trim().StartsWith("//", StringComparison.Ordinal)) reason = L.T("is a network or device path");
        else if (OperatingSystem.IsWindows() && !Path.IsPathFullyQualified(p)) reason = L.T("is not an absolute local path");
        else if (!OperatingSystem.IsWindows() && !Path.IsPathRooted(p)) reason = L.T("is not an absolute local path");
        if (reason is null) return p;
        warning = L.F($"IdentityFile “{raw.Trim()}” ignored: {reason}. Assign the key later in Settings.");
        return null;
    }

    private static (string Key, string Value) SplitDirective(string l)
    {
        var i = 0;
        while (i < l.Length && !char.IsWhiteSpace(l[i]) && l[i] != '=') i++;
        var key = l[..i];
        var rest = l[i..].TrimStart();
        if (rest.StartsWith('=')) rest = rest[1..].TrimStart();
        return (key, rest);
    }

    private static void ValidateCommon(ImportCandidate c)
    {
        if (c.Status != ImportStatus.Valid) return;
        var v = EndpointValidator.ValidateHost(c.Host);
        if (!v.Ok) { c.Status = ImportStatus.Skipped; c.Reason = L.F($"Invalid host: {v.Error}"); return; }
        c.Host = v.Normalized;
        if (c.Port is < 1 or > 65535) { c.Status = ImportStatus.Skipped; c.Reason = L.T("Port out of range."); return; }
        if (c.UserName is { } u && EndpointValidator.ValidateUser(u, false) is { } uerr) { c.Status = ImportStatus.Skipped; c.Reason = uerr; return; }
        if (string.IsNullOrWhiteSpace(c.Name)) c.Name = c.Host;
    }

    // ───────────── planning and applying ─────────────

    /// <summary>
    /// Resolves spaces and detects duplicates by space + host + port + protocol.
    /// <paramref name="defaultSpaceId"/> is used when the row does not give a customer.
    /// </summary>
    public static void Plan(IEnumerable<ImportCandidate> candidates, InventoryStore store, Guid? defaultSpaceId)
    {
        var spaces = store.GetSpaces(true);
        var assets = store.GetAssets(null, true);
        var profiles = store.GetProfiles();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
        {
            if (c.Status == ImportStatus.Skipped) continue;
            c.Status = ImportStatus.Valid; c.Reason = null; c.ExistingAssetId = null; c.ExistingProfileId = null; c.CreatesSpace = false;
            Space? space = c.SpaceName is { } sn ? spaces.FirstOrDefault(s => string.Equals(s.Name, sn, StringComparison.CurrentCultureIgnoreCase))
                : spaces.FirstOrDefault(s => s.Id == defaultSpaceId);
            if (space is null && c.SpaceName is null) { c.Status = ImportStatus.Skipped; c.Reason = L.T("No customer: choose a destination space."); continue; }
            c.CreatesSpace = space is null;
            var key = $"{c.SpaceName ?? space!.Name}|{TrustStore.NormalizeHost(c.Host)}|{c.Port}|{c.Protocol}";
            if (!seen.Add(key)) { c.Status = ImportStatus.Skipped; c.Reason = L.T("Repeated within the same file."); continue; }
            if (space is null) continue;
            foreach (var a in assets.Where(a => a.SpaceId == space.Id && TrustStore.NormalizeHost(a.Host) == TrustStore.NormalizeHost(c.Host)))
            {
                var p = profiles.FirstOrDefault(p => p.AssetId == a.Id && p.Port == c.Port && p.Protocol == c.Protocol);
                if (p != null)
                {
                    c.Status = ImportStatus.Duplicate; c.ExistingAssetId = a.Id; c.ExistingProfileId = p.Id;
                    c.Reason = L.F($"“{a.Name}” already exists in “{space.Name}” with {c.Protocol.ToString().ToUpperInvariant()} {c.Port}.");
                    break;
                }
                c.ExistingAssetId ??= a.Id; // same device, new protocol: the profile is added to the existing device
            }
        }
    }

    public static ImportSummary Apply(IEnumerable<ImportCandidate> candidates, InventoryStore store, Guid? defaultSpaceId, DuplicateAction duplicates)
    {
        int created = 0, updated = 0, skipped = 0, spacesCreated = 0;
        var spaceCache = store.GetSpaces(true).ToList();
        var keyCreds = store.GetCredentials().Where(c => c.Kind == CredentialKind.PrivateKey && c.KeyPath != null).ToList();
        foreach (var c in candidates)
        {
            if (c.Status == ImportStatus.Skipped || (c.Status == ImportStatus.Duplicate && duplicates == DuplicateAction.Skip)) { skipped++; continue; }
            var space = c.SpaceName is { } sn ? spaceCache.FirstOrDefault(s => string.Equals(s.Name, sn, StringComparison.CurrentCultureIgnoreCase))
                : spaceCache.FirstOrDefault(s => s.Id == defaultSpaceId);
            if (space is null)
            {
                if (c.SpaceName is null) { skipped++; continue; }
                space = new Space { Name = c.SpaceName };
                store.SaveSpace(space);
                spaceCache.Add(space);
                spacesCreated++;
            }
            Guid? siteId = c.SiteName is { } site ? store.EnsureSite(space.Id, site).Id : null;
            Guid? folderId = c.FolderPath is { } fp ? store.EnsureFolderPath(space.Id, fp).Id : null;

            Guid? credId = null;
            if (c.KeyPath is { } kp)
            {
                var cred = keyCreds.FirstOrDefault(k => string.Equals(k.KeyPath, kp, StringComparison.Ordinal));
                if (cred is null)
                {
                    cred = new Credential { Alias = L.F($"Key {Path.GetFileName(kp)}"), Kind = CredentialKind.PrivateKey, KeyPath = kp };
                    store.SaveCredential(cred);
                    keyCreds.Add(cred);
                }
                credId = cred.Id;
            }

            if (c.Status == ImportStatus.Duplicate && c.ExistingProfileId is { } pid && store.GetProfile(pid) is { } existing && store.GetAsset(existing.AssetId) is { } ea)
            {
                ea.Name = c.Name; ea.Alias = c.Alias ?? ea.Alias; ea.SiteId = siteId ?? ea.SiteId; ea.FolderId = folderId ?? ea.FolderId;
                if (c.OsName != null) { ea.OsName = c.OsName; ea.OsManual = true; }
                ea.Environment = c.Environment ?? ea.Environment; ea.Notes = c.Notes ?? ea.Notes;
                if (c.Tags.Count > 0) ea.Tags = ea.Tags.Union(c.Tags, StringComparer.CurrentCultureIgnoreCase).ToList();
                store.SaveAsset(ea);
                existing.UserName = c.UserName ?? existing.UserName; existing.Domain = c.Domain ?? existing.Domain;
                if (credId != null) { existing.CredentialId = credId; existing.AuthMode = AuthMode.PrivateKey; }
                store.SaveProfile(existing);
                updated++;
                continue;
            }

            var asset = c.ExistingAssetId is { } aid ? store.GetAsset(aid) : null;
            if (asset is null)
            {
                asset = new Asset
                {
                    SpaceId = space.Id, SiteId = siteId, FolderId = folderId, Name = c.Name, Alias = c.Alias, Host = c.Host,
                    OsName = c.OsName, OsManual = c.OsName != null,
                    Environment = c.Environment ?? Environments.Production, Notes = c.Notes, Tags = c.Tags,
                };
                store.SaveAsset(asset);
            }
            store.SaveProfile(new ConnectionProfile
            {
                AssetId = asset.Id, Protocol = c.Protocol, Port = c.Port, UserName = c.UserName, Domain = c.Domain,
                AuthMode = credId != null ? AuthMode.PrivateKey : AuthMode.Ask, CredentialId = credId,
            });
            created++;
        }
        return new ImportSummary(created, updated, skipped, spacesCreated);
    }

    public static ImportParseResult ParseFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var name = Path.GetFileName(path);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".rdp") return ParseRdp(bytes, name);
        if (ext is ".csv" or ".txt" or ".tsv") return ParseCsv(bytes, name);
        if (name.Equals("config", StringComparison.OrdinalIgnoreCase) || ext is ".conf" or ".config" || name.Contains("ssh", StringComparison.OrdinalIgnoreCase))
            return ParseOpenSshConfig(bytes, name);
        // Content: CSV header or Host directives.
        var head = DecodeText(bytes.Take(4096).ToArray(), out _);
        return head.Contains("\nHost ", StringComparison.OrdinalIgnoreCase) || head.StartsWith("Host ", StringComparison.OrdinalIgnoreCase)
            ? ParseOpenSshConfig(bytes, name) : ParseCsv(bytes, name);
    }
}
