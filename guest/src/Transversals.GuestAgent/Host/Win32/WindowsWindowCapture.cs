using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Host.Win32;

/// <summary>
/// Captures a window's client area with PrintWindow, so the window is never raised, focused, or required to be
/// unobscured. The whole root window is rendered (PW_RENDERFULLCONTENT) and the target's client rect is cropped out,
/// which also works for child controls. Downscaled with HALFTONE StretchBlt and encoded as opaque PNG, like
/// <see cref="WindowsScreenCapture"/>.
/// </summary>
public sealed class WindowsWindowCapture : IWindowCapture
{
    public WindowCaptureResult? Capture(long handle, int maxLongEdge)
    {
        if (maxLongEdge < 1) throw new ArgumentOutOfRangeException(nameof(maxLongEdge));

        IntPtr hwnd = new(handle);
        if (handle == 0 || !NativeMethods.IsWindow(hwnd)) return null;

        IntPtr root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero) root = hwnd;
        // Checked first: a minimized root has an off-screen stub rect that would otherwise fail the crop checks
        // with a misleading message.
        if (NativeMethods.IsIconic(root))
            throw new SemanticCapabilityException(
                $"Window {handle} is minimized; restore it first (ui_interact restore, which may change the foreground window) or use take_screenshot.");

        if (!NativeMethods.GetClientRect(hwnd, out NativeMethods.RECT client))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"GetClientRect failed for window {handle}.");
        int clientWidth = client.Right - client.Left;
        int clientHeight = client.Bottom - client.Top;
        if (clientWidth <= 0 || clientHeight <= 0)
            throw new SemanticCapabilityException(
                $"Window {handle} has an empty client area ({clientWidth}x{clientHeight}); it may be minimized or hidden.");

        if (!NativeMethods.GetWindowRect(root, out NativeMethods.RECT windowRect))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"GetWindowRect failed for window {root.ToInt64()}.");
        // Both corners of the client area in screen space, so the crop and the root window rect share one
        // coordinate space (GetClientRect alone is in the target's own, possibly differently scaled, units).
        NativeMethods.POINT origin = default;
        NativeMethods.POINT corner = new() { X = clientWidth, Y = clientHeight };
        if (!NativeMethods.ClientToScreen(hwnd, ref origin) || !NativeMethods.ClientToScreen(hwnd, ref corner))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"ClientToScreen failed for window {handle}.");

        int rootWidth = windowRect.Right - windowRect.Left;
        int rootHeight = windowRect.Bottom - windowRect.Top;
        if (rootWidth <= 0 || rootHeight <= 0)
            throw new SemanticCapabilityException(
                $"Window {handle}'s top-level window has an empty area ({rootWidth}x{rootHeight}); it may be minimized or hidden.");

        int left = origin.X - windowRect.Left;
        int top = origin.Y - windowRect.Top;
        int cropWidth = corner.X - origin.X;
        int cropHeight = corner.Y - origin.Y;
        if (cropWidth < 0 || cropHeight < 0)
            throw new SemanticCapabilityException(
                $"Window {handle} uses a right-to-left mirrored layout, which capture_window does not support; use take_screenshot instead.");
        if (cropWidth == 0 || cropHeight == 0)
            throw new SemanticCapabilityException(
                $"Window {handle} has an empty client area on screen ({cropWidth}x{cropHeight}); it may be minimized or hidden.");
        // Clamping would return an image that no longer matches the reported client size, so refuse instead.
        if (left < 0 || top < 0 || left + cropWidth > rootWidth || top + cropHeight > rootHeight)
            throw new SemanticCapabilityException(
                $"Window {handle} extends outside its top-level window; capture the top-level window instead.");

        BitmapSource bitmap = CaptureBitmap(root, handle, rootWidth, rootHeight, left, top, cropWidth, cropHeight, maxLongEdge);
        return new WindowCaptureResult(WindowsScreenCapture.EncodeOpaquePng(bitmap), clientWidth, clientHeight);
    }

    /// <summary>
    /// Renders the root window with PrintWindow, then copies (or HALFTONE-downscales) the crop rect into a second
    /// bitmap. All GDI handles are released before returning (the BitmapSource holds its own pixel copy).
    /// </summary>
    private static BitmapSource CaptureBitmap(
        IntPtr root,
        long handle,
        int rootWidth,
        int rootHeight,
        int left,
        int top,
        int cropWidth,
        int cropHeight,
        int maxLongEdge)
    {
        (int width, int height) = WindowsScreenCapture.FitLongEdge(cropWidth, cropHeight, maxLongEdge);

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            throw new InvalidOperationException("GetDC failed for the screen.");
        IntPtr fullDc = IntPtr.Zero;
        IntPtr fullBitmap = IntPtr.Zero;
        IntPtr outDc = IntPtr.Zero;
        IntPtr outBitmap = IntPtr.Zero;
        IntPtr previousFull = IntPtr.Zero;
        IntPtr previousOut = IntPtr.Zero;
        try
        {
            fullDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (fullDc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleDC failed.");
            fullBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, rootWidth, rootHeight);
            if (fullBitmap == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleBitmap failed.");
            previousFull = NativeMethods.SelectObject(fullDc, fullBitmap);

            if (!NativeMethods.PrintWindow(root, fullDc, NativeMethods.PW_RENDERFULLCONTENT))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"PrintWindow failed for window {handle}.");

            outDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (outDc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleDC failed.");
            outBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
            if (outBitmap == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleBitmap failed.");
            previousOut = NativeMethods.SelectObject(outDc, outBitmap);

            bool copied;
            if (width == cropWidth && height == cropHeight)
            {
                copied = NativeMethods.BitBlt(outDc, 0, 0, width, height, fullDc, left, top, NativeMethods.SRCCOPY);
            }
            else
            {
                NativeMethods.SetStretchBltMode(outDc, NativeMethods.HALFTONE);
                NativeMethods.SetBrushOrgEx(outDc, 0, 0, IntPtr.Zero);
                copied = NativeMethods.StretchBlt(
                    outDc, 0, 0, width, height, fullDc, left, top, cropWidth, cropHeight, NativeMethods.SRCCOPY);
            }
            int bltError = Marshal.GetLastWin32Error();
            NativeMethods.SelectObject(outDc, previousOut);
            previousOut = IntPtr.Zero;
            if (!copied) throw new Win32Exception(bltError, "Window image crop (BitBlt/StretchBlt) failed.");

            return Imaging.CreateBitmapSourceFromHBitmap(
                outBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
        finally
        {
            if (previousOut != IntPtr.Zero) NativeMethods.SelectObject(outDc, previousOut);
            if (previousFull != IntPtr.Zero) NativeMethods.SelectObject(fullDc, previousFull);
            if (outBitmap != IntPtr.Zero) NativeMethods.DeleteObject(outBitmap);
            if (outDc != IntPtr.Zero) NativeMethods.DeleteDC(outDc);
            if (fullBitmap != IntPtr.Zero) NativeMethods.DeleteObject(fullBitmap);
            if (fullDc != IntPtr.Zero) NativeMethods.DeleteDC(fullDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
