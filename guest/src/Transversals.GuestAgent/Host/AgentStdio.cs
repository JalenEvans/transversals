using System.Text;

namespace Transversals.GuestAgent.Host;

/// <summary>NDJSON stdio wrappers with explicit UTF-8 (no BOM), independent of the Windows console code page.</summary>
/// <remarks>
/// Console.In/Out decode and encode with the console code page (a legacy ANSI/OEM page on Windows), which turns
/// non-ASCII text into mojibake. These wrap the raw standard streams instead. Both leave the stream open: the
/// standard streams live for the whole process, and disposing them could block on a stalled pipe.
/// </remarks>
public static class AgentStdio
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>UTF-8 line reader; a leading UTF-8 BOM is consumed, never surfaced as text.</summary>
    public static TextReader CreateReader(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return new StreamReader(input, Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: -1, leaveOpen: true);
    }

    /// <summary>
    /// UTF-8 writer that never emits a BOM. Not synchronized: the NDJSON session is its only writer and writes
    /// one response at a time. Callers flush after each line.
    /// </summary>
    public static TextWriter CreateWriter(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        return new StreamWriter(output, Utf8NoBom, bufferSize: -1, leaveOpen: true);
    }
}
