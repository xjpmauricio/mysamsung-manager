using System.Buffers.Binary;

namespace MySamsungManager;

/// <summary>Lê bocados de um ficheiro (por HTTP com Range, ou do disco nos testes).</summary>
public interface IRangeSource
{
    long Length { get; }
    Task<byte[]> ReadAsync(long offset, int count, CancellationToken ct);
}

/// <summary>
/// Uma parte de um MKV grande descarregado pela TV. A TV descarrega os bytes [From, To] do ficheiro original
/// (com Range) e depois escreve <see cref="Head"/> por cima dos primeiros bytes e junta <see cref="Cues"/> no fim:
/// fica um MKV completo (cabeçalho do filme + os clusters desta parte + índice para os saltos), com menos de 2 GB.
/// Os tempos dentro da parte são os do filme (não começam em 0): <see cref="Start"/> é onde a parte começa.
/// </summary>
public sealed record MkvPart(long From, long To, byte[] Head, byte[] Cues, long Bytes, double Start, double Dur)
{
    /// <summary>Bytes descarregados (To − From + 1).</summary>
    public long Range => To - From + 1;
}

public sealed record MkvPlan(List<MkvPart> Parts, double DurationSec);

/// <summary>
/// Planeia como partir um MKV em partes com menos de 2 GB sem o reconverter, lendo do ficheiro remoto só o
/// cabeçalho e o índice (Cues). Cada parte começa num cluster que abre com uma imagem completa (um ponto do índice
/// da faixa de vídeo), para tocar logo sem lixo. O cabeçalho de cada parte é o do filme (EBML, Info, Tracks) com um
/// SeekHead que aponta para o índice da parte, escrito no fim dela.
/// </summary>
public static class MkvSplitter
{
    /// <summary>Tamanho máximo de cada parte (a TV, Tizen 4, não grava ficheiros com 2 GB ou mais).</summary>
    /// <summary>
    /// Tamanho máximo de cada parte (a TV não grava ficheiros de 2 GB ou mais). Para testes:
    /// a variável de ambiente MYSAMSUNG_DL_PART_MB baixa-o (partes pequenas sem precisar de um filme de vários GB).
    /// </summary>
    public static readonly long MaxPartBytes =
        long.TryParse(Environment.GetEnvironmentVariable("MYSAMSUNG_DL_PART_MB"), out var mb) && mb >= 30 ? mb << 20 : 1_900_000_000;

    private const uint IdEbml = 0x1A45DFA3, IdSegment = 0x18538067, IdSeekHead = 0x114D9B74, IdSeek = 0x4DBB, IdSeekId = 0x53AB,
        IdSeekPos = 0x53AC, IdInfo = 0x1549A966, IdTracks = 0x1654AE6B, IdCues = 0x1C53BB6B, IdCluster = 0x1F43B675,
        IdVoid = 0xEC, IdCuePoint = 0xBB, IdCueTime = 0xB3, IdCueTrackPos = 0xB7, IdCueTrack = 0xF7, IdCueClusterPos = 0xF1,
        IdCueRelPos = 0xF0, IdCueDuration = 0xB2, IdCueBlock = 0x5378, IdTimecodeScale = 0x2AD7B1, IdDuration = 0x4489,
        IdTrackEntry = 0xAE, IdTrackNumber = 0xD7, IdTrackType = 0x83;

    private sealed record TrackPos(long Track, long ClusterAbs, long? Rel, long? Dur, long? Block);
    private sealed record CuePoint(long Time, List<TrackPos> Tracks);

