namespace Transversals.GuestAgent.Host;

public sealed record WindowCaptureResult(CapturedImage Image, int ClientWidth, int ClientHeight);

public interface IWindowCapture
{
    /// <summary>Captures the client area of a top-level or child window. Returns null when handle is not a window.</summary>
    WindowCaptureResult? Capture(long handle, int maxLongEdge);
}
