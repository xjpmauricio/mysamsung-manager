using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MySamsungManager;

/// <summary>
/// Imagens dos filmes da pasta Movies do disco ligado à TV.
/// A TV não consegue copiar um frame de vídeo (o hardware desenha-o por cima da página), por isso o PC faz a imagem
/// com o ffmpeg, sem copiar o filme: pede à TV só os bocados de que precisa (GET /api/links → "reads"; a TV manda-os em
/// POST /api/diskbytes), reconstrói o ficheiro com o resto a zeros e tira um keyframe a ~12% do filme.
///   MKV: cabeçalho (até ao primeiro Cluster) + 24 MB a meio → o ffmpeg ressincroniza no primeiro Cluster.
///   MP4: caixas do topo até à "moov" (índice) → posição exata de um keyframe → só esse frame.
/// As imagens ficam em %LOCALAPPDATA%\MySamsungManager\diskthumbs; a TV descarrega-as para a pen (GET /diskthumbs/{id}.jpg).
/// </summary>
public sealed class DiskThumbs
{
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MySamsungManager", "diskthumbs");
    private const long MB = 1 << 20;
    private const double At = 0.12;          // ponto do filme (fração da duração / do tamanho)
    private const long TvLimit = int.MaxValue; // a TV (Tizen 4) não lê para lá dos 2 GB de um ficheiro

    private readonly object _gate = new();
    private readonly Queue<(string Id, long Size, string Ext)> _todo = new();
    private readonly HashSet<string> _queued = new();
    private readonly Dictionary<string, DateTime> _later = new();   // filmes que a TV não conseguiu ler: só depois desta hora
    private Job? _job;

    public event Action? Changed;

    private sealed class Job(string id, long size, string ext)
    {
        public string Id = id; public long Size = size; public string Ext = ext;
        public readonly SortedDictionary<long, byte[]> Pieces = new();
        public List<(long Off, long Len)> Want = new();
        public int Stage, Tries;
        public DateTime Touched = DateTime.UtcNow;
    }

    public DiskThumbs() { Directory.CreateDirectory(Dir); }

    public static string FileFor(string id) => Path.Combine(Dir, id + ".jpg");
    public static bool Has(string id) => File.Exists(FileFor(id));
    private static string FailFile(string id) => Path.Combine(Dir, id + ".fail");

    /// <summary>
    /// A TV mudou os ids dos filmes (antigo → novo: deixaram de ter o nome do disco). As imagens já feitas passam
    /// para os ids novos, em vez de se voltarem a fazer.
    /// </summary>
    public static void Rename(IReadOnlyDictionary<string, string>? map)
    {
        if (map == null) return;
        foreach (var (oldId, newId) in map)
        {
            if (!SafeId(oldId) || !SafeId(newId)) continue;
            try { if (Has(oldId) && !Has(newId)) File.Move(FileFor(oldId), FileFor(newId)); }
            catch (Exception ex) { Log.Write($"imagem {oldId} → {newId}: {ex.Message}"); }
        }
    }
    private static bool SafeId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 32 && id.All(char.IsAsciiLetterOrDigit);

    /// <summary>Filmes do disco que a TV mostra: os que ainda não têm imagem entram na fila.</summary>
    public void Consider(IEnumerable<TvItem> items)
    {
        lock (_gate)
        {
            foreach (var it in items)
            {
                if (!it.Disk || it.Size <= 0 || string.IsNullOrEmpty(it.Ext) || Has(it.Id) || _queued.Contains(it.Id)) continue;
                var ext = it.Ext.ToLowerInvariant();
                if (ext is not ("mkv" or "mp4" or "m4v" or "mov" or "webm")) continue;
                // já falhou: tenta outra vez só passado um dia
                if (File.Exists(FailFile(it.Id)) && DateTime.UtcNow - File.GetLastWriteTimeUtc(FailFile(it.Id)) < TimeSpan.FromDays(1)) continue;
                _queued.Add(it.Id);
                // filme em partes (descarregado pela TV): a imagem sai da 1.ª parte, que é um MKV completo
                _todo.Enqueue((it.Id, it.ReadSize is > 0 ? it.ReadSize.Value : it.Size, ext));
            }
            NextJob();
        }
    }