    /// <param name="maxPart">tamanho máximo de cada parte (testes usam valores pequenos)</param>
    public static async Task<(MkvPlan? Plan, string? Error)> PlanAsync(IRangeSource src, CancellationToken ct, long maxPart = 0)
    {
        if (maxPart <= 0) maxPart = MaxPartBytes;
        long len = src.Length;
        var head = await src.ReadAsync(0, (int)Math.Min(len, 512 * 1024), ct);
        // EBML + Segment
        if (!ReadElement(head, 0, out var ebml) || ebml.Id != IdEbml) return (null, "Não é um ficheiro MKV.");
        long segPos = ebml.End;
        if (!ReadElement(head, (int)segPos, out var seg) || seg.Id != IdSegment) return (null, "MKV sem Segment.");
        long segData = seg.DataStart;
        byte[] ebmlBytes = head[..(int)segPos];

        // elementos do topo até ao primeiro cluster (Info, Tracks, SeekHead, Cues…)
        long pos = segData, firstCluster = -1, infoPos = -1, tracksPos = -1, cuesPos = -1, seekPos = -1;
        for (int n = 0; n < 400 && pos < len; n++)
        {
            var e = await HeaderAtAsync(src, head, pos, ct);
            if (e == null) return (null, "MKV com um cabeçalho que não consigo ler.");
            if (e.Id == IdCluster) { firstCluster = pos; break; }
            if (e.Id == IdInfo) infoPos = pos;
            else if (e.Id == IdTracks) tracksPos = pos;
            else if (e.Id == IdCues) cuesPos = pos;
            else if (e.Id == IdSeekHead && seekPos < 0) seekPos = pos;
            if (e.Unknown) return (null, "MKV sem tamanhos (gravação em direto): não dá para partir.");
            pos = e.End;
        }
        if (firstCluster < 0 || infoPos < 0 || tracksPos < 0) return (null, "MKV sem os dados do filme no início.");

        // SeekHead: onde está o índice (normalmente no fim do ficheiro)
        if (cuesPos < 0 && seekPos >= 0)
        {
            var sh = await ElementBytesAsync(src, head, seekPos, ct);
            if (sh != null) foreach (var s in Children(sh, Hdr(sh).DataStart, sh.Length))
                if (s.Id == IdSeek)
                {
                    uint id = 0; long p = -1;
                    foreach (var c in Children(sh, s.DataStart, s.End))
                    {
                        if (c.Id == IdSeekId) id = (uint)UInt(sh, c.DataStart, (int)c.Size);
                        else if (c.Id == IdSeekPos) p = UInt(sh, c.DataStart, (int)c.Size);
                    }
                    if (id == IdCues && p >= 0) cuesPos = segData + p;
                }
        }
        if (cuesPos < 0) return (null, "Este MKV não tem índice (Cues): a TV não conseguiria saltar dentro das partes.");

        var info = await ElementBytesAsync(src, head, infoPos, ct);
        var tracks = await ElementBytesAsync(src, head, tracksPos, ct);
        var cues = await ElementBytesAsync(src, head, cuesPos, ct, 64 << 20);
        if (info == null || tracks == null || cues == null) return (null, "Não consegui ler o cabeçalho do MKV.");

        long scale = 1_000_000; double durTicks = 0;
        foreach (var c in Children(info, Hdr(info).DataStart, info.Length))
        {
            if (c.Id == IdTimecodeScale) scale = UInt(info, c.DataStart, (int)c.Size);
            else if (c.Id == IdDuration) durTicks = c.Size == 4 ? BinaryPrimitives.ReadSingleBigEndian(info.AsSpan((int)c.DataStart, 4))
                                                                : BinaryPrimitives.ReadDoubleBigEndian(info.AsSpan((int)c.DataStart, 8));
        }
        double durationSec = durTicks * scale / 1e9;
        long videoTrack = -1;
        foreach (var t in Children(tracks, Hdr(tracks).DataStart, tracks.Length))
        {
            if (t.Id != IdTrackEntry) continue;
            long num = -1, type = 0;
            foreach (var c in Children(tracks, t.DataStart, t.End))
            {
                if (c.Id == IdTrackNumber) num = UInt(tracks, c.DataStart, (int)c.Size);
                else if (c.Id == IdTrackType) type = UInt(tracks, c.DataStart, (int)c.Size);
            }
            if (type == 1 && videoTrack < 0) videoTrack = num;
        }

        // pontos do índice
        var points = new List<CuePoint>();
        foreach (var cp in Children(cues, Hdr(cues).DataStart, cues.Length))
        {
            if (cp.Id != IdCuePoint) continue;
            long time = 0; var tps = new List<TrackPos>();
            foreach (var c in Children(cues, cp.DataStart, cp.End))
            {
                if (c.Id == IdCueTime) time = UInt(cues, c.DataStart, (int)c.Size);
                else if (c.Id == IdCueTrackPos)
                {
                    long tr = 0, cl = -1; long? rel = null, du = null, bl = null;
                    foreach (var x in Children(cues, c.DataStart, c.End))
                    {
                        long v = UInt(cues, x.DataStart, (int)Math.Min(8, x.Size));
                        if (x.Id == IdCueTrack) tr = v; else if (x.Id == IdCueClusterPos) cl = v;
                        else if (x.Id == IdCueRelPos) rel = v; else if (x.Id == IdCueDuration) du = v; else if (x.Id == IdCueBlock) bl = v;
                    }
                    if (cl >= 0) tps.Add(new TrackPos(tr, segData + cl, rel, du, bl));
                }
            }
            if (tps.Count > 0) points.Add(new CuePoint(time, tps));
        }
        if (points.Count == 0) return (null, "O índice (Cues) do MKV está vazio.");
        points.Sort((a, b) => a.Time.CompareTo(b.Time));

        // onde se pode cortar: clusters que começam com uma imagem completa (índice da faixa de vídeo)
        var cutTimes = new SortedDictionary<long, long>(); // posição do cluster → tempo (ticks)
        foreach (var p in points)
            foreach (var tp in p.Tracks)
                if ((videoTrack < 0 || tp.Track == videoTrack) && tp.ClusterAbs > firstCluster && !cutTimes.ContainsKey(tp.ClusterAbs))
                    cutTimes[tp.ClusterAbs] = p.Time;
        var cuts = cutTimes.Keys.ToList();

        // fim dos clusters (o que vem depois — índice, tags — não entra nas partes)
        long lastCluster = Math.Max(firstCluster, points.SelectMany(p => p.Tracks).Max(t => t.ClusterAbs));
        long clustersEnd = lastCluster;
        for (int n = 0; n < 100_000 && clustersEnd < len; n++)
        {
            var e = await HeaderAtAsync(src, null, clustersEnd, ct);
            if (e == null || e.Id != IdCluster) break;
            if (e.Unknown) return (null, "MKV com clusters sem tamanho: não dá para partir.");
            clustersEnd = Math.Min(len, e.End);
        }

        // cabeçalho de uma parte (o tamanho é o mesmo em todas, exceto o preenchimento da 1.ª)
        byte[] info0 = info, tracks0 = tracks;
        int headLen(bool withSeek) => ebmlBytes.Length + 12 + (withSeek ? SeekHeadLen : 0) + info0.Length + tracks0.Length;
        // a 1.ª parte começa no início do ficheiro: o cabeçalho novo tem de caber no lugar do antigo, com o resto
        // preenchido por um elemento Void (no mínimo 9 bytes). Sem espaço para o SeekHead, vai sem ele.
        bool fits(int hl) => hl == firstCluster || firstCluster - hl >= 9;
        bool seekInFirst = fits(headLen(true));
        if (!seekInFirst && !fits(headLen(false))) return (null, "MKV com um cabeçalho invulgar: não dá para partir.");
        int H = headLen(true);

        // escolhe os cortes: a maior parte possível abaixo do limite (cabeçalho + índice incluídos)
        const long cuesRoom = 24 << 20;
        var bounds = new List<long> { firstCluster };
        long start = firstCluster;
        while (start < clustersEnd)
        {
            long room = maxPart - H - cuesRoom;
            if (clustersEnd - start <= room) break;
            long best = -1;
            foreach (var c in cuts) { if (c <= start) continue; if (c - start > room) break; best = c; }
            if (best < 0) return (null, "O MKV tem pontos de corte demasiado afastados para partes de menos de 2 GB.");
            bounds.Add(best);
            start = best;
        }
        bounds.Add(clustersEnd);

        double tickSec = scale / 1e9;
        var parts = new List<MkvPart>();
        for (int k = 0; k + 1 < bounds.Count; k++)
        {
            long bodyStart = bounds[k], bodyEnd = bounds[k + 1];
            bool first = k == 0, withSeek = !first || seekInFirst;
            int hl = headLen(withSeek);
            int pad = first ? (int)(firstCluster - hl) : 0; // a 1.ª parte começa no início do ficheiro original
            int headTotal = hl + pad;
            long bodyLen = bodyEnd - bodyStart;
            long segData2 = ebmlBytes.Length + 12;

            // índice da parte: os pontos dos clusters desta parte, com as posições na parte
            var cueBody = new List<byte>();
            foreach (var p in points)
            {
                var mine = p.Tracks.Where(t => t.ClusterAbs >= bodyStart && t.ClusterAbs < bodyEnd).ToList();
                if (mine.Count == 0) continue;
                var cpBody = new List<byte>();
                cpBody.AddRange(UIntElement(IdCueTime, p.Time));
                foreach (var t in mine)
                {
                    var tb = new List<byte>();
                    tb.AddRange(UIntElement(IdCueTrack, t.Track));
                    tb.AddRange(UIntElement(IdCueClusterPos, t.ClusterAbs - bodyStart + headTotal - segData2));
                    if (t.Rel is long r) tb.AddRange(UIntElement(IdCueRelPos, r));
                    if (t.Dur is long d) tb.AddRange(UIntElement(IdCueDuration, d));
                    if (t.Block is long b) tb.AddRange(UIntElement(IdCueBlock, b));
                    cpBody.AddRange(Element(IdCueTrackPos, tb));
                }
                cueBody.AddRange(Element(IdCuePoint, cpBody));
            }
            byte[] cuesBytes = Element(IdCues, cueBody);
            long total = headTotal + bodyLen + cuesBytes.Length;
            if (total >= 2_000_000_000) return (null, "Uma parte ficava com 2 GB ou mais.");

            var h = new List<byte>(headTotal);
            h.AddRange(ebmlBytes);
            h.AddRange(Id(IdSegment));
            h.AddRange(Size8(total - segData2));
            long infoAt = (withSeek ? SeekHeadLen : 0), tracksAt = infoAt + info0.Length;
            if (withSeek)
            {
                var sb = new List<byte>();
                sb.AddRange(SeekEntry(IdInfo, infoAt));
                sb.AddRange(SeekEntry(IdTracks, tracksAt));
                sb.AddRange(SeekEntry(IdCues, headTotal + bodyLen - segData2));
                h.AddRange(Id(IdSeekHead)); h.AddRange(Size8(sb.Count)); h.AddRange(sb);
            }
            h.AddRange(info0);
            h.AddRange(tracks0);
            if (pad > 0) { h.Add((byte)IdVoid); h.AddRange(Size8(pad - 9)); h.AddRange(new byte[pad - 9]); }
            if (h.Count != headTotal) return (null, "Erro interno ao montar o cabeçalho de uma parte.");

            double startSec = first ? 0 : cutTimes[bodyStart] * tickSec;
            parts.Add(new MkvPart(first ? 0 : bodyStart - headTotal, bodyEnd - 1, [.. h], cuesBytes, total, startSec, 0));
        }
        // duração de cada parte = até ao início da seguinte (a última, até ao fim do filme)
        for (int k = 0; k < parts.Count; k++)
        {
            double end = k + 1 < parts.Count ? parts[k + 1].Start : (durationSec > 0 ? durationSec : parts[k].Start);
            parts[k] = parts[k] with { Dur = Math.Max(0, end - parts[k].Start) };
        }
        // a 1.ª parte com padding precisa de pelo menos 9 bytes (Void com tamanho de 8 bytes)
        if (parts[0].Head.Length != firstCluster) return (null, "Erro interno no cabeçalho da 1.ª parte.");
        return (new MkvPlan(parts, durationSec), null);
    }

