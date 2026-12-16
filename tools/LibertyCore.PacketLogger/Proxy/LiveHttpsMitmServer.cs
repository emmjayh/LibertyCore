using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LibertyCore.PacketLogger.Proxy;

/// <summary>
/// Live HTTPS MITM passthrough proxy for capturing plaintext HTTP/1.1 & WebSocket traffic
/// against real NCSoft endpoints (api.g.nc.com, lime-tl-api.plaync.com, lime-tl-pub.plaync.com,
/// fizz-download.playnccdn.com, tl.plaync.com) while bypassing local hosts file via direct UDP DNS.
/// </summary>
public static class LiveHttpsMitmServer
{
    private static readonly ConcurrentDictionary<string, IPAddress> DnsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock LogLock = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<int> RunAsync(
        string capturesDirectory,
        bool redactCredentials,
        CancellationToken cancellationToken)
    {
        string certPath = Path.Combine(capturesDirectory, "certs", "libertycore-server.pfx");
        if (!File.Exists(certPath))
        {
            Console.Error.WriteLine($"[LiveHttpsMitm] Server certificate not found: {certPath}");
            Console.Error.WriteLine("[LiveHttpsMitm] Start LibertyCore.Host once so it generates captures/certs/libertycore-server.pfx, then re-run.");
            return 1;
        }

        using X509Certificate2 serverCert = X509CertificateLoader.LoadPkcs12FromFile(
            certPath,
            password: null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);

        string logPath = Path.Combine(
            capturesDirectory,
            $"live_https_{DateTime.Now:yyyyMMdd_HHmmss}.log");

        using var logWriter = new StreamWriter(logPath, append: false, Utf8NoBom) { AutoFlush = true };
        WriteLogLine(logWriter, $"# LibertyCore Live HTTPS MITM Capture Started {DateTimeOffset.Now:O}");
        WriteLogLine(logWriter, $"# Cert: {certPath}");
        WriteLogLine(logWriter, $"# RedactCredentials: {redactCredentials}");
        WriteLogLine(logWriter, new string('-', 88));

        var listener = new TcpListener(IPAddress.Loopback, 443);
        try
        {
            listener.Start();
        }
        catch (SocketException ex)
        {
            Console.Error.WriteLine($"[LiveHttpsMitm] Failed to bind 127.0.0.1:443: {ex.Message}");
            Console.Error.WriteLine("[LiveHttpsMitm] Ensure no other process (or PacketLogger --mode local) is bound to port 443.");
            return 1;
        }

        Console.WriteLine($"[LiveHttpsMitm] Listening on 127.0.0.1:443 (plaintext passthrough -> real NCSoft servers)");
        Console.WriteLine($"[LiveHttpsMitm] Plaintext log: {logPath}");
        Console.WriteLine("[LiveHttpsMitm] Press Ctrl+C to stop.");

        long connId = 0;
        var activeTasks = new ConcurrentDictionary<long, Task>();

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                long id = Interlocked.Increment(ref connId);
                Task task = Task.Run(
                    () => HandleClientAsync(id, client, serverCert, logWriter, redactCredentials, cancellationToken),
                    CancellationToken.None);
                activeTasks[id] = task;
                _ = task.ContinueWith(_ => activeTasks.TryRemove(id, out Task? _), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal Ctrl+C shutdown.
        }
        finally
        {
            listener.Stop();
            await Task.WhenAll(activeTasks.Values).ConfigureAwait(false);
        }

        Console.WriteLine($"[LiveHttpsMitm] Stopped cleanly. Capture saved to: {logPath}");
        return 0;
    }