    private void NextJob()
    {
        // um filme de cada vez; um trabalho parado (TV desligada a meio) é largado ao fim de 2 minutos
        if (_job != null && DateTime.UtcNow - _job.Touched < TimeSpan.FromMinutes(2)) return;
        if (_job != null) { _queued.Remove(_job.Id); _job = null; }
        for (int left = _todo.Count; left > 0; left--)
        {
            var (id, size, ext) = _todo.Dequeue();
            if (Has(id)) { _queued.Remove(id); continue; }
            if (_later.TryGetValue(id, out var when) && when > DateTime.UtcNow) { _todo.Enqueue((id, size, ext)); continue; }
            _job = new Job(id, size, ext);
            if (ext is "mkv" or "webm") _job.Want = [(0, Math.Min(size, 2 * MB))];
            else _job.Want = [(0, Math.Min(size, MB))];
            return;
        }
    }

    /// <summary>Para o /api/links: bocados que a TV tem de ler agora ({id, off, len}).</summary>
    public object[] Reads()
    {
        lock (_gate)
        {
            NextJob();
            if (_job == null) return [];
            var j = _job;
            return j.Want.Where(w => !Covered(j, w.Off, w.Len)).Select(w => (object)new { id = j.Id, off = w.Off, len = w.Len }).ToArray();
        }
    }

    /// <summary>Um bocado lido pela TV (base64).</summary>
    public void Piece(string id, long off, string base64)
    {
        if (off < 0) { Skip(id); return; }
        byte[] data;
        try { data = Convert.FromBase64String(base64.Trim()); } catch { return; }
        Job? ready = null;
        lock (_gate)
        {
            if (_job == null || _job.Id != id || data.Length == 0) return;
            _job.Pieces[off] = data;
            _job.Touched = DateTime.UtcNow;
            if (_job.Want.All(w => Covered(_job, w.Off, w.Len))) ready = _job;
        }
        if (ready != null) Task.Run(() => Advance(ready));
    }

    /// <summary>A TV não conseguiu ler o filme agora (p.ex. está a dar): passa ao seguinte e volta a este no fim da fila.</summary>
    private void Skip(string id)
    {
        lock (_gate)
        {
            if (_job == null || _job.Id != id) return;
            _todo.Enqueue((_job.Id, _job.Size, _job.Ext));
            _later[id] = DateTime.UtcNow.AddMinutes(5);
            _job = null;
            NextJob();
        }
    }

    // ---------- bocados recebidos ----------

    private static bool Covered(Job j, long off, long len) => Read(j, off, len) != null;

    /// <summary>Bytes [off, off+len) se já os tivermos todos (os bocados podem vir partidos em vários pedidos).</summary>
    private static byte[]? Read(Job j, long off, long len)
    {
        if (len <= 0) return [];
        var res = new byte[len];
        long pos = off, end = off + len;
        while (pos < end)
        {
            bool found = false;
            foreach (var (po, pd) in j.Pieces)
            {
                if (po <= pos && po + pd.Length > pos)
                {
                    long n = Math.Min(end, po + pd.Length) - pos;
                    Array.Copy(pd, pos - po, res, pos - off, n);
                    pos += n; found = true; break;
                }
            }
            if (!found) return null;
        }
        return res;
    }

    // ---------- passos ----------

    private void Advance(Job j)
    {
        List<(long, long)>? want = null;
        bool done = false, failed = false;
        try
        {
            if (j.Ext is "mkv" or "webm") (want, done, failed) = StepMkv(j);
            else (want, done, failed) = StepMp4(j);
        }
        catch (Exception ex) { Log.Write($"imagem do disco {j.Id}: {ex.Message}"); failed = true; }
        lock (_gate)
        {
            if (_job != j) return;
            if (want != null && !done && !failed && ++j.Stage < 12) { j.Want = want; j.Touched = DateTime.UtcNow; return; }
            if (!done) { try { File.WriteAllText(FailFile(j.Id), ""); } catch { } Log.Write($"imagem do disco {j.Id}: não deu"); }
            else Log.Write($"imagem do disco {j.Id}: feita");
            _queued.Remove(j.Id);
            _job = null;
            NextJob();
        }
        if (done) Changed?.Invoke();
    }

