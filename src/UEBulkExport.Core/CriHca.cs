using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using VGAudio.Codecs.CriHca;
using VGAudio.Containers.Hca;

namespace UEBulkExport;

internal readonly struct CriHcaKey(ulong code, ushort? subkey)
{
    internal ulong EffectiveKey(ushort bankSubkey)
    {
        var value = subkey ?? bankSubkey;
        return value == 0 ? code : unchecked(code * (((ulong)value << 16) | ((ushort)~value + 2UL)));
    }

    internal byte[] ToDecoderSidecar()
    {
        if (subkey is null) return Encoding.ASCII.GetBytes(code.ToString(CultureInfo.InvariantCulture));
        var bytes = new byte[10];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, code);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(8), subkey.Value);
        return bytes;
    }
}

internal static class CriHcaKeyFile
{
    internal const int MaxBytes = 128;
    private const string KeyHint = "Use a nonzero decimal or 0x-prefixed key, or an 8-byte binary HCA key.";

    internal static CriHcaKey Read(string path) => Parse(ReadBytes(path));

    internal static string Fingerprint(string path) => Convert.ToHexString(SHA256.HashData(Read(path).ToDecoderSidecar()));

    internal static CriHcaKey Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw new UserFacingException("The CRI HCA key file is too large.", KeyHint);
        var text = Encoding.UTF8.GetString(bytes).Trim().TrimStart('\uFEFF').Trim();
        var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        var number = hex ? text.AsSpan(2) : text.AsSpan();
        if (ulong.TryParse(number, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out var value))
        {
            if (value != 0) return new CriHcaKey(value, null);
            throw new UserFacingException("The CRI HCA key is zero.", KeyHint);
        }
        if (bytes.Length is 8 or 10)
        {
            value = BinaryPrimitives.ReadUInt64BigEndian(bytes);
            if (value != 0)
                return new CriHcaKey(value, bytes.Length == 10 ? BinaryPrimitives.ReadUInt16BigEndian(bytes[8..]) : null);
        }
        throw new UserFacingException("The CRI HCA key file has an unsupported format.", KeyHint);
    }

    private static byte[] ReadBytes(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxBytes) throw new UserFacingException("The CRI HCA key file is too large.", KeyHint);
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new UserFacingException("The CRI HCA key file could not be read.", "Choose an accessible local key file.");
        }
    }
}

internal static class CriHca
{
    private const int TestFrameCount = 10;
    private delegate bool KeyValidator(CriHcaFrame frame, byte[][] packets,
        VGAudio.Codecs.CriHca.CriHcaKey key, byte[] scratch);
    private static readonly Lazy<KeyValidator> ValidatePackets = new(BindKeyValidator);

    internal static bool IsHca(ReadOnlySpan<byte> data) => data.Length >= 8 &&
        (BinaryPrimitives.ReadUInt32BigEndian(data) & 0x7f7f7f7f) == 0x48434100;

    internal static string? Validate(ReadOnlyMemory<byte> data, CriHcaKey? key, ushort subkey, CancellationToken ct)
    {
        if (!IsHca(data.Span)) return null;
        try
        {
            if (!MemoryMarshal.TryGetArray(data, out var buffer) || buffer.Array is null)
                throw new InvalidDataException("The HCA input is unavailable.");
            using var source = new MemoryStream(buffer.Array, buffer.Offset, buffer.Count, writable: false);
            var structure = new HcaReader { Decrypt = false }.ReadMetadata(source);
            if (structure.Hca.EncryptionType != 56) return null;
            if (key is null)
                return "Encrypted CRI HCA requires --cri-hca-key-file or a matching .hcakey file.";

            var frameSize = structure.Hca.FrameSize;
            var frameCount = structure.Hca.FrameCount;
            var start = structure.HeaderSize;
            if (frameSize < 8 || frameCount <= 0 || start < 8 || start + (long)frameSize * frameCount > data.Length)
                return "The encrypted HCA frame table is truncated or unsupported.";
            var packets = new List<byte[]>(TestFrameCount);
            for (var frame = 0; frame < frameCount && packets.Count < TestFrameCount; frame++)
            {
                ct.ThrowIfCancellationRequested();
                var packet = data.Span.Slice(start + frame * frameSize, frameSize);
                // A blank payload is independent of the key and supplies no evidence.
                if (packet[2..^2].IndexOfAnyExcept((byte)0) >= 0) packets.Add(packet.ToArray());
            }
            var codecKey = new VGAudio.Codecs.CriHca.CriHcaKey(key.Value.EffectiveKey(subkey));
            return packets.Count == 0 || ValidatePackets.Value(new CriHcaFrame(structure.Hca), packets.ToArray(),
                codecKey, new byte[frameSize])
                ? null : "The CRI HCA key did not validate against the encrypted audio frames.";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return "The CRI HCA header or audio frames could not be validated. Check the key and the source bank.";
        }
    }

    // VGAudio 2.2.1 exposes automatic key selection publicly but keeps the single-key test private.
    [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicMethods, typeof(CriHcaEncryption))]
    private static KeyValidator BindKeyValidator() =>
        (typeof(CriHcaEncryption).GetMethod("TestKey", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException("The pinned VGAudio HCA key validator is unavailable."))
        .CreateDelegate<KeyValidator>();
}
