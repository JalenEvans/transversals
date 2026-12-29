using System.Text;
using Transversals.GuestAgent.Host;

namespace Transversals.GuestAgent.Tests;

// A-005 / T19: agent stdio must be UTF-8 regardless of the Windows console code page.
public sealed class AgentStdioTests
{
    private const string NonAscii = "{\"text\":\"abc é😀 xyz\"}";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Returns at most one byte per read, so multi-byte characters and surrogate pairs straddle reads.</summary>
    private sealed class OneByteAtATimeStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream inner = new(bytes);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(count, 1));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void T19_reader_decodes_utf8_lines_exactly()
    {
        using MemoryStream input = new(Utf8NoBom.GetBytes(NonAscii + "\nsecond é\n"));

        TextReader reader = AgentStdio.CreateReader(input);

        Assert.Equal(NonAscii, reader.ReadLine());
        Assert.Equal("second é", reader.ReadLine());
        Assert.Null(reader.ReadLine());
    }

    [Fact]
    public async Task T19_reader_decodes_a_surrogate_pair_split_across_stream_reads()
    {
        using OneByteAtATimeStream input = new(Utf8NoBom.GetBytes(NonAscii + "\n"));

        TextReader reader = AgentStdio.CreateReader(input);

        Assert.Equal(NonAscii, await reader.ReadLineAsync());
    }

    [Fact]
    public void T19_reader_does_not_surface_a_leading_utf8_bom()
    {
        byte[] bytes = [.. Encoding.UTF8.GetPreamble(), .. Utf8NoBom.GetBytes("{\"id\":\"é\"}\n")];
        using MemoryStream input = new(bytes);

        TextReader reader = AgentStdio.CreateReader(input);

        Assert.Equal("{\"id\":\"é\"}", reader.ReadLine());
    }

    [Fact]
    public async Task T19_writer_emits_exact_utf8_bytes_without_a_bom()
    {
        using MemoryStream output = new();
        TextWriter writer = AgentStdio.CreateWriter(output);

        await writer.WriteAsync("é😀\n");
        await writer.FlushAsync();

        byte[] written = output.ToArray();
        Assert.Equal(Utf8NoBom.GetBytes("é😀\n"), written);
        Assert.False(written.Length >= 3 && written[0] == 0xEF && written[1] == 0xBB && written[2] == 0xBF, "BOM emitted.");
    }

    [Fact]
    public async Task T19_writer_does_not_emit_a_bom_on_later_writes_either()
    {
        using MemoryStream output = new();
        TextWriter writer = AgentStdio.CreateWriter(output);

        await writer.WriteAsync("a\n");
        await writer.FlushAsync();
        await writer.WriteAsync("é\n");
        await writer.FlushAsync();

        Assert.Equal(Utf8NoBom.GetBytes("a\né\n"), output.ToArray());
    }

    [Fact]
    public async Task T19_session_round_trip_preserves_non_ascii_through_reader_and_writer()
    {
        const string request = "{\"id\":\"r1\",\"text\":\"é😀 über\"}";
        using MemoryStream input = new(Utf8NoBom.GetBytes(request + "\n"));
        using MemoryStream output = new();
        FakeLineHandler handler = new();

        int code = await NdjsonSessionRunner
            .RunAsync(
                handler.HandleAsync,
                AgentStdio.CreateReader(input),
                AgentStdio.CreateWriter(output),
                TimeSpan.FromSeconds(2),
                CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, code);
        Assert.Equal([request], handler.Snapshot());
        // The session ends each response with the platform's line ending (CRLF on Windows); the host strips the CR.
        Assert.Equal(Utf8NoBom.GetBytes($"resp:{request}{Environment.NewLine}"), output.ToArray());
    }
}