    private (List<(long, long)>?, bool, bool) StepMkv(Job j)
    {
        var head = j.Pieces.TryGetValue(0, out var h) ? h : null;
        if (head == null) return (null, false, true);
        int cl = IndexOf(head, [0x1F, 0x43, 0xB6, 0x75]);
        if (cl < 0) return (null, false, true);
        // tentativas: 12% e, se não sair imagem, 30%
        double frac = j.Tries == 0 ? At : 0.30;
        long off = MkvOffset(j, frac), len = Math.Min(24 * MB, j.Size - off);
        var chunk = Read(j, off, len);
        if (chunk == null) return ([(0, head.Length), (off, len)], false, false);
        var tmp = Path.Combine(Path.GetTempPath(), "mysamsung-" + j.Id + ".mkv");
        try
        {
            using (var f = File.Create(tmp)) { f.Write(head, 0, cl); f.Write(chunk); }
            if (Ffmpeg(tmp, null, j.Id)) return (null, true, false);
        }
        finally { try { File.Delete(tmp); } catch { } }
        if (j.Tries++ == 0)
        {
            j.Pieces.Remove(off);
            long o2 = MkvOffset(j, 0.30);
            if (o2 != off) return ([(0, head.Length), (o2, Math.Min(24 * MB, j.Size - o2))], false, false);
        }
        return (null, false, true);
    }

    /// <summary>Onde ler o bocado do meio: a fração pedida, mas sempre antes dos 2 GB (limite da TV).</summary>
    private static long MkvOffset(Job j, double frac) => Math.Max(0, Math.Min((long)(j.Size * frac), TvLimit - 24 * MB - 1));

    private (List<(long, long)>?, bool, bool) StepMp4(Job j)
    {
        // 1) caixas do topo, até encontrar a "moov"
        long pos = 0;
        while (pos + 8 <= j.Size)
        {
            if (pos >= TvLimit) return (null, false, true);
            var hd = Read(j, pos, Math.Min(16, j.Size - pos));
            if (hd == null) return ([(pos, Math.Min(16, j.Size - pos))], false, false);
            long n = BinaryPrimitives.ReadUInt32BigEndian(hd);
            string type = Encoding.ASCII.GetString(hd, 4, 4);
            if (n == 1 && hd.Length >= 16) n = (long)BinaryPrimitives.ReadUInt64BigEndian(hd.AsSpan(8));
            else if (n == 0) n = j.Size - pos;
            if (n < 8) return (null, false, true);
            if (type == "moov")
            {
                if (n > 96 * MB || pos + n > TvLimit) return (null, false, true);
                var moov = Read(j, pos, n);
                if (moov == null) return ([(pos, n)], false, false);
                // 2) keyframe a ~12% e onde está no ficheiro
                var kf = Mp4Index.KeyFrame(moov[8..], At);
                if (kf == null) return (null, false, true);
                var (t, off, size, poff, psize) = kf.Value;
                if (off + size > TvLimit) return (null, false, true);
                if (Read(j, off, size) == null || Read(j, poff, psize) == null) return ([(pos, n), (off, size), (poff, psize)], false, false);
                // 3) ficheiro esparso com o início, a moov e esse frame; o resto fica a zeros (não ocupa disco)
                var tmp = Path.Combine(Path.GetTempPath(), "mysamsung-" + j.Id + "." + j.Ext);
                try
                {
                    using (var f = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite))
                    {
                        MakeSparse(f.SafeFileHandle);
                        f.SetLength(j.Size);
                        foreach (var (po, pd) in j.Pieces) { f.Position = po; f.Write(pd); }
                    }
                    bool ok = Ffmpeg(tmp, t, j.Id);
                    return (null, ok, !ok);
                }
                finally { try { File.Delete(tmp); } catch { } }
            }
            pos += n;
        }
        return (null, false, true);
    }

    /// <summary>Um keyframe do ficheiro → JPEG 480 px. seek: segundo do keyframe (MP4); null = o primeiro keyframe que aparecer (MKV).</summary>
    private static bool Ffmpeg(string input, double? seek, string id)
    {
        var outFile = FileFor(id) + ".tmp.jpg";
        var args = new List<string> { "-v", "error", "-y" };
        // MP4: tempos tal como estão no índice (sem a "edit list", que os desloca e fazia saltar para um keyframe que não temos)
        if (seek != null) args.AddRange(["-ignore_editlist", "1", "-ss", seek.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "-noaccurate_seek"]);
        args.AddRange(["-skip_frame", "nokey", "-i", input, "-map", "0:v:0", "-an", "-sn", "-frames:v", "1",
                       "-vf", "scale=480:-2:flags=bicubic,format=yuvj420p", "-q:v", "4", outFile]);
        try
        {
            var (code, _, err) = FfmpegTools.RunAsync(args, TimeSpan.FromSeconds(60), CancellationToken.None).GetAwaiter().GetResult();
            if (code != 0 || !File.Exists(outFile) || new FileInfo(outFile).Length < 2000)
            {
                Log.Write($"imagem do disco {id}: ffmpeg {code} {err.Split('\n').LastOrDefault(x => x.Trim().Length > 0)}");
                try { File.Delete(outFile); } catch { }
                return false;
            }
            File.Move(outFile, FileFor(id), true);
            return true;
        }
        catch (Exception ex) { Log.Write($"imagem do disco {id}: {ex.Message}"); return false; }
    }

    private static int IndexOf(byte[] b, byte[] p)
    {
        for (int i = 0; i + p.Length <= b.Length; i++)
        {
            int k = 0;
            while (k < p.Length && b[i + k] == p[k]) k++;
            if (k == p.Length) return i;
        }
        return -1;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, int inSize, IntPtr outBuf, int outSize, out int ret, IntPtr ov);
    private static void MakeSparse(SafeFileHandle h) => DeviceIoControl(h, 0x000900C4 /* FSCTL_SET_SPARSE */, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
}

