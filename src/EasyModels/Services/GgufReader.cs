using System.Text;

namespace EasyModels.Services;

/// <summary>
/// Reads the metadata at the start of a GGUF file (format version 2 and 3). Only the header is read: the key/value
/// section and the tensor list, never the weights. Spec: https://github.com/ggml-org/ggml/blob/master/docs/gguf.md
/// </summary>
public static class GgufReader
{
    public sealed class Info
    {
        public string Architecture { get; init; } = "";
        public Dictionary<string, object> Values { get; } = [];
        public long FileBytes { get; init; }

        public long? Int(string key) => Values.TryGetValue(key, out var v) ? v switch
        {
            long l => l, ulong u => (long)u, int i => i, uint u2 => u2, short s => s, ushort us => us, byte b => b, sbyte sb => sb,
            bool bo => bo ? 1 : 0,
            long[] arr when arr.Length > 0 => arr.Max(), // per-layer arrays (some models vary head counts by layer)
            _ => null,
        } : null;

        /// <summary>Per-layer values, when the model stores an array (e.g. KV heads that differ between layers).</summary>
        public long[]? Array(string key) => Values.TryGetValue(key, out var v) && v is long[] a ? a : null;

        public long? Arch(string suffix) => Int($"{Architecture}.{suffix}");
    }

    public static Info Read(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        return Read(fs, fs.Length, allowPartial: false);
    }

    /// <summary>
    /// Reads GGUF metadata from a stream (e.g. a MemoryStream fetched via HTTP Range requests).
    /// When <paramref name="allowPartial"/> is true, reaching the end of the buffer early returns whatever
    /// keys were already parsed (architecture & layer counts almost always precede the tokenizer vocabulary).
    /// </summary>
    public static Info Read(Stream stream, long totalFileBytes, bool allowPartial = false)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (r.ReadUInt32() != 0x46554747) throw new InvalidDataException("Not a GGUF file (no GGUF magic).");
        var version = r.ReadUInt32();
        if (version < 2) throw new InvalidDataException($"GGUF version {version} is too old.");
        r.ReadUInt64(); // tensor count
        var kvCount = r.ReadUInt64();
        var values = new Dictionary<string, object>();
        string arch = "";
        for (ulong i = 0; i < kvCount; i++)
        {
            try
            {
                var key = ReadString(r);
                var type = r.ReadUInt32();
                var value = ReadValue(r, type);
                if (value is not null) values[key] = value;
                if (key == "general.architecture" && value is string a) arch = a;
            }
            catch (EndOfStreamException) when (allowPartial)
            {
                break;
            }
        }
        return new Info { FileBytes = totalFileBytes, Architecture = arch }.With(values);
    }

    static Info With(this Info target, Dictionary<string, object> values)
    {
        foreach (var kv in values) target.Values[kv.Key] = kv.Value;
        return target;
    }

    static string ReadString(BinaryReader r)
    {
        var len = r.ReadUInt64();
        if (len > 1 << 24) throw new InvalidDataException("GGUF string too long.");
        var bytes = r.ReadBytes((int)len);
        if (bytes.Length < (int)len) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    // Returns numbers as long (or double), strings as string, numeric arrays as long[]; other arrays are skipped (null).
    static object? ReadValue(BinaryReader r, uint type) => type switch
    {
        0 => (long)r.ReadByte(),
        1 => (long)r.ReadSByte(),
        2 => (long)r.ReadUInt16(),
        3 => (long)r.ReadInt16(),
        4 => (long)r.ReadUInt32(),
        5 => (long)r.ReadInt32(),
        6 => (double)r.ReadSingle(),
        7 => r.ReadByte() != 0,
        8 => ReadString(r),
        9 => ReadArray(r),
        10 => (long)r.ReadUInt64(),
        11 => r.ReadInt64(),
        12 => r.ReadDouble(),
        _ => throw new InvalidDataException($"Unknown GGUF value type {type}."),
    };

    static object? ReadArray(BinaryReader r)
    {
        var itemType = r.ReadUInt32();
        var count = r.ReadUInt64();
        if (itemType is 8)
        {
            for (ulong i = 0; i < count; i++)
            {
                var slen = (long)r.ReadUInt64();
                if (r.BaseStream.Position + slen > r.BaseStream.Length) throw new EndOfStreamException();
                r.BaseStream.Seek(slen, SeekOrigin.Current); // e.g. the vocabulary
            }
            return null;
        }
        if (itemType is 9) throw new InvalidDataException("Nested GGUF arrays are not supported.");
        var size = itemType switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => 0 };
        if (size == 0) throw new InvalidDataException($"Unknown GGUF array type {itemType}.");
        if (count > 4096 || itemType is 6 or 12) // long arrays (token types, scores) are not needed
        {
            var skip = (long)count * size;
            if (r.BaseStream.Position + skip > r.BaseStream.Length) throw new EndOfStreamException();
            r.BaseStream.Seek(skip, SeekOrigin.Current);
            return null;
        }
        var arr = new long[count];
        for (ulong i = 0; i < count; i++) arr[i] = Convert.ToInt64(ReadValue(r, itemType));
        return arr;
    }
}
