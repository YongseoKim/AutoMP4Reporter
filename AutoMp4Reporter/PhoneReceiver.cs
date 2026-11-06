using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using QRCoder;

namespace AutoMp4Reporter;

public sealed class PhoneReceiver : IDisposable
{
    const long MaxBytes = 8L * 1024 * 1024 * 1024;

    readonly TcpListener listener;
    readonly CancellationTokenSource cancellation = new();
    readonly string token;
    readonly Action<string> videoReceived;
    readonly Task listen;

    PhoneReceiver(TcpListener listener, string token, string address, byte[] qrCode, Action<string> videoReceived)
    {
        this.listener = listener;
        this.token = token;
        Address = address;
        QrCode = qrCode;
        this.videoReceived = videoReceived;
        listen = Task.Run(ListenAsync);
    }

    public string Address { get; }

    public byte[] QrCode { get; }

    public static Task<PhoneReceiver> StartAsync(Action<string> videoReceived)
    {
        var ip = LanAddress()
            ?? throw new InvalidOperationException("Connect this PC to Wi-Fi, then try again.");
        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var address = "http://" + ip + ":" + port + "/" + token;
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(address, QRCodeGenerator.ECCLevel.Q);
            var qrCode = new PngByteQRCode(data).GetGraphic(10);
            return Task.FromResult(new PhoneReceiver(listener, token, address, qrCode, videoReceived));
        }
        catch
        {
            listener.Stop();
            throw;
        }
    }

    public void Dispose()
    {
        cancellation.Cancel();
        listener.Stop();
        try
        {
            listen.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
    }

    async Task ListenAsync()
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellation.Token);
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var (headers, prelude) = await ReadHeadersAsync(stream, cancellation.Token);
                var request = headers.Split("\r\n");
                var start = request[0].Split(' ');
                if (start.Length < 2)
                {
                    await WriteAsync(stream, 400, "Bad Request", "text/plain; charset=utf-8", "Bad request."u8.ToArray());
                    return;
                }

                var target = start[1];
                var query = target.IndexOf('?');
                if (query >= 0)
                {
                    target = target[..query];
                }

                if (!string.Equals(target, "/" + token, StringComparison.Ordinal))
                {
                    await WriteAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "Not found."u8.ToArray());
                    return;
                }

                if (start[0] == "GET")
                {
                    await WriteAsync(stream, 200, "OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Page));
                    return;
                }

                if (start[0] != "POST")
                {
                    await WriteAsync(stream, 405, "Method Not Allowed", "text/plain; charset=utf-8", "Use the upload page."u8.ToArray());
                    return;
                }

                var contentLength = HeaderValue(request, "Content-Length");
                var contentType = HeaderValue(request, "Content-Type");
                if (!long.TryParse(contentLength, out var length) || length < 0 || length > MaxBytes)
                {
                    await WriteAsync(stream, 400, "Bad Request", "text/plain; charset=utf-8", "The video could not be received."u8.ToArray());
                    return;
                }

                var boundary = Boundary(contentType);
                if (boundary is null)
                {
                    await WriteAsync(stream, 400, "Bad Request", "text/plain; charset=utf-8", "The video could not be received."u8.ToArray());
                    return;
                }

                var reader = new BodyReader(stream, prelude, length);
                string saved;
                try
                {
                    saved = await SaveVideoAsync(reader, boundary, cancellation.Token);
                }
                catch (InvalidDataException)
                {
                    await WriteAsync(stream, 400, "Bad Request", "text/plain; charset=utf-8", "The video could not be received."u8.ToArray());
                    return;
                }

                await WriteAsync(stream, 200, "OK", "text/plain; charset=utf-8", "ok"u8.ToArray());
                videoReceived(saved);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
            }
        }
    }

    static async Task<(string Headers, byte[] Prelude)> ReadHeadersAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (buffer.Length < 64 * 1024)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                throw new IOException("The phone closed the connection.");
            }

            buffer.Write(chunk, 0, read);
            var bytes = buffer.GetBuffer();
            var length = (int)buffer.Length;
            var split = bytes.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (split < 0)
            {
                continue;
            }

            var headers = Encoding.ASCII.GetString(bytes, 0, split);
            var prelude = bytes.AsSpan(split + 4, length - (split + 4)).ToArray();
            return (headers, prelude);
        }

        throw new IOException("The upload request was too large.");
    }

    async Task<string> SaveVideoAsync(BodyReader reader, string boundary, CancellationToken cancellationToken)
    {
        var headerBytes = await ReadUntilAsync(reader, "\r\n\r\n"u8.ToArray(), cancellationToken);
        var partHeader = Encoding.UTF8.GetString(headerBytes);
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AutoMp4Reporter",
            "inbox");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, FileName(partHeader));
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        try
        {
            var marker = Encoding.ASCII.GetBytes("\r\n--" + boundary);
            var found = await CopyUntilAsync(reader, output, marker, cancellationToken);
            await output.FlushAsync(cancellationToken);
            if (!found || output.Length == 0)
            {
                throw new InvalidDataException("The phone did not send a video.");
            }
        }
        catch
        {
            output.Dispose();
            File.Delete(path);
            throw;
        }

        return path;
    }

    static async Task<byte[]> ReadUntilAsync(BodyReader reader, byte[] marker, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var found = await CopyUntilAsync(reader, output, marker, cancellationToken);
        if (!found || output.Length > 16 * 1024)
        {
            throw new InvalidDataException("The upload was not a video form.");
        }

        return output.ToArray();
    }

    static async Task<bool> CopyUntilAsync(BodyReader reader, Stream output, byte[] marker, CancellationToken cancellationToken)
    {
        var carry = new byte[Math.Max(marker.Length - 1, 0)];
        var carryLength = 0;
        var chunk = new byte[128 * 1024];
        while (true)
        {
            var read = await reader.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                if (carryLength > 0)
                {
                    output.Write(carry, 0, carryLength);
                }

                return false;
            }

            var combined = new byte[carryLength + read];
            Buffer.BlockCopy(carry, 0, combined, 0, carryLength);
            Buffer.BlockCopy(chunk, 0, combined, carryLength, read);
            var found = combined.AsSpan().IndexOf(marker);
            if (found >= 0)
            {
                if (found > 0)
                {
                    output.Write(combined, 0, found);
                }

                var rest = found + marker.Length;
                if (rest < combined.Length)
                {
                    reader.Unread(combined, rest, combined.Length - rest);
                }

                return true;
            }

            var keep = marker.Length - 1;
            if (combined.Length > keep)
            {
                output.Write(combined, 0, combined.Length - keep);
                Buffer.BlockCopy(combined, combined.Length - keep, carry, 0, keep);
                carryLength = keep;
            }
            else
            {
                Buffer.BlockCopy(combined, 0, carry, 0, combined.Length);
                carryLength = combined.Length;
            }
        }
    }

    static string FileName(string partHeader)
    {
        var name = "video.mp4";
        var star = partHeader.IndexOf("filename*=", StringComparison.OrdinalIgnoreCase);
        if (star >= 0)
        {
            var encoded = partHeader[(star + "filename*=".Length)..];
            var lineEnd = encoded.IndexOf('\r');
            if (lineEnd >= 0)
            {
                encoded = encoded[..lineEnd];
            }

            var separator = encoded.IndexOf("''", StringComparison.Ordinal);
            if (separator >= 0)
            {
                name = Path.GetFileName(Uri.UnescapeDataString(encoded[(separator + 2)..].Trim()));
            }
        }
        else
        {
            var marker = "filename=\"";
            var start = partHeader.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start >= 0)
            {
                start += marker.Length;
                var end = partHeader.IndexOf('"', start);
                if (end > start)
                {
                    name = Path.GetFileName(partHeader[start..end]);
                }
            }
        }

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = "video.mp4";
        }

        return DateTime.Now.ToString("yyyyMMdd-HHmmss-") + name;
    }

    static string? HeaderValue(string[] lines, string name)
    {
        var prefix = name + ":";
        foreach (var line in lines)
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return line[prefix.Length..].Trim();
            }
        }

        return null;
    }

    static string? Boundary(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return null;
        }

        const string key = "boundary=";
        var start = contentType.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        var value = contentType[(start + key.Length)..].Trim().Trim('"');
        var end = value.IndexOf(';');
        if (end >= 0)
        {
            value = value[..end].Trim().Trim('"');
        }

        return value.Length == 0 ? null : value;
    }

    static async Task WriteAsync(NetworkStream stream, int status, string reason, string contentType, byte[] body)
    {
        var head = Encoding.ASCII.GetBytes(
            "HTTP/1.1 " + status + " " + reason + "\r\n" +
            "Content-Type: " + contentType + "\r\n" +
            "Content-Length: " + body.Length + "\r\n" +
            "Connection: close\r\n" +
            "Cache-Control: no-store\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(body);
    }

    static string? LanAddress()
    {
        string? wired = null;
        string? other = null;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            foreach (var address in adapter.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                var bytes = address.Address.GetAddressBytes();
                if (bytes[0] == 169 && bytes[1] == 254)
                {
                    continue;
                }

                var text = address.Address.ToString();
                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && IsPrivate(bytes))
                {
                    return text;
                }

                if (IsPrivate(bytes))
                {
                    wired ??= text;
                }
                else
                {
                    other ??= text;
                }
            }
        }

        return wired ?? other;
    }

    static bool IsPrivate(byte[] bytes)
    {
        if (bytes[0] == 10)
        {
            return true;
        }

        if (bytes[0] == 192 && bytes[1] == 168)
        {
            return true;
        }

        return bytes[0] == 172 && bytes[1] is >= 16 and <= 31;
    }

    const string Page = """
        <!DOCTYPE html>
        <html lang="ko">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>동영상 보내기</title>
        <style>
        body { font-family: sans-serif; margin: 24px; color: #111; }
        h1 { font-size: 1.4rem; }
        input, button { font-size: 1.1rem; }
        button { margin-top: 16px; padding: 12px 18px; }
        #status { margin-top: 16px; }
        </style>
        </head>
        <body>
        <h1>동영상 보내기</h1>
        <p>같은 Wi-Fi에 연결된 상태에서 동영상을 고르고 보내세요.</p>
        <input id="file" type="file" accept="video/*,.mp4,.mov,.mkv,.avi,.webm">
        <br>
        <button id="send" type="button">보내기</button>
        <p id="status"></p>
        <script>
        const status = document.getElementById('status');
        document.getElementById('send').onclick = () => {
          const file = document.getElementById('file').files[0];
          if (!file) { status.textContent = '동영상을 먼저 고르세요.'; return; }
          const data = new FormData();
          data.append('video', file, file.name);
          const request = new XMLHttpRequest();
          request.open('POST', location.pathname);
          request.upload.onprogress = (event) => {
            if (event.lengthComputable) status.textContent = Math.round(event.loaded * 100 / event.total) + '%';
          };
          request.onload = () => { status.textContent = request.status === 200 ? 'PC로 전달했습니다.' : '전달하지 못했습니다.'; };
          request.onerror = () => { status.textContent = 'PC에 연결하지 못했습니다.'; };
          status.textContent = '보내는 중...';
          request.send(data);
        };
        </script>
        </body>
        </html>
        """;

    sealed class BodyReader
    {
        readonly NetworkStream stream;
        readonly byte[] initial;
        int initialOffset;
        byte[]? pushed;
        int pushedOffset;
        long left;

        public BodyReader(NetworkStream stream, byte[] initial, long contentLength)
        {
            this.stream = stream;
            this.initial = initial;
            left = contentLength;
        }

        public void Unread(byte[] data, int offset, int count)
        {
            if (count <= 0)
            {
                return;
            }

            var blob = new byte[count];
            Buffer.BlockCopy(data, offset, blob, 0, count);
            if (pushed is null || pushedOffset >= pushed.Length)
            {
                pushed = blob;
                pushedOffset = 0;
            }
            else
            {
                var merged = new byte[count + pushed.Length - pushedOffset];
                Buffer.BlockCopy(blob, 0, merged, 0, count);
                Buffer.BlockCopy(pushed, pushedOffset, merged, count, pushed.Length - pushedOffset);
                pushed = merged;
                pushedOffset = 0;
            }

            left += count;
        }

        public async Task<int> ReadAsync(byte[] buffer, CancellationToken cancellationToken)
        {
            if (left <= 0)
            {
                return 0;
            }

            var want = (int)Math.Min(buffer.Length, left);
            if (pushed is not null && pushedOffset < pushed.Length)
            {
                var take = Math.Min(want, pushed.Length - pushedOffset);
                Buffer.BlockCopy(pushed, pushedOffset, buffer, 0, take);
                pushedOffset += take;
                left -= take;
                return take;
            }

            if (initialOffset < initial.Length)
            {
                var take = Math.Min(want, initial.Length - initialOffset);
                Buffer.BlockCopy(initial, initialOffset, buffer, 0, take);
                initialOffset += take;
                left -= take;
                return take;
            }

            var read = await stream.ReadAsync(buffer.AsMemory(0, want), cancellationToken);
            left -= read;
            return read;
        }
    }
}