    // SeekHead com 3 entradas, sempre do mesmo tamanho (posições em 8 bytes)
    private static readonly int SeekHeadLen = 4 + 8 + 3 * SeekEntry(IdInfo, 0).Length;

    private static byte[] SeekEntry(uint id, long pos)
    {
        var b = new List<byte>();
        var idb = Id(id);
        b.AddRange(Id(IdSeekId)); b.AddRange(Size8(idb.Length)); b.AddRange(idb);
        b.AddRange(Id(IdSeekPos)); b.AddRange(Size8(8)); b.AddRange(BE(pos, 8));
        return Element(IdSeek, b, fixedSize: true);
    }

    // ---------- EBML ----------

    private sealed record El(uint Id, long DataStart, long Size, bool Unknown, long Start)
    {
        public long End => DataStart + Size;
    }

    private static El Hdr(byte[] b) { ReadElement(b, 0, out var e); return e; }

    private static bool ReadElement(byte[] b, int p, out El e)
    {
        e = null!;
        if (!Vint(b, p, true, out var id, out int il, out _)) return false;
        if (!Vint(b, p + il, false, out var size, out int sl, out bool unk)) return false;
        e = new El((uint)id, p + il + sl, size, unk, p);
        return true;
    }

    private static bool Vint(byte[] b, int p, bool keepMarker, out long v, out int len, out bool unknown)
    {
        v = 0; len = 0; unknown = false;
        if (p >= b.Length) return false;
        int first = b[p], mask = 0x80;
        len = 1;
        while (len <= 8 && (first & mask) == 0) { len++; mask >>= 1; }
        if (len > 8 || p + len > b.Length) return false;
        v = keepMarker ? first : first & (mask - 1);
        unknown = (first & (mask - 1)) == mask - 1;
        for (int i = 1; i < len; i++) { v = (v << 8) | b[p + i]; if (b[p + i] != 0xFF) unknown = false; }
        if (keepMarker) unknown = false;
        return true;
    }

