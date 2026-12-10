using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using PackLegion.Compression.Schemes;
using XCompression;

// Rebuilds WD1 v8 FAT/DAT pairs from an original pair. Scheme-0 entries are copied as stored.
// Scheme-3 entries (WD1 = XMemCompress / LZX, magic 0FF512EE) are decoded and recompressed, so the
// compressor is the only difference from the original:
//   --mode xmem (default)  Microsoft XMemCompress via XnaNative.dll, framed like the originals
//   --mode lz4             PackLegion's LZ4LW.Compress (WDL's scheme 3; NOT valid for WD1, kept for WDL tests)
//   --mode raw             no recompression, stored bytes copied (same as tools/wd1_fat_rawcopy_repack.py)
// Each new entry is decoded back and compared with the raw data.
// Layout: entries in original offset order, 16-byte aligned (Gibbed's layout), or back to back with --tight
// (the original's layout, so an identical compressor gives a byte-identical .dat).
// --compare reports how many stored entries match the original byte for byte.
//
// Hybrid packing (--overlay [DIR], normally with --mode raw): loose files under DIR, at their archive paths
// (worlds\windy_city\generated\...; Gibbed unpack's __UNKNOWN\<type>\XXXXXXXX.ext names give the hash
// directly), replace the entry with the same path hash in every source archive that holds it, keeping its
// place in the .dat. Files no source archive holds are added to --new-into (default windy_city). Only
// overlay files are compressed: XMemCompress with the replaced entry's settings, or for a new file the
// archive's settings, stored uncompressed when that is not smaller (or when the replaced entry was).
//
// Usage (defaults = retail windy_city backup -> worlds\windy_city, both archives, xmem):
//   WD1Repack.exe
//   WD1Repack.exe --names windy_city_cache --dst DIR --tight --compare
//   WD1Repack.exe --mode raw --overlay              hybrid, overlay = Downloads\wd1_overlay
//   WD1Repack.exe --check <known unpacked file>     decoder self-test against windy_city
internal static class Program
{
    const string Worlds = @"C:\Program Files (x86)\Steam\steamapps\common\Watch_Dogs\data_win64\worlds";
    const string DefaultOverlay = @"C:\Users\qstli\Downloads\wd1_overlay";
    const int Align = 16;
    const uint XMemMagic = 0x0FF512EE, XMemVersion = 0x01030000;
    static int Limit = int.MaxValue; // --limit N: stop after N compressed entries (quick test; output is partial)

    static int Main(string[] args)
    {
        string src = Path.Combine(Worlds, "windy_cityo");
        string dst = Path.Combine(Worlds, "windy_city");
        string mode = "xmem", overlayDir = null, newInto = "windy_city";
        bool tight = false, compare = false;
        var names = new List<string> { "windy_city", "windy_city_cache" };
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--src") src = args[++i];
            else if (args[i] == "--dst") dst = args[++i];
            else if (args[i] == "--mode") mode = args[++i];
            else if (args[i] == "--tight") tight = true;
            else if (args[i] == "--compare") compare = true;
            else if (args[i] == "--limit") Limit = int.Parse(args[++i]);
            else if (args[i] == "--check") return Check(Path.Combine(src, "windy_city"), args[++i]);
            else if (args[i] == "--overlay")
                overlayDir = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : DefaultOverlay;
            else if (args[i] == "--new-into") newInto = args[++i];
            else if (args[i] == "--names")
            {
                names.Clear();
                while (i + 1 < args.Length && !args[i + 1].StartsWith("--")) names.Add(args[++i]);
            }
            else { Console.Error.WriteLine($"unknown argument {args[i]}"); return 1; }
        }
        if (mode != "xmem" && mode != "lz4" && mode != "raw") { Console.Error.WriteLine($"unknown mode {mode}"); return 1; }
        if (string.Equals(Path.GetFullPath(src).TrimEnd('\\'), Path.GetFullPath(dst).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("--src and --dst must differ");
            return 1;
        }

        Overlay overlay = null;
        if (overlayDir != null)
        {
            if (!Directory.Exists(overlayDir)) { Console.Error.WriteLine($"overlay folder not found: {overlayDir}"); return 1; }
            overlay = Overlay.Load(overlayDir, src);
            if (overlay == null) return 1;
            foreach (var g in overlay.Files.Values.SelectMany(f => f.Owners.Select(a => (f, a)))
                                                  .Where(x => !names.Contains(x.a, StringComparer.OrdinalIgnoreCase)).GroupBy(x => x.a))
                Console.WriteLine($"  WARNING: {g.Count()} overlay file(s) are also in {g.Key}, which is not being packed; that copy stays (e.g. {g.First().f.Path})");
            if (overlay.Files.Values.Any(f => f.Owners.Count == 0) && !names.Contains(newInto, StringComparer.OrdinalIgnoreCase))
                Console.WriteLine($"  WARNING: new files go into {newInto}, which is not being packed; they are skipped");
        }

        Directory.CreateDirectory(dst);
        foreach (var name in names) Repack(src, dst, name, mode, tight, compare, overlay,
                                           string.Equals(name, newInto, StringComparison.OrdinalIgnoreCase));
        return 0;
    }

