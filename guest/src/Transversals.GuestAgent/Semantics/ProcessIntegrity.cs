using System.Runtime.InteropServices;
using static Transversals.GuestAgent.Host.Win32.NativeMethods;

namespace Transversals.GuestAgent.Semantics;

/// <summary>
/// Process integrity levels (Low 0x1000, Medium 0x2000, High 0x3000, System 0x4000). Windows blocks a process from
/// reading or driving windows of a process at a higher level (UIPI), so such a window is reported as an elevated
/// target instead of being read. Reading a level sends no window messages, so it is safe on a hung window.
/// </summary>
internal static class ProcessIntegrity
{
    private const int MediumLevel = 0x2000;
    private static int _ownLevel;

    /// <summary>A target is elevated only if its level is known and above the agent's own.</summary>
    internal static bool IsElevatedAbove(int? targetLevel, int ownLevel) =>
        targetLevel is int level && level > ownLevel;

    /// <summary>Whether the process runs above the agent's own level (unknown: not elevated).</summary>
    internal static bool IsElevated(uint processId) =>
        processId != 0 && IsElevatedAbove(LevelOf(processId), OwnLevel);

    /// <summary>A process's integrity level, or null if it cannot be read (fail open). Test seam.</summary>
    internal static Func<uint, int?> LevelOf { get; set; } = ReadLevel;

    /// <summary>
    /// The agent's own integrity level (Medium if unreadable). Test seam; read on first use. Read from both the UI
    /// Automation worker and the host-command thread, so the cache is one int (0 = not read yet; a read of 0 or
    /// failure is stored as Medium) accessed with Volatile, which cannot tear. Two first reads may both compute it;
    /// they get the same value.
    /// </summary>
    internal static int OwnLevel
    {
        get
        {
            int level = Volatile.Read(ref _ownLevel);
            if (level != 0) return level;
            level = ReadLevel((uint)Environment.ProcessId) is int read and > 0 ? read : MediumLevel;
            Volatile.Write(ref _ownLevel, level);
            return level;
        }
        set => Volatile.Write(ref _ownLevel, value);
    }

    // OpenProcess (limited query) -> OpenProcessToken (query) -> TokenIntegrityLevel: the level is the last
    // sub-authority of the label SID. Any failure (exited process, access denied, no Win32) yields null.
    private static int? ReadLevel(uint processId)
    {
        IntPtr process = IntPtr.Zero;
        IntPtr token = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (process == IntPtr.Zero) return null;
            if (!OpenProcessToken(process, TOKEN_QUERY, out token)) return null;

            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int length);
            if (length <= 0) return null;
            buffer = Marshal.AllocHGlobal(length);
            if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out _)) return null;

            // TOKEN_MANDATORY_LABEL starts with SID_AND_ATTRIBUTES, whose first field is the SID pointer.
            IntPtr sid = Marshal.ReadIntPtr(buffer);
            int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
            if (count == 0) return null;
            return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (token != IntPtr.Zero) CloseHandle(token);
            if (process != IntPtr.Zero) CloseHandle(process);
        }
    }
}
