using System.ComponentModel;
using System.Runtime.InteropServices;
using static Transversals.GuestAgent.Host.Win32.NativeMethods;

namespace Transversals.GuestAgent.Host.Win32;

/// <summary>Synthesizes keyboard and mouse input with SendInput.</summary>
public sealed class WindowsInputSender : IInputSender
{
    private const ushort VK_RETURN = VirtualKeyMap.VK_RETURN;
    private const ushort VK_TAB = VirtualKeyMap.VK_TAB;
    private static readonly TimeSpan ChordEventDelay = TimeSpan.FromMilliseconds(30);

    private static readonly IReadOnlyDictionary<string, ushort> VirtualKeys = VirtualKeyMap.Keys;

    public bool IsKnownKey(string key) => VirtualKeys.ContainsKey(key);

    public void TypeText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<INPUT> inputs = new(text.Length * 2);
        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            switch (character)
            {
                case '\r':
                    if (index + 1 < text.Length && text[index + 1] == '\n') continue;
                    AddVirtualKeyPress(inputs, VK_RETURN);
                    break;
                case '\n':
                    AddVirtualKeyPress(inputs, VK_RETURN);
                    break;
                case '\t':
                    AddVirtualKeyPress(inputs, VK_TAB);
                    break;
                default:
                    inputs.Add(Keyboard(0, character, KEYEVENTF_UNICODE));
                    inputs.Add(Keyboard(0, character, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
                    break;
            }
        }

        Send(inputs);
    }

    public void SendChord(IReadOnlyList<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ushort[] virtualKeys = keys
            .Select(key => VirtualKeys.TryGetValue(key, out ushort vk)
                ? vk
                : throw new ArgumentException($"Unknown key '{key}'.", nameof(keys)))
            .ToArray();

        // One event per SendInput with a pause between: some apps (e.g. Windows 11 Notepad) drop a chord
        // whose events all arrive in a single burst.
        int pressed = 0;
        try
        {
            foreach (ushort vk in virtualKeys)
            {
                if (pressed > 0) Thread.Sleep(ChordEventDelay);
                Send([Keyboard(vk, 0, ExtendedFlag(vk))]);
                pressed++;
            }

            for (; pressed > 0; pressed--)
            {
                Thread.Sleep(ChordEventDelay);
                ushort vk = virtualKeys[pressed - 1];
                Send([Keyboard(vk, 0, ExtendedFlag(vk) | KEYEVENTF_KEYUP)]);
            }
        }
        catch
        {
            ReleasePressedKeys(virtualKeys, pressed);
            throw;
        }
    }

    /// <summary>Best effort: releases the first <paramref name="pressed"/> keys in reverse order, ignoring failures.</summary>
    private static void ReleasePressedKeys(ushort[] virtualKeys, int pressed)
    {
        for (int index = pressed - 1; index >= 0; index--)
        {
            try
            {
                ushort vk = virtualKeys[index];
                Send([Keyboard(vk, 0, ExtendedFlag(vk) | KEYEVENTF_KEYUP)]);
            }
            catch
            {
                // Keep releasing the rest; the original failure is rethrown by the caller.
            }
        }
    }

    public void Click(int x, int y, MouseButton button, bool isDouble)
    {
        ScreenBounds screen = WindowsScreenCapture.ReadVirtualScreen();
        if (screen.Width <= 1 || screen.Height <= 1)
            throw new InvalidOperationException("The virtual screen has no area (no interactive desktop?).");

        // Normalize to 0..65535 across the whole virtual desktop.
        int normalizedX = (int)Math.Round((x - screen.Left) * 65535.0 / (screen.Width - 1));
        int normalizedY = (int)Math.Round((y - screen.Top) * 65535.0 / (screen.Height - 1));
        (uint down, uint up) = button switch
        {
            MouseButton.Left => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
            MouseButton.Right => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            _ => throw new ArgumentOutOfRangeException(nameof(button)),
        };

        const uint position = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        List<INPUT> inputs = [Mouse(normalizedX, normalizedY, position | MOUSEEVENTF_MOVE)];
        int clicks = isDouble ? 2 : 1;
        for (int click = 0; click < clicks; click++)
        {
            inputs.Add(Mouse(normalizedX, normalizedY, position | down));
            inputs.Add(Mouse(normalizedX, normalizedY, position | up));
        }

        Send(inputs);
    }

    private static uint ExtendedFlag(ushort vk) => VirtualKeyMap.IsExtended(vk) ? KEYEVENTF_EXTENDEDKEY : 0;

    private static void AddVirtualKeyPress(List<INPUT> inputs, ushort vk)
    {
        inputs.Add(Keyboard(vk, 0, 0));
        inputs.Add(Keyboard(vk, 0, KEYEVENTF_KEYUP));
    }

    private static INPUT Keyboard(ushort vk, ushort scan, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } },
    };

    private static INPUT Mouse(int dx, int dy, uint flags) => new()
    {
        type = INPUT_MOUSE,
        u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = flags } },
    };

    private static void Send(List<INPUT> inputs)
    {
        if (inputs.Count == 0) return;
        INPUT[] array = inputs.ToArray();
        uint sent = SendInput((uint)array.Length, array, Marshal.SizeOf<INPUT>());
        if (sent != array.Length)
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                $"SendInput delivered {sent} of {array.Length} events (blocked by UIPI or a secure desktop?).");
    }
}