    sealed class OverlayFile { public string Path, FullPath; public uint Hash; public List<string> Owners = new List<string>(); public bool Used; }

    // The overlay's loose files by path hash; Owners = the source archives that hold that hash (none = new file).
    // windy_city_cache's entries are all in windy_city too, so a file is often replaced in both.
    sealed class Overlay
    {
        public Dictionary<uint, OverlayFile> Files = new Dictionary<uint, OverlayFile>();

        public static Overlay Load(string dir, string srcDir)
        {
            var o = new Overlay();
            string root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
            bool ok = true;
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                string rel = path.Substring(root.Length);
                uint hash;
                if (rel.StartsWith(@"__UNKNOWN\", StringComparison.OrdinalIgnoreCase))
                {
                    string stem = Path.GetFileNameWithoutExtension(rel);
                    if (!uint.TryParse(stem, System.Globalization.NumberStyles.HexNumber, null, out hash) || stem.Length != 8)
                    {
                        Console.Error.WriteLine($"overlay: {rel} is under __UNKNOWN but its name is not an 8-digit hex hash");
                        ok = false;
                        continue;
                    }
                }
                else hash = Gibbed.Disrupt.FileFormats.ProjectHelpers.Hasher(rel.Replace('/', '\\').ToLowerInvariant());
                if (o.Files.TryGetValue(hash, out var dup))
                {
                    Console.Error.WriteLine($"overlay: {rel} and {dup.Path} have the same hash {hash:X8}");
                    ok = false;
                    continue;
                }
                o.Files[hash] = new OverlayFile { Path = rel, FullPath = path, Hash = hash };
            }
            if (!ok) return null;

            // Which archive each file replaces: every v8 FAT in the source folder counts, packed or not.
            foreach (var fatPath in Directory.GetFiles(srcDir, "*.fat"))
            {
                string archive = Path.GetFileNameWithoutExtension(fatPath);
                byte[] fat = File.ReadAllBytes(fatPath);
                if (BitConverter.ToUInt32(fat, 0) != 0x46415433 || BitConverter.ToUInt32(fat, 4) != 8) continue;
                foreach (var e in ReadEntries(fat, archive))
                    if (o.Files.TryGetValue(e[0], out var f)) f.Owners.Add(archive);
            }
            int replacing = o.Files.Values.Count(f => f.Owners.Count > 0);
            Console.WriteLine($"overlay {dir}: {o.Files.Count} files, {replacing} replace existing entries, {o.Files.Count - replacing} new");
            return o;
        }
    }

    // Stored form of an overlay file: XMemCompress framed like `settings` (an original entry's stored bytes),
    // or uncompressed when there are no settings, compression does not help, or keepRaw is set.
    static byte[] PackOverlayFile(byte[] raw, byte[] settings, bool keepRaw, out uint scheme, string path)
    {
        scheme = 0;
        if (keepRaw || settings == null || raw.Length == 0) return raw;
        byte[] packed = XMemEncode(raw, settings);
        if (!SafeEquals(() => XMemDecode(packed, raw.Length), raw))
            throw new InvalidDataException($"overlay {path}: XMemCompress output does not decode back");
        if (packed.Length >= raw.Length) return raw;
        scheme = 3;
        return packed;
    }

