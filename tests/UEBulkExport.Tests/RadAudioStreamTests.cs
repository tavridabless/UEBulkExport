namespace UEBulkExport.Tests;

public sealed class RadAudioStreamTests
{
    [Fact]
    public void Removes_only_the_tables_at_the_start_of_cached_chunks()
    {
        byte[] header = [.. "ADAR"u8, 12, 0];
        byte[] constantTable = [.. "SEEK"u8, 0, 32, 0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 1, 0];
        byte[] variableTable = [.. "SEEK"u8, 1, 2, 0, 0, 0, 0, 0, 1, 0, 32, 0, 0, 0, 2, 0, 0, 0, 0, 0, 1, 0];
        byte[] firstPayload = [0x55, 1, .. "SEEK"u8, 0x55];
        byte[] secondPayload = [0x55, 2, 5];
        byte[] input = [.. header, .. constantTable, .. firstPayload, .. variableTable, .. secondPayload];
        byte[] expected = [.. header, .. firstPayload, .. secondPayload];

        Assert.Equal(expected, RadAudioStream.RemoveChunkSeekTables(input,
            [header.Length, constantTable.Length + firstPayload.Length, variableTable.Length + secondPayload.Length]));
    }

    [Fact]
    public void Does_not_copy_streams_that_have_no_container_seek_tables()
    {
        byte[] input = [.. "ADAR"u8, 0x55, .. "SEEK"u8];

        Assert.Same(input, RadAudioStream.RemoveChunkSeekTables(input, [input.Length]));
    }

    [Fact]
    public void Rejects_truncated_and_mismatched_seek_tables()
    {
        byte[] input = [.. "ADARSEEK"u8, 1, 1, 0, 0, 0, 0, 0, 32, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0x55];

        Assert.Throws<InvalidDataException>(() => RadAudioStream.RemoveChunkSeekTables(input, [4, input.Length - 4]));
        Assert.Throws<InvalidDataException>(() => RadAudioStream.RemoveChunkSeekTables(input, [4, input.Length]));
        Assert.Throws<InvalidDataException>(() => RadAudioStream.RemoveChunkSeekTables(input, [4]));
    }
}
