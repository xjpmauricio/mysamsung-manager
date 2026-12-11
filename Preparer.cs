using System.IO;
using System.Threading.Channels;

namespace MySamsungManager;

/// <summary>
/// Fila que prepara, um de cada vez, o MP4 de cada vídeo enviado (em %LOCALAPPDATA%\MySamsungManager\files).
/// Quando fica pronto, a app da TV descarrega-o para a pen USB; depois de a TV o ter, o ficheiro do PC é apagado.
/// </summary>
public sealed class Preparer : IDisposable
{
    public static readonly string FilesDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MySamsungManager", "files");

    private readonly LinkStore _store;
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private string? _currentId;
    private CancellationTokenSource? _currentCts;

    public Preparer(LinkStore store)
    {
        _store = store;
        Directory.CreateDirectory(FilesDir);
        _store.Removed += OnRemoved;
        _ = Task.Run(WorkLoopAsync);
    }

    /// <summary>O ficheiro que a TV descarrega: a cópia preparada, ou o próprio ficheiro do PC.</summary>
    public static string FileFor(VideoLink l) => l.DirectPath ?? (l.Parts is { Count: > 0 } ? PartFile(l.Id, 0) : Path.Combine(FilesDir, l.Id + "." + l.Ext));
    public static string PartFile(string id, int n) => Path.Combine(FilesDir, $"{id}.p{n:00}.mkv");
    public static string SubFile(string id, int n) => Path.Combine(FilesDir, $"{id}.s{n}.srt");

    /// <summary>Apaga tudo o que foi preparado para este vídeo (cópia e legendas). Nunca o ficheiro original do PC.</summary>
    private static void DeletePrepared(string id)
    {
        try { foreach (var f in Directory.GetFiles(FilesDir, id + ".*")) TryDelete(f); } catch { }
    }

    public void Enqueue(string id) => _queue.Writer.TryWrite(id);

    /// <summary>No arranque: volta a pôr na fila o que não acabou; apaga ficheiros órfãos.</summary>
    public void Resume()
    {
        var links = _store.All;
        foreach (var l in links)
        {
            if (l.Status == LinkStatus.OnTv)
            {
                DeletePrepared(l.Id);
                if (l.ThumbAtSec <= 0) _ = RefreshThumbAsync(l, fromUrl: true); // imagem do meio do vídeo, a partir do link
                continue;
            }
            // preparados antes das partes: com mais de 2 GB a TV não os consegue gravar — prepara outra vez
            bool needsParts = l.SizeBytes > FfmpegTools.MaxPartBytes && l.Parts is not { Count: > 0 };
            if (l.Status == LinkStatus.Ready && File.Exists(FileFor(l)) && !needsParts)
            {
                // vídeos preparados antes desta versão: imagem nova, tirada do meio do vídeo
                if (l.ThumbAtSec <= 0) _ = RefreshThumbAsync(l);
                continue;
            }
            if (l.Status == LinkStatus.Failed) continue;
            _store.Modify(l.Id, x => x with { Status = LinkStatus.Preparing, Progress = 0, Error = null });
            Enqueue(l.Id);
        }
        var ids = links.Select(l => l.Id).ToHashSet();
        foreach (var f in Directory.GetFiles(FilesDir))
            if (!ids.Contains(Path.GetFileName(f).Split('.')[0])) TryDelete(f);
    }

    private async Task RefreshThumbAsync(VideoLink l, bool fromUrl = false)
    {
        var thumb = await FfmpegTools.ThumbnailAsync(fromUrl ? l.Url : FileFor(l), l.DurationSec, CancellationToken.None);
        if (thumb != null)
            _store.Modify(l.Id, x => x with { Thumbnail = thumb, ThumbAtSec = FfmpegTools.ThumbnailTime(l.DurationSec) });
    }

    /// <summary>A TV já tem o vídeo na pen: o ficheiro do PC deixa de ser preciso.</summary>
    public void Delivered(string id) => DeletePrepared(id);

    private async Task WorkLoopAsync()
    {
        await foreach (var id in _queue.Reader.ReadAllAsync(_cts.Token))
        {
            var link = _store.Get(id);
            if (link == null || link.Status != LinkStatus.Preparing) continue;
            DeletePrepared(id); // restos de uma tentativa anterior
            var final = Path.Combine(FilesDir, id + ".mp4");
            var tmp = final + ".part";
            using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            lock (_gate) { _currentId = id; _currentCts = jobCts; }
            try
            {
                var lastReport = DateTime.MinValue;
                var r = await FfmpegTools.PrepareAsync(link, tmp, p =>
                {
                    if ((DateTime.UtcNow - lastReport).TotalMilliseconds < 700 && p < 1) return;
                    lastReport = DateTime.UtcNow;
                    _store.Modify(id, x => x with { Progress = p }, persist: false);
                }, jobCts.Token);

                if (jobCts.IsCancellationRequested) { DeletePrepared(id); continue; }
                if (!r.Ok)
                {
                    DeletePrepared(id);
                    _store.Modify(id, x => x with { Status = LinkStatus.Failed, Error = r.Error });
                    continue;
                }
                long size;
                if (r.Parts is { Count: > 0 }) { size = r.Parts.Sum(x => x.Bytes); final = link.IsLocal ? link.Url : PartFile(id, 0); }
                else
                {
                    if (r.DirectPath == null) File.Move(tmp, final, true);
                    else final = r.DirectPath;
                    size = new FileInfo(final).Length;
                }
                // imagem do tile tirada do vídeo pronto (ou do original do PC), alguns minutos dentro do vídeo
                var thumb = await FfmpegTools.ThumbnailAsync(final, link.DurationSec, CancellationToken.None);
                _store.Modify(id, x => x with
                {
                    Status = LinkStatus.Ready, Progress = 1, SizeBytes = size, SizeIsEstimate = false, TvProgress = 0,
                    Ext = r.Ext, DirectPath = r.DirectPath, VideoInfo = r.VideoInfo, Audio = r.Audio, Subs = r.Subs, Width = r.Width, Height = r.Height, Parts = r.Parts,
                    Thumbnail = thumb ?? x.Thumbnail, ThumbAtSec = thumb != null ? FfmpegTools.ThumbnailTime(link.DurationSec) : x.ThumbAtSec,
                });
                Log.Write($"pronto {id}: {size / 1048576.0:0} MB");
            }
            catch (Exception ex)
            {
                Log.Write($"preparar {id}: {ex}");
                DeletePrepared(id);
                _store.Modify(id, x => x with { Status = LinkStatus.Failed, Error = ex.Message });
            }
            finally
            {
                lock (_gate) { _currentId = null; _currentCts = null; }
            }
        }
    }

    private void OnRemoved(string id)
    {
        lock (_gate) if (_currentId == id) _currentCts?.Cancel();
        // dá tempo ao ffmpeg de terminar antes de apagar
        _ = Task.Run(async () => { await Task.Delay(1500); DeletePrepared(id); });
    }

    private static void TryDelete(string f) { try { if (File.Exists(f)) File.Delete(f); } catch { } }

    public void Dispose() => _cts.Cancel();
}