    static long EntryOffset(uint[] e) => ((long)e[3] << 3) | ((e[2] >> 29) & 7);

    // Appends an entry's stored bytes (16-aligned unless tight) and points its FAT fields at them.
    static void WriteEntryData(Stream dat, uint[] e, byte[] data, bool tight)
    {
        if (!tight)
        {
            long pad = (-dat.Position) & (Align - 1);
            if (pad > 0) dat.Write(new byte[pad], 0, (int)pad);
        }
        long off = dat.Position;
        dat.Write(data, 0, data.Length);
        e[2] = ((uint)data.Length & 0x1FFFFFFF) | ((uint)(off & 7) << 29);
        e[3] = (uint)(off >> 3);
    }

    static uint[][] ReadEntries(byte[] fat, string name)
    {
        if (BitConverter.ToUInt32(fat, 0) != 0x46415433 || BitConverter.ToUInt32(fat, 4) != 8)
            throw new InvalidDataException($"{name}.fat: not a v8 FAT");
        int count = BitConverter.ToInt32(fat, 0xC);
        var entries = new uint[count][];
        for (int i = 0; i < count; i++)
        {
            entries[i] = new uint[4];
            for (int k = 0; k < 4; k++) entries[i][k] = BitConverter.ToUInt32(fat, 0x10 + i * 16 + k * 4);
        }
        return entries;
    }

