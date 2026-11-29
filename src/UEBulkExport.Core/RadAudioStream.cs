using System.Buffers.Binary;

namespace UEBulkExport;

internal static class RadAudioStream
{
    internal static bool IsFormat(string? format) => format is not null &&
        (format.Equals("RADA", StringComparison.OrdinalIgnoreCase) ||
         format.StartsWith("RADA_", StringComparison.OrdinalIgnoreCase));

    internal static byte[] RemoveChunkSeekTables(byte[] stream, IEnumerable<int> chunkSizes)
    {
        // Unreal writes a separate seek table at the start of each cached audio chunk.
        // CUE4Parse concatenates the chunks, while RAD decoders expect only the codec data.
        var offsets = new List<(int Start, int Size)>();
        var cursor = 0;
        var remaining = stream.Length;
        foreach (var chunkSize in chunkSizes)
        {
            if (chunkSize < 0 || chunkSize > stream.Length - cursor)
                throw new InvalidDataException("RAD Audio chunk extends outside the exported data.");

            var chunk = stream.AsSpan(cursor, chunkSize);
            if (chunk.StartsWith("SEEK"u8))
            {
                if (!TryReadSeekTableSize(chunk, out var tableSize))
                    throw new InvalidDataException("Invalid UE RAD Audio seek table.");
                offsets.Add((cursor, tableSize));
                remaining -= tableSize;
            }
            cursor += chunkSize;
        }
        if (cursor != stream.Length)
            throw new InvalidDataException("RAD Audio chunks do not cover the exported data.");
        if (offsets.Count == 0) return stream;

        var restored = new byte[remaining];
        var written = 0;
        cursor = 0;
        foreach (var (start, size) in offsets)
        {
            stream.AsSpan(cursor, start - cursor).CopyTo(restored.AsSpan(written));
            written += start - cursor;
            cursor = start + size;
        }
        stream.AsSpan(cursor).CopyTo(restored.AsSpan(written));
        return restored;
    }

    private static bool TryReadSeekTableSize(ReadOnlySpan<byte> chunk, out int size)
    {
        size = 0;
        if (chunk.Length < 5) return false;
        var cursor = 5; // Four-byte magic, one-byte seek-table mode.
        switch (chunk[4])
        {
            case 0: // Constant samples per entry, then an array of offset deltas.
                cursor += 8; // Frames per entry and start time.
                if (!TrySkipDeltas(chunk, ref cursor, out _)) return false;
                break;
            case 1: // Variable samples per entry, with both offset and time deltas.
                if (!TrySkipDeltas(chunk, ref cursor, out var entries)) return false;
                if (chunk.Length - cursor < 4) return false;
                cursor += 4; // Initial sample time.
                if (!TrySkipDeltas(chunk, ref cursor, out var timeEntries) || timeEntries != entries) return false;
                break;
            default:
                return false;
        }
        if (cursor >= chunk.Length) return false;
        size = cursor;
        return true;
    }

    private static bool TrySkipDeltas(ReadOnlySpan<byte> chunk, ref int cursor, out int count)
    {
        count = 0;
        if (chunk.Length - cursor < 4) return false;
        count = BinaryPrimitives.ReadInt32LittleEndian(chunk[cursor..]);
        cursor += 4;
        if (count <= 0 || count > (chunk.Length - cursor) / 2) return false;
        cursor += count * 2;
        return true;
    }
}
