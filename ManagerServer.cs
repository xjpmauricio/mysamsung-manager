using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MySamsungManager;

/// <summary>
/// Servidor HTTP mínimo para a app da TV (porta fixa — o endereço vai dentro da app quando é instalada):
///   GET    /api/links           → lista de links (JSON)
///   DELETE /api/links/{id}      → apagar (também POST /api/links/{id}/delete)
///   GET    /player/youtube?v=ID → leitor do YouTube (servido daqui para ter uma origem http válida)
/// </summary>
public sealed partial class ManagerServer : IDisposable
{
    public const int DefaultPort = 8790;

    private readonly LinkStore _store;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private long _lastTvTicks;

    public ManagerServer(LinkStore store) => _store = store;

    public int Port { get; private set; }

    /// <summary>Armazenamento interno da TV (bytes), enviado pela app da TV. null até chegar.</summary>
    public (long Total, long Free)? TvStorage { get; private set; }

    private volatile StrongBox<(string Id, long Seq, DateTime Utc)>? _playBox;
    private (string Id, long Seq, DateTime Utc)? _playRequest => _playBox?.Value;

    /// <summary>Pede à app da TV que abra este vídeo (entregue no próximo pedido da lista, ~3 s).</summary>
    public void RequestPlay(string id) =>
        _playBox = new StrongBox<(string, long, DateTime)>((id, DateTime.UtcNow.Ticks, DateTime.UtcNow));