    static void Repack(string srcDir, string dstDir, string name, string mode, bool tight, bool compare,
                       Overlay overlay, bool addNew)
    {
        byte[] fat = File.ReadAllBytes(Path.Combine(srcDir, name + ".fat"));
        var entries = ReadEntries(fat, name);
        int count = entries.Length;
        int tailStart = 0x10 + count * 16;

        string outDat = Path.Combine(dstDir, name + ".dat");
        string outFat = Path.Combine(dstDir, name + ".fat");
        var order = Enumerable.Range(0, count).OrderBy(i => EntryOffset(entries[i])).ToArray();
        int recompressed = 0, verifyFail = 0, identical = 0, compressedTotal = 0, replaced = 0;
        long origStored = 0, newStored = 0;
        var failSamples = new List<string>();
        var diffSamples = new List<string>();
        var added = new List<uint[]>();
        byte[] settings = null; // the first scheme-3 entry's stored bytes: XMemCompress settings for new files

        using (var srcDat = File.OpenRead(Path.Combine(srcDir, name + ".dat")))
        using (var dat = File.Create(outDat + ".tmp"))
        {
            for (int n = 0; n < order.Length; n++)
            {
                uint[] e = entries[order[n]];
                int stored = (int)(e[2] & 0x1FFFFFFF);
                int usize = (int)((e[1] >> 3) & 0x1FFFFFFF);
                uint scheme = e[1] & 7;
                byte[] orig = new byte[stored];
                srcDat.Position = EntryOffset(e);
                ReadExactly(srcDat, orig);
                byte[] data = orig;
                if (scheme == 3 && settings == null) settings = orig;

                if (overlay != null && overlay.Files.TryGetValue(e[0], out var of) &&
                    of.Owners.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    byte[] raw = File.ReadAllBytes(of.FullPath);
                    data = PackOverlayFile(raw, scheme == 3 ? orig : null, scheme == 0, out uint newScheme, of.Path);
                    e[1] = newScheme == 0 ? 0u : ((uint)raw.Length << 3) | newScheme;
                    of.Used = true;
                    replaced++;
                }
                else if (scheme == 3)
                {
                    if (compressedTotal == Limit) break;
                    compressedTotal++;
                    if (mode != "raw")
                    {
                        byte[] raw = XMemDecode(orig, usize);
                        byte[] packed = mode == "xmem" ? XMemEncode(raw, orig) : LZ4LW.Compress(raw);
                        bool ok = mode == "xmem" ? SafeEquals(() => XMemDecode(packed, usize), raw) : VerifyLz4InPlace(packed, raw);
                        if (!ok)
                        {
                            verifyFail++;
                            if (failSamples.Count < 10) failSamples.Add($"{e[0]:X8} (u{usize} c{packed.Length})");
                        }
                        origStored += stored;
                        newStored += packed.Length;
                        data = packed;
                        recompressed++;
                    }
                    if (compare)
                    {
                        if (data.Length == orig.Length && data.SequenceEqual(orig)) identical++;
                        else if (diffSamples.Count < 10) diffSamples.Add(DescribeDiff(e[0], orig, data));
                    }
                }

                WriteEntryData(dat, e, data, tight);
                if (n % 1000 == 0) Console.WriteLine($"  {name}: {n}/{count}");
            }

            // New overlay files go after the original data, in path order.
            if (overlay != null && addNew)
                foreach (var of in overlay.Files.Values.Where(f => f.Owners.Count == 0).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
                {
                    byte[] raw = File.ReadAllBytes(of.FullPath);
                    byte[] data = PackOverlayFile(raw, settings, false, out uint scheme, of.Path);
                    var e = new uint[] { of.Hash, scheme == 0 ? 0u : ((uint)raw.Length << 3) | scheme, 0, 0 };
                    WriteEntryData(dat, e, data, tight);
                    added.Add(e);
                    of.Used = true;
                }
        }

        // The FAT is sorted by hash (as the originals are) and keeps the original header and tail.
        var all = entries.Concat(added).OrderBy(e => e[0]).ToList();
        using (var f = File.Create(outFat + ".tmp"))
        {
            f.Write(fat, 0, 0xC);
            f.Write(BitConverter.GetBytes(all.Count), 0, 4);
            foreach (var e in all)
                foreach (var v in e) f.Write(BitConverter.GetBytes(v), 0, 4);
            f.Write(fat, tailStart, fat.Length - tailStart);
        }
        Replace(outDat + ".tmp", outDat);
        Replace(outFat + ".tmp", outFat);

        Console.WriteLine($"{name}: {all.Count} entries, mode {mode}, {(tight ? "tight" : "16-aligned")} layout; " +
                          $"{recompressed} recompressed ({origStored:N0} -> {newStored:N0} B stored), " +
                          $"{verifyFail} FAIL the decode check; dat {new FileInfo(outDat).Length:N0} B");
        if (overlay != null)
        {
            Console.WriteLine($"  overlay: {replaced} entries replaced, {added.Count} added");
            foreach (var of in overlay.Files.Values.Where(f => f.Used && (f.Owners.Count == 0 ? addNew : f.Owners.Contains(name, StringComparer.OrdinalIgnoreCase))))
                Console.WriteLine($"    {(of.Owners.Count == 0 ? "added   " : "replaced")} {of.Hash:X8} {of.Path}");
        }
        foreach (var s in failSamples) Console.WriteLine($"  fail: {s}");
        if (compare)
        {
            Console.WriteLine($"  compare: {identical} of {compressedTotal} compressed entries byte-identical to the original");
            foreach (var s in diffSamples) Console.WriteLine($"  differs: {s}");
            Console.WriteLine($"  compare: .dat {FileState(Path.Combine(srcDir, name + ".dat"), outDat)}, .fat {FileState(Path.Combine(srcDir, name + ".fat"), outFat)}");
        }
    }

    // ---- XMemCompress framing (mirrors Gibbed.Disrupt.Packing EntryDecompression.DecompressXMemCompress) ----
    // big-endian header: magic, version, 0, 0, windowSize, chunkSize, s64 uncompressedSize, s64 compressedSize
    // (sum of chunk payloads), s32 largestUncompressedChunk, s32 largestCompressedChunk; then per chunk
    // s32 size + payload. Each chunk is compressed/decompressed with its own context.

    struct XMemHeader { public uint Window, Chunk; public long USize, CSize; public int LargestU, LargestC; public int HeaderEnd; }

    static uint ReadBE32(byte[] b, int p) => (uint)(b[p] << 24 | b[p + 1] << 16 | b[p + 2] << 8 | b[p + 3]);
    static long ReadBE64(byte[] b, int p) => (long)ReadBE32(b, p) << 32 | ReadBE32(b, p + 4);
    static void WriteBE32(Stream s, uint v) { s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
    static void WriteBE64(Stream s, long v) { WriteBE32(s, (uint)(v >> 32)); WriteBE32(s, (uint)v); }

    static XMemHeader ParseHeader(byte[] src)
    {
        if (ReadBE32(src, 0) != XMemMagic) throw new InvalidDataException("not XMemCompress (magic)");
        if (ReadBE32(src, 4) != XMemVersion) throw new InvalidDataException("unknown XMemCompress version");
        if (ReadBE32(src, 8) != 0 || ReadBE32(src, 12) != 0) throw new InvalidDataException("non-zero XMemCompress reserved fields");
        return new XMemHeader
        {
            Window = ReadBE32(src, 16), Chunk = ReadBE32(src, 20),
            USize = ReadBE64(src, 24), CSize = ReadBE64(src, 32),
            LargestU = (int)ReadBE32(src, 40), LargestC = (int)ReadBE32(src, 44), HeaderEnd = 48,
        };
    }

    static byte[] XMemDecode(byte[] src, int usize)
    {
        var h = ParseHeader(src);
        if (h.USize != usize) throw new InvalidDataException("XMemCompress uncompressed size mismatch");
        var output = new byte[usize];
        int p = h.HeaderEnd, o = 0;
        while (o < usize)
        {
            int csize = (int)ReadBE32(src, p);
            p += 4;
            int want = Math.Min(h.LargestU, usize - o);
            int got = want, consumed = csize;
            using (var ctx = new DecompressionContext(h.Window, h.Chunk))
            {
                var result = ctx.Decompress(src, p, ref consumed, output, o, ref got);
                if (result != ErrorCode.None || got != want) throw new InvalidDataException($"XMemCompress chunk decode failed ({result})");
            }
            p += csize;
            o += got;
        }
        return output;
    }

    static readonly ConstructorInfo CompressionCtor = typeof(CompressionContext).GetConstructor(
        BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(uint), typeof(uint) }, null);
    static readonly FieldInfo CompressionHandle = typeof(CompressionContext).GetField("_Handle", BindingFlags.Instance | BindingFlags.NonPublic);
    static readonly FieldInfo NativeCompressField = typeof(BaseContext).GetField("NativeCompress", BindingFlags.Instance | BindingFlags.NonPublic);

    // Gibbed's contexts are stream-mode (flags 1): Compress buffers its input, and the encoder only emits
    // the rest when called again with no input. The wrapper has no such call, so flush through its delegate.
    static int Flush(CompressionContext ctx, byte[] outBuf, int outOffset)
    {
        var handle = (IntPtr)CompressionHandle.GetValue(ctx);
        var native = (Delegate)NativeCompressField.GetValue(ctx);
        int total = 0;
        var pin = System.Runtime.InteropServices.GCHandle.Alloc(outBuf, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            while (true)
            {
                int outCount = outBuf.Length - outOffset - total, inCount = 0;
                var args = new object[] { handle, pin.AddrOfPinnedObject() + outOffset + total, outCount, IntPtr.Zero, inCount };
                int result = (int)native.DynamicInvoke(args);
                if (result != 0) throw new InvalidOperationException($"XMemCompress flush failed ({result:X8})");
                int wrote = (int)args[2];
                total += wrote;
                if (wrote == 0) break;
            }
        }
        finally { pin.Free(); }
        return total;
    }

    // Compresses raw with the same window/chunk settings as the original entry's header.
    static byte[] XMemEncode(byte[] raw, byte[] origForSettings)
    {
        var h = ParseHeader(origForSettings);
        int chunkU = h.LargestU;
        var chunks = new List<byte[]>();
        var outBuf = new byte[chunkU * 2 + 4096];
        for (int o = 0; o < raw.Length; o += chunkU)
        {
            int inCount = Math.Min(chunkU, raw.Length - o);
            int outCount = outBuf.Length;
            using (var ctx = (CompressionContext)CompressionCtor.Invoke(new object[] { h.Window, h.Chunk }))
            {
                var result = ctx.Compress(raw, o, ref inCount, outBuf, 0, ref outCount);
                if (result != ErrorCode.None) throw new InvalidOperationException($"XMemCompress failed ({result})");
                if (inCount != Math.Min(chunkU, raw.Length - o)) throw new InvalidOperationException("XMemCompress did not take the whole chunk");
                outCount += Flush(ctx, outBuf, outCount);
            }
            var c = new byte[outCount];
            Buffer.BlockCopy(outBuf, 0, c, 0, outCount);
            chunks.Add(c);
        }
        using var ms = new MemoryStream();
        WriteBE32(ms, XMemMagic);
        WriteBE32(ms, XMemVersion);
        WriteBE32(ms, 0);
        WriteBE32(ms, 0);
        WriteBE32(ms, h.Window);
        WriteBE32(ms, h.Chunk);
        WriteBE64(ms, raw.Length);
        WriteBE64(ms, chunks.Sum(c => (long)c.Length));
        WriteBE32(ms, (uint)chunkU);
        WriteBE32(ms, (uint)chunks.Max(c => c.Length));
        foreach (var c in chunks)
        {
            WriteBE32(ms, (uint)c.Length);
            ms.Write(c, 0, c.Length);
        }
        return ms.ToArray();
    }

    static bool SafeEquals(Func<byte[]> decode, byte[] raw)
    {
        try { return decode().SequenceEqual(raw); }
        catch (Exception) { return false; }
    }

    static string DescribeDiff(uint hash, byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length), i = 0;
        while (i < n && a[i] == b[i]) i++;
        return $"{hash:X8} orig {a.Length} B, new {b.Length} B, first difference at byte {i}";
    }

