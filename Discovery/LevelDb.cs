using System.Buffers.Binary;
using System.IO;

namespace DevStarter.Discovery;

// Chrome'un LevelDB veritabanlarını (ör. "Sync Data/LevelDB") salt okunur okuyan küçük okuyucu.
// Tablo dosyaları (.ldb/.sst, Snappy sıkıştırmalı bloklar) ve yazma günlüğü (.log) okunur; her anahtarın
// en yüksek sıra numaralı kaydı geçerlidir, silme kayıtları anahtarı kaldırır.
// Chrome çalışırken dosyalar açık olabilir: paylaşımlı okunur, okunamayan dosya atlanır.
static class LevelDb
{
    public static Dictionary<string, byte[]> Read(string dir, Func<string, bool>? keyFilter = null)
    {
        var best = new Dictionary<string, (ulong Seq, bool Live, byte[] Value)>(StringComparer.Ordinal);

        void Put(byte[] rawKey, ulong seq, bool live, byte[] value)
        {
            var key = System.Text.Encoding.UTF8.GetString(rawKey);
            if (keyFilter != null && !keyFilter(key)) return;
            if (!best.TryGetValue(key, out var cur) || cur.Seq < seq) best[key] = (seq, live, value);
        }

        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is not (".ldb" or ".sst" or ".log")) continue;
            byte[] data;
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                data = new byte[fs.Length];
                fs.ReadExactly(data);
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            try
            {
                if (ext == ".log") ReadLog(data, Put);
                else ReadTable(data, Put);
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidDataException) { }
        }

        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (k, v) in best)
            if (v.Live) result[k] = v.Value;
        return result;
    }

    // ---------- tablo dosyası ----------

    static void ReadTable(byte[] data, Action<byte[], ulong, bool, byte[]> put)
    {
        if (data.Length < 48) return;
        // Son 8 bayt sihirli sayı; öncesinde metaindex ve index blok tanıtıcıları
        if (BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(data.Length - 8)) != 0xdb4775248b80fb57UL) return;
        int p = data.Length - 48;
        Varint(data, ref p);
        Varint(data, ref p);
        long indexOffset = (long)Varint(data, ref p);
        long indexSize = (long)Varint(data, ref p);

        foreach (var (_, handle) in Block(data, indexOffset, indexSize))
        {
            int q = 0;
            long off = (long)Varint(handle, ref q);
            long size = (long)Varint(handle, ref q);
            foreach (var (key, value) in Block(data, off, size))
            {
                if (key.Length < 8) continue;
                ulong trailer = BinaryPrimitives.ReadUInt64LittleEndian(key.AsSpan(key.Length - 8));
                put(key[..^8], trailer >> 8, (trailer & 0xff) == 1, value);
            }
        }
    }

    static IEnumerable<(byte[] Key, byte[] Value)> Block(byte[] data, long offset, long size)
    {
        if (offset < 0 || size < 0 || offset + size + 5 > data.Length) yield break;
        var raw = data.AsSpan((int)offset, (int)size).ToArray();
        byte compression = data[offset + size];
        if (compression == 1) raw = Snappy(raw);
        else if (compression != 0) yield break;   // desteklenmeyen sıkıştırma

        if (raw.Length < 4) yield break;
        int restarts = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(raw.Length - 4));
        int end = raw.Length - 4 - 4 * restarts;
        int i = 0;
        byte[] key = Array.Empty<byte>();
        while (i < end)
        {
            int shared = (int)Varint(raw, ref i);
            int nonShared = (int)Varint(raw, ref i);
            int valueLen = (int)Varint(raw, ref i);
            var next = new byte[shared + nonShared];
            Array.Copy(key, next, shared);
            Array.Copy(raw, i, next, shared, nonShared);
            i += nonShared;
            key = next;
            var value = raw.AsSpan(i, valueLen).ToArray();
            i += valueLen;
            yield return (key, value);
        }
    }

    // ---------- yazma günlüğü ----------

    static void ReadLog(byte[] data, Action<byte[], ulong, bool, byte[]> put)
    {
        const int BlockSize = 32768;
        var record = new MemoryStream();
        int i = 0;
        while (i + 7 <= data.Length)
        {
            int left = BlockSize - i % BlockSize;
            if (left < 7)
            {
                i += left;
                continue;
            }
            int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i + 4));
            byte type = data[i + 6];
            i += 7;
            if (type == 0 && length == 0)
            {
                i += left - 7;
                continue;
            }
            if (i + length > data.Length) break;   // yarım yazılmış son kayıt
            switch (type)
            {
                case 1:   // tam kayıt
                    Batch(data.AsSpan(i, length).ToArray(), put);
                    break;
                case 2:   // ilk parça
                    record.SetLength(0);
                    record.Write(data, i, length);
                    break;
                case 3:   // orta
                    record.Write(data, i, length);
                    break;
                case 4:   // son
                    record.Write(data, i, length);
                    Batch(record.ToArray(), put);
                    record.SetLength(0);
                    break;
            }
            i += length;
        }
    }

    static void Batch(byte[] r, Action<byte[], ulong, bool, byte[]> put)
    {
        if (r.Length < 12) return;
        ulong seq = BinaryPrimitives.ReadUInt64LittleEndian(r);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(8));
        int i = 12;
        for (uint n = 0; n < count && i < r.Length; n++)
        {
            byte type = r[i++];
            int kl = (int)Varint(r, ref i);
            var key = r.AsSpan(i, kl).ToArray();
            i += kl;
            if (type == 1)
            {
                int vl = (int)Varint(r, ref i);
                var value = r.AsSpan(i, vl).ToArray();
                i += vl;
                put(key, seq + n, true, value);
            }
            else
            {
                put(key, seq + n, false, Array.Empty<byte>());
            }
        }
    }

    // ---------- yardımcılar ----------

    public static ulong Varint(byte[] b, ref int i)
    {
        ulong result = 0;
        int shift = 0;
        while (true)
        {
            byte c = b[i++];
            result |= (ulong)(c & 0x7f) << shift;
            if (c < 0x80) return result;
            shift += 7;
            if (shift > 63) throw new InvalidDataException("varint");
        }
    }

    // Snappy blok formatı: uzunluk (varint), ardından düz metin ve geri-kopya etiketleri
    static byte[] Snappy(byte[] src)
    {
        int i = 0;
        int length = (int)Varint(src, ref i);
        var dst = new byte[length];
        int o = 0;
        while (i < src.Length)
        {
            byte tag = src[i++];
            int kind = tag & 3;
            if (kind == 0)
            {
                int len = tag >> 2;
                if (len >= 60)
                {
                    int bytes = len - 59;
                    len = 0;
                    for (int b = 0; b < bytes; b++) len |= src[i++] << (8 * b);
                }
                len += 1;
                Array.Copy(src, i, dst, o, len);
                i += len;
                o += len;
                continue;
            }
            int copyLen, copyOff;
            if (kind == 1)
            {
                copyLen = ((tag >> 2) & 7) + 4;
                copyOff = ((tag >> 5) << 8) | src[i++];
            }
            else if (kind == 2)
            {
                copyLen = (tag >> 2) + 1;
                copyOff = src[i] | (src[i + 1] << 8);
                i += 2;
            }
            else
            {
                copyLen = (tag >> 2) + 1;
                copyOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(i));
                i += 4;
            }
            if (copyOff <= 0 || copyOff > o) throw new InvalidDataException("snappy");
            for (int c = 0; c < copyLen; c++, o++) dst[o] = dst[o - copyOff];
        }
        if (o != length) throw new InvalidDataException("snappy length");
        return dst;
    }
}

