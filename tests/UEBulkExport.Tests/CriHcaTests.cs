using System.Buffers.Binary;
using VGAudio.Containers.Hca;
using VGAudio.Formats.Pcm16;
using VGAudio.Utilities;

namespace UEBulkExport.Tests;

public sealed class CriHcaTests
{
    [Fact]
    public void Encrypted_awb_uses_its_subkey_and_rejects_missing_or_wrong_keys()
    {
        const ushort subkey = 0x7462;
        var goodKey = CriHcaKeyFile.Parse("280659805470727247\n"u8);
        var wrongKey = CriHcaKeyFile.Parse("107259026251395909"u8);
        const int rate = 32000;
        var pcm = Enumerable.Range(0, rate)
            .Select(index => (short)(18000 * Math.Sin(2 * Math.PI * 431 * index / rate))).ToArray();
        var encrypted = new HcaWriter().GetFile(new Pcm16Format([pcm], rate), new HcaConfiguration());
        EncryptHca(encrypted, new VGAudio.Codecs.CriHca.CriHcaKey(goodKey.EffectiveKey(subkey)));
        var bank = new byte[32 + encrypted.Length];
        "AFS2"u8.CopyTo(bank);
        bank[4] = 1;
        bank[5] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(bank.AsSpan(6), 2);
        BinaryPrimitives.WriteInt32LittleEndian(bank.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bank.AsSpan(12), 32);
        BinaryPrimitives.WriteUInt16LittleEndian(bank.AsSpan(14), subkey);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(18), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(22), (uint)bank.Length);
        encrypted.CopyTo(bank, 32);

        var awb = Assert.IsType<CriAudioBank>(CriAudioBank.OpenAwb(bank));
        var stream = Assert.Single(awb.Tracks);
        Assert.Equal(subkey, awb.Subkey);
        Assert.Null(CriHca.Validate(stream, goodKey, awb.Subkey, CancellationToken.None));
        Assert.Contains("did not validate", CriHca.Validate(stream, wrongKey, awb.Subkey, CancellationToken.None));
        Assert.Contains(".hcakey", CriHca.Validate(stream, null, awb.Subkey, CancellationToken.None));
    }

    [Fact]
    public void Ten_byte_key_overrides_the_awb_subkey()
    {
        Span<byte> key = stackalloc byte[10];
        BinaryPrimitives.WriteUInt64BigEndian(key, 0x02030405060708);
        BinaryPrimitives.WriteUInt16BigEndian(key[8..], 0x000b);
        var parsed = CriHcaKeyFile.Parse(key);
        var expected = new CriHcaKey(0x02030405060708, null).EffectiveKey(0x000b);

        Assert.Equal(expected, parsed.EffectiveKey(0x42));
        Assert.True(key.SequenceEqual(parsed.ToDecoderSidecar()));
    }

    private static void EncryptHca(byte[] stream, VGAudio.Codecs.CriHca.CriHcaKey key)
    {
        // The pinned VGAudio writer produces plaintext even when given an encryption key.
        // Construct a real type-56 test stream with its public substitution table.
        using var input = new MemoryStream(stream, writable: false);
        var header = new HcaReader { Decrypt = false }.ReadMetadata(input);
        var cipher = stream.AsSpan(0, header.HeaderSize).IndexOf("ciph"u8);
        Assert.True(cipher >= 0);
        BinaryPrimitives.WriteUInt16BigEndian(stream.AsSpan(cipher + 4), 56);
        var crc = new Crc16(0x8005);
        BinaryPrimitives.WriteUInt16BigEndian(stream.AsSpan(header.HeaderSize - 2),
            crc.Compute(stream, header.HeaderSize - 2));
        for (var index = 0; index < header.Hca.FrameCount; index++)
        {
            var offset = header.HeaderSize + index * header.Hca.FrameSize;
            var packet = stream.AsSpan(offset, header.Hca.FrameSize).ToArray();
            for (var i = 0; i < packet.Length - 2; i++) packet[i] = key.EncryptionTable[packet[i]];
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(packet.Length - 2), crc.Compute(packet, packet.Length - 2));
            packet.CopyTo(stream, offset);
        }
    }
}
