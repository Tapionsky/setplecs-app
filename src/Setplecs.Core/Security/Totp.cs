using System.Security.Cryptography;
using System.Text;

namespace Setplecs.Core.Security;

/// <summary>Time-based one-time codes (RFC 6238: HMAC-SHA1, 6 digits, 30 s), compatible with authenticator apps.</summary>
public static class Totp
{
    public const int Digits = 6;
    public const int PeriodSeconds = 30;
    public const int SecretBytes = 20;

    public static long StepAt(DateTime utc) => (long)Math.Floor((utc - DateTime.UnixEpoch).TotalSeconds / PeriodSeconds);

    public static string Code(byte[] secret, long step, int digits = Digits)
    {
        var counter = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian) Array.Reverse(counter);
        var hash = HMACSHA1.HashData(secret, counter);
        var o = hash[^1] & 0x0F;
        var bin = (hash[o] & 0x7F) << 24 | hash[o + 1] << 16 | hash[o + 2] << 8 | hash[o + 3];
        var mod = (int)Math.Pow(10, digits);
        return (bin % mod).ToString(new string('0', digits));
    }

    /// <summary>
    /// Checks a code with a clock tolerance of ±<paramref name="window"/> steps. Rejects steps already used
    /// (<paramref name="lastUsedStep"/>) so that a code seen by someone else is not valid twice.
    /// Returns the accepted step, or null.
    /// </summary>
    public static long? Verify(byte[] secret, string? code, DateTime utc, long lastUsedStep, int window = 1)
    {
        var c = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (c.Length != Digits) return null;
        var now = StepAt(utc);
        for (var d = -window; d <= window; d++)
        {
            var step = now + d;
            if (step <= lastUsedStep) continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, step)), Encoding.ASCII.GetBytes(c))) return step;
        }
        return null;
    }

    /// <summary>Link to add the account to an authenticator app (also shown as a QR code).</summary>
    public static string OtpAuthUri(byte[] secret, string account, string issuer = "Setplecs") =>
        $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}?secret={Base32.Encode(secret)}" +
        $"&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={PeriodSeconds}";
}

/// <summary>Base32 (RFC 4648, no padding), the format of TOTP seeds and of the recovery key.</summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    /// <summary>Accepts lower case, spaces and hyphens. Null if it contains invalid characters.</summary>
    public static byte[]? Decode(string? text)
    {
        var s = new string((text ?? "").ToUpperInvariant().Where(c => !char.IsWhiteSpace(c) && c != '-' && c != '=').ToArray());
        var output = new List<byte>(s.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var ch in s)
        {
            var v = Alphabet.IndexOf(ch);
            if (v < 0) return null;
            buffer = (buffer << 5) | v; bits += 5;
            if (bits >= 8) { output.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
        }
        return output.ToArray();
    }
}