    static string FileState(string a, string b)
    {
        var fa = new FileInfo(a); var fb = new FileInfo(b);
        if (fa.Length != fb.Length) return $"size differs ({fa.Length:N0} vs {fb.Length:N0})";
        using var sa = fa.OpenRead(); using var sb = fb.OpenRead();
        var ba = new byte[1 << 20]; var bb = new byte[1 << 20];
        long pos = 0;
        while (true)
        {
            int ra = sa.Read(ba, 0, ba.Length), rb = sb.Read(bb, 0, bb.Length);
            if (ra != rb) return "read mismatch";
            if (ra == 0) return "BYTE-IDENTICAL";
            for (int i = 0; i < ra; i++) if (ba[i] != bb[i]) return $"same size, first difference at byte {pos + i:N0}";
            pos += ra;
        }
    }

    // PackLegion's in-place LZ4LW decode of new bytes, compared with the raw data (lz4 mode only).
    static bool VerifyLz4InPlace(byte[] packed, byte[] raw)
    {
        try
        {
            using var input = new MemoryStream(packed);
            using var output = new MemoryStream();
            LZ4LW.Decompress(input, packed.Length, output, raw.Length);
            return output.Length == raw.Length && output.ToArray().SequenceEqual(raw);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Decoder self-test: decode every scheme-3 entry whose size equals a known unpacked file, report matches.
    static int Check(string archive, string knownFile)
    {
        byte[] want = File.ReadAllBytes(knownFile);
        byte[] fat = File.ReadAllBytes(archive + ".fat");
        var entries = ReadEntries(fat, Path.GetFileName(archive));
        int tried = 0, matched = 0;
        using var dat = File.OpenRead(archive + ".dat");
        foreach (var e in entries)
        {
            if ((e[1] & 7) != 3 || (int)((e[1] >> 3) & 0x1FFFFFFF) != want.Length) continue;
            var data = new byte[e[2] & 0x1FFFFFFF];
            dat.Position = EntryOffset(e);
            ReadExactly(dat, data);
            tried++;
            if (XMemDecode(data, want.Length).SequenceEqual(want)) { matched++; Console.WriteLine($"match: {e[0]:X8}"); }
        }
        Console.WriteLine($"{tried} same-size compressed entries, {matched} match {knownFile}");
        return matched > 0 ? 0 : 2;
    }

    static void ReadExactly(Stream s, byte[] buf)
    {
        int got = 0;
        while (got < buf.Length)
        {
            int r = s.Read(buf, got, buf.Length - got);
            if (r <= 0) throw new EndOfStreamException();
            got += r;
        }
    }

    static void Replace(string tmp, string target)
    {
        if (File.Exists(target)) File.Delete(target);
        File.Move(tmp, target);
    }
}
