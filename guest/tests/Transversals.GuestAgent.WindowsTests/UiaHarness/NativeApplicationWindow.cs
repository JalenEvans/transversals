using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Transversals.GuestAgent.WindowsTests.UiaHarness;

/// <summary>
/// Raw Win32 test windows: <see cref="Create()"/> is shaped like the hidden TApplication window Delphi/VCL
/// apps use to own every form; <see cref="CreateTopLevel"/> is a normal visible window of any class name.
/// Create and Destroy must run on the same thread, and that thread must pump messages (the STA harness
/// thread does).
/// </summary>
internal static class NativeApplicationWindow
{
    private const string ClassName = "TApplication";
    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_CAPTION = 0x00C00000;
    private const uint WS_SYSMENU = 0x00080000;
    private const uint WS_MINIMIZEBOX = 0x00020000;
    private const int ERROR_CLASS_ALREADY_EXISTS = 1410;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    private static readonly Lazy<IntPtr> DefaultWindowProc = new(() =>
        NativeLibrary.GetExport(NativeLibrary.Load("user32.dll"), "DefWindowProcW"));

    private static readonly object RegistrationLock = new();
    private static readonly HashSet<string> RegisteredClasses = new(StringComparer.Ordinal);

    public static IntPtr Create() => CreateWindow(
        ClassName,
        string.Empty,
        WS_POPUP | WS_CAPTION | WS_CLIPSIBLINGS | WS_SYSMENU | WS_MINIMIZEBOX | WS_VISIBLE,
        GetSystemMetrics(SM_CXSCREEN) / 2,
        GetSystemMetrics(SM_CYSCREEN) / 2,
        0,
        0);

    /// <summary>A responsive, visible, normally sized top-level window of the given class, on screen.</summary>
    public static IntPtr CreateTopLevel(string className, string title) => CreateWindow(
        className,
        title,
        WS_OVERLAPPEDWINDOW | WS_VISIBLE,
        x: 60,
        y: 60,
        width: 320,
        height: 200);

    /// <summary>
    /// A hidden window of a fresh class whose messages go to <paramref name="windowProc"/> (a function pointer
    /// the caller keeps alive). The class name must be unique to this window procedure.
    /// </summary>
    public static IntPtr CreateHidden(string className, IntPtr windowProc) =>
        CreateWindow(className, string.Empty, 0, 0, 0, 0, 0, windowProc);

    /// <summary>A visible push button (system BUTTON class) as a child window of <paramref name="parent"/>.</summary>
    public static IntPtr CreateChildButton(IntPtr parent, string text)
    {
        const uint WS_CHILD = 0x40000000;
        IntPtr handle = CreateWindowExW(
            0, "BUTTON", text, WS_CHILD | WS_VISIBLE, 20, 20, 120, 32,
            parent, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (handle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx failed for the child button.");
        return handle;
    }

    /// <summary>A visible single-line native EDIT control as a child window of <paramref name="parent"/>.</summary>
    public static IntPtr CreateChildEdit(IntPtr parent)
    {
        const uint WS_CHILD = 0x40000000;
        const uint WS_BORDER = 0x00800000;
        const uint ES_AUTOHSCROLL = 0x0080;
        IntPtr handle = CreateWindowExW(
            0, "EDIT", string.Empty, WS_CHILD | WS_VISIBLE | WS_BORDER | ES_AUTOHSCROLL, 20, 20, 240, 24,
            parent, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (handle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx failed for the child edit.");
        return handle;
    }

    private static IntPtr CreateWindow(
        string className, string title, uint style, int x, int y, int width, int height, IntPtr? windowProc = null)
    {
        EnsureClassRegistered(className, windowProc ?? DefaultWindowProc.Value);

        IntPtr handle = CreateWindowExW(
            0, className, title, style, x, y, width, height,
            IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (handle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateWindowEx failed for class '{className}'.");
        return handle;
    }

    public static void Destroy(IntPtr handle)
    {
        if (handle != IntPtr.Zero) DestroyWindow(handle);
    }

    private static void EnsureClassRegistered(string className, IntPtr windowProc)
    {
        lock (RegistrationLock)
        {
            if (RegisteredClasses.Contains(className)) return;
            WNDCLASSEX windowClass = new()
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = windowProc,
                hInstance = GetModuleHandleW(null),
                lpszClassName = className,
            };
            if (RegisterClassExW(ref windowClass) == 0 && Marshal.GetLastWin32Error() != ERROR_CLASS_ALREADY_EXISTS)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"RegisterClassEx failed for class '{className}'.");
            RegisteredClasses.Add(className);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);
}