    /// <summary>Último pedido da app da TV (para mostrar "TV ligada").</summary>
    public DateTime LastTvSeenUtc => new(Interlocked.Read(ref _lastTvTicks), DateTimeKind.Utc);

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
                var (method, path, query) = await ReadRequestAsync(s, ct);
                if (method == null) return;
                if (client.Client.RemoteEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
                    Interlocked.Exchange(ref _lastTvTicks, DateTime.UtcNow.Ticks);

                if (method == "OPTIONS") { await SendAsync(s, 204, "text/plain", ""); return; }

                if (method == "GET" && path == "/api/links")
                {
                    // "play": pedido do PC para a TV abrir um vídeo (a TV ignora pedidos antigos ou já tratados)
                    var pr = _playRequest;
                    object? play = pr == null ? null : new { id = pr.Value.Id, seq = pr.Value.Seq, ageSec = (DateTime.UtcNow - pr.Value.Utc).TotalSeconds };
                    var body = JsonSerializer.Serialize(new { version = _store.Version, links = _store.All, play }, LinkStore.JsonOptions);
                    await SendAsync(s, 200, "application/json; charset=utf-8", body);
                    return;
                }
                var del = DeleteRx().Match(path);
                if (del.Success && (method == "DELETE" || (method == "POST" && path.EndsWith("/delete"))))
                {
                    bool ok = _store.Remove(del.Groups[1].Value);
                    Log.Write($"TV apagou {del.Groups[1].Value}: {ok}");
                    await SendAsync(s, ok ? 200 : 404, "application/json", ok ? "{\"ok\":true}" : "{\"ok\":false}");
                    return;
                }
                var stream = StreamRx().Match(path);
                if (stream.Success && method is "GET" or "HEAD")
                {
                    await StreamConvertedAsync(s, method, stream.Groups[1].Value, query, ct);
                    return;
                }
                var hlsList = HlsListRx().Match(path);
                if (hlsList.Success && method is "GET" or "HEAD")
                {
                    await ServeHlsPlaylistAsync(s, hlsList.Groups[1].Value, query, ct);
                    return;
                }
                var hlsSeg = HlsSegRx().Match(path);
                if (hlsSeg.Success && method is "GET" or "HEAD")
                {
                    await ServeHlsSegmentAsync(s, method, hlsSeg.Groups[1].Value, hlsSeg.Groups[2].Value, ct);
                    return;
                }
                if (method == "GET" && path == "/api/tvinfo")
                {
                    // a app da TV envia o espaço do armazenamento interno (bytes)
                    var qi = System.Web.HttpUtility.ParseQueryString(query);
                    if (long.TryParse(qi["total"], out var total) && long.TryParse(qi["free"], out var free) && total > 0)
                    {
                        TvStorage = (total, free);
                        Log.Write($"TV: {free / 1073741824.0:0.0} GB livres de {total / 1073741824.0:0.0} GB");
                    }
                    await SendAsync(s, 200, "application/json", "{\"ok\":true}");
                    return;
                }
                if (method == "GET" && path == "/api/ping")
                {
                    await SendAsync(s, 200, "application/json", "{\"app\":\"mysamsung-manager\",\"ok\":true}");
                    return;
                }
                if (method == "GET" && path == "/player/youtube")
                {
                    var v = System.Web.HttpUtility.ParseQueryString(query)["v"] ?? "";
                    if (!YtIdRx().IsMatch(v)) { await SendAsync(s, 400, "text/plain", "id inválido"); return; }
                    await SendAsync(s, 200, "text/html; charset=utf-8", YouTubePlayerPage.Replace("{{ID}}", v));
                    return;
                }
                await SendAsync(s, 404, "text/plain", "não encontrado");
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            catch (Exception ex) { Log.Write("servidor: " + ex); }
        }
    }

    // ---------------- conversão em HLS (o que a TV usa) ----------------

    private sealed class HlsSession
    {
        public required string Key;     // "link|nonce": a TV repete o mesmo endereço ao recarregar a lista
        public required string Sid;
        public required string LinkId;
        public required string Dir;
        public Process? Proc;
        public long LastTicks = DateTime.UtcNow.Ticks;
        public Task? Starting;
    }

    private readonly object _hlsGate = new();
    private readonly Dictionary<string, HlsSession> _hls = new();
    private Timer? _hlsJanitor;

    /// <summary>
    /// GET /stream/{id}.m3u8?t=segundos&amp;s=nonce → lista HLS do vídeo convertido a partir de t.
    /// Um nonce novo (a TV gera um por "ver"/salto) = nova conversão; o mesmo nonce = a mesma (recargas da lista).
    /// </summary>
    private async Task ServeHlsPlaylistAsync(NetworkStream s, string linkId, string query, CancellationToken ct)
    {
        var link = _store.Get(linkId);
        if (link == null || !FfmpegTools.Available) { await SendAsync(s, 404, "text/plain", "não encontrado"); return; }
        var q = System.Web.HttpUtility.ParseQueryString(query);
        double.TryParse(q["t"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var start);
        var key = linkId + "|" + (q["s"] ?? "0");

        HlsSession session;
        List<HlsSession> old = [];
        lock (_hlsGate)
        {
            _hlsJanitor ??= new Timer(_ => CleanupHls(TimeSpan.FromSeconds(40)), null, 10_000, 10_000);
            if (!_hls.TryGetValue(key, out session!))
            {
                // um salto/novo "ver" deste link substitui as conversões anteriores dele
                old = _hls.Values.Where(x => x.LinkId == linkId).ToList();
                foreach (var o in old) _hls.Remove(o.Key);
                var sid = Guid.NewGuid().ToString("N")[..10];
                var dir = Path.Combine(Path.GetTempPath(), "mysamsung-hls", sid);
                Directory.CreateDirectory(dir);
                session = new HlsSession { Key = key, Sid = sid, LinkId = linkId, Dir = dir };
                var sess = session;
                session.Starting = Task.Run(async () => sess.Proc = await FfmpegTools.StartConversionAsync(link.Url, start, sess.Dir));
                _hls[key] = session;
            }
            session.LastTicks = DateTime.UtcNow.Ticks;
        }
        foreach (var o in old) StopSession(o);

        // espera pelos primeiros segmentos (o leitor da TV quer uma lista com conteúdo)
        var file = Path.Combine(session.Dir, "index.m3u8");
        var until = DateTime.UtcNow.AddSeconds(25);
        string? text = null;
        while (DateTime.UtcNow < until)
        {
            if (session.Starting is { IsCompleted: true } && session.Proc is { HasExited: true } && !File.Exists(file)) break;
            try
            {
                if (File.Exists(file))
                {
                    text = await File.ReadAllTextAsync(file, ct);
                    if (CountSegments(text) >= 2 || text.Contains("#EXT-X-ENDLIST")) break;
                }
            }
            catch (IOException) { } // o ffmpeg está a escrever a lista
            await Task.Delay(250, ct);
        }
        if (text == null || CountSegments(text) == 0)
        {
            await SendAsync(s, 502, "text/plain", "a conversão não arrancou");
            return;
        }

        // segmentos com caminho absoluto para a sessão
        var sb = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            var l = line.TrimEnd('\r');
            sb.Append(l.Length > 0 && !l.StartsWith('#') ? $"/hls/{session.Sid}/{l}" : l).Append('\n');
        }
        await SendAsync(s, 200, "application/vnd.apple.mpegurl", sb.ToString());
    }

    private static int CountSegments(string m3u8) => m3u8.Split('\n').Count(l => l.StartsWith("#EXTINF"));

    private async Task ServeHlsSegmentAsync(NetworkStream s, string method, string sid, string name, CancellationToken ct)
    {
        HlsSession? session;
        lock (_hlsGate) session = _hls.Values.FirstOrDefault(x => x.Sid == sid);
        var file = session == null ? null : Path.Combine(session.Dir, name);
        if (session == null || !File.Exists(file)) { await SendAsync(s, 404, "text/plain", "não encontrado"); return; }
        session.LastTicks = DateTime.UtcNow.Ticks;
        var bytes = await File.ReadAllBytesAsync(file!, ct);
        var header = $"HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nContent-Length: {bytes.Length}\r\n" +
                     "Access-Control-Allow-Origin: *\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
        if (method != "HEAD") await s.WriteAsync(bytes, ct);
    }

    private void CleanupHls(TimeSpan idle)
    {
        List<HlsSession> dead;
        lock (_hlsGate)
        {
            dead = _hls.Values.Where(x => DateTime.UtcNow - new DateTime(Interlocked.Read(ref x.LastTicks), DateTimeKind.Utc) > idle).ToList();
            foreach (var d in dead) _hls.Remove(d.Key);
        }
        foreach (var d in dead) StopSession(d);
    }

    private static void StopSession(HlsSession x)
    {
        _ = Task.Run(async () =>
        {
            try { if (x.Starting != null) await x.Starting; } catch { }
            try { if (x.Proc is { HasExited: false }) x.Proc.Kill(true); } catch { }
            await Task.Delay(500);
            try { Directory.Delete(x.Dir, true); } catch { }
            Log.Write($"conversão HLS {x.Sid} terminada");
        });
    }

    /// <summary>
    /// GET /stream/{id}.mp4?t=segundos → o vídeo convertido para H.264/AAC em tempo real (MP4 fragmentado).
    /// Um ffmpeg por pedido; termina quando a TV fecha a ligação (sair, ou saltar para outro instante).
    /// </summary>
    private async Task StreamConvertedAsync(NetworkStream s, string method, string id, string query, CancellationToken ct)
    {
        var link = _store.Get(id);
        if (link == null) { await SendAsync(s, 404, "text/plain", "não encontrado"); return; }
        if (!FfmpegTools.Available) { await SendAsync(s, 404, "text/plain", "falta o ffmpeg"); return; }

        double.TryParse(System.Web.HttpUtility.ParseQueryString(query)["t"], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var start);

        const string header = "HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\nAccess-Control-Allow-Origin: *\r\n" +
                              "Cache-Control: no-store\r\nAccept-Ranges: none\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
        if (method == "HEAD") return;

        using var p = await FfmpegTools.StartConversionAsync(link.Url, start);
        try
        {
            var stdout = p.StandardOutput.BaseStream;
            var buf = new byte[256 * 1024];
            int n;
            while ((n = await stdout.ReadAsync(buf, ct)) > 0)
                await s.WriteAsync(buf.AsMemory(0, n), ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            try { if (!p.HasExited) p.Kill(true); } catch { }
            Log.Write($"conversão de {id} terminou");
        }
    }

    private static async Task SendAsync(NetworkStream s, int code, string type, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var reason = code switch { 200 => "OK", 204 => "No Content", 400 => "Bad Request", 404 => "Not Found", _ => "OK" };
        var header =
            $"HTTP/1.1 {code} {reason}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\n" +
            "Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, POST, DELETE, OPTIONS\r\n" +
            "Access-Control-Allow-Headers: Content-Type\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(header));
        await s.WriteAsync(bytes);
    }

    private static async Task<(string? Method, string Path, string Query)> ReadRequestAsync(NetworkStream s, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(10));
        var buf = new byte[16 * 1024];
        int total = 0;
        while (total < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(total), t.Token);
            if (n == 0) return (null, "", "");
            total += n;
            var text = Encoding.ASCII.GetString(buf, 0, total);
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) continue;
            var first = text[..text.IndexOf("\r\n", StringComparison.Ordinal)].Split(' ');
            if (first.Length < 2) return (null, "", "");
            var target = first[1];
            int q = target.IndexOf('?');
            return (first[0].ToUpperInvariant(), q < 0 ? target : target[..q], q < 0 ? "" : target[q..]);
        }
        return (null, "", "");
    }

    public void Dispose()
    {
        _cts.Cancel();
        _hlsJanitor?.Dispose();
        CleanupHls(TimeSpan.Zero - TimeSpan.FromSeconds(1)); // pára todas as conversões
        try { Directory.Delete(Path.Combine(Path.GetTempPath(), "mysamsung-hls"), true); } catch { }
        try { _listener?.Stop(); } catch { }
    }

    [GeneratedRegex(@"^/api/links/([A-Za-z0-9]{1,32})(?:/delete)?$")] private static partial Regex DeleteRx();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")] private static partial Regex YtIdRx();
    [GeneratedRegex(@"^/stream/([A-Za-z0-9]{1,32})\.mp4$")] private static partial Regex StreamRx();
    [GeneratedRegex(@"^/stream/([A-Za-z0-9]{1,32})\.m3u8$")] private static partial Regex HlsListRx();
    [GeneratedRegex(@"^/hls/([a-f0-9]{10})/(seg\d{5}\.ts)$")] private static partial Regex HlsSegRx();

    /// <summary>
    /// Leitor do YouTube (IFrame API) sem controlos próprios: a app da TV desenha os controlos e manda
    /// comandos por postMessage ({cmd:"play"|"pause"|"toggle"|"seek", t}); a página responde com o estado e o tempo.
    /// </summary>
    private const string YouTubePlayerPage = """
<!DOCTYPE html>
<html><head><meta charset="utf-8"><title>mysamsung</title>
<style>html,body{margin:0;width:100%;height:100%;background:#000;overflow:hidden}#p{width:100%;height:100%}</style>
</head><body><div id="p"></div>
<script>
var player = null;
function post(type, data) { try { parent.postMessage({ src: 'mysamsung-yt', type: type, data: data }, '*'); } catch (e) { } }
function onYouTubeIframeAPIReady() {
  player = new YT.Player('p', {
    width: '100%', height: '100%', videoId: '{{ID}}',
    playerVars: { autoplay: 1, controls: 0, rel: 0, modestbranding: 1, playsinline: 1, iv_load_policy: 3, fs: 0, disablekb: 1 },
    events: {
      onReady: function (e) { e.target.playVideo(); post('ready', { title: (e.target.getVideoData() || {}).title }); },
      onStateChange: function (e) { post('state', e.data); },
      onError: function (e) { post('error', e.data); }
    }
  });
}
setInterval(function () {
  if (player && player.getCurrentTime) post('time', { t: player.getCurrentTime() || 0, d: player.getDuration() || 0 });
}, 500);
window.addEventListener('message', function (e) {
  var m = e.data || {};
  if (!player || !player.playVideo) return;
  if (m.cmd === 'play') player.playVideo();
  else if (m.cmd === 'pause') player.pauseVideo();
  else if (m.cmd === 'toggle') { if (player.getPlayerState() === 1) player.pauseVideo(); else player.playVideo(); }
  else if (m.cmd === 'seek') player.seekTo(Math.max(0, m.t), true);
});
</script>
<script src="https://www.youtube.com/iframe_api"></script>
</body></html>
""";
}
