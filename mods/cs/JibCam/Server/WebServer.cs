using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace JibCam.Server;

/// <summary>
/// A small web server for the phone's page, on threads of its own (never the game's). Plain HTTP
/// (no warnings on the phone), or HTTPS with the mod's own certificate for gyro mode (phones only
/// give a page the motion sensors on a secure link). Plain requests, no WebSockets: phones accept
/// a self-signed certificate for a page once you allow it, but often not for a WebSocket.
/// <list type="bullet">
/// <item><c>GET /</c>: the page.</item>
/// <item><c>GET /frame?after=N</c>: the next picture (JPEG) newer than N, waiting up to a second.</item>
/// <item><c>POST /input</c>: the phone's drags, stick and gyro; answers the status.</item>
/// <item><c>POST /cmd?c=record|recenter|snap|follow|lock|vertical</c>: a press; answers the status.</item>
/// <item><c>GET /keepawake.mp4</c>: a tiny looping video that keeps the phone's screen on.</item>
/// <item><c>GET /clip</c>: the last saved clip (MP4), to keep on the phone.</item>
/// </list>
/// Every request needs the access code (<c>k=</c>) from the link shown in the game.
/// </summary>
internal sealed class WebServer : IDisposable
{
    const int MaxClients = 24;
    readonly int port;
    readonly X509Certificate2? certificate;
    readonly string code;
    readonly PhoneLink link;
    readonly Func<string?> lastClip;
    readonly Action<string> log;
    readonly byte[] page, keepAwake;
    readonly Dictionary<string, byte[]> fonts;
    readonly List<TcpClient> clients = new();
    TcpListener? listener;
    volatile bool stopping;

    public WebServer(int port, X509Certificate2? certificate, string code, PhoneLink link, Func<string?> lastClip, Action<string> log)
    {
        this.port = port;
        this.certificate = certificate;
        this.code = code;
        this.link = link;
        this.lastClip = lastClip;
        this.log = log;
        page = Encoding.UTF8.GetBytes(Web.WebPage.Html);
        keepAwake = Web.WebAssets.KeepAwakeMp4();
        fonts = Web.WebAssets.Fonts();
    }

    public bool Secure => certificate is not null;

    /// <summary>Starts listening on every network interface. Throws <see cref="SocketException"/> if the port is taken.</summary>
    public void Start()
    {
        listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        new Thread(AcceptLoop) { IsBackground = true, Name = "JibCam web server" }.Start();
    }

    void AcceptLoop()
    {
        while (!stopping)
        {
            TcpClient client;
            try { client = listener!.AcceptTcpClient(); }
            catch (Exception) when (stopping) { return; }
            catch (SocketException e) { log($"web server: {e.Message}"); Thread.Sleep(200); continue; }
            catch (ObjectDisposedException) { return; }
            lock (clients)
            {
                if (clients.Count >= MaxClients) { client.Dispose(); continue; }
                clients.Add(client);
            }
            new Thread(() => Serve(client)) { IsBackground = true, Name = "JibCam web client" }.Start();
        }
    }

