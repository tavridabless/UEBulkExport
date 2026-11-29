using System.Buffers.Binary;

namespace UEBulkExport;

internal sealed record CriAudioBank(ushort Subkey, IReadOnlyList<ReadOnlyMemory<byte>> Tracks)
{
    internal static CriAudioBank? OpenAwb(ReadOnlyMemory<byte> input)
    {
        var data = input.Span;
        if (!data.StartsWith("AFS2"u8)) return null;
        if (data.Length < 16) throw new InvalidDataException("The CRI AWB header is truncated.");

        var offsetWidth = data[5];
        var idWidth = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
        var count = BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
        var alignment = BinaryPrimitives.ReadUInt16LittleEndian(data[12..]);
        var subkey = BinaryPrimitives.ReadUInt16LittleEndian(data[14..]);
        var tableEnd = 16L + (long)count * idWidth + (count + 1L) * offsetWidth;
        if (offsetWidth is not (2 or 4) || idWidth is not (2 or 4) || alignment == 0 || count is < 1 or > 100_000 ||
            tableEnd > data.Length)
            throw new InvalidDataException("The CRI AWB stream table is invalid.");

        var offsets = data[(16 + count * idWidth)..];
        var tracks = new ReadOnlyMemory<byte>[count];
        for (var index = 0; index < count; index++)
        {
            var start = ReadOffset(offsets[(index * offsetWidth)..], offsetWidth);
            var end = ReadOffset(offsets[((index + 1) * offsetWidth)..], offsetWidth);
            start = Align(start, alignment);
            if (end < data.Length) end = Align(end, alignment);
            if (start < tableEnd || end < start || end > data.Length)
                throw new InvalidDataException("A CRI AWB track extends past the end of the bank.");
            tracks[index] = input.Slice((int)start, (int)(end - start));
        }
        return new CriAudioBank(subkey, tracks);
    }

    internal static bool TryGetEmbeddedAwb(ReadOnlyMemory<byte> input, out ReadOnlyMemory<byte> awb)
    {
        // The single ACB Header row points to AwbFile as a binary @UTF column.
        // A zero-length value means the waves are in a companion file.
        awb = default;
        var data = input.Span;
        if (data.Length < 32 || !data.StartsWith("@UTF"u8) || ReadBig(data[4..]) + 8L != data.Length ||
            ReadBig(data[28..]) != 1)
            return false;
        var row = 8 + BinaryPrimitives.ReadUInt16BigEndian(data[10..]);
        var strings = 8L + ReadBig(data[12..]);
        var blobs = 8L + ReadBig(data[16..]);
        var columns = BinaryPrimitives.ReadUInt16BigEndian(data[24..]);
        if (row < 32 || row > strings || strings > blobs || blobs > data.Length ||
            !IsUtfName(data, strings + ReadBig(data[20..]), blobs, "Header\0"u8))
            return false;

        var schema = 32;
        var rowValue = row;
        for (var index = 0; index < columns; index++)
        {
            if (schema + 5 > row) return false;
            var attribute = data[schema];
            var type = attribute & 0x0f;
            var name = strings + ReadBig(data[(schema + 1)..]);
            schema += 5;
            var width = type switch
            {
                0 or 1 => 1,
                2 or 3 => 2,
                4 or 5 or 8 or 10 => 4,
                6 or 7 or 9 or 11 => 8,
                12 => 16,
                _ => 0
            };
            if (width == 0) return false;
            var value = -1;
            if ((attribute & 0x20) != 0)
            {
                value = schema;
                schema += width;
                if (schema > row) return false;
            }
            else if ((attribute & 0x40) != 0)
            {
                value = rowValue;
                rowValue += width;
                if (rowValue > strings) return false;
            }
            if (type != 11 || !IsUtfName(data, name, blobs, "AwbFile\0"u8)) continue;
            if (value < 0) return true;
            var start = blobs + ReadBig(data[value..]);
            var length = ReadBig(data[(value + 4)..]);
            if (length == 0) return true;
            if (start > data.Length || length > data.Length - start) return false;
            awb = input.Slice((int)start, (int)length);
            return true;
        }
        return false;
    }

    private static bool IsUtfName(ReadOnlySpan<byte> data, long offset, long limit, ReadOnlySpan<byte> expected) =>
        offset + expected.Length <= limit && data.Slice((int)offset, expected.Length).SequenceEqual(expected);

    private static uint ReadBig(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32BigEndian(data);

    private static long ReadOffset(ReadOnlySpan<byte> data, int width) => width == 2
        ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt32LittleEndian(data);

    private static long Align(long value, int alignment) => ((value + alignment - 1) / alignment) * alignment;
}