    private static async Task HandleClientAsync(
        long connId,
        TcpClient client,
        X509Certificate2 serverCert,
        StreamWriter logWriter,
        bool redactCredentials,
        CancellationToken cancellationToken)
    {
        using TcpClient clientScope = client;
        client.NoDelay = true;

        string? sniHost = null;
        try
        {
            await using var clientSsl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            var serverAuthOptions = new SslServerAuthenticationOptions
            {
                ServerCertificateSelectionCallback = (_, hostName) =>
                {
                    sniHost = string.IsNullOrWhiteSpace(hostName) ? "api.g.nc.com" : hostName.Trim();
                    return serverCert;
                },
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                ApplicationProtocols = [SslApplicationProtocol.Http11]
            };

            await clientSsl.AuthenticateAsServerAsync(serverAuthOptions, cancellationToken).ConfigureAwait(false);
            string targetHost = string.IsNullOrWhiteSpace(sniHost) ? "api.g.nc.com" : sniHost;

            IPAddress upstreamIp = await ResolveExternalIpv4Async(targetHost, cancellationToken).ConfigureAwait(false);
            Console.WriteLine($"[LiveHttpsMitm #{connId}] {targetHost} -> {upstreamIp}:443");

            using var upstream = new TcpClient { NoDelay = true };
            await upstream.ConnectAsync(upstreamIp, 443, cancellationToken).ConfigureAwait(false);

            await using var upstreamSsl = new SslStream(upstream.GetStream(), leaveInnerStreamOpen: false);
            await upstreamSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http11]
            }, cancellationToken).ConfigureAwait(false);

            using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task c2s = PumpAsync(connId, targetHost, "C2S", clientSsl, upstreamSsl, logWriter, redactCredentials, linkCts.Token);
            Task s2c = PumpAsync(connId, targetHost, "S2C", upstreamSsl, clientSsl, logWriter, redactCredentials, linkCts.Token);

            await Task.WhenAny(c2s, s2c).ConfigureAwait(false);
            await linkCts.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(c2s, s2c).ConfigureAwait(false); } catch { }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            WriteLogLine(logWriter, $"[{DateTime.Now:HH:mm:ss.fff}] [#{connId} {sniHost ?? "?"}] ERROR: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task PumpAsync(
        long connId,
        string host,
        string direction,
        Stream source,
        Stream destination,
        StreamWriter logWriter,
        bool redactCredentials,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[32768];
        while (!cancellationToken.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            if (read <= 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);

            LogChunk(connId, host, direction, buffer.AsSpan(0, read), logWriter, redactCredentials);
        }
    }

    private static void LogChunk(
        long connId,
        string host,
        string direction,
        ReadOnlySpan<byte> data,
        StreamWriter logWriter,
        bool redactCredentials)
    {
        int printable = 0;
        int sampleLen = Math.Min(data.Length, 256);
        for (int i = 0; i < sampleLen; i++)
        {
            byte b = data[i];
            if (b is >= 0x20 and <= 0x7E or (byte)'\r' or (byte)'\n' or (byte)'\t')
            {
                printable++;
            }
        }

        bool isText = sampleLen > 0 && (printable * 100 / sampleLen) >= 75;
        var sb = new StringBuilder(Math.Min(data.Length + 128, 16384));
        sb.Append('[').Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("] [#").Append(connId).Append(' ')
          .Append(host).Append("] [").Append(direction).Append("] (").Append(data.Length).AppendLine(" bytes)");

        if (isText)
        {
            string text = Encoding.UTF8.GetString(data);
            if (redactCredentials)
            {
                text = RedactSensitiveHeaders(text);
            }

            if (text.Length > 12000)
            {
                sb.Append(text.AsSpan(0, 12000));
                sb.AppendLine().Append("... [truncated ").Append(text.Length - 12000).AppendLine(" chars]");
            }
            else
            {
                sb.AppendLine(text);
            }

            // Compressed (gzip/deflate) or otherwise non-UTF-8 bodies are mangled by the text dump above;
            // keep a lossless base64 copy of the body bytes (headers excluded so redaction still holds).
            ReadOnlySpan<byte> body = data;
            int headerEnd = data.IndexOf("\r\n\r\n"u8);
            // HTTP messages start with "HTTP/" (responses) or an uppercase method token (requests).
            if (headerEnd >= 0 && char.IsAsciiLetterUpper((char)data[0]))
            {
                body = data[(headerEnd + 4)..];
            }

            if (!body.IsEmpty && !IsPlainUtf8Text(body))
            {
                sb.Append("  [BODY-B64 ").Append(body.Length).Append("B] ").AppendLine(Convert.ToBase64String(body));
            }
        }
        else
        {
            int hexLen = Math.Min(data.Length, 128);
            sb.Append("  [BINARY ").Append(data.Length).Append("B] head=").AppendLine(Convert.ToHexString(data[..hexLen]));
            sb.Append("  [BODY-B64 ").Append(data.Length).Append("B] ").AppendLine(Convert.ToBase64String(data));
        }

        WriteLogLine(logWriter, sb.ToString());
    }

    private static bool IsPlainUtf8Text(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            if (b < 0x20 && b is not ((byte)'\r' or (byte)'\n' or (byte)'\t'))
            {
                return false;
            }
        }

        return System.Text.Unicode.Utf8.IsValid(bytes);
    }

    private static string RedactSensitiveHeaders(string text)
    {
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Set-Cookie:", StringComparison.OrdinalIgnoreCase))
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    lines[i] = lines[i][..(colon + 1)] + " [REDACTED]\r";
                }
            }
        }

        return string.Join('\n', lines);
    }

    private static void WriteLogLine(StreamWriter writer, string line)
    {
        lock (LogLock)
        {
            writer.WriteLine(line);
        }
    }

    private static async Task<IPAddress> ResolveExternalIpv4Async(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return literal;
        }

        if (DnsCache.TryGetValue(host, out IPAddress? cached))
        {
            return cached;
        }

        IPAddress[] dnsServers = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("8.8.8.8")];
        foreach (IPAddress server in dnsServers)
        {
            IPAddress? resolved = await QueryDnsARecordAsync(host, server, cancellationToken).ConfigureAwait(false);
            if (resolved is not null && !IPAddress.IsLoopback(resolved))
            {
                DnsCache[host] = resolved;
                return resolved;
            }
        }

        throw new InvalidOperationException($"Unable to resolve external IPv4 for '{host}' via 1.1.1.1 / 8.8.8.8.");
    }

    private static async Task<IPAddress?> QueryDnsARecordAsync(string host, IPAddress dnsServer, CancellationToken cancellationToken)
    {
        using var udp = new UdpClient();
        using var ms = new MemoryStream(128);
        ushort txId = (ushort)Random.Shared.Next(1, 65535);
        byte[] hdr = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(2, 2), 0x0100); // standard recursive query
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(4, 2), 1);      // 1 question
        ms.Write(hdr);

        foreach (string label in host.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            byte[] labelBytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)labelBytes.Length);
            ms.Write(labelBytes);
        }
        ms.WriteByte(0);
        ms.Write([0x00, 0x01, 0x00, 0x01]); // QTYPE=A, QCLASS=IN

        byte[] query = ms.ToArray();
        await udp.SendAsync(query, new IPEndPoint(dnsServer, 53), cancellationToken).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

        UdpReceiveResult resp;
        try
        {
            resp = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }

        byte[] buf = resp.Buffer;
        if (buf.Length < 12)
        {
            return null;
        }

        ushort answerCount = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(6, 2));
        int offset = 12;
        // Skip question name
        while (offset < buf.Length && buf[offset] != 0)
        {
            offset += 1 + buf[offset];
        }
        offset += 5; // null terminator + QTYPE(2) + QCLASS(2)

        for (int i = 0; i < answerCount && offset + 12 <= buf.Length; i++)
        {
            if ((buf[offset] & 0xC0) == 0xC0)
            {
                offset += 2;
            }
            else
            {
                while (offset < buf.Length && buf[offset] != 0)
                {
                    offset += 1 + buf[offset];
                }
                offset++;
            }

            if (offset + 10 > buf.Length)
            {
                break;
            }

            ushort type = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(offset, 2));
            ushort rdLen = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(offset + 8, 2));
            offset += 10;

            if (type == 1 && rdLen == 4 && offset + 4 <= buf.Length)
            {
                return new IPAddress(buf.AsSpan(offset, 4));
            }

            offset += rdLen;
        }

        return null;
    }
}
