using System.Buffers.Binary;

namespace UEBulkExport.Tests;

public sealed class AudioRoutingTests
{
    [Theory]
    [InlineData(1, "wav", "WAV PCM", false)]
    [InlineData(2, "wav", "WAV ADPCM", false)]
    [InlineData(0xffff, "wem", "Wwise Vorbis", true)]
    [InlineData(0x3041, "wem", "Wwise Opus", true)]
    public void Riff_subformat_takes_precedence_over_file_extension(int code, string extension, string codec, bool vgmstream)
    {
        var bytes = new byte[22];
        "RIFF"u8.CopyTo(bytes);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20), (ushort)code);

        var route = AudioRouting.Detect("ogg", bytes);

        Assert.Equal(extension, route.Extension);
        Assert.Equal(codec, route.Codec);
        Assert.Equal(vgmstream, route.PreferVgmstream);
    }

    [Theory]
    [InlineData("mp4", "KB2i", "Bink video", false)]
    [InlineData("BINKA_1000_StreamCache", "KB2i", "Bink Audio", true)]
    [InlineData("bin", "BCF1", "Bink Audio", true)]
    [InlineData("bin", "ADAR", "RAD Audio", true)]
    [InlineData("bin", "FSB5", "FMOD FSB5", true)]
    [InlineData("bin", "AFS2", "CRI AWB", true)]
    [InlineData("bin", "CRID", "CRI USM", false)]
    [InlineData("OPUS_31", "Other", "Unreal Opus", true)]
    public void Routes_distinguish_game_audio_from_video(string hint, string signature, string codec, bool vgmstream)
    {
        var route = AudioRouting.Detect(hint, System.Text.Encoding.ASCII.GetBytes(signature));

        Assert.Equal(codec, route.Codec);
        Assert.Equal(vgmstream, route.PreferVgmstream);
    }

    [Fact]
    public async Task Vorbis_passthrough_requires_the_codec_headers_and_intact_pages()
    {
        var identification = new byte[30];
        "\u0001vorbis"u8.CopyTo(identification);
        identification[11] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(identification.AsSpan(12), 44100);
        identification[29] = 1;
        byte[] vorbis =
        [
            .. Page(2, 0, identification),
            .. Page(0, 1, "\u0003vorbis"u8),
            .. Page(0, 2, "\u0005vorbis"u8),
            .. Page(4, 3, [1, 2, 3])
        ];
        byte[] opus = Page(2, 0, "OpusHead"u8);
        var corrupt = (byte[])vorbis.Clone();
        corrupt[^1]++;

        Assert.Equal("Ogg Opus", AudioRouting.Detect("ogg", opus).Codec);
        Assert.False(AudioRouting.CanCopyVorbis(opus));
        Assert.False(AudioRouting.CanCopyVorbis(corrupt));
        Assert.False(AudioRouting.CanCopyVorbis(vorbis.AsSpan(0, vorbis.Length - 1)));
        Assert.True(AudioRouting.CanCopyVorbis(vorbis));

        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "copy.ogg");
        var audio = new Audio(new Options { AudioFormat = AudioFormat.Ogg, FFmpegPath = "missing-ffmpeg" });
        var result = await audio.TryConvertPortableAsync(vorbis, path, AudioFormat.Ogg,
            new("Game/Content/Tone.uasset", null, "OGG"), CancellationToken.None);

        Assert.Equal(AudioConversionStatus.Converted, result);
        Assert.Equal(vorbis, File.ReadAllBytes(path));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, "*" + AtomicFile.TemporarySuffix));
    }

    private static byte[] Page(byte flags, uint sequence, ReadOnlySpan<byte> packet)
    {
        var page = new byte[28 + packet.Length];
        "OggS"u8.CopyTo(page);
        page[5] = flags;
        page[14] = 23;
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18), sequence);
        page[26] = 1;
        page[27] = (byte)packet.Length;
        packet.CopyTo(page.AsSpan(28));

        uint checksum = 0;
        foreach (var value in page)
        {
            checksum ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
                checksum = (checksum << 1) ^ ((checksum & 0x80000000) == 0 ? 0u : 0x04c11db7u);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), checksum);
        return page;
    }
}
