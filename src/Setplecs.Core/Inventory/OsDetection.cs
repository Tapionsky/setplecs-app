namespace Setplecs.Core.Inventory;

/// <summary>
/// Operating system of a device: list of usual values and detection from what the server
/// announces (SSH banner, before authenticating) or from /etc/os-release (after signing in over SSH).
/// What the user chose by hand is never overwritten (see <see cref="ShouldReplace"/> and the store).
/// </summary>
public static class OsDetection
{
    public const int MaxLength = 80;
    public const string Windows = "Windows";

    /// <summary>Values proposed in the editor (the user can type another one).</summary>
    public static readonly string[] Presets =
    [
        "Windows", "Windows Server", "Ubuntu", "Debian", "Red Hat Enterprise Linux", "Rocky Linux", "AlmaLinux", "CentOS",
        "SUSE Linux", "Alpine Linux", "Raspberry Pi OS", "Linux", "FreeBSD", "macOS", "FortiOS", "ArubaOS", "Cisco IOS",
        "MikroTik RouterOS", "Huawei VRP", "VMware ESXi", "Proxmox VE",
    ];

    /// <summary>
    /// Fixed, read-only command that runs through a separate channel after signing in.
    /// It never includes data entered by the user.
    /// </summary>
    public const string OsReleaseCommand = "cat /etc/os-release 2>/dev/null || cat /usr/lib/os-release 2>/dev/null";

    /// <summary>
    /// System family from the SSH banner (“SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13.5”). Usually without version.
    /// Returns null if the banner does not say (e.g. Red Hat's OpenSSH, which adds no suffix).
    /// </summary>
    public static string? FromSshBanner(string? banner)
    {
        if (string.IsNullOrWhiteSpace(banner)) return null;
        var b = banner.Trim();
        bool Has(string s) => b.Contains(s, StringComparison.OrdinalIgnoreCase);
        if (Has("OpenSSH_for_Windows")) return Windows;
        if (Has("Raspbian")) return "Raspberry Pi OS";
        if (Has("Ubuntu")) return "Ubuntu";
        if (Has("Debian")) return "Debian";
        if (Has("FreeBSD")) return "FreeBSD";
        if (Has("FortiSSH")) return "FortiOS";
        if (Has("ROSSSH")) return "MikroTik RouterOS";
        if (Has("Cisco")) return "Cisco IOS";
        if (Has("HUAWEI")) return "Huawei VRP";
        if (Has("Aruba")) return "ArubaOS";
        return null;
    }

    /// <summary>
    /// The banner is from a Unix-like system where reading /etc/os-release makes sense (OpenSSH other than Windows, Dropbear).
    /// Nothing is run on network devices (FortiOS, Cisco…).
    /// </summary>
    public static bool AllowsOsRelease(string? banner)
    {
        if (string.IsNullOrWhiteSpace(banner)) return false;
        if (banner.Contains("OpenSSH_for_Windows", StringComparison.OrdinalIgnoreCase)) return false;
        return banner.Contains("OpenSSH", StringComparison.OrdinalIgnoreCase) || banner.Contains("dropbear", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Readable name from the contents of os-release: PRETTY_NAME, or NAME + VERSION_ID.</summary>
    public static string? FromOsRelease(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (val.Length >= 2 && (val[0] == '"' || val[0] == '\'') && val[^1] == val[0]) val = val[1..^1];
            values.TryAdd(key, val.Replace("\\\"", "\"").Replace("\\\\", "\\"));
        }
        var name = values.GetValueOrDefault("PRETTY_NAME");
        if (string.IsNullOrWhiteSpace(name))
        {
            var n = values.GetValueOrDefault("NAME");
            if (string.IsNullOrWhiteSpace(n)) return null;
            var v = values.GetValueOrDefault("VERSION_ID");
            name = string.IsNullOrWhiteSpace(v) ? n : $"{n} {v}";
        }
        return Normalize(name);
    }

    /// <summary>Trims, removes control characters and limits the length. Null if it ends up empty.</summary>
    public static string? Normalize(string? name)
    {
        if (name is null) return null;
        var clean = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0) return null;
        return clean.Length > MaxLength ? clean[..MaxLength].TrimEnd() : clean;
    }

    /// <summary>
    /// Should a detection replace the current detected value? A precise detection (os-release) always replaces it;
    /// an approximate one (SSH banner, RDP) does not replace a more specific value of the same family
    /// (“Ubuntu” does not replace “Ubuntu 24.04 LTS”).
    /// </summary>
    public static bool ShouldReplace(string? current, string candidate, bool precise)
    {
        if (string.IsNullOrWhiteSpace(current)) return true;
        if (string.Equals(current, candidate, StringComparison.OrdinalIgnoreCase)) return false;
        if (precise) return true;
        return !current.StartsWith(candidate, StringComparison.OrdinalIgnoreCase);
    }
}