    private static IEnumerable<El> Children(byte[] b, long start, long end)
    {
        long p = start;
        while (p < end && p < b.Length)
        {
            if (!ReadElement(b, (int)p, out var e)) yield break;
            if (e.Unknown) yield break;
            yield return e;
            p = e.End;
        }
    }

    private static long UInt(byte[] b, long p, int n)
    {
        long v = 0;
        for (int i = 0; i < n && p + i < b.Length; i++) v = (v << 8) | b[p + i];
        return v;
    }

    /// <summary>Cabeçalho do elemento que começa em pos (posição absoluta no ficheiro).</summary>
    private static async Task<El?> HeaderAtAsync(IRangeSource src, byte[]? head, long pos, CancellationToken ct)
    {
        byte[] b; long baseOff;
        if (head != null && pos + 16 <= head.Length) { b = head; baseOff = 0; }
        else { b = await src.ReadAsync(pos, (int)Math.Min(16, src.Length - pos), ct); baseOff = pos; }
        if (!ReadElement(b, (int)(pos - baseOff), out var e)) return null;
        return e with { DataStart = e.DataStart + baseOff, Start = pos };
    }

    /// <summary>O elemento inteiro (cabeçalho + dados) que começa em pos.</summary>
    private static async Task<byte[]?> ElementBytesAsync(IRangeSource src, byte[] head, long pos, CancellationToken ct, long max = 16 << 20)
    {
        var e = await HeaderAtAsync(src, head, pos, ct);
        if (e == null || e.Unknown) return null;
        long total = e.End - pos;
        if (total > max || e.End > src.Length) return null;
        if (e.End <= head.Length) return head[(int)pos..(int)e.End];
        return await src.ReadAsync(pos, (int)total, ct);
    }

