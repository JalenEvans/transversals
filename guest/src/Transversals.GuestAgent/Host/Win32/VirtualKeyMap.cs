namespace Transversals.GuestAgent.Host.Win32;

/// <summary>Normalized key names to Win32 virtual-key codes, shared by SendInput and window-message input.</summary>
internal static class VirtualKeyMap
{
    internal const ushort VK_RETURN = 0x0D;
    internal const ushort VK_TAB = 0x09;
    internal const ushort VK_MENU = 0x12;

    internal static readonly IReadOnlyDictionary<string, ushort> Keys = Build();

    // Keys that need the extended-key flag to avoid being read as their numpad twins.
    private static readonly HashSet<ushort> ExtendedKeys =
    [
        0x21, 0x22, 0x23, 0x24, // pageup, pagedown, end, home
        0x25, 0x26, 0x27, 0x28, // left, up, right, down
        0x2D, 0x2E,             // insert, delete
        0x5B,                   // left win
    ];

    internal static bool IsExtended(ushort vk) => ExtendedKeys.Contains(vk);

    internal static ushort Resolve(string key) =>
        Keys.TryGetValue(key, out ushort vk) ? vk : throw new ArgumentException($"Unknown key '{key}'.", nameof(key));

    private static Dictionary<string, ushort> Build()
    {
        Dictionary<string, ushort> map = new(StringComparer.Ordinal)
        {
            ["ctrl"] = 0x11,
            ["shift"] = 0x10,
            ["alt"] = VK_MENU,
            ["win"] = 0x5B,
            ["enter"] = VK_RETURN,
            ["tab"] = VK_TAB,
            ["esc"] = 0x1B,
            ["space"] = 0x20,
            ["backspace"] = 0x08,
            ["delete"] = 0x2E,
            ["insert"] = 0x2D,
            ["home"] = 0x24,
            ["end"] = 0x23,
            ["pageup"] = 0x21,
            ["pagedown"] = 0x22,
            ["left"] = 0x25,
            ["up"] = 0x26,
            ["right"] = 0x27,
            ["down"] = 0x28,
        };
        for (char letter = 'a'; letter <= 'z'; letter++)
            map[letter.ToString()] = (ushort)('A' + (letter - 'a'));
        for (char digit = '0'; digit <= '9'; digit++)
            map[digit.ToString()] = digit;
        for (int function = 1; function <= 24; function++)
            map[$"f{function}"] = (ushort)(0x70 + function - 1);
        return map;
    }
}