// En basit protobuf okuyucu: alan numarası → değer (varint veya bayt dizisi)
static class Proto
{
    public readonly record struct Field(int Number, int Wire, ulong Varint, byte[] Bytes);

    public static List<Field> Parse(byte[] b)
    {
        var list = new List<Field>();
        int i = 0;
        while (i < b.Length)
        {
            ulong tag = LevelDb.Varint(b, ref i);
            int number = (int)(tag >> 3), wire = (int)(tag & 7);
            switch (wire)
            {
                case 0: list.Add(new Field(number, wire, LevelDb.Varint(b, ref i), Array.Empty<byte>())); break;
                case 1: list.Add(new Field(number, wire, 0, b.AsSpan(i, 8).ToArray())); i += 8; break;
                case 2:
                    int len = (int)LevelDb.Varint(b, ref i);
                    list.Add(new Field(number, wire, 0, b.AsSpan(i, len).ToArray()));
                    i += len;
                    break;
                case 5: list.Add(new Field(number, wire, 0, b.AsSpan(i, 4).ToArray())); i += 4; break;
                default: throw new InvalidDataException("protobuf wire type");
            }
        }
        return list;
    }

    // Aynı alan birden çok kez geçerse protobuf kuralı gereği sonuncusu geçerlidir
    public static byte[]? Bytes(List<Field> fields, int number)
    {
        for (int i = fields.Count - 1; i >= 0; i--)
            if (fields[i].Number == number && fields[i].Wire == 2) return fields[i].Bytes;
        return null;
    }

    public static string Str(List<Field> fields, int number)
        => Bytes(fields, number) is byte[] b ? System.Text.Encoding.UTF8.GetString(b) : "";

    public static long Int(List<Field> fields, int number)
    {
        for (int i = fields.Count - 1; i >= 0; i--)
            if (fields[i].Number == number && fields[i].Wire == 0) return (long)fields[i].Varint;
        return 0;
    }
}