/// <summary>Leitura mínima do índice de um MP4 (moov): onde está um keyframe perto de um ponto do filme.</summary>
internal static class Mp4Index
{
    private static IEnumerable<(string Type, int Start, int End)> Boxes(ReadOnlySpan<byte> b, int s, int e)
    {
        var list = new List<(string, int, int)>();
        while (s + 8 <= e)
        {
            long n = BinaryPrimitives.ReadUInt32BigEndian(b[s..]);
            string t = Encoding.ASCII.GetString(b.Slice(s + 4, 4));
            int h = 8;
            if (n == 1) { n = (long)BinaryPrimitives.ReadUInt64BigEndian(b[(s + 8)..]); h = 16; }
            if (n == 0) n = e - s;
            if (n < h || s + n > e) break;
            list.Add((t, s + h, (int)(s + n)));
            s += (int)n;
        }
        return list;
    }

    private static (int, int)? Find(ReadOnlySpan<byte> b, int s, int e, params string[] path)
    {
        foreach (var (t, a, z) in Boxes(b, s, e))
            if (t == path[0]) return path.Length == 1 ? (a, z) : Find(b, a, z, path[1..]);
        return null;
    }

    /// <summary>(segundo, posição no ficheiro, tamanho) do keyframe de vídeo ≤ frac da duração, e posição/tamanho do keyframe anterior.</summary>
    public static (double Time, long Off, long Size, long PrevOff, long PrevSize)? KeyFrame(byte[] arr, double frac)
    {
        ReadOnlySpan<byte> m = arr;
        foreach (var (type, a, z) in Boxes(m, 0, m.Length))
        {
            if (type != "trak") continue;
            var hd = Find(m, a, z, "mdia", "hdlr");
            if (hd == null || Encoding.ASCII.GetString(m.Slice(hd.Value.Item1 + 8, 4)) != "vide") continue;
            var md = Find(m, a, z, "mdia", "mdhd")!.Value;
            long ts, dur;
            if (m[md.Item1] == 1) { ts = BinaryPrimitives.ReadUInt32BigEndian(m[(md.Item1 + 20)..]); dur = (long)BinaryPrimitives.ReadUInt64BigEndian(m[(md.Item1 + 24)..]); }
            else { ts = BinaryPrimitives.ReadUInt32BigEndian(m[(md.Item1 + 12)..]); dur = BinaryPrimitives.ReadUInt32BigEndian(m[(md.Item1 + 16)..]); }
            var stbl = Find(m, a, z, "mdia", "minf", "stbl");
            if (stbl == null || ts == 0) return null;
            var tb = new Dictionary<string, int>();
            foreach (var (t2, a2, _) in Boxes(m, stbl.Value.Item1, stbl.Value.Item2)) tb[t2] = a2;
            if (!tb.TryGetValue("stts", out var stts) || !tb.TryGetValue("stsz", out var stsz) || !tb.TryGetValue("stsc", out var stsc)) return null;
            uint U(int p) => BinaryPrimitives.ReadUInt32BigEndian(arr.AsSpan(p));

            // amostra no ponto pedido (stts: [quantas, duração])
            long target = (long)(dur * frac), t = 0, i = 0, tgt = 0;
            int nStts = (int)U(stts + 4);
            for (int e = 0; e < nStts; e++)
            {
                long c = U(stts + 8 + e * 8), d = U(stts + 12 + e * 8);
                if (d > 0 && t + c * d > target) { tgt = i + (target - t) / d; break; }
                t += c * d; i += c; tgt = i - 1;
            }
            // keyframe ≤ essa amostra (stss; sem stss todas são keyframes)
            long k = tgt, kPrev = -1;
            if (tb.TryGetValue("stss", out var stss))
            {
                int n = (int)U(stss + 4); k = U(stss + 8) - 1;
                for (int e = 0; e < n; e++) { long x = U(stss + 8 + e * 4) - 1; if (x <= tgt) { if (e > 0) kPrev = k; k = x; } else break; }
            }
            // tempo do keyframe
            double kt = 0; t = 0; i = 0;
            for (int e = 0; e < nStts; e++)
            {
                long c = U(stts + 8 + e * 8), d = U(stts + 12 + e * 8);
                if (k < i + c) { kt = (t + (k - i) * d) / (double)ts; break; }
                t += c * d; i += c;
            }
            // tamanho de cada amostra
            long fixedSize = U(stsz + 4);
            long SizeOf(long s) => fixedSize != 0 ? fixedSize : U(stsz + 12 + (int)s * 4);
            // posições dos "chunks" (stco ou co64)
            bool co64 = !tb.TryGetValue("stco", out var co) && tb.TryGetValue("co64", out co);
            if (co == 0) return null;
            int nCo = (int)U(co + 4);
            long ChunkOff(long c) => co64 ? (long)BinaryPrimitives.ReadUInt64BigEndian(arr.AsSpan(co + 8 + (int)c * 8)) : U(co + 8 + (int)c * 4);
            // onde está a amostra s no ficheiro (stsc: [primeiro chunk, amostras por chunk, ...])
            int nSc = (int)U(stsc + 4);
            (long Off, long Size)? Where(long s)
            {
                long s0 = 0;
                for (int e = 0; e < nSc; e++)
                {
                    long first = U(stsc + 8 + e * 12), per = U(stsc + 12 + e * 12);
                    long last = e + 1 < nSc ? U(stsc + 8 + (e + 1) * 12) - 1 : nCo;
                    long cnt = (last - first + 1) * per;
                    if (per > 0 && s < s0 + cnt)
                    {
                        long ch = first - 1 + (s - s0) / per, f = s0 + (s - s0) / per * per;
                        long off = ChunkOff(ch);
                        for (long x = f; x < s; x++) off += SizeOf(x);
                        return (off, SizeOf(s));
                    }
                    s0 += cnt;
                }
                return null;
            }
            var cur = Where(k);
            if (cur == null) return null;
            // e o keyframe anterior: com frames B o ffmpeg pode saltar para esse
            var prev = kPrev >= 0 ? Where(kPrev) : null;
            return (kt, cur.Value.Off, cur.Value.Size, prev?.Off ?? cur.Value.Off, prev?.Size ?? cur.Value.Size);
        }
        return null;
    }
}
