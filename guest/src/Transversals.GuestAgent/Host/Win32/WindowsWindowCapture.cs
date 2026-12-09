using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Transversals.GuestAgent.Host.Win32;

/// <summary>
/// Captures a window's client area with PrintWindow, so the window is never raised, focused, or required to be
/// unobscured. Downscaled with HALFTONE StretchBlt and encoded as opaque PNG, like <see cref="WindowsScreenCapture"/>.
/// </summary>
public sealed class WindowsWindowCapture : IWindowCapture
{
    public WindowCaptureResult? Capture(long handle, int maxLongEdge)
    {
        if (maxLongEdge < 1) throw new ArgumentOutOfRangeException(nameof(maxLongEdge));

        IntPtr hwnd = new(handle);
        if (handle == 0 || !NativeMethods.IsWindow(hwnd)) return null;

        if (!NativeMethods.GetClientRect(hwnd, out NativeMethods.RECT client))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"GetClientRect failed for window {handle}.");
        int clientWidth = client.Right - client.Left;
        int clientHeight = client.Bottom - client.Top;
        if (clientWidth <= 0 || clientHeight <= 0)
            throw new InvalidOperationException(
                $"Window {handle} has an empty client area ({clientWidth}x{clientHeight}); it may be minimized or hidden.");

        BitmapSource bitmap = CaptureBitmap(hwnd, handle, clientWidth, clientHeight, maxLongEdge);
        return new WindowCaptureResult(WindowsScreenCapture.EncodeOpaquePng(bitmap), clientWidth, clientHeight);
    }

    /// <summary>
    /// Renders the client area at full size with PrintWindow, then downscales into a second bitmap when needed.
    /// All GDI handles are released before returning (the BitmapSource holds its own pixel copy).
    /// </summary>
    private static BitmapSource CaptureBitmap(IntPtr hwnd, long handle, int clientWidth, int clientHeight, int maxLongEdge)
    {
        (int width, int height) = WindowsScreenCapture.FitLongEdge(clientWidth, clientHeight, maxLongEdge);

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            throw new InvalidOperationException("GetDC failed for the screen.");
        IntPtr fullDc = IntPtr.Zero;
        IntPtr fullBitmap = IntPtr.Zero;
        IntPtr scaledDc = IntPtr.Zero;
        IntPtr scaledBitmap = IntPtr.Zero;
        try
        {
            fullDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (fullDc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleDC failed.");
            fullBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, clientWidth, clientHeight);
            if (fullBitmap == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleBitmap failed.");

            IntPtr previousFull = NativeMethods.SelectObject(fullDc, fullBitmap);
            try
            {
                if (!NativeMethods.PrintWindow(
                        hwnd, fullDc, NativeMethods.PW_CLIENTONLY | NativeMethods.PW_RENDERFULLCONTENT))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"PrintWindow failed for window {handle}.");

                if (width == clientWidth && height == clientHeight)
                {
                    NativeMethods.SelectObject(fullDc, previousFull);
                    previousFull = IntPtr.Zero;
                    return ToBitmapSource(fullBitmap);
                }

                scaledDc = NativeMethods.CreateCompatibleDC(screenDc);
                if (scaledDc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleDC failed.");
                scaledBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
                if (scaledBitmap == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleBitmap failed.");

                IntPtr previousScaled = NativeMethods.SelectObject(scaledDc, scaledBitmap);
                NativeMethods.SetStretchBltMode(scaledDc, NativeMethods.HALFTONE);
                NativeMethods.SetBrushOrgEx(scaledDc, 0, 0, IntPtr.Zero);
                bool copied = NativeMethods.StretchBlt(
                    scaledDc, 0, 0, width, height, fullDc, 0, 0, clientWidth, clientHeight, NativeMethods.SRCCOPY);
                int bltError = Marshal.GetLastWin32Error();
                NativeMethods.SelectObject(scaledDc, previousScaled);
                if (!copied) throw new Win32Exception(bltError, "Window image downscale (StretchBlt) failed.");

                return ToBitmapSource(scaledBitmap);
            }
            finally
            {
                if (previousFull != IntPtr.Zero) NativeMethods.SelectObject(fullDc, previousFull);
            }
        }
        finally
        {
            if (scaledBitmap != IntPtr.Zero) NativeMethods.DeleteObject(scaledBitmap);
            if (scaledDc != IntPtr.Zero) NativeMethods.DeleteDC(scaledDc);
            if (fullBitmap != IntPtr.Zero) NativeMethods.DeleteObject(fullBitmap);
            if (fullDc != IntPtr.Zero) NativeMethods.DeleteDC(fullDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static BitmapSource ToBitmapSource(IntPtr bitmap) =>
        Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
}
