using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MySamsungManager;

/// <summary>
/// Servidor HTTP mínimo para a app da TV (porta fixa — o endereço vai dentro da app quando é instalada):
///   GET  /api/links                    → lista de vídeos (+ pedido de "play" do PC)
///   POST /api/links/{id}/delete        → apagar a partir da TV
///   GET  /files/{id}.mp4 (ou .mkv)     → o vídeo preparado, para a TV descarregar para a pen (suporta Range)
///   GET  /files/{id}.s{N}.srt          → legendas (UTF-8)
///   GET  /files/{id}.p{NN}.mkv         → parte de um vídeo com mais de 2 GB (a TV não grava ficheiros maiores)
///   GET  /api/progress?id=&amp;p=&amp;done=&amp;error= → progresso da receção na TV
///   GET  /api/tvinfo?...               → espaço da TV e da pen USB
///   GET  /api/log?m=                   → mensagens de diagnóstico da app da TV
///   POST /api/player                   → estado do leitor da TV (~0,5 s com ele aberto) → comandos do PC (ver TvRemote)
///   GET  /dl/{id}.{ext}                → filme descarregado pelo PC, para a TV copiar (suporta Range; ver PcDownloads)
///   POST /api/downloads                → estado dos downloads feitos pela TV → comandos do PC (ver TvDownloads)
///   POST /api/library                  → estado da app da TV: pastas da pen, vídeos, o que está a dar (ver TvLibrary)
///   POST /api/diskbytes?id=&amp;off=          → bocado (base64) de um filme do disco da TV, para fazer a imagem (ver DiskThumbs)
///   GET  /diskthumbs/{id}.jpg          → imagem de um filme do disco, feita pelo PC
///   GET  /subs/{token}.srt             → legendas enviadas do PC para um filme do disco (ver SubtitleUploads)
///   GET  /api/subsprogress?t=&amp;done=&amp;name=&amp;error= → a TV gravou (ou não) essas legendas
/// </summary>
public sealed partial class ManagerServer : IDisposable
{
    public const int DefaultPort = 8790;

    private readonly LinkStore _store;
    private readonly Preparer _preparer;
    private readonly TvLibrary _library;
    private readonly DiskThumbs _disk;
    private readonly TvRemote _remote;
    private readonly SubtitleUploads _subs;
    private readonly TvDownloads _downloads;
    private readonly PcDownloads _pcDownloads;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private long _lastTvTicks;

    public ManagerServer(LinkStore store, Preparer preparer, TvLibrary library, DiskThumbs disk, TvRemote remote, SubtitleUploads subs, TvDownloads downloads, PcDownloads pcDownloads)
    {
        _pcDownloads = pcDownloads;
        _downloads = downloads;
        _subs = subs;
        _remote = remote;
        _disk = disk;
        _store = store;
        _preparer = preparer;
        _library = library;
    }

    public int Port { get; private set; }

    /// <summary>Pen USB ligada à TV (bytes), enviada pela app da TV. null se não houver pen / ainda não chegou.</summary>
    public (long Total, long Free)? UsbStorage { get; private set; }

    /// <summary>Último pedido da app da TV (para mostrar "TV ligada").</summary>
    public DateTime LastTvSeenUtc => new(Interlocked.Read(ref _lastTvTicks), DateTimeKind.Utc);

    private volatile StrongBox<(string Id, long Seq, DateTime Utc)>? _playBox;

    /// <summary>Pede à app da TV que abra este vídeo (entregue no próximo pedido da lista, ~3 s).</summary>
    public void RequestPlay(string id) =>
        _playBox = new StrongBox<(string, long, DateTime)>((id, DateTime.UtcNow.Ticks, DateTime.UtcNow));

    private object? PlayRequest()
    {
        var pr = _playBox?.Value;
        return pr == null ? null : new { id = pr.Value.Id, seq = pr.Value.Seq, ageSec = (DateTime.UtcNow - pr.Value.Utc).TotalSeconds };
    }

