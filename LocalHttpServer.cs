using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace MegaMusic;

// Minimal loopback HTTP server for serving pre-loaded audio buffers to MediaPlayer.
// Uses TcpListener directly (no HttpListener / no URL ACL registration required).
sealed class LocalHttpServer : IDisposable
{
    private record Entry(byte[] Data, int Len, string ContentType);

    private readonly TcpListener _tcp;
    private readonly Dictionary<string, Entry> _map = new();
    private readonly object _lock = new();
    private volatile bool _stopped;

    public int Port => ((IPEndPoint)_tcp.LocalEndpoint).Port;

    public LocalHttpServer()
    {
        _tcp = new TcpListener(IPAddress.Loopback, 0);
        _tcp.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    // Register a buffer and return its URL. `data` must stay alive (not freed) until Remove() is called.
    public string Add(string guid, byte[] data, int len, string ext)
    {
        var ct = ext.ToLowerInvariant() switch
        {
            ".mp3"  => "audio/mpeg",
            ".flac" => "audio/flac",
            ".wav"  => "audio/wav",
            ".m4a" or ".aac" => "audio/mp4",
            ".wma"  => "audio/x-ms-wma",
            ".ogg"  => "audio/ogg",
            _ => "application/octet-stream"
        };
        lock (_lock) _map[guid] = new Entry(data, len, ct);
        return $"http://127.0.0.1:{Port}/{guid}";
    }

    public void Remove(string guid) { lock (_lock) _map.Remove(guid); }

    private async Task AcceptLoopAsync()
    {
        while (!_stopped)
        {
            TcpClient client;
            try { client = await _tcp.AcceptTcpClientAsync(); }
            catch { break; }
            _ = Task.Run(() => Serve(client));
        }
    }

    private void Serve(TcpClient client)
    {
        using (client)
            try { ServeCore(client.GetStream()); } catch { }
    }

    private void ServeCore(NetworkStream ns)
    {
        // Read until \r\n\r\n (end of HTTP headers)
        var hdr = new byte[4096];
        int n = 0;
        while (n < hdr.Length)
        {
            if (ns.Read(hdr, n, 1) == 0) return;
            n++;
            if (n >= 4 && hdr[n-4] == '\r' && hdr[n-3] == '\n' && hdr[n-2] == '\r' && hdr[n-1] == '\n') break;
        }

        var text  = Encoding.ASCII.GetString(hdr, 0, n);
        var lines = text.Split("\r\n", System.StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return;

        var reqParts = lines[0].Split(' ');
        if (reqParts.Length < 2) return;
        var path = reqParts[1].TrimStart('/');
        var q = path.IndexOf('?'); if (q >= 0) path = path[..q];

        var headers = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            var sep = lines[i].IndexOf(':');
            if (sep > 0) headers[lines[i][..sep].Trim()] = lines[i][(sep+1)..].Trim();
        }

        Entry? entry;
        lock (_lock) _map.TryGetValue(path, out entry);

        if (entry == null)
        {
            var r = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            ns.Write(r); return;
        }

        long total = entry.Len;
        long start = 0, end = total - 1;
        int code = 200;
        string? contentRange = null;

        if (headers.TryGetValue("Range", out var rng) && rng.StartsWith("bytes="))
        {
            var parts = rng[6..].Split('-');
            if (long.TryParse(parts[0], out var rs)) start = rs;
            if (parts.Length > 1 && parts[1].Length > 0 && long.TryParse(parts[1], out var re)) end = re;
            code = 206;
            contentRange = $"bytes {start}-{end}/{total}";
        }

        long bodyLen = end - start + 1;
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} {(code == 206 ? "Partial Content" : "OK")}\r\n");
        sb.Append($"Content-Type: {entry.ContentType}\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        if (contentRange != null) sb.Append($"Content-Range: {contentRange}\r\n");
        sb.Append($"Content-Length: {bodyLen}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        ns.Write(Encoding.ASCII.GetBytes(sb.ToString()));
        ns.Write(entry.Data, (int)start, (int)bodyLen);
        ns.Flush();
    }

    public void Dispose()
    {
        _stopped = true;
        try { _tcp.Stop(); } catch { }
    }
}
