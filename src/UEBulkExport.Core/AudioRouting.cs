using System.Buffers.Binary;

namespace UEBulkExport;

internal readonly record struct AudioRoute(string Extension, string Codec, bool PreferVgmstream = false,
    bool AllowSeekableInput = false, bool Vorbis = false);

internal readonly record struct AudioSourceMetadata(string SourcePath, string? EventName, string SourceCodec,
    string? SourceName = null, int SampleRate = 0, int Channels = 0, string? CodecName = null);

internal static class AudioRouting
{
    private static readonly uint[] OggChecksumTable = BuildOggChecksumTable();

    public static AudioRoute Detect(string hint, ReadOnlySpan<byte> data)
    {
        hint = hint.Trim().TrimStart('.').ToLowerInvariant();
        if (TryReadOggPage(data, out var page) && (page.Flags & 2) != 0)
        {
            var packet = data[page.BodyOffset..page.Length];
            if (packet.StartsWith("\u0001vorbis"u8)) return new("ogg", "Ogg Vorbis", Vorbis: true);
            if (packet.StartsWith("OpusHead"u8)) return new("opus", "Ogg Opus");
            return new("oga", "Ogg");
        }
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WAVE"u8))
            return GetRiffFormat(data) switch
            {
                0xffff => new("wem", "Wwise Vorbis", true),
                0x3041 => new("wem", "Wwise Opus", true),
                0x0002 when hint == "wem" => new("wem", "Wwise ADPCM", true),
                0x0002 => new("wav", "WAV ADPCM"),
                0x0001 or 0x0003 or 0xfffe => new("wav", "WAV PCM"),
                _ when hint == "wem" => new("wem", "Wwise WEM", true),
                _ => new("wav", "WAV")
            };
        if (data.StartsWith("BCF1"u8) || data.StartsWith("UEBA"u8) || Tagged(hint, "binka"))
            return new("binka", "Bink Audio", true);
        if (data.StartsWith("ADAR"u8) || data.StartsWith("RADA"u8) || Tagged(hint, "rada"))
            return new("rada", "RAD Audio", true);
        if (data.StartsWith("FSB5"u8)) return new("fsb", "FMOD FSB5", true);
        if (data.StartsWith("BKHD"u8)) return new("bnk", "Wwise BNK", true);
        if (data.StartsWith("AKPK"u8)) return new("pck", "Wwise PCK", true);
        if (data.StartsWith("AFS2"u8)) return new("awb", "CRI AWB", true);
        if (data.StartsWith("@UTF"u8) && hint != "usm") return new("acb", "CRI ACB", true);
        if (data.Length >= 4 && (data[0] & 0x7f) == 'H' && (data[1] & 0x7f) == 'C' &&
            (data[2] & 0x7f) == 'A' && (data[3] & 0x7f) == 0)
            return new("hca", "CRI HCA", true);
        if (data.StartsWith("UEOPUS"u8) || Tagged(hint, "opus") || hint is "ueopus" or "lopus")
            return new("ueopus", "Unreal Opus", true);
        if (data.StartsWith("fLaC"u8)) return new("flac", "FLAC");
        if (data.StartsWith("ID3"u8) || IsMp3Frame(data)) return new("mp3", "MP3");
        if (data.Length >= 8 && data[4..].StartsWith("ftyp"u8))
            return new(hint is "m4a" or "mov" ? hint : "mp4", "ISO base media", AllowSeekableInput: true);
        if (data.StartsWith("CRID"u8)) return new("usm", "CRI USM", AllowSeekableInput: true);
        if (data.StartsWith("KB2"u8) || data.StartsWith("BIK"u8))
            return new(hint == "bik" ? hint : "bk2", "Bink video", AllowSeekableInput: true);
        if (Tagged(hint, "pcm")) return new("pcm", "Unreal PCM");

        return hint switch
        {
            "bk2" or "bik" or "mp4" or "m4a" or "mov" or "usm" or "webm" or "mkv" =>
                new(hint, hint.ToUpperInvariant(), AllowSeekableInput: true),
            "wem" or "bnk" or "pck" or "bank" or "fsb" or "acb" or "awb" or "hca" or "at9" or "xma" or
                "adx" or "adpcm" => new(hint, hint.ToUpperInvariant(), true),
            "ogg" or "oga" => new("oga", "Ogg"),
            _ => new(hint.Length == 0 ? "bin" : hint, hint.Length == 0 ? "Unknown" : hint.ToUpperInvariant())
        };
    }