    public void Start(int port = DefaultPort)
    {
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        Port = port;
        _ = AcceptLoopAsync(_listener, _cts.Token);
        Log.Write($"servidor a ouvir na porta {port}");
    }

    private async Task AcceptLoopAsync(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(ct); } catch { break; }
            _ = Task.Run(() => HandleAsync(c, ct), ct);
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                var s = client.GetStream();
                var req = await ReadRequestAsync(s, ct);
                if (req == null) return;
                var (method, path, query, headers, reqBody) = req.Value;
                var tvIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
                if (client.Client.RemoteEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
                    Interlocked.Exchange(ref _lastTvTicks, DateTime.UtcNow.Ticks);
                _library.Seen(tvIp);
                // várias TVs com a app aberta: só a que o PC segue (a da drive) recebe ops, "play" e comandos do leitor
                bool activeTv = _library.IsActive(tvIp);
                var q = System.Web.HttpUtility.ParseQueryString(query);

                if (method == "OPTIONS") { await SendAsync(s, 204, "text/plain", ""); return; }

                if (method == "GET" && path == "/api/links")
                {
                    var play = activeTv ? PlayRequest() : null;
                    // + mudanças às pastas pedidas no PC (ops) e a revisão das pastas que o PC conhece
                    var (ops, lib) = _library.ForTv();
                    if (!activeTv) ops = [];
                    // + imagens dos filmes do disco: bocados que o PC quer ler e imagens prontas ({id: versão})
                    var diskThumbs = _library.View().Items.Where(i => i.Disk && DiskThumbs.Has(i.Id))
                        .ToDictionary(i => i.Id, i => File.GetLastWriteTimeUtc(DiskThumbs.FileFor(i.Id)).Ticks.ToString());
                    var body = JsonSerializer.Serialize(new { version = _store.Version, links = _store.All, play, ops, lib, reads = _disk.Reads(), diskThumbs }, LinkStore.JsonOptions);
                    await SendAsync(s, 200, "application/json; charset=utf-8", body);
                    return;
                }

                if (method == "POST" && path == "/api/player")
                {
                    var cmds = activeTv ? _remote.Receive(reqBody) : [];
                    // + o pedido de "play" (outro vídeo escolhido no PC abre logo, sem esperar pela lista)
                    var body = JsonSerializer.Serialize(new { cmds, play = activeTv ? PlayRequest() : null });
                    await SendAsync(s, 200, "application/json; charset=utf-8", body);
                    return;
                }

                if (method == "POST" && path == "/api/downloads")
                {
                    // só a TV que o PC segue (a da drive) manda nos downloads e recebe os comandos
                    var body = activeTv ? _downloads.Receive(reqBody) : "{\"cmds\":[]}";
                    await SendAsync(s, 200, "application/json; charset=utf-8", body);
                    return;
                }

                if (method == "POST" && path == "/api/library")
                {
                    _library.Receive(reqBody, tvIp);
                    _disk.Consider(_library.View().Items);
                    await SendAsync(s, 200, "application/json", "{\"ok\":true}");
                    return;
                }

                if (method == "POST" && path == "/api/diskbytes")
                {
                    if (long.TryParse(q["off"], out var off) && q["id"] is { } did) _disk.Piece(did, off, reqBody);
                    await SendAsync(s, 200, "application/json", "{\"ok\":true}");
                    return;
                }

                var dthumb = DiskThumbRx().Match(path);
                if (dthumb.Success && method == "GET")
                {
                    var f = DiskThumbs.FileFor(dthumb.Groups[1].Value);
                    if (!File.Exists(f)) { await SendAsync(s, 404, "text/plain", ""); return; }
                    var bytes = await File.ReadAllBytesAsync(f, ct);
                    var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: {bytes.Length}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                    await s.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
                    await s.WriteAsync(bytes, ct);
                    return;
                }

                var subs = SubsRx().Match(path);
                if (subs.Success && method == "GET")
                {
                    await ServeSubsAsync(s, subs.Groups[1].Value, ct);
                    return;
                }

                if (method == "GET" && path == "/api/subsprogress")
                {
                    if (q["t"] is { Length: > 0 } tok) _subs.Report(tok, q["done"] == "1", q["name"], q["error"]);
                    await SendAsync(s, 200, "application/json", "{\"ok\":true}");
                    return;
                }

                var del = DeleteRx().Match(path);
                if (del.Success && (method == "DELETE" || method == "POST"))
                {
                    bool ok = _store.Remove(del.Groups[1].Value);
                    Log.Write($"TV apagou {del.Groups[1].Value}: {ok}");
                    await SendAsync(s, ok ? 200 : 404, "application/json", ok ? "{\"ok\":true}" : "{\"ok\":false}");
                    return;
                }

                var dl = DlRx().Match(path);
                if (dl.Success && method is "GET" or "HEAD")
                {
                    var f = _pcDownloads.FileFor(dl.Groups[1].Value, dl.Groups[2].Value);
                    Log.Write($"download do PC {method} {path} {headers.GetValueOrDefault("range")}");
                    if (f == null) { await SendAsync(s, 404, "text/plain", "não encontrado"); return; }
                    try { await ServePathAsync(s, method, f, "video/" + (dl.Groups[2].Value == "mp4" ? "mp4" : "x-matroska"), Path.GetFileName(f), headers.GetValueOrDefault("range"), ct); }
                    catch (Exception ex) { Log.Write($"download do PC {path}: ligação terminou ({ex.GetType().Name}: {ex.Message})"); }
                    return;
                }

                var file = FileRx().Match(path);
                if (file.Success && method is "GET" or "HEAD")
                {
                    Log.Write($"ficheiro {method} {path} | {string.Join(" | ", headers.Select(h => h.Key + ": " + h.Value))}");
                    try { await ServeFileAsync(s, method, file.Groups[1].Value, file.Groups[2].Value, headers.GetValueOrDefault("range"), ct); }
                    catch (Exception ex) { Log.Write($"ficheiro {path}: ligação terminou ({ex.GetType().Name}: {ex.Message})"); }
                    return;
                }

                var thumb = ThumbRx().Match(path);
                if (thumb.Success && method == "GET")
                {
                    // imagem do tile como ficheiro JPEG (a TV não abre imagens "data:" embebidas)
                    var t = _store.Get(thumb.Groups[1].Value)?.Thumbnail;
                    if (t == null || !t.StartsWith("data:")) { await SendAsync(s, 404, "text/plain", ""); return; }
                    var bytes = Convert.FromBase64String(t[(t.IndexOf(',') + 1)..]);
                    var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: {bytes.Length}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: max-age=86400\r\nConnection: close\r\n\r\n";
                    await s.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
                    await s.WriteAsync(bytes, ct);
                    return;
                }
                if (method == "GET" && path == "/api/progress")
                {
                    HandleProgress(q["id"], q["p"], q["done"], q["error"], q["size"]);
                    await SendAsync(s, 200, "application/json", "{\"ok\":true}");
                    return;
                }

                if (method == "GET" && path == "/api/tvinfo")
                {
                    if (long.TryParse(q["usbTotal"], out var ut) && long.TryParse(q["usbFree"], out var uf) && ut > 0) UsbStorage = (ut, uf);
                    else if (q["usb"] == "0") UsbStorage = null;
                    await SendAsync(s, 200, "application/json", "{\"ok\":true}");
                    return;
                }

                if (method == "GET" && path == "/api/log")
                {
                    Log.Write("TV: " + q["m"]);
                    await SendAsync(s, 200, "application/json", "{\"ok\":true}");
                    return;
                }

                if (method == "GET" && path == "/api/ping")
                {
                    await SendAsync(s, 200, "application/json", "{\"app\":\"mysamsung-manager\",\"ok\":true}");
                    return;
                }
                await SendAsync(s, 404, "text/plain", "não encontrado");
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            catch (Exception ex) { Log.Write("servidor: " + ex); }
        }
    }

    /// <summary>A TV conta como vai a receção do vídeo para a pen.</summary>
    private void HandleProgress(string? id, string? p, string? done, string? error, string? size)
    {
        if (string.IsNullOrEmpty(id) || _store.Get(id) == null) return;
        if (done == "1")
        {
            long.TryParse(size, out var sz);
            _store.Modify(id, x => x with { Status = LinkStatus.OnTv, TvProgress = 1, Error = null, SizeBytes = sz > 0 ? sz : x.SizeBytes, SizeIsEstimate = false });
            _preparer.Delivered(id);
            Log.Write($"TV recebeu {id}");
        }
        else if (!string.IsNullOrEmpty(error))
        {
            _store.Modify(id, x => x with { Error = "TV: " + error, TvProgress = 0 });
            Log.Write($"TV falhou {id}: {error}");
        }
        else if (double.TryParse(p, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
        {
            _store.Modify(id, x => x with { TvProgress = Math.Clamp(v, 0, 1), Error = null }, persist: false);
        }
    }

    /// <summary>Legendas para a TV, aos bocados (para a barra de progresso do PC).</summary>
    private async Task ServeSubsAsync(NetworkStream s, string token, CancellationToken ct)
    {
        var f = SubtitleUploads.FileFor(token);
        if (!File.Exists(f)) { await SendAsync(s, 404, "text/plain", ""); return; }
        var bytes = await File.ReadAllBytesAsync(f, ct);
        var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/x-subrip; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
        const int chunk = 16 * 1024;
        for (int off = 0; off < bytes.Length; off += chunk)
        {
            int n = Math.Min(chunk, bytes.Length - off);
            await s.WriteAsync(bytes.AsMemory(off, n), ct);
            _subs.Sent(token, off + n, bytes.Length);
        }
        if (bytes.Length == 0) _subs.Sent(token, 0, 0);
    }

    /// <summary>Envia o MP4 preparado; aceita "Range: bytes=N-" (o gestor de downloads da TV pode retomar).</summary>
    private async Task ServeFileAsync(NetworkStream s, string method, string id, string suffix, string? range, CancellationToken ct)
    {
        var link = _store.Get(id);
        string? path = null, type = "video/mp4";
        if (link != null && suffix.EndsWith(".srt")) { path = Path.Combine(Preparer.FilesDir, id + suffix); type = "application/x-subrip; charset=utf-8"; }
        else if (link != null && suffix.StartsWith(".p")) { path = Path.Combine(Preparer.FilesDir, id + suffix); type = "video/x-matroska"; }
        else if (link != null && suffix == "." + link.Ext) { path = Preparer.FileFor(link); if (link.Ext != "mp4") type = "video/x-matroska"; }
        if (path == null || !File.Exists(path)) { await SendAsync(s, 404, "text/plain", "ainda não está pronto"); return; }
        await ServePathAsync(s, method, path, type, id + suffix, range, ct);
    }

    /// <summary>Um ficheiro do PC, inteiro ou um bocado ("Range: bytes=N-M").</summary>
    private async Task ServePathAsync(NetworkStream s, string method, string path, string type, string name, string? range, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, true);
        long len = fs.Length, start = 0, end = len - 1;
        bool partial = false;
        var m = range == null ? null : RangeRx().Match(range);
        if (m is { Success: true })
        {
            start = long.Parse(m.Groups[1].Value);
            if (m.Groups[2].Success && m.Groups[2].Value.Length > 0) end = Math.Min(long.Parse(m.Groups[2].Value), len - 1);
            if (start >= len) { await SendAsync(s, 416, "text/plain", ""); return; }
            partial = true;
        }
        long count = end - start + 1;
        var sb = new StringBuilder();
        sb.Append(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n")
          .Append($"Content-Type: {type}\r\n")
          .Append($"Content-Length: {count}\r\n")
          .Append("Accept-Ranges: bytes\r\n");
        if (partial) sb.Append($"Content-Range: bytes {start}-{end}/{len}\r\n");
        sb.Append($"Content-Disposition: attachment; filename=\"{name}\"\r\n")
          .Append("Access-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
        if (method == "HEAD") return;

        fs.Seek(start, SeekOrigin.Begin);
        var buf = new byte[1 << 20];
        long left = count;
        while (left > 0)
        {
            int n = await fs.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, left)), ct);
            if (n <= 0) break;
            await s.WriteAsync(buf.AsMemory(0, n), ct);
            left -= n;
        }
        Log.Write($"ficheiro {name}: enviados {(count - left) / 1048576.0:0} MB de {count / 1048576.0:0} MB (início {start})");
    }

    private static async Task SendAsync(NetworkStream s, int code, string type, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var reason = code switch { 200 => "OK", 204 => "No Content", 400 => "Bad Request", 404 => "Not Found", 416 => "Range Not Satisfiable", _ => "OK" };
        var header =
            $"HTTP/1.1 {code} {reason}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\n" +
            "Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, POST, DELETE, OPTIONS\r\n" +
            "Access-Control-Allow-Headers: Content-Type\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(header));
        await s.WriteAsync(bytes);
    }

    private static async Task<(string Method, string Path, string Query, Dictionary<string, string> Headers, string Body)?> ReadRequestAsync(NetworkStream s, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(10));
        var buf = new byte[16 * 1024];
        int total = 0;
        while (total < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(total), t.Token);
            if (n == 0) return null;
            total += n;
            var text = Encoding.ASCII.GetString(buf, 0, total);
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) continue;
            var lines = text[..end].Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines.Skip(1))
            {
                int i = l.IndexOf(':');
                if (i > 0) headers[l[..i].Trim()] = l[(i + 1)..].Trim();
            }
            // corpo (POST /api/library): o que já veio com o cabeçalho + o resto, até Content-Length (máx. 8 MB)
            var body = "";
            if (int.TryParse(headers.GetValueOrDefault("content-length"), out var len) && len > 0 && len <= 8 << 20)
            {
                var data = new byte[len];
                int have = Math.Min(len, total - (end + 4));
                Array.Copy(buf, end + 4, data, 0, have);
                while (have < len)
                {
                    int m = await s.ReadAsync(data.AsMemory(have), t.Token);
                    if (m == 0) break;
                    have += m;
                }
                body = Encoding.UTF8.GetString(data, 0, have);
            }
            var target = first[1];
            int q = target.IndexOf('?');
            return (first[0].ToUpperInvariant(), q < 0 ? target : target[..q], q < 0 ? "" : target[q..], headers, body);
        }
        return null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
    }

    [GeneratedRegex(@"^/api/links/([A-Za-z0-9]{1,32})(?:/delete)?$")] private static partial Regex DeleteRx();
    [GeneratedRegex(@"^/files/([A-Za-z0-9]{1,32})(\.s\d{1,2}\.srt|\.p\d{2}\.mkv|\.mp4|\.mkv|\.m4v|\.mov)$")] private static partial Regex FileRx();
    [GeneratedRegex(@"bytes=(\d+)-(\d*)")] private static partial Regex RangeRx();
    [GeneratedRegex(@"^/dl/([A-Za-z0-9]{1,32})\.(mkv|webm|mp4|ts|avi)$")] private static partial Regex DlRx();
    [GeneratedRegex(@"^/thumbs/([A-Za-z0-9]{1,32})\.jpg$")] private static partial Regex ThumbRx();
    [GeneratedRegex(@"^/diskthumbs/([A-Za-z0-9]{1,32})\.jpg$")] private static partial Regex DiskThumbRx();
    [GeneratedRegex(@"^/subs/([A-Za-z0-9]{1,32})\.srt$")] private static partial Regex SubsRx();
}