    void Serve(TcpClient client)
    {
        var peer = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
        try
        {
            client.NoDelay = true;
            Stream stream = client.GetStream();
            stream.ReadTimeout = 30_000;
            stream.WriteTimeout = 10_000;
            if (certificate is not null)
            {
                var ssl = new SslStream(stream, false);
                ssl.AuthenticateAsServer(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false,
                });
                stream = ssl;
            }
            using (stream)
            {
                var reader = new RequestReader(stream);
                while (!stopping && reader.Next() is { } request)
                {
                    if (!Answer(stream, request, peer)) break;
                }
            }
        }
        catch (Exception e) when (e is IOException or AuthenticationException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // The phone went away, or it refused the certificate (it asks the person first): nothing to do.
        }
        finally
        {
            lock (clients) clients.Remove(client);
            client.Dispose();
        }
    }

    /// <summary>Answers one request. False to close the connection.</summary>
    bool Answer(Stream s, Request r, string peer)
    {
        if (r.Path == "/favicon.ico") return Send(s, 204, "text/plain", Array.Empty<byte>());
        // The game's fonts: public, and cached by the phone.
        if (r.Method == "GET" && fonts.TryGetValue(r.Path, out var font)) return Send(s, 200, "font/woff2", font, "", "public, max-age=86400");
        // The QR code's short form of the link (capitals): on to the page with the code.
        if (r.Method == "GET" && r.Path.Length > 1 && r.Path[1..].Equals(code, StringComparison.OrdinalIgnoreCase))
            return Send(s, 302, "text/plain", Array.Empty<byte>(), $"Location: /?k={code}\r\n");
        if (r.Query.GetValueOrDefault("k") != code)
            return Send(s, 403, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(
                "<!doctype html><meta name=viewport content='width=device-width'><body style='font:18px sans-serif;background:#111;color:#eee;padding:24px'>"
                + "<h2>Jib Cam</h2><p>This link is missing its code. Scan the QR code shown in the game during a replay.</p>"));

        switch (r.Method, r.Path)
        {
            case ("GET", "/"):
            case ("GET", "/index.html"):
                return Send(s, 200, "text/html; charset=utf-8", page);

            case ("GET", "/frame"):
            {
                long.TryParse(r.Query.GetValueOrDefault("after"), out var after);
                var (jpeg, seq) = link.WaitFrame(after, 1000);
                if (jpeg is null) return Send(s, 204, "text/plain", Array.Empty<byte>(), $"X-Seq: {seq}\r\n");
                return Send(s, 200, "image/jpeg", jpeg, $"X-Seq: {seq}\r\n");
            }

            case ("GET", "/stream"):
                StreamFrames(s);
                return false;

            case ("POST", "/input"):
                long.TryParse(r.Query.GetValueOrDefault("s"), out var inputSeq);
                if (!link.TakeInput(Encoding.ASCII.GetString(r.Body), peer, inputSeq)) return Send(s, 400, "text/plain", Encoding.ASCII.GetBytes("bad input"));
                return Json(s, link.Status);

            case ("GET", "/keepawake.mp4"):
                return Send(s, 200, "video/mp4", keepAwake);

            case ("POST", "/cmd"):
                if (!link.Command(r.Query.GetValueOrDefault("c") ?? "")) return Send(s, 400, "text/plain", Encoding.ASCII.GetBytes("unknown command"));
                return Json(s, link.Status);

            case ("GET", "/status"):
                link.Touch();
                return Json(s, link.Status);

            case ("GET", "/clip"):
                return SendClip(s);

            default:
                return Send(s, 404, "text/plain", Encoding.ASCII.GetBytes("not found"));
        }
    }

    /// <summary>
    /// The phone's picture as one long response: each frame is a 4-byte length, 4 bytes of when it was
    /// filmed (ms, the link's clock) and the JPEG, all big-endian; a zero-length frame each idle second.
    /// No request per frame, so Wi-Fi round trips don't pace the picture.
    /// </summary>
    void StreamFrames(Stream s)
    {
        s.Write(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n"));
        s.Flush();
        long seq = 0;
        var head = new byte[8];
        while (!stopping)
        {
            var (jpeg, next, ms) = link.WaitTimedFrame(seq, 1000);
            seq = next;
            var length = jpeg?.Length ?? 0;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(head, length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(4), (uint)ms);
            s.Write(head);
            if (jpeg is not null) s.Write(jpeg);
            s.Flush();
        }
    }

    static bool Json(Stream s, string json) => Send(s, 200, "application/json", Encoding.UTF8.GetBytes(json));

    bool SendClip(Stream s)
    {
        var path = lastClip();
        if (path is null || !File.Exists(path)) return Send(s, 404, "text/plain", Encoding.ASCII.GetBytes("no clip yet"));
        FileStream file;
        // The encoder may still be finishing it.
        try { file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (IOException) { return Send(s, 409, "text/plain", Encoding.ASCII.GetBytes("the clip is still being saved: try again in a moment")); }
        using (file)
        {
            var name = Path.GetFileName(path).Replace("\"", "");
            var head = $"HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\nContent-Length: {file.Length}\r\n"
                + $"Content-Disposition: attachment; filename=\"{name}\"\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            s.Write(Encoding.ASCII.GetBytes(head));
            file.CopyTo(s, 1 << 16);
            s.Flush();
        }
        return false;
    }

    static bool Send(Stream s, int status, string type, byte[] body, string extraHeaders = "", string cache = "no-store")
    {
        var reason = status switch { 200 => "OK", 302 => "Found", 204 => "No Content", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 409 => "Conflict", _ => "Error" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: {cache}\r\n"
            + $"Connection: keep-alive\r\n{extraHeaders}\r\n";
        var h = Encoding.ASCII.GetBytes(head);
        var all = new byte[h.Length + body.Length];
        h.CopyTo(all, 0);
        body.CopyTo(all, h.Length);
        s.Write(all);
        s.Flush();
        return true;
    }

    public void Dispose()
    {
        stopping = true;
        try { listener?.Stop(); } catch (SocketException) { }
        lock (clients)
        {
            foreach (var c in clients) c.Dispose();
            clients.Clear();
        }
    }

    // ---- requests ----

    internal sealed record Request(string Method, string Path, Dictionary<string, string> Query, byte[] Body);

    /// <summary>Reads HTTP/1.1 requests one after another from a kept-alive connection.</summary>
    internal sealed class RequestReader(Stream stream)
    {
        const int MaxHead = 16 * 1024, MaxBody = 8 * 1024;
        readonly byte[] buffer = new byte[MaxHead + MaxBody];
        int length;

        /// <summary>The next request, or null when the connection closes or sends something we don't take.</summary>
        public Request? Next()
        {
            int end;
            while ((end = HeadEnd()) < 0)
            {
                if (length >= MaxHead) return null;
                var n = stream.Read(buffer, length, MaxHead - length);
                if (n <= 0) return null;
                length += n;
            }
            var head = Encoding.ASCII.GetString(buffer, 0, end);
            var lines = head.Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            var contentLength = 0;
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(line[(colon + 1)..].Trim(), out contentLength);
            }
            if (contentLength is < 0 or > MaxBody) return null;
            var start = end + 4;
            while (length < start + contentLength)
            {
                var n = stream.Read(buffer, length, start + contentLength - length);
                if (n <= 0) return null;
                length += n;
            }
            var body = buffer.AsSpan(start, contentLength).ToArray();
            // Keep what's left (a next request already sent).
            var used = start + contentLength;
            Buffer.BlockCopy(buffer, used, buffer, 0, length - used);
            length -= used;

            var target = first[1];
            var q = target.IndexOf('?');
            var path = q < 0 ? target : target[..q];
            var query = new Dictionary<string, string>();
            if (q >= 0)
                foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    var key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
                    query[key] = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
                }
            return new Request(first[0].ToUpperInvariant(), path, query, body);
        }

        int HeadEnd()
        {
            for (var i = 0; i + 3 < length; i++)
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n') return i;
            return -1;
        }
    }
}
