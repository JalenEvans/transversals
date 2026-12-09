namespace Transversals.GuestAgent.Host;

public interface IWindowMessenger
{
    bool Exists(long handle);

    bool IsKnownKey(string key);

    void SetText(long handle, string text);

    void TypeText(long handle, string text);

    void SendChord(long handle, IReadOnlyList<string> keys);

    /// <summary>x/y null =&gt; BM_CLICK; otherwise client-coordinate button messages.</summary>
    void Click(long handle, int? x, int? y, MouseButton button, bool isDouble);
}