    private static byte[] Id(uint id) =>
        id > 0xFFFFFF ? BE(id, 4) : id > 0xFFFF ? BE(id, 3) : id > 0xFF ? BE(id, 2) : [(byte)id];

    private static byte[] BE(long v, int n)
    {
        var b = new byte[n];
        for (int i = n - 1; i >= 0; i--) { b[i] = (byte)v; v >>= 8; }
        return b;
    }

    /// <summary>Tamanho EBML em 8 bytes (0x01 + 7 bytes).</summary>
    private static byte[] Size8(long v) { var b = BE(v, 8); b[0] = 0x01; return b; }

    private static byte[] SizeMin(long v)
    {
        for (int n = 1; n <= 8; n++)
            if (v < (1L << (7 * n)) - 1)
            {
                var b = BE(v, n);
                b[0] |= (byte)(0x80 >> (n - 1));
                return b;
            }
        return Size8(v);
    }

    private static byte[] Element(uint id, List<byte> body, bool fixedSize = false)
    {
        var r = new List<byte>(body.Count + 12);
        r.AddRange(Id(id));
        r.AddRange(fixedSize ? Size8(body.Count) : SizeMin(body.Count));
        r.AddRange(body);
        return [.. r];
    }

    private static byte[] UIntElement(uint id, long v)
    {
        int n = 1;
        while (n < 8 && v >= 1L << (8 * n)) n++;
        return Element(id, [.. BE(v, n)]);
    }
}
