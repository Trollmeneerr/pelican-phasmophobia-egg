using System.Buffers.Binary;
using System.Text;

namespace PhasmoServer.Photon;

/// <summary>
/// Photon's GpBinaryV18 format. Values are kept as their raw encoded bytes (type byte included) and only
/// decoded when the server needs them, so game data is relayed exactly as the sender wrote it.
/// </summary>
public static class Gp
{
    public static readonly byte[] Null = [8];
    private const int MaxDepth = 32;

    // ---- writing ----
    public static byte[] Byte(byte v) => v == 0 ? [34] : [3, v];
    public static byte[] Bool(bool v) => [(byte)(v ? 28 : 27)];

    public static byte[] Int(int v)
    {
        if (v == 0) return [30];
        if (v is > 0 and <= 0xFF) return [11, (byte)v];
        if (v is < 0 and >= -0xFF) return [12, (byte)-v];
        if (v is > 0 and <= 0xFFFF) return [13, (byte)v, (byte)(v >> 8)];
        if (v is < 0 and >= -0xFFFF) return [14, (byte)-v, (byte)(-v >> 8)];
        var b = new List<byte> { 9 };
        VarUInt(b, (uint)((v << 1) ^ (v >> 31)));
        return b.ToArray();
    }

    public static byte[] String(string v)
    {
        var b = new List<byte> { 7 };
        RawString(b, v);
        return b.ToArray();
    }

    public static byte[] Bytes(byte[] v)
    {
        var b = new List<byte> { 67 };
        VarUInt(b, (uint)v.Length);
        b.AddRange(v);
        return b.ToArray();
    }

    public static byte[] IntArray(IReadOnlyCollection<int> v)
    {
        var b = new List<byte> { 73 };
        VarUInt(b, (uint)v.Count);
        foreach (int i in v) VarUInt(b, (uint)((i << 1) ^ (i >> 31)));
        return b.ToArray();
    }

    public static byte[] StringArray(IReadOnlyCollection<string> v)
    {
        var b = new List<byte> { 71 };
        VarUInt(b, (uint)v.Count);
        foreach (string s in v) RawString(b, s);
        return b.ToArray();
    }

    public static byte[] BoolArray(IReadOnlyList<bool> v)
    {
        var b = new List<byte> { 66 };
        VarUInt(b, (uint)v.Count);
        var bits = new byte[(v.Count + 7) / 8];
        for (int i = 0; i < v.Count; i++)
            if (v[i]) bits[i / 8] |= (byte)(1 << (i % 8));
        b.AddRange(bits);
        return b.ToArray();
    }

    public static byte[] Hashtable(IEnumerable<KeyValuePair<byte[], byte[]>> entries)
    {
        var list = entries.ToList();
        var b = new List<byte> { 21 };
        VarUInt(b, (uint)list.Count);
        foreach (var (key, value) in list)
        {
            b.AddRange(key);
            b.AddRange(value);
        }
        return b.ToArray();
    }

    public static void WriteParams(List<byte> b, Dictionary<byte, byte[]> p)
    {
        b.Add((byte)p.Count);
        foreach (var (key, value) in p)
        {
            b.Add(key);
            b.AddRange(value);
        }
    }

