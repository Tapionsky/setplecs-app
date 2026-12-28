using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Setplecs.Core.Inventory;

public enum HostKind { IPv4, IPv6, DnsName }

public sealed record HostValidation(bool Ok, string? Error, HostKind? Kind, string Normalized);

/// <summary>
/// Destination validation. Accepts IPv4, IPv6 and DNS names; separates the host from the port;
/// never interprets the input as a shell command (shell characters are rejected).
/// </summary>
public static partial class EndpointValidator
{
    [GeneratedRegex(@"^(?=.{1,253}$)(?!-)[A-Za-z0-9_-]{1,63}(?<!-)(\.(?!-)[A-Za-z0-9_-]{1,63}(?<!-))*\.?$")]
    private static partial Regex DnsName();

    public static HostValidation ValidateHost(string? input)
    {
        var s = (input ?? "").Trim();
        if (s.Length == 0) return new(false, L.T("Enter an IP address or a device name."), null, s);
        if (s.Any(char.IsWhiteSpace)) return new(false, L.T("The address cannot contain spaces."), null, s);
        if (s.IndexOfAny([';', '|', '&', '`', '$', '<', '>', '\'', '"', '\\', '(', ')', '{', '}', '*', '?', '!']) >= 0)
            return new(false, L.T("The address contains invalid characters."), null, s);
        if (s.Contains("://")) return new(false, L.T("Type only the device, without “protocol://”."), null, s);
        if (s.Contains('@')) return new(false, L.T("Type the user in its own field."), null, s);

        // [IPv6] or IPv6 without brackets
        var bare = s.StartsWith('[') && s.EndsWith(']') ? s[1..^1] : s;
        if (bare.Contains(':'))
        {
            if (IPAddress.TryParse(bare, out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6)
                return new(true, null, HostKind.IPv6, v6.ToString());
            // host:port
            var idx = s.LastIndexOf(':');
            if (idx > 0 && int.TryParse(s[(idx + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _) && !s[..idx].Contains(':'))
                return new(false, L.T("Type the port in the “Port” field, not next to the address."), null, s);
            return new(false, L.T("Invalid IPv6 address."), null, s);
        }
        if (Regex.IsMatch(s, @"^\d+(\.\d+){3}$"))
        {
            if (IPAddress.TryParse(s, out var v4) && v4.AddressFamily == AddressFamily.InterNetwork
                && s.Split('.').All(p => p.Length <= 3 && int.Parse(p, CultureInfo.InvariantCulture) <= 255))
                return new(true, null, HostKind.IPv4, v4.ToString());
            return new(false, L.T("Invalid IPv4 address (each part must be between 0 and 255)."), null, s);
        }
        if (Regex.IsMatch(s, @"^[\d.]+$"))
            return new(false, L.T("Incomplete IPv4 address."), null, s);
        if (!DnsName().IsMatch(s))
            return new(false, L.T("Invalid device name."), null, s);
        return new(true, null, HostKind.DnsName, s.TrimEnd('.'));
    }

    public static string? ValidatePort(string? input, out int port)
    {
        port = 0;
        var s = (input ?? "").Trim();
        if (s.Length == 0) return L.T("Enter the port.");
        if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out port)) return L.T("The port must be a number.");
        if (port is < 1 or > 65535) return L.T("The port must be between 1 and 65535.");
        return null;
    }

    public static string? ValidateUser(string? input, bool required)
    {
        var s = (input ?? "").Trim();
        if (s.Length == 0) return required ? L.T("Enter the user.") : null;
        if (s.Any(char.IsControl)) return L.T("The user contains invalid characters.");
        if (s.Length > 256) return L.T("The user is too long.");
        return null;
    }
}
