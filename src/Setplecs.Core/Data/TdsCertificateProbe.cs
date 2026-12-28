using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Setplecs.Core.Rdp;

namespace Setplecs.Core.Data;

public enum TdsProbeOutcome { Ok, EncryptionNotSupported, DnsFailed, Refused, Timeout, Unreachable, ProtocolError, Cancelled }

public sealed record TdsProbeResult(TdsProbeOutcome Outcome, string Message, RdpCertificateInfo? Certificate = null, X509Certificate2? Raw = null);

/// <summary>
/// Reads the TLS certificate of a SQL Server before sending credentials. SqlClient does not let us decide on the
/// certificate with our own function, so Setplecs obtains it by itself: PRELOGIN message requesting encryption
/// (MS-TDS 2.2.6.5) and TLS handshake wrapped in TDS packets, as the client itself does. If the server requires
/// strict encryption (TDS 8, SQL Server 2022), the direct TLS handshake is tried. No credentials or data are sent.
/// </summary>
public static class TdsCertificateProbe
{
    private const byte PacketPrelogin = 0x12;

    public static async Task<TdsProbeResult> ProbeAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        var first = await TryAsync(host, port, timeout, strict: false, ct).ConfigureAwait(false);
        if (first.Outcome != TdsProbeOutcome.ProtocolError) return first;
        // Server with “Force Strict Encryption”: it expects TLS before PRELOGIN.
        var strict = await TryAsync(host, port, timeout, strict: true, ct).ConfigureAwait(false);
        return strict.Outcome == TdsProbeOutcome.Ok ? strict : first;
    }

    private static async Task<TdsProbeResult> TryAsync(string host, int port, TimeSpan timeout, bool strict, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            var net = tcp.GetStream();
            Stream tlsTransport = net;
            if (!strict)
            {
                await net.WriteAsync(PreloginRequest(), cts.Token).ConfigureAwait(false);
                var payload = await ReadPacketAsync(net, cts.Token).ConfigureAwait(false);
                var enc = ParseEncryption(payload);
                if (enc is null) return new(TdsProbeOutcome.ProtocolError, L.T("The service did not respond like a SQL Server."));
                if (enc == 0x02) return new(TdsProbeOutcome.EncryptionNotSupported, L.T("The server does not support encryption (it has no certificate configured)."));
                tlsTransport = new TdsHandshakeStream(net);
            }

            X509Certificate2? cert = null;
            var errors = SslPolicyErrors.None;
            var chainFlags = X509ChainStatusFlags.NoError;
            using var ssl = new SslStream(tlsTransport, leaveInnerStreamOpen: true, (_, c, chain, e) =>
            {
                // Only observed: Setplecs makes the decision later, with the user.
                if (c != null) cert = new X509Certificate2(c);
                errors = e;
                if (chain != null) foreach (var s in chain.ChainStatus) chainFlags |= s.Status;
                return true;
            });
            var opts = new SslClientAuthenticationOptions { TargetHost = host, EnabledSslProtocols = SslProtocols.None };
            if (strict) opts.ApplicationProtocols = [new SslApplicationProtocol("tds/8.0")];
            await ssl.AuthenticateAsClientAsync(opts, cts.Token).ConfigureAwait(false);
            if (cert is null) return new(TdsProbeOutcome.ProtocolError, L.T("The server did not present a certificate."));
            return new(TdsProbeOutcome.Ok, L.T("Certificate read."), RdpCertificateProbe.Describe(cert, errors, chainFlags), cert);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(TdsProbeOutcome.Cancelled, "Cancelado."); }
        catch (OperationCanceledException) { return new(TdsProbeOutcome.Timeout, L.F($"No reply from {host}:{port} in {timeout.TotalSeconds:0} s.")); }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => new(TdsProbeOutcome.DnsFailed, L.F($"Could not resolve “{host}”.")),
                SocketError.ConnectionRefused => new(TdsProbeOutcome.Refused, L.F($"{host}:{port} refused the connection (port closed or SQL Server without TCP/IP).")),
                SocketError.TimedOut => new(TdsProbeOutcome.Timeout, L.F($"No reply from {host}:{port}.")),
                SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown => new(TdsProbeOutcome.Unreachable, L.F($"{host} is not reachable from this network.")),
                _ => new(TdsProbeOutcome.ProtocolError, L.F($"Network error: {ex.SocketErrorCode}.")),
            };
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or EndOfStreamException or InvalidDataException)
        {
            return new(TdsProbeOutcome.ProtocolError, L.F($"The TLS handshake with the server was not completed: {ex.Message}"));
        }
    }

    /// <summary>PRELOGIN with VERSION and ENCRYPTION = ENCRYPT_ON.</summary>
    internal static byte[] PreloginRequest()
    {
        // Options: VERSION (0x00) at 11, 6 bytes; ENCRYPTION (0x01) at 17, 1 byte; terminator 0xFF.
        byte[] payload =
        [
            0x00, 0x00, 0x0B, 0x00, 0x06,
            0x01, 0x00, 0x11, 0x00, 0x01,
            0xFF,
            0x10, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x01,
        ];
        return Packet(payload, 1);
    }

    internal static byte[] Packet(ReadOnlySpan<byte> payload, byte packetId)
    {
        var p = new byte[8 + payload.Length];
        p[0] = PacketPrelogin;
        p[1] = 0x01; // end of message
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), (ushort)p.Length);
        p[6] = packetId;
        payload.CopyTo(p.AsSpan(8));
        return p;
    }

    internal static async Task<byte[]> ReadPacketAsync(Stream s, CancellationToken ct)
    {
        var header = new byte[8];
        await s.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        if (header[0] is not (0x04 or PacketPrelogin)) throw new InvalidDataException(L.T("Invalid TDS response."));
        var len = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        if (len is < 8 or > 32768) throw new InvalidDataException(L.T("Invalid TDS response."));
        var payload = new byte[len - 8];
        await s.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return payload;
    }

    /// <summary>ENCRYPTION value of the PRELOGIN reply (0 off, 1 on, 2 not supported, 3 required), or null.</summary>
    internal static byte? ParseEncryption(byte[] payload)
    {
        var i = 0;
        while (i + 5 <= payload.Length && payload[i] != 0xFF)
        {
            var token = payload[i];
            var offset = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(i + 1));
            var length = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(i + 3));
            if (token == 0x01 && length >= 1 && offset < payload.Length) return payload[offset];
            i += 5;
        }
        return null;
    }

    /// <summary>During the TLS handshake, each record goes inside a TDS PRELOGIN packet (MS-TDS 3.2.5.1).</summary>
    private sealed class TdsHandshakeStream(Stream inner) : Stream
    {
        private byte[] _pending = [];
        private int _pos;
        private byte _packetId = 1;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (_pos >= _pending.Length)
            {
                _pending = await ReadPacketAsync(inner, ct).ConfigureAwait(false);
                _pos = 0;
            }
            var n = Math.Min(buffer.Length, _pending.Length - _pos);
            _pending.AsMemory(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            for (var off = 0; off < buffer.Length; off += 4088)
            {
                var chunk = buffer.Slice(off, Math.Min(4088, buffer.Length - off));
                await inner.WriteAsync(Packet(chunk.Span, ++_packetId), ct).ConfigureAwait(false);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, default).GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, default).GetAwaiter().GetResult();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override void Flush() => inner.Flush();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