    private static void RawString(List<byte> b, string v)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(v);
        VarUInt(b, (uint)utf8.Length);
        b.AddRange(utf8);
    }

    private static void VarUInt(List<byte> b, uint v)
    {
        while (v >= 0x80)
        {
            b.Add((byte)(v | 0x80));
            v >>= 7;
        }
        b.Add((byte)v);
    }

    // ---- reading ----
    public static Dictionary<byte, byte[]> ReadParams(ReadOnlySpan<byte> d, ref int pos)
    {
        int count = d[pos++];
        var result = new Dictionary<byte, byte[]>(count);
        for (int i = 0; i < count; i++)
        {
            byte key = d[pos++];
            result[key] = ReadRaw(d, ref pos);
        }
        return result;
    }

    public static byte[] ReadRaw(ReadOnlySpan<byte> d, ref int pos)
    {
        int start = pos;
        Skip(d, ref pos, 0);
        return d[start..pos].ToArray();
    }

    public static bool? AsBool(byte[]? raw) => raw switch
    {
        [28] => true,
        [27] => false,
        [2, var b] => b != 0,
        _ => null
    };

    public static int? AsInt(byte[]? raw)
    {
        if (raw is null || raw.Length == 0) return null;
        int pos = 1;
        switch (raw[0])
        {
            case 29 or 30 or 34: return 0;
            case 3 or 11: return raw[1];
            case 12: return -raw[1];
            case 4: return BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(1));
            case 13: return BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(1));
            case 14: return -BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(1));
            case 9: return ZigZag(ReadVarUInt(raw, ref pos));
            default: return null;
        }
    }

    public static string? AsString(byte[]? raw)
    {
        if (raw is null || raw.Length == 0 || raw[0] != 7) return null;
        int pos = 1;
        return ReadString(raw, ref pos);
    }

    public static byte[]? AsBytes(byte[]? raw)
    {
        if (raw is null || raw.Length == 0 || raw[0] != 67) return null;
        int pos = 1;
        int n = ReadCount(raw, ref pos);
        return raw.AsSpan(pos, n).ToArray();
    }

    public static int[]? AsIntArray(byte[]? raw)
    {
        if (raw is null || raw.Length == 0 || raw[0] != 73) return null;
        int pos = 1;
        var result = new int[ReadCount(raw, ref pos)];
        for (int i = 0; i < result.Length; i++) result[i] = ZigZag(ReadVarUInt(raw, ref pos));
        return result;
    }

    public static string[]? AsStringArray(byte[]? raw)
    {
        if (raw is null || raw.Length == 0) return null;
        int pos = 1;
        if (raw[0] == 71)
        {
            var result = new string[ReadCount(raw, ref pos)];
            for (int i = 0; i < result.Length; i++) result[i] = ReadString(raw, ref pos);
            return result;
        }
        if (raw[0] == 23)
        {
            int n = ReadCount(raw, ref pos);
            var result = new List<string>();
            for (int i = 0; i < n; i++)
                if (AsString(ReadRaw(raw, ref pos)) is { } s) result.Add(s);
            return result.ToArray();
        }
        return null;
    }

    public static PropertyMap AsHashtable(byte[]? raw)
    {
        var result = new PropertyMap();
        if (raw is null || raw.Length == 0 || raw[0] != 21) return result;
        int pos = 1;
        int n = ReadCount(raw, ref pos);
        for (int i = 0; i < n; i++)
        {
            byte[] key = ReadRaw(raw, ref pos);
            result[key] = ReadRaw(raw, ref pos);
        }
        return result;
    }

    private static int ZigZag(uint v) => (int)(v >> 1) ^ -(int)(v & 1);

    private static uint ReadVarUInt(ReadOnlySpan<byte> d, ref int pos)
    {
        uint v = 0;
        for (int shift = 0; shift < 35; shift += 7)
        {
            byte b = d[pos++];
            v |= (uint)(b & 0x7F) << shift;
            if (b < 0x80) return v;
        }
        throw new InvalidDataException("Bad varint");
    }

    /// <summary>Every element takes at least one bit, so larger counts can only be malformed or hostile.</summary>
    private static int ReadCount(ReadOnlySpan<byte> d, ref int pos)
    {
        uint n = ReadVarUInt(d, ref pos);
        if (n > (long)(d.Length - pos) * 8) throw new InvalidDataException("Bad length");
        return (int)n;
    }

    private static string ReadString(ReadOnlySpan<byte> d, ref int pos)
    {
        int n = ReadCount(d, ref pos);
        string s = Encoding.UTF8.GetString(d.Slice(pos, n));
        pos += n;
        return s;
    }

    private static void Skip(ReadOnlySpan<byte> d, ref int pos, int depth)
    {
        byte type = d[pos++];
        SkipBody(d, ref pos, type, depth);
    }

    private static void SkipVar(ReadOnlySpan<byte> d, ref int pos)
    {
        for (int i = 0; i < 10; i++)
            if (d[pos++] < 0x80) return;
        throw new InvalidDataException("Bad varint");
    }

    private static void Advance(ReadOnlySpan<byte> d, ref int pos, long n)
    {
        if (n < 0 || pos + n > d.Length) throw new InvalidDataException("Value runs past the message");
        pos += (int)n;
    }

    private static void SkipBlobs(ReadOnlySpan<byte> d, ref int pos, int count)
    {
        for (int i = 0; i < count; i++)
        {
            int length = ReadCount(d, ref pos);
            Advance(d, ref pos, length);
        }
    }

    private static void SkipBody(ReadOnlySpan<byte> d, ref int pos, byte type, int depth)
    {
        if (depth > MaxDepth) throw new InvalidDataException("Nested too deeply");
        int n;
        byte key, value;
        switch (type)
        {
            case 8 or (>= 27 and <= 34): // null and constants
                return;
            case 2 or 3 or 11 or 12 or 15 or 16:
                Advance(d, ref pos, 1);
                return;
            case 4 or 13 or 14 or 17 or 18:
                Advance(d, ref pos, 2);
                return;
            case 5:
                Advance(d, ref pos, 4);
                return;
            case 6:
                Advance(d, ref pos, 8);
                return;
            case 9 or 10:
                SkipVar(d, ref pos);
                return;
            case 7 or 67 or >= 128: // string, byte[], custom type (short form)
                SkipBlobs(d, ref pos, 1);
                return;
            case 19: // custom type
                Advance(d, ref pos, 1);
                SkipBlobs(d, ref pos, 1);
                return;
            case 20: // dictionary
                (key, value) = SkipDictionaryHeader(d, ref pos, depth);
                SkipDictionaryElements(d, ref pos, key, value, depth);
                return;
            case 21:
                SkipHashtable(d, ref pos, depth);
                return;
            case 23 or 64: // object[], array of arrays
                n = ReadCount(d, ref pos);
                for (int i = 0; i < n; i++) Skip(d, ref pos, depth + 1);
                return;
            case 66: // bool[] is bit-packed
                n = ReadCount(d, ref pos);
                Advance(d, ref pos, (n + 7L) / 8);
                return;
            case 68:
                n = ReadCount(d, ref pos);
                Advance(d, ref pos, n * 2L);
                return;
            case 69:
                n = ReadCount(d, ref pos);
                Advance(d, ref pos, n * 4L);
                return;
            case 70:
                n = ReadCount(d, ref pos);
                Advance(d, ref pos, n * 8L);
                return;
            case 71: // string[]
                n = ReadCount(d, ref pos);
                SkipBlobs(d, ref pos, n);
                return;
            case 73 or 74: // int[], long[]
                n = ReadCount(d, ref pos);
                for (int i = 0; i < n; i++) SkipVar(d, ref pos);
                return;
            case 83: // custom type[]
                n = ReadCount(d, ref pos);
                Advance(d, ref pos, 1);
                SkipBlobs(d, ref pos, n);
                return;
            case 84: // dictionary[]
                (key, value) = SkipDictionaryHeader(d, ref pos, depth);
                n = ReadCount(d, ref pos);
                for (int i = 0; i < n; i++) SkipDictionaryElements(d, ref pos, key, value, depth + 1);
                return;
            case 85: // hashtable[]
                n = ReadCount(d, ref pos);
                for (int i = 0; i < n; i++) SkipHashtable(d, ref pos, depth + 1);
                return;
            default:
                throw new InvalidDataException($"Unknown Photon type {type}");
        }
    }

    private static void SkipHashtable(ReadOnlySpan<byte> d, ref int pos, int depth)
    {
        if (depth > MaxDepth) throw new InvalidDataException("Nested too deeply");
        int n = ReadCount(d, ref pos);
        for (long i = 0; i < n * 2L; i++) Skip(d, ref pos, depth + 1);
    }

    private static (byte Key, byte Value) SkipDictionaryHeader(ReadOnlySpan<byte> d, ref int pos, int depth)
    {
        if (depth > MaxDepth) throw new InvalidDataException("Nested too deeply");
        byte key = d[pos++], value = d[pos++];
        if (value == 20) SkipDictionaryHeader(d, ref pos, depth + 1);
        else if (value == 64)
        {
            while (d[pos++] == 64) { }
            value = 0; // array values carry their own type
        }
        return (key, value);
    }

    private static void SkipDictionaryElements(ReadOnlySpan<byte> d, ref int pos, byte key, byte value, int depth)
    {
        int n = ReadCount(d, ref pos);
        for (int i = 0; i < n; i++)
        {
            if (key == 0) Skip(d, ref pos, depth + 1);
            else SkipBody(d, ref pos, key, depth + 1);
            if (value == 0) Skip(d, ref pos, depth + 1);
            else SkipBody(d, ref pos, value, depth + 1);
        }
    }
}

/// <summary>A Photon hashtable: raw encoded key to raw encoded value.</summary>
public sealed class PropertyMap : Dictionary<byte[], byte[]>
{
    public PropertyMap() : base(RawComparer.Instance) { }

    public byte[]? Get(byte key) => TryGetValue(Gp.Byte(key), out var v) ? v : null;
    public void Set(byte key, byte[] value) => this[Gp.Byte(key)] = value;

    public void Merge(PropertyMap changes, bool deleteNull)
    {
        foreach (var (key, value) in changes)
        {
            if (deleteNull && value is [8]) Remove(key);
            else this[key] = value;
        }
    }

    public bool Includes(PropertyMap subset) =>
        subset.All(e => TryGetValue(e.Key, out var v) ? v.AsSpan().SequenceEqual(e.Value) : e.Value is [8]);

    private sealed class RawComparer : IEqualityComparer<byte[]>
    {
        public static readonly RawComparer Instance = new();
        public bool Equals(byte[]? a, byte[]? b) => a.AsSpan().SequenceEqual(b);

        public int GetHashCode(byte[] v)
        {
            var h = new HashCode();
            h.AddBytes(v);
            return h.ToHashCode();
        }
    }
}