    public static bool CanCopyVorbis(ReadOnlySpan<byte> data)
    {
        if (!TryReadOggPage(data, out var first) || first.Flags != 2 || first.Sequence != 0 ||
            first.Length - first.BodyOffset != 30 || !data[first.BodyOffset..].StartsWith("\u0001vorbis"u8))
            return false;
        var identification = data.Slice(first.BodyOffset, 30);
        if (BinaryPrimitives.ReadUInt32LittleEndian(identification[7..]) != 0 || identification[11] == 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(identification[12..]) == 0 || identification[29] != 1)
            return false;

        uint sequence = 0;
        var headers = 0;
        var continued = false;
        while (TryReadOggPage(data, out var page))
        {
            if (page.Serial != first.Serial || page.Sequence != sequence++ ||
                continued != ((page.Flags & 1) != 0) || (page.Flags & 2) != 0 && page.Sequence != 0 ||
                page.Checksum != OggChecksum(data[..page.Length]))
                return false;

            var offset = page.BodyOffset;
            foreach (var segment in data[27..page.BodyOffset])
            {
                if (headers < 3 && !continued)
                {
                    // Vorbis identification, comment and setup packets must precede audio packets.
                    var expected = headers == 0 ? "\u0001vorbis"u8 : headers == 1 ? "\u0003vorbis"u8 : "\u0005vorbis"u8;
                    if (segment < expected.Length || !data[offset..].StartsWith(expected)) return false;
                }
                continued = segment == 255;
                if (!continued) headers++;
                offset += segment;
            }
            data = data[page.Length..];
            if ((page.Flags & 4) != 0) return data.IsEmpty && headers > 3 && !continued;
        }
        return false;
    }

    private static bool Tagged(string hint, string codec) =>
        hint == codec || hint.StartsWith(codec + "_", StringComparison.Ordinal);

    private static bool IsMp3Frame(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0xff && (data[1] & 0xe6) == 0xe2 &&
        (data[1] & 0x18) != 0x08 && (data[2] & 0xf0) != 0xf0 && (data[2] & 0x0c) != 0x0c;

    private static ushort GetRiffFormat(ReadOnlySpan<byte> data)
    {
        data = data[12..];
        while (data.Length >= 8)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            if (data.StartsWith("fmt "u8) && data.Length >= 10 && length >= 2)
                return BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
            var next = 8L + length + (length & 1);
            if (next > data.Length) break;
            data = data[(int)next..];
        }
        return 0;
    }

    private readonly record struct OggPage(int BodyOffset, int Length, byte Flags, uint Serial, uint Sequence,
        uint Checksum);

    private static bool TryReadOggPage(ReadOnlySpan<byte> data, out OggPage page)
    {
        page = default;
        if (data.Length < 27 || !data.StartsWith("OggS"u8) || data[4] != 0 || (data[5] & ~7) != 0) return false;
        var body = 27 + data[26];
        if (body > data.Length) return false;
        var total = body;
        foreach (var segment in data[27..body]) total += segment;
        if (total > data.Length) return false;
        page = new(body, total, data[5], BinaryPrimitives.ReadUInt32LittleEndian(data[14..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[18..]), BinaryPrimitives.ReadUInt32LittleEndian(data[22..]));
        return true;
    }

    private static uint OggChecksum(ReadOnlySpan<byte> data)
    {
        uint checksum = 0;
        for (var index = 0; index < data.Length; index++)
        {
            var value = index is >= 22 and < 26 ? 0 : data[index];
            checksum = (checksum << 8) ^ OggChecksumTable[(byte)((checksum >> 24) ^ value)];
        }
        return checksum;
    }

    private static uint[] BuildOggChecksumTable()
    {
        var table = new uint[256];
        for (var index = 0; index < table.Length; index++)
        {
            var value = (uint)index << 24;
            for (var bit = 0; bit < 8; bit++)
                value = (value << 1) ^ ((value & 0x80000000) == 0 ? 0u : 0x04c11db7u);
            table[index] = value;
        }
        return table;
    }
}
