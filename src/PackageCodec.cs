using System.Buffers.Binary;
using System.IO.Compression;
using SevenZip;
using SevenZip.Compression.LZMA;

namespace SuperDepot;

/// <summary>
/// Stored package bytes are a solid LZMA stream (7-Zip's high-ratio method) wrapped around a
/// stored-method ZIP. Legacy ZIP inputs are still accepted and are rewritten to this form on publish.
/// </summary>
public static class PackageCodec
{
    public const byte Version = 1;
    public const byte MethodLzma = 1;
    const int HeaderLength = 15;
    const int MaxDictionary = 16 * 1024 * 1024;
    const int MaxExpanded = 128 * 1024 * 1024 + 16 * 1024 * 1024;

    public static bool IsHighRatio(ReadOnlySpan<byte> package) =>
        package.Length >= 4 &&
        package[0] == (byte)'S' && package[1] == (byte)'D' &&
        package[2] == (byte)'P' && package[3] == (byte)'K';

    /// <summary>ZIP bytes for validation. High-ratio packages are decoded; ZIP is returned unchanged.</summary>
    public static byte[] OpenZip(byte[] package)
    {
        if (package is null) throw new ArgumentNullException(nameof(package));
        if (!IsHighRatio(package)) return package;
        try
        {
            return Decode(package);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidParamException
            or DataErrorException or ArgumentException or OutOfMemoryException)
        {
            throw new InvalidDataException("LZMA 包无效");
        }
    }

    /// <summary>Bytes to store. ZIP is recompressed; an existing high-ratio package is kept.</summary>
    public static byte[] ToStoredPackage(byte[] package)
    {
        if (package is null) throw new ArgumentNullException(nameof(package));
        if (IsHighRatio(package)) return package.ToArray();
        var storedZip = RewriteStored(package);
        return Encode(storedZip);
    }

    static byte[] RewriteStored(byte[] zip)
    {
        using var input = new ZipArchive(new MemoryStream(zip, writable: false));
        using var buffer = new MemoryStream();
        using (var output = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in input.Entries)
            {
                var created = output.CreateEntry(entry.FullName, CompressionLevel.NoCompression);
                created.ExternalAttributes = entry.ExternalAttributes;
                try { created.LastWriteTime = entry.LastWriteTime; }
                catch (ArgumentOutOfRangeException)
                {
                    created.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                }
                if (entry.FullName.EndsWith('/')) continue;
                using var source = entry.Open();
                using var target = created.Open();
                source.CopyTo(target);
            }
        }
        if (buffer.Length > MaxExpanded)
            throw new InvalidDataException("LZMA 展开体积超过上限");
        return buffer.ToArray();
    }

    static byte[] Encode(byte[] storedZip)
    {
        int dict = storedZip.Length < 4096 ? 1 << 16 : 1 << 20;
        while (dict < storedZip.Length && dict < (1 << 23))
            dict <<= 1;

        var encoder = new Encoder();
        encoder.SetCoderProperties(
            new[]
            {
                CoderPropID.DictionarySize,
                CoderPropID.PosStateBits,
                CoderPropID.LitContextBits,
                CoderPropID.LitPosBits,
                CoderPropID.NumFastBytes,
                CoderPropID.MatchFinder,
                CoderPropID.EndMarker
            },
            new object[] { dict, 2, 3, 0, 128, "bt4", true });

        using var props = new MemoryStream();
        using var compressed = new MemoryStream();
        encoder.WriteCoderProperties(props);
        encoder.Code(new MemoryStream(storedZip), compressed, storedZip.Length, -1, null!);
        var propBytes = props.ToArray();
        if (propBytes.Length != 5)
            throw new InvalidDataException("LZMA 属性长度不正确");
        CheckProps(propBytes);

        var payload = compressed.ToArray();
        var output = new byte[HeaderLength + payload.Length];
        output[0] = (byte)'S';
        output[1] = (byte)'D';
        output[2] = (byte)'P';
        output[3] = (byte)'K';
        output[4] = Version;
        output[5] = MethodLzma;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(6), (uint)storedZip.Length);
        propBytes.CopyTo(output.AsSpan(10));
        payload.CopyTo(output.AsSpan(HeaderLength));
        return output;
    }

    static byte[] Decode(byte[] package)
    {
        if (package.Length < HeaderLength)
            throw new InvalidDataException("LZMA 包过短");
        if (package[4] != Version || package[5] != MethodLzma)
            throw new InvalidDataException("不支持的包版本");
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(package.AsSpan(6));
        if (size == 0 || size > MaxExpanded)
            throw new InvalidDataException("LZMA 展开体积超过上限");
        var props = package.AsSpan(10, 5).ToArray();
        CheckProps(props);

        var decoder = new Decoder();
        decoder.SetDecoderProperties(props);
        using var output = new MemoryStream();
        decoder.Code(new MemoryStream(package, HeaderLength, package.Length - HeaderLength),
            output, package.Length - HeaderLength, size, null!);
        var bytes = output.ToArray();
        if (bytes.Length != size)
            throw new InvalidDataException("LZMA 展开长度不符");
        return bytes;
    }

    static void CheckProps(byte[] props)
    {
        if (props.Length != 5 || props[0] >= 9 * 5 * 5)
            throw new InvalidDataException("LZMA 属性无效");
        uint dict = BinaryPrimitives.ReadUInt32LittleEndian(props.AsSpan(1));
        if (dict < 1 || dict > MaxDictionary)
            throw new InvalidDataException("LZMA 字典超过上限");
    }
}
