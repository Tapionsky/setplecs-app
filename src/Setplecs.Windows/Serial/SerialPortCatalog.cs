using System.IO.Ports;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Setplecs.Windows.Serial;

/// <summary>Serial port present on the PC, with the adapter name shown by Device Manager.</summary>
public sealed record SerialPortInfo(string PortName, string? FriendlyName)
{
    public string Display => string.IsNullOrWhiteSpace(FriendlyName) ? PortName
        : FriendlyName.Contains($"({PortName})", StringComparison.OrdinalIgnoreCase) ? FriendlyName : $"{PortName} · {FriendlyName}";
}

/// <summary>
/// Lists the COM ports. The names come from HARDWARE\DEVICEMAP\SERIALCOMM (the same as SerialPort.GetPortNames) and
/// the device name from the Enum branch of the registry, read-only and without administrator privileges.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class SerialPortCatalog
{
    [GeneratedRegex(@"^COM(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ComName();

    public static IReadOnlyList<SerialPortInfo> List()
    {
        string[] names;
        try { names = SerialPort.GetPortNames(); } catch { names = []; }
        var friendly = FriendlyNames();
        return names.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n => new SerialPortInfo(n, friendly.GetValueOrDefault(n)))
            .OrderBy(p => ComName().Match(p.PortName) is { Success: true } m ? int.Parse(m.Groups[1].Value) : int.MaxValue)
            .ThenBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Enum\&lt;bus&gt;\&lt;device&gt;\&lt;instance&gt;\Device Parameters\PortName → FriendlyName.</summary>
    private static Dictionary<string, string> FriendlyNames()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum");
            if (root is null) return map;
            foreach (var bus in new[] { "USB", "FTDIBUS", "ACPI", "PCI", "BTHENUM", "Root", "SWD" })
            {
                using var b = root.OpenSubKey(bus);
                if (b is null) continue;
                foreach (var dev in b.GetSubKeyNames())
                {
                    using var d = b.OpenSubKey(dev);
                    if (d is null) continue;
                    foreach (var inst in d.GetSubKeyNames())
                    {
                        using var i = d.OpenSubKey(inst);
                        using var p = i?.OpenSubKey("Device Parameters");
                        if (p?.GetValue("PortName") is string port && port.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                            && i!.GetValue("FriendlyName") is string name && !string.IsNullOrWhiteSpace(name))
                            map[port] = name;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return map;
    }
}
