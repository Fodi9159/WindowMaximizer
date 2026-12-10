using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// WindowMaximizer: remembers whether each top-level window was closed
// maximized, and re-maximizes it the next time it opens; windows closed
// normal reopen with their saved position/size. Works for classic
// Win32 windows and UWP apps (ApplicationFrameHost frame windows).
//
// Runs in the system tray. Right-click the icon for the menu: "Start with
// Windows (elevated)" (creates/removes a logon scheduled task) and "Exit".
// The app always runs elevated (requireAdministrator in app.manifest).
//
// State is stored per window "key" in HKCU\Software\WindowMaximizer.
// A window's key is "<exe>|<pathHash>|<class>" (plus "|<title>" for UWP frame
// windows, which share exe/class across apps, and Explorer windows, which share
// exe/class across folders - the title is what separates them). The path hash
// keeps two same-named programs in different folders apart.
//
// NOTE: window text is read with SendMessageTimeout(SMTO_ABORTIFHUNG) and
// only for UWP frame and Explorer windows, because plain GetWindowText blocks
// forever if any window on the system has a hung thread.

internal static partial class Program
{
    // ---- P/Invoke ----
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? pszSubAppName, string? pszSubIdList);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_TRANSIENTWINDOW = 3;
    private const int WM_SETTINGCHANGE = 0x001A;

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint PROC_QUERY_LIMITED_INFO = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    private const uint EVENT_OBJECT_CREATE = 0x8000;
    private const uint EVENT_OBJECT_DESTROY = 0x8001;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint EVENT_OBJECT_HIDE = 0x8003;
    private const uint EVENT_OBJECT_STATECHANGE = 0x800A;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const int OBJID_WINDOW = 0;
    private const int STATE_SYSTEM_MINIMIZED = 0x8;
    private const int STATE_SYSTEM_MAXIMIZED = 0x10;

    private const uint GW_OWNER = 4;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int WS_MAXIMIZEBOX = 0x00010000;
    private const int WS_MAXIMIZE = 0x01000000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const uint DWMWA_CLOAKED = 14;
    private const int SW_SHOWMAXIMIZED = 3;
    private const int SW_SHOWMINIMIZED = 2;
    private const int SW_SHOWNORMAL = 1;
    private const int WPF_RESTORETOMAXIMIZED = 0x0002;

    private const int WH_MOUSE_LL = 14;
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_DOWN = 0x28;
    private const int VK_SPACE = 0x20;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_MENU = 0x12;

    private const uint WM_GETTEXT = 0x000D;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private const string RegRoot = @"Software\WindowMaximizer";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "WindowMaximizer";
    private const string AutoStartTaskName = "WindowMaximizer";
    private const string AutoStartOptOutValue = "AutoStartOptOut";
    private const string UwpFrameExe = "ApplicationFrameHost.exe";
    // A title can contain almost anything, so use a control-character sentinel
    // that a real title is not expected to carry.
    internal const string TitleFallbackMarker = "\u0001wm-title-independent";

    private sealed class WinInfo
    {
        public required uint Pid;
        public required string Exe;
        public required string ExePath;
        public required string Class;
        public required string Title;
        public required bool Maximized;
        public required int ShowCmd;
        public required RECT NormalBounds;
        // Per-window disambiguation: the first live window of a base key is instance
        // 1 (plain key), the second 2, etc. Assigned when the window is first seen
        // and kept until it closes, so z-order churn never swaps identities. A closed
        // window's index is freed, so a reopened window takes it back and finds its
        // own record. Two same-title windows (two "Untitled - Notepad") keep separate
        // records instead of sharing one key.
        // ponytail: positional allocation; if two same-title windows close with
        // different states and reopen in swapped order, state follows order (the app
        // itself decides which window is "the same" - unknowable).
        public required int Instance;
        // WPF windows carry a per-launch random GUID in their class (HwndWrapper[App;;<guid>])
        // and Avalonia windows use the same idea with a dash (Avalonia-<guid>) that is
        // regenerated for every window on every launch; strip it so the key is stable
        // across launches and "closed maximized" restores.
        // ponytail: only strips a 36-char hex GUID, other classes untouched.
        private string? _baseKey;
        // Exe/Class/Title/ExePath are required and never change, so this is
        // computed once per window instead of on every access in the hot loops.
        public string BaseKey => _baseKey ??= BuildBaseKey(Exe, Class, Title, ExePath);
        // The old path-free key. Records written before path-aware keys still
        // work: reads fall back to this, then the first close writes the new key.
        public string LegacyBaseKey => BuildBaseKey(Exe, Class, Title);
        // Registry key: base key plus an instance suffix for siblings of the same
        // base key.
        public string Key => Instance <= 1 ? BaseKey : $"{BaseKey}|#{Instance}";
        public string LegacyKey => Instance <= 1 ? LegacyBaseKey : $"{LegacyBaseKey}|#{Instance}";
        // A separate record used only when the title-derived key misses. It is
        // never consulted before the exact key, so an explicit normal close
        // still wins over a fallback written by another window.
        public string? FallbackKey
        {
            get
            {
                string? baseKey = Program.TitleFallbackKey(Exe, Class, Title, ExePath);
                return baseKey == null ? null : Instance <= 1 ? baseKey : $"{baseKey}|#{Instance}";
            }
        }
    }

    // ponytail: compiled once; the patterns are fixed-length so this avoids re-parsing every call.
    private static readonly Regex WpfGuidSuffix = new(@";[0-9a-fA-F-]{36}", RegexOptions.Compiled);
    // Avalonia-<8>-<4>-<4>-<4>-<12>; the class is otherwise the literal "Avalonia".
    private static readonly Regex AvaloniaGuidSuffix = new(
        @"-[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
        RegexOptions.Compiled);

    internal static string StableClass(string cls)
    {
        string stable = WpfGuidSuffix.Replace(cls, "");
        // Only Avalonia classes carry this shape; leave every other class alone.
        if (stable.StartsWith("Avalonia-", StringComparison.Ordinal))
            stable = AvaloniaGuidSuffix.Replace(stable, "");
        return stable;
    }

    internal static string BuildBaseKey(string exe, string cls, string title, string? exePath = null)
    {
        string stable = StableClass(cls);
        // The path segment separates two different programs that happen to share
        // an exe name. Omitting it keeps the old key shape for tests and for the
        // legacy fallback used by records written before this field existed.
        string path = string.IsNullOrEmpty(exePath) ? "" : "|" + PathHash(exePath);
        return string.IsNullOrEmpty(title)
            ? $"{exe}{path}|{stable}"
            : $"{exe}{path}|{stable}|{title}";
    }

    internal static string PathHash(string path)
    {
        string normalized = path.Trim().ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..12].ToLowerInvariant();
    }

    // Titled windows normally use their title as part of their identity. Apps
    // such as browsers, terminals and editors change it during the window's
    // life, so remember an additional title-independent record. Explorer
    // folders and UWP apps are excluded: their titles distinguish genuinely
    // separate windows that must never share state.
    internal static string? TitleFallbackKey(string exe, string cls, string title, string? exePath = null)
    {
        if (string.IsNullOrEmpty(title)) return null;
        if (exe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
            && StableClass(cls).Equals("CabinetWClass", StringComparison.Ordinal))
            return null;
        if (exe.Equals(UwpFrameExe, StringComparison.OrdinalIgnoreCase)) return null;
        return BuildBaseKey(exe, cls, TitleFallbackMarker, exePath);
    }

    internal static bool ShouldAutoStart(bool enabled, bool optedOut) => !enabled && !optedOut;

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Shell_DwmTabWindow",
    };

    // Standard Win32 dialogs build their children asynchronously during
    // WM_INITDIALOG (e.g. cleanmgr's "Disk Cleanup for (C:)" populates its file
    // list while scanning), and ANY placement write during that phase - even a
    // move-only SetWindowPos a full second after the dialog is visible - breaks
    // child creation and leaves the dialog blank (cleanmgr, verified 2026-11).
    // There is no external signal for "scan finished" (list items are data, not
    // child windows), and once cleanmgr is initialized it REJECTS external moves
    // outright (SetWindowPos returns TRUE but WM_WINDOWPOSCHANGING is forced to
    // SWP_NOMOVE), so a deferred move would be a no-op anyway. Dialogs are
    // therefore observe-only: their close position is recorded, but nothing is
    // ever sent to them. The maximized path still applies (dialogs are almost
    // never maximized, and a maximized record on one means the user explicitly
    // put it there).
    private static bool IsDialogClass(string cls) =>
        cls.Equals("#32770", StringComparison.Ordinal);

    // ---------------------------------------------------------------------
    // Timers
    //
    // Every timing value the watcher uses is a registry setting, not a compiled
    // constant. HKCU\Software\WindowMaximizer holds DWORD millisecond values; the
    // tray "Timers..." dialog edits all of them. Values are re-read at most once a
    // second, so a change applies while the app is running.
    //
    // The two settle values explain the blank-window bug: every app can still be
    // building its native window when Windows first reports it (Win32 dialogs fill
    // children in WM_INITDIALOG, Qt apps recreate the native window in steps,
    // Chromium shells reparent a transitory top-level window). A placement write
    // in that phase can blank the window, so a window is not written to until it
    // has been on screen for a settle delay. A lone window gets the short base;
    // once its process has another visible window (a tab moved to a new window, a
    // split, a dialog stack) it gets the multi-window value. ONLYOFFICE "unpin tab
    // to window" is the multi-window case: it creates several short-lived windows
    // while it moves the tab.
    // ---------------------------------------------------------------------
    private sealed class TimerSpec
    {
        public required string Name;
        public required string Label;
        public required string Group;
        public required int Default;
        public required int Min;
        public required int Max;
        public int Step = 50;
        public string Hint = "";
        public string OffHint = "";
    }

    private static class Timing
    {
        public const string SettleValueName = "SettleMs";
        private static readonly TimerSpec[] Specs =
        {
            new() { Name = "BaseSettleMs", Label = "Single-window settle", Group = "Settle (milliseconds)",
                Default = 150, Min = 0, Max = 10000, Step = 50,
                Hint = "Wait before placing a lone window; 0 = immediate.",
                OffHint = "No settle delay." },
            new() { Name = "SettleMs", Label = "Multi-window settle", Group = "Settle (milliseconds)",
                Default = 500, Min = 0, Max = 10000, Step = 50,
                Hint = "Wait while the app has several windows (e.g. a tab moved to a new window); 0 = immediate.",
                OffHint = "No settle delay." },
            new() { Name = "CandidatePollMs", Label = "Candidate recheck", Group = "Polling (milliseconds)",
                Default = 100, Min = 10, Max = 1000, Step = 10,
                Hint = "Recheck rate for a just-opened window while its title settles.",
                OffHint = "Skip this recheck and use the next poll." },
            new() { Name = "FastPollMs", Label = "Fast placement poll", Group = "Polling (milliseconds)",
                Default = 200, Min = 50, Max = 5000, Step = 50,
                Hint = "Placement poll while a maximized window exists.",
                OffHint = "No fast poll; fall back to the safety poll." },
            new() { Name = "ReopenPollMs", Label = "Full pass poll", Group = "Polling (milliseconds)",
                Default = 250, Min = 50, Max = 5000, Step = 50,
                Hint = "Full-pass rate while a reopen, close or restore is pending.",
                OffHint = "No fast full pass; fall back to the safety poll." },
            new() { Name = "FallbackPollMs", Label = "Fallback safety poll", Group = "Polling (milliseconds)",
                Default = 2000, Min = 250, Max = 60000, Step = 250,
                Hint = "Idle safety-net poll for events the shell hook misses.",
                OffHint = "No idle poll; only events wake the watcher." },
            new() { Name = "CandidateFallbackMs", Label = "No-poll candidate recheck", Group = "Polling (milliseconds)",
                Default = 100, Min = 10, Max = 2000, Step = 10,
                Hint = "Recheck rate for a just-opened window when every other poll is off.",
                OffHint = "Stop rechecking; only a new event can resolve it." },
            new() { Name = "TextTimeoutMs", Label = "Window text read", Group = "Timeouts (milliseconds)",
                Default = 300, Min = 50, Max = 5000, Step = 50,
                Hint = "SendMessageTimeout limit for reading a window title.",
                OffHint = "No wait for a hung window; its title may be missed." },
            new() { Name = "RestoreGiveUpMs", Label = "Restore warning delay", Group = "Timeouts (milliseconds)",
                Default = 15000, Min = 1000, Max = 120000, Step = 1000,
                Hint = "When to warn that a window is refusing a restore; retrying continues.",
                OffHint = "Never warn; keep retrying." },
            new() { Name = "RestoreRetryMs", Label = "Restore retry gap", Group = "Timeouts (milliseconds)",
                Default = 1000, Min = 100, Max = 10000, Step = 100,
                Hint = "Minimum gap between attempts to restore a window that refuses.",
                OffHint = "Retry on every pass." },
            new() { Name = "ShellLookupMs", Label = "Explorer folder lookup", Group = "Timeouts (milliseconds)",
                Default = 250, Min = 10, Max = 5000, Step = 50,
                Hint = "How long to wait for Explorer's shell location before using its title.",
                OffHint = "Skip the fast folder lookup; wait for the folder title." },
            new() { Name = "ShellLookupRetryMs", Label = "Explorer lookup retry", Group = "Timeouts (milliseconds)",
                Default = 30000, Min = 1000, Max = 300000, Step = 1000,
                Hint = "Delay before retrying after two timed-out Explorer lookups.",
                OffHint = "Stay on the folder-title path until restart." },
            new() { Name = "OpenReassertMs", Label = "Open re-assert window", Group = "Window state (milliseconds)",
                Default = 2000, Min = 0, Max = 20000, Step = 100,
                Hint = "How long after an automatic open restore an app self-demote is put back.",
                OffHint = "No startup self-demote correction." },
            new() { Name = "UserRestoreMs", Label = "User restore click window", Group = "Window state (milliseconds)",
                Default = 1500, Min = 0, Max = 10000, Step = 100,
                Hint = "How long a caption/taskbar Restore click suppresses the startup re-assert.",
                OffHint = "Ignore user restore clicks." },
            new() { Name = "TeardownGraceMs", Label = "Un-maximize commit", Group = "Window state (milliseconds)",
                Default = 650, Min = 0, Max = 10000, Step = 50,
                Hint = "How long a normal reading must last before it is treated as a real restore.",
                OffHint = "Commit the restore immediately." },
            new() { Name = "MaximizeHistoryMs", Label = "Maximize history", Group = "Window state (milliseconds)",
                Default = 2500, Min = 0, Max = 20000, Step = 100,
                Hint = "How long a recent maximize can decide the close state and fast polling.",
                OffHint = "No maximize history." },
            new() { Name = "ReappearGraceMs", Label = "Reappear grace", Group = "Window state (milliseconds)",
                Default = 2000, Min = 0, Max = 20000, Step = 100,
                Hint = "How long a re-shown window is watched for a self-demote.",
                OffHint = "No reappear handling." },
            new() { Name = "TitleSettleMs", Label = "Title settle", Group = "Window state (milliseconds)",
                Default = 5000, Min = 0, Max = 60000, Step = 100,
                Hint = "How long Explorer's generic title may settle into the folder name.",
                OffHint = "No title-settle retries." },
            new() { Name = "ReopenGraceMs", Label = "Reopen grace", Group = "Window state (milliseconds)",
                Default = 5000, Min = 0, Max = 60000, Step = 100,
                Hint = "How long after a close a re-show counts as a reopen.",
                OffHint = "No reopen grace." },
            new() { Name = "CloseSettleMs", Label = "Close group settle", Group = "Close grouping (milliseconds)",
                Default = 1000, Min = 0, Max = 30000, Step = 100,
                Hint = "Quiet time before a close group is written.",
                OffHint = "Write the close immediately." },
            new() { Name = "CloseGroupMs", Label = "Close group maximum", Group = "Close grouping (milliseconds)",
                Default = 3000, Min = 0, Max = 60000, Step = 100,
                Hint = "Maximum time a close group waits for sibling closes.",
                OffHint = "Write the close immediately." },
            new() { Name = "StateCleanupMs", Label = "State cleanup", Group = "Close grouping (milliseconds)",
                Default = 10000, Min = 0, Max = 60000, Step = 1000,
                Hint = "How often stale per-window bookkeeping is pruned.",
                OffHint = "Never prune; state stays until restart." },
            new() { Name = "RecordKeepDays", Label = "Close record age", Group = "Close grouping (milliseconds)",
                Default = 30, Min = 1, Max = 365, Step = 1,
                Hint = "How long an app's close state is kept without a new close.",
                OffHint = "Never prune; state stays until restart." },
        };

        private static readonly Dictionary<string, TimerSpec> ByName =
            Specs.ToDictionary(s => s.Name, StringComparer.Ordinal);
        private static readonly object Sync = new();
        private static readonly Dictionary<string, int> Values = new(StringComparer.Ordinal);
        private static readonly HashSet<string> Disabled = new(StringComparer.Ordinal);
        private static long _readAt;
        private static bool _loaded;
        private static volatile int _settleOverride = -1; // --settle, wins over registry

        public static IReadOnlyList<TimerSpec> All => Specs;

        public static int BaseSettleMs => IsEnabled("BaseSettleMs") ? Get("BaseSettleMs") : 0;
        public static int CandidatePollMs => Get("CandidatePollMs");
        public static int FastPollMs => Get("FastPollMs");
        public static int ReopenPollMs => Get("ReopenPollMs");
        public static int FallbackPollMs => Get("FallbackPollMs");
        public static uint TextTimeoutMs => (uint)Get("TextTimeoutMs");
        public static int RestoreGiveUpMs => Get("RestoreGiveUpMs");
        public static int CandidateFallbackMs => Get("CandidateFallbackMs");
        public static int RestoreRetryMs => IsEnabled("RestoreRetryMs") ? Get("RestoreRetryMs") : 0;
        public static int ShellLookupMs => IsEnabled("ShellLookupMs") ? Get("ShellLookupMs") : 0;
        public static int ShellLookupRetryMs => IsEnabled("ShellLookupRetryMs") ? Get("ShellLookupRetryMs") : 0;
        public static int OpenReassertMs => IsEnabled("OpenReassertMs") ? Get("OpenReassertMs") : 0;
        public static int UserRestoreMs => IsEnabled("UserRestoreMs") ? Get("UserRestoreMs") : 0;
        public static int TeardownGraceMs => IsEnabled("TeardownGraceMs") ? Get("TeardownGraceMs") : 0;
        public static int MaximizeHistoryMs => IsEnabled("MaximizeHistoryMs") ? Get("MaximizeHistoryMs") : 0;
        public static int ReappearGraceMs => IsEnabled("ReappearGraceMs") ? Get("ReappearGraceMs") : 0;
        public static int TitleSettleMs => IsEnabled("TitleSettleMs") ? Get("TitleSettleMs") : 0;
        public static int ReopenGraceMs => IsEnabled("ReopenGraceMs") ? Get("ReopenGraceMs") : 0;
        public static int CloseSettleMs => IsEnabled("CloseSettleMs") ? Get("CloseSettleMs") : 0;
        public static int CloseGroupMs => IsEnabled("CloseGroupMs") ? Get("CloseGroupMs") : 0;
        public static int StateCleanupMs => IsEnabled("StateCleanupMs") ? Get("StateCleanupMs") : int.MaxValue;
        public static int RecordKeepDays => IsEnabled("RecordKeepDays") ? Get("RecordKeepDays") : int.MaxValue;

        public static bool IsEnabled(string name)
        {
            lock (Sync)
            {
                RefreshLocked();
                return !Disabled.Contains(name);
            }
        }

        // Restore attempts never give up. RestoreGiveUpMs is now only the delay
        // before a one-time warning, so a slow or stubborn app can still come
        // back maximized whenever it finally accepts the placement.
        public static DateTime RestoreDeadline() => DateTime.MaxValue;

        public static TimeSpan RestoreWarnAfter =>
            IsEnabled("RestoreGiveUpMs")
                ? TimeSpan.FromMilliseconds(Get("RestoreGiveUpMs"))
                : TimeSpan.MaxValue;

        public static int SettleMs
        {
            get
            {
                if (!IsEnabled(SettleValueName)) return 0;
                if (_settleOverride >= 0) return _settleOverride;
                return Get(SettleValueName);
            }
        }

        public static int Get(string name)
        {
            lock (Sync)
            {
                RefreshLocked();
                return Values.TryGetValue(name, out int v)
                    ? v
                    : ByName.TryGetValue(name, out var spec) ? spec.Default : 0;
            }
        }

        // The dialog shows the value that is actually in force, including a --settle
        // one-run override; OK saves all fields and clears that override.
        public static int Current(string name) =>
            name == SettleValueName && _settleOverride >= 0 ? _settleOverride : Get(name);

        public static void SetSettleOverride(int ms)
        {
            var spec = ByName[SettleValueName];
            _settleOverride = Math.Clamp(ms, spec.Min, spec.Max);
        }

        public static void Save(IReadOnlyDictionary<string, int> chosen,
            IReadOnlyDictionary<string, bool>? enabled = null)
        {
            lock (Sync)
            {
                try
                {
                    using var key = Registry.CurrentUser.CreateSubKey(RegRoot);
                    foreach (var spec in Specs)
                    {
                        int v = chosen.TryGetValue(spec.Name, out int raw) ? raw : spec.Default;
                        v = Math.Clamp(v, spec.Min, spec.Max);
                        key?.SetValue(spec.Name, v, RegistryValueKind.DWord);
                        Values[spec.Name] = v;
                        bool on = enabled == null || !enabled.TryGetValue(spec.Name, out bool e) || e;
                        key?.SetValue(spec.Name + "Enabled", on ? 1 : 0, RegistryValueKind.DWord);
                        if (on) Disabled.Remove(spec.Name); else Disabled.Add(spec.Name);
                    }
                    _settleOverride = -1; // the tray choice wins over a previous --settle
                    _readAt = Environment.TickCount64;
                    _loaded = true;
                    Log("timers saved: " + Summary());
                }
                catch (Exception ex) { Log("timers save failed: " + ex.Message); }
            }
        }

        public static void LogAll()
        {
            // First load logs the full summary; later calls are a no-op inside the
            // one-second cache window, so startup does not duplicate the line.
            lock (Sync) RefreshLocked();
        }

        private static void RefreshLocked()
        {
            long now = Environment.TickCount64;
            if (_loaded && now - _readAt < 1000) return;
            _readAt = now;
            bool changed = !_loaded;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegRoot);
                foreach (var spec in Specs)
                {
                    int v = spec.Default;
                    if (key?.GetValue(spec.Name) is int raw)
                        v = Math.Clamp(raw, spec.Min, spec.Max);
                    if (!Values.TryGetValue(spec.Name, out int old) || old != v)
                    {
                        Values[spec.Name] = v;
                        changed = true;
                    }
                    bool on = !(key?.GetValue(spec.Name + "Enabled") is int e) || e != 0;
                    if (on == Disabled.Contains(spec.Name))
                    {
                        if (on) Disabled.Remove(spec.Name); else Disabled.Add(spec.Name);
                        changed = true;
                    }
                }
            }
            catch
            {
                // Unreadable registry: keep what was loaded (defaults on first use).
                foreach (var spec in Specs)
                    Values.TryAdd(spec.Name, spec.Default);
            }
            _loaded = true;
            if (changed) Log("timers: " + Summary());
        }

        private static string Summary() =>
            string.Join(", ", Specs.Select(s =>
                $"{s.Name}={(Disabled.Contains(s.Name) ? "off" : (s.Name == SettleValueName && _settleOverride >= 0
                    ? _settleOverride
                    : Values.GetValueOrDefault(s.Name, s.Default)))}"));
    }

    private static int SettleMs => Timing.SettleMs;
    private static int BaseSettleMs => Timing.BaseSettleMs;

    // Tray editor for every timing value. One modal dialog keeps the UI simple; the
    // watcher re-reads the values within a second, so no restart is needed.
    private static void ShowTimersDialog()
    {
        bool dark = IsDarkEffective();
        var rows = new List<(TimerSpec Spec, NumericUpDown Box, CheckBox On)>();
        var controls = new List<Control>();
        // Two columns keep every timing value visible at once on a normal
        // 1080p screen. The left column is the timing that runs the loop; the
        // right column decides how a window's open/close state is remembered.
        int[] colX = { 14, 404 };
        int[] colY = { 14, 14 };
        string?[] colGroup = { null, null };
        int ColumnFor(string name) =>
            name.StartsWith("Window state", StringComparison.Ordinal)
            || name.StartsWith("Close grouping", StringComparison.Ordinal) ? 1 : 0;
        foreach (var spec in Timing.All)
        {
            int c = ColumnFor(spec.Group);
            int x = colX[c];
            if (spec.Group != colGroup[c])
            {
                colGroup[c] = spec.Group;
                controls.Add(new Label
                {
                    Text = spec.Group,
                    AutoSize = true,
                    Location = new Point(x, colY[c]),
                    Font = new Font(FluentFont(), FontStyle.Bold),
                });
                colY[c] += 22;
            }
            controls.Add(new Label
            {
                Text = spec.Label,
                AutoSize = true,
                Location = new Point(x + 12, colY[c] + 3),
            });
            var box = new NumericUpDown
            {
                Minimum = spec.Min,
                Maximum = spec.Max,
                Increment = spec.Step,
                Value = Math.Clamp(Timing.Current(spec.Name), spec.Min, spec.Max),
                Location = new Point(x + 270, colY[c]),
                Width = 100,
                Enabled = Timing.IsEnabled(spec.Name),
            };
            var on = new CheckBox
            {
                Text = "On",
                Checked = Timing.IsEnabled(spec.Name),
                AutoSize = false,
                Location = new Point(x + 220, colY[c] + 1),
                Size = new Size(44, 22),
            };
            on.CheckedChanged += (_, _) => box.Enabled = on.Checked;
            if (dark)
            {
                box.BackColor = Color.FromArgb(45, 45, 45);
                box.ForeColor = Color.White;
                on.ForeColor = Color.White;
            }
            controls.Add(on);
            controls.Add(box);
            rows.Add((spec, box, on));
            colY[c] += 26;
        }

        int y = Math.Max(colY[0], colY[1]) + 4;
        controls.Add(new Label
        {
            Text = "Uncheck On to ignore a timer. Changes apply within a second. 0 = immediate for settle.",
            AutoSize = false,
            Size = new Size(750, 30),
            Location = new Point(14, y),
            ForeColor = dark ? Color.Silver : SystemColors.GrayText,
        });
        y += 40;

        var defaults = new Button
        {
            Text = "Defaults",
            Location = new Point(14, y),
            Size = new Size(100, 26),
        };
        var apply = new Button
        {
            Text = "Apply",
            Location = new Point(124, y),
            Size = new Size(84, 26),
        };
        var cancel = new Button
        {
            Text = "Cancel",
            DialogResult = DialogResult.Cancel,
            Location = new Point(218, y),
            Size = new Size(90, 26),
        };
        var ok = new Button
        {
            Text = "OK",
            DialogResult = DialogResult.OK,
            Location = new Point(686, y),
            Size = new Size(90, 26),
        };
        controls.AddRange(new Control[] { defaults, apply, ok, cancel });

        using var tips = new ToolTip();
        foreach (var (spec, box, on) in rows)
        {
            tips.SetToolTip(box, $"{spec.Hint}\nDefault {spec.Default} ms; range {spec.Min}-{spec.Max}.");
            tips.SetToolTip(on, "Uncheck to ignore this timer. " + spec.OffHint);
        }

        using var dlg = new Form
        {
            Text = "Timers",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowIcon = true,
            ShowInTaskbar = true,
            Icon = _trayIcon,
            AutoScroll = true,
            ClientSize = new Size(790, Math.Min(y + 40, 820)),
            Font = FluentFont(),
        };
        if (dark)
        {
            dlg.BackColor = Color.FromArgb(32, 32, 32);
            dlg.ForeColor = Color.White;
        }
        dlg.Controls.AddRange(controls.ToArray());
        // Set the real client size after the controls exist: AutoScroll otherwise
        // keeps the form at the size it had before the two columns were added.
        dlg.ClientSize = new Size(790, Math.Min(y + 40, 820));
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        defaults.Click += (_, _) =>
        {
            foreach (var (spec, box, on) in rows)
            {
                box.Value = Math.Clamp(spec.Default, spec.Min, spec.Max);
                on.Checked = true;
            }
        };
        // Apply saves the boxes without closing, so the user can tune a value and
        // watch the watcher react. OK saves and closes.
        void SaveFields()
        {
            var chosen = new Dictionary<string, int>(StringComparer.Ordinal);
            var enabled = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (spec, box, on) in rows)
            {
                chosen[spec.Name] = (int)box.Value;
                enabled[spec.Name] = on.Checked;
            }
            Timing.Save(chosen, enabled);
        }
        apply.Click += (_, _) => SaveFields();
        tips.SetToolTip(apply, "Save the current values and keep this dialog open.");
        if (dlg.ShowDialog() == DialogResult.OK) SaveFields();
    }

    private static NotifyIcon? _notifyIcon;
    private static Icon? _trayIcon;
    private static AutoResetEvent? _wakeEvent;
    // Single-instance mutex; held for the whole process lifetime (see Main).
    private static Mutex? _instanceMutex;
    // Windows that just became visible, queued by the WinEvent callback for
    // immediate restore (see WatcherLoop). Single writer (the message-pump
    // thread), single reader (the watcher thread).
    private static readonly ConcurrentQueue<IntPtr> ShowQueue = new();
    // Titles are the only cross-process read in a snapshot (SendMessageTimeout into
    // each app's UI thread), so each one is kept until its window renames itself.
    // Gen is that window's NAMECHANGE counter at the moment the title was read:
    // an entry whose gen is still current is a title no event invalidated. A
    // global counter would make one rename re-read every window's title. Pid
    // guards handles the OS reused for a new process.
    private static readonly ConcurrentDictionary<IntPtr, (uint Pid, string Title, int Gen)> TitleCache = new();
    private static readonly ConcurrentDictionary<IntPtr, int> TitleGen = new();
    // Two narrow hooks: create/show/hide/destroy and state/location/name. The old
    // single hook covered the whole numeric range in between, so focus and resize
    // events on every window in the system called into us for nothing.
    private static IntPtr _winEventHook;
    private static IntPtr _winEventStateHook;
    // Last accepted wake for a renamed window, keyed by handle + process so a
    // reused handle cannot suppress the new window's first rename.
    private static readonly ConcurrentDictionary<(IntPtr Hwnd, uint Pid), long> NameWakeAt = new();
    // A window that has renamed since it appeared gets the long title-settle
    // retry window; ordinary windows only need the short placement settle.
    private static readonly ConcurrentDictionary<IntPtr, DateTime> RenamedAt = new();
    // Windows the watcher is still deciding about. The event callback reads this
    // so a browser tab change on an old window does not wake the watcher.
    private static readonly ConcurrentDictionary<IntPtr, byte> ActiveCandidates = new();
    private const int NameWakeThrottleMs = 200;
    private static System.Threading.Timer? _nameWakeTimer;
    private static WinEventDelegate? _winEventProc; // kept alive: the OS holds a reference to it
    private static IntPtr _mouseHook;
    private static LowLevelMouseProc? _mouseProc;   // kept alive: the OS holds a reference to it
    private static IntPtr _keyboardHook;
    private static LowLevelKeyboardProc? _keyboardProc; // kept alive: the OS holds a reference to it
    private static long _userRestoreAt;             // caption/taskbar restore click
    private static long _userRestoreHwnd;           // 0 = taskbar-wide, else target
    private static long _explicitRestoreAt;         // gesture that itself restores (button, Win+Down)
    private static long _explicitRestoreHwnd;
    private static long _userActionAt;              // last mouse button or key press, any window
    // When the low-level restore hooks may be removed again (0 = keep them).
    private static long _restoreHooksOffAt;
    private static long _userActionHwnd;            // window that input went to (0 = none)
    private static volatile bool _displayChanged;   // set by WM_DISPLAYCHANGE on the message pump
    private static volatile bool _fullPassRequested; // show/hide/close: needs a snapshot even with polls off
    // Session ending: the watcher flushes its close groups now and sets SessionFlushDone.
    private static volatile bool _sessionFlushRequested;
    private static readonly ManualResetEventSlim SessionFlushDone = new(false);
    // Last placement each window was seen with, captured by the WinEvent callback.
    // A maximize raises no STATECHANGE on Windows 11 (it arrives as
    // LOCATIONCHANGE), so a maximize followed by a close before the next poll used
    // to be invisible to the close record and was remembered as "closed normal".
    // Written on the message-pump thread, read on the watcher thread.
    private static readonly ConcurrentDictionary<IntPtr, (bool Maximized, RECT NormalBounds, DateTime At, string? Title)> ObservedPlacement = new();
    private static uint _wmTaskbarCreated;
    private static Form? _hiddenForm;
    private static TaskbarNativeWindow? _msgWindow;

    [STAThread]
    private static int Main(string[] args)
    {
        // Windows 11 Fluent baseline: visual styles + per-monitor DPI so the
        // tray menu renders with the modern theme, Segoe UI Variable, and
        // crisp scaling. Must run before any handle is created.
        try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); } catch { }
        try { Application.EnableVisualStyles(); } catch { }
        try { Application.SetCompatibleTextRenderingDefault(false); } catch { }

        bool verbose = args.Contains("--verbose");

        // --settle <ms>: one-run override for the multi-window placement settle delay.
        // Mainly for testing; the persistent setting is the SettleMs registry value.
        int settleArg = Array.IndexOf(args, "--settle");
        if (settleArg >= 0 && settleArg + 1 < args.Length
            && int.TryParse(args[settleArg + 1], out int settleMs) && settleMs >= 0)
            Timing.SetSettleOverride(settleMs);

        // Headless autostart control (also used by the tray menu, same code path):
        //   --autostart on|off   -> sets/removes the Run key, exit code 0 = ok
        //   --autostart query    -> exit code 0 = enabled, 1 = disabled
        if (args.Contains("--autostart"))
        {
            int ai = Array.IndexOf(args, "--autostart");
            string mode = ai >= 0 && ai + 1 < args.Length ? args[ai + 1].ToLowerInvariant() : "";
            try
            {
                switch (mode)
                {
                    case "on": return SetAutoStartByUser(true) ? 0 : 1;
                    case "off": return SetAutoStartByUser(false) ? 0 : 1;
                    case "query": return IsAutoStartEnabled() ? 0 : 1;
                    default: return 2;
                }
            }
            catch (Exception ex)
            {
                Log("autostart CLI failed: " + ex.Message);
                return 1;
            }
        }

        // Single-instance guard: a second copy would fight this one over window
        // placement and interleave log writes. "Local\" scopes the mutex to this
        // logon session, so two Windows users can each run their own copy.
        // Placed AFTER the --autostart CLI block above so toggling autostart
        // while the app runs still works (the CLI path exits before this).
        // Held in a field for the process lifetime - disposing it would release it.
        _instanceMutex = new Mutex(true, @"Local\WindowMaximizer.SingleInstance", out bool firstInstance);
        if (!firstInstance)
        {
            Log("second instance detected; exiting");
            return 0;
        }

        // Self-heal a stale scheduled task left from before the power-settings fix
        // (StopIfGoingOnBatteries=true kills the task-launched instance on sleep/wake).
        // schtasks can be slow under endpoint software; never block startup on it.
        _ = Task.Run(() =>
        {
            try { EnsureAutoStartTaskHealthy(); }
            catch (Exception ex) { Log("task heal check failed: " + ex.Message); }
            bool on;
            try { on = IsAutoStartEnabled(); } catch { on = false; }
            // On by default: enable unless the user explicitly turned it off.
            try
            {
                if (ShouldAutoStart(on, IsAutoStartOptedOut()) && SetAutoStart(true))
                {
                    on = true;
                    Log("autostart: enabled by default");
                }
            }
            catch (Exception ex) { Log("autostart default failed: " + ex.Message); }
            SetAutoStartKnown(on);
        });

        // Register for TaskbarCreated (Explorer restart) so the tray icon is
        // recreated instead of silently vanishing while the process keeps running.
        try { _wmTaskbarCreated = RegisterWindowMessage("TaskbarCreated"); } catch { }

        // Event-driven detection: wake the watcher the moment a window is created,
        // shown, hidden, destroyed, or toggles maximize/minimize. The callback runs
        // on this (message-pumping) thread and just signals the watcher thread, so
        // all window logic stays on one thread. The fallback poll covers gaps.
        _wakeEvent = new AutoResetEvent(false);
        // Renames that are throttled still queue the window; this timer gives the
        // last one a wake so a final title is never left unprocessed (even with all
        // polls disabled).
        _nameWakeTimer = new System.Threading.Timer(_ => _wakeEvent?.Set(), null, Timeout.Infinite, Timeout.Infinite);
        InstallWinEventHooks();
        // The mouse/keyboard hooks are installed by the watcher (SyncRestoreHooks):
        // they only matter during a restore grace, and a system-wide low-level hook
        // on every mouse move and keystroke is real CPU on every user of this PC.

        Application.AddMessageFilter(new DisplayChangeFilter());

        // Watcher runs on a background thread so the tray message pump stays responsive.
        new Thread(() =>
        {
            try { WatcherLoop(verbose); }
            catch (Exception ex) { Log("FATAL: " + ex); }
        })
        { IsBackground = true }.Start();

        Application.ThreadException += (_, e) => Log("ThreadException: " + e.Exception);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ApplicationExit += (_, _) =>
        {
            UnhookWinEventHooks();
            _nameWakeTimer?.Dispose();
            _nameWakeTimer = null;
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
            if (_notifyIcon != null) { _notifyIcon.Visible = false; _notifyIcon.Dispose(); }
            _trayIcon?.Dispose();
            try { _regRead?.Dispose(); } catch { }
            _regRead = null;
            FlushLog();
            try { _hiddenForm?.Dispose(); } catch { }
            try { _msgWindow?.DestroyHandle(); } catch { }
        };

        // SystemEvents needs a pump (we have one via Application.Run). Register
        // before any Control is created (same restriction as SetUnhandledExceptionMode).
        try
        {
            SystemEvents.PowerModeChanged += (s, e) =>
            {
                Log($"power {e.Mode}");
                if (e.Mode == PowerModes.Resume)
                {
                    _wakeEvent?.Set();
                    _displayChanged = true;
                    try { RehookWinEvent(); } catch { }
                    try { RecreateTrayIcon(); } catch (Exception ex) { Log("resume tray recreate failed: " + ex.Message); }
                }
                else if (e.Mode == PowerModes.Suspend)
                {
                    Log("power suspend");
                }
            };
            SystemEvents.SessionEnding += (s, e) =>
            {
                Log($"session ending {e.Reason}");
                // The watcher owns the close groups, so only request the flush here.
                // Wait briefly so the writes land before Windows ends the session.
                SessionFlushDone.Reset();
                _sessionFlushRequested = true;
                _fullPassRequested = true;
                _wakeEvent?.Set();
                if (!SessionFlushDone.Wait(TimeSpan.FromSeconds(2)))
                    Log("session flush: watcher did not answer in time");
            };
            SystemEvents.SessionSwitch += (s, e) => Log($"session switch {e.Reason}");
            // Fires when the Windows light/dark mode changes (ImmersiveColorSet).
            SystemEvents.UserPreferenceChanged += (s, e) =>
            {
                if (e.Category == UserPreferenceCategory.General)
                {
                    try { OnSystemThemeMaybeChanged(); } catch { }
                }
            };
        }
        catch (Exception ex) { Log("SystemEvents hook failed: " + ex.Message); }

        // Hidden form keeps a top-level window handle on this thread so
        // TaskbarCreated broadcasts are delivered, and provides an Invoke
        // target for cross-thread tray recreation (e.g. from SystemEvents).
        _hiddenForm = new TaskbarForm();
        // Force handle creation without showing
        var _h = _hiddenForm.Handle;
        _msgWindow = new TaskbarNativeWindow();
        Log($"msg windows created form={_h:X} native={_msgWindow.Handle:X} taskbarMsg={_wmTaskbarCreated}");

        try
        {
            CreateTrayIcon();
        }
        catch (Exception ex)
        {
            Log("tray init failed: " + ex);
            MessageBox.Show("WindowMaximizer could not start its tray icon:\n" + ex.Message,
                "WindowMaximizer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        Timing.LogAll(); // log the effective timers at startup
        if (Timing.ShellLookupMs > 0)
            StartShellLookupWorker(); // warm Shell.Application off the watcher thread
        StartShortcutSyncWorker();
        Log($"started (autostart={(_autoStartKnown < 0 ? "checking" : _autoStartKnown == 1 ? "on" : "off")}, elevated={IsElevated()})");
        Application.Run(new ApplicationContext());
        return 0;
    }

    // ---- Tray menu ----

    private static int _autoStartKnown = -1; // -1 unknown, 1 on, 0 off
    private static bool _autoStartApplying; // programmatic checkmark, not a user click
    private static ToolStripMenuItem? _autoStartItem;

    private static void SetAutoStartKnown(bool on)
    {
        _autoStartKnown = on ? 1 : 0;
        var item = _autoStartItem;
        if (item == null || item.IsDisposed || _hiddenForm == null) return;
        try
        {
            _hiddenForm.BeginInvoke(new Action(() =>
            {
                if (item.IsDisposed) return;
                _autoStartApplying = true;
                try { item.Checked = on; } finally { _autoStartApplying = false; }
                item.Enabled = true;
            }));
        }
        catch { }
    }

    private static ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        var startItem = new ToolStripMenuItem("Start with Windows (elevated)")
        {
            CheckOnClick = true,
            ToolTipText = "Runs at sign-in as administrator via a scheduled task (no UAC prompt)",
        };
        // Claim the slot before reading the state: otherwise the background probe
        // can land between the two and its update would be dropped, leaving the
        // item unchecked and disabled. Later results arrive via SetAutoStartKnown.
        _autoStartItem = startItem;
        startItem.Checked = _autoStartKnown == 1;
        startItem.Enabled = _autoStartKnown >= 0;
        bool reverting = false;
        startItem.CheckedChanged += (_, _) =>
        {
            if (reverting || _autoStartApplying) return;
            bool want = startItem.Checked;
            startItem.Enabled = false;
            void Finish(bool ok)
            {
                if (startItem.IsDisposed) return;
                reverting = true;
                if (!ok) startItem.Checked = !want; // failed; undo the checkmark
                else _autoStartKnown = want ? 1 : 0;
                reverting = false;
                startItem.Enabled = true;
                Log(ok ? $"autostart -> {(want ? "on" : "off")}" : "autostart toggle failed");
            }
            // schtasks can take seconds. Keep the tray menu responsive and let
            // the UI thread restore the checkmark when it finishes.
            _ = Task.Run(() =>
            {
                bool ok;
                try { ok = SetAutoStartByUser(want); }
                catch (Exception ex) { Log("autostart: " + ex.Message); ok = false; }
                if (_hiddenForm != null)
                {
                    try { _hiddenForm.BeginInvoke(new Action(() => Finish(ok))); return; }
                    catch { }
                }
                Finish(ok); // shutdown race: no UI left to protect
            });
        };

        // Theme submenu: System (follow Windows) is the default; Light/Dark override.
        var themeItem = new ToolStripMenuItem("Theme")
        {
            ToolTipText = "System follows Windows Settings > Personalization > Colors",
        };
        var systemItem = new ToolStripMenuItem("System (follow Windows)");
        var lightItem = new ToolStripMenuItem("Light");
        var darkItem = new ToolStripMenuItem("Dark");
        var current = GetThemeMode();
        systemItem.Checked = current == ThemeMode.System;
        lightItem.Checked = current == ThemeMode.Light;
        darkItem.Checked = current == ThemeMode.Dark;
        void SelectTheme(ThemeMode mode)
        {
            SetThemeMode(mode);
            systemItem.Checked = mode == ThemeMode.System;
            lightItem.Checked = mode == ThemeMode.Light;
            darkItem.Checked = mode == ThemeMode.Dark;
            ApplyThemeToMenu(menu, IsDarkEffective());
        }
        systemItem.Click += (_, _) => SelectTheme(ThemeMode.System);
        lightItem.Click += (_, _) => SelectTheme(ThemeMode.Light);
        darkItem.Click += (_, _) => SelectTheme(ThemeMode.Dark);
        themeItem.DropDownItems.Add(systemItem);
        themeItem.DropDownItems.Add(lightItem);
        themeItem.DropDownItems.Add(darkItem);

        // Timers editor: polling intervals, settle delays and timeouts are all
        // registry values and are picked up by the watcher within a second.
        var timersItem = new ToolStripMenuItem("Timers...")
        {
            ToolTipText = "Polling intervals, settle delays and timeouts",
        };
        timersItem.Click += (_, _) => ShowTimersDialog();

        var exitItem = new ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => Application.Exit();

        menu.Items.Add(startItem);
        menu.Items.Add(themeItem);
        menu.Items.Add(timersItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);
        ApplyThemeToMenu(menu, IsDarkEffective());
        return menu;
    }

    // Records the window's placement at the moment the shell reports an event for
    // it. Cheap (one GetWindowPlacement, no activation) and only called from the
    // WinEvent callback, so the close record knows a window was maximized even when
    // no watcher pass ran between the maximize and the close (maximize + Alt+F4, a
    // window that closes itself right after maximizing, the watcher busy in a slow
    // pass). LOCATIONCHANGE, HIDE and DESTROY all still return the placement, and
    // the watcher removes the entry when it records the close.
    private static void ObservePlacement(IntPtr hwnd, bool withTitle = false)
    {
        try
        {
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (!GetWindowPlacement(hwnd, ref wp)) return;
            bool maximized = wp.showCmd == SW_SHOWMAXIMIZED
                || (wp.showCmd == SW_SHOWMINIMIZED && (wp.flags & WPF_RESTORETOMAXIMIZED) != 0);
            // HIDE/DESTROY is the last moment the title is readable. The snapshot's
            // title can be one poll old, which records a renamed window under the
            // old name and loses its bounds on reopen.
            string? title = withTitle ? GetWindowTextSafe(hwnd) : null;
            ObservedPlacement[hwnd] = (maximized, wp.rcNormalPosition, DateTime.Now, title);
        }
        catch { }
    }

    // Runs on the main thread's message pump; only signals the watcher thread.
    // Filters to events we care about so focus/selection churn doesn't wake it.
    private static void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        switch (eventType)
        {
            case EVENT_OBJECT_CREATE:
            case EVENT_OBJECT_SHOW:
                if (idObject == OBJID_WINDOW)
                {
                    if (eventType == EVENT_OBJECT_CREATE)
                    {
                        ObservedPlacement.TryRemove(hwnd, out _); // new window, not a reuse of an old reading
                        TitleCache.TryRemove(hwnd, out _);        // and not a reuse of an old title
                        TitleGen.TryRemove(hwnd, out _);           // nor of an old rename counter
                        ForgetNameWakes(hwnd);                    // nor of an old rename throttle
                        RenamedAt.TryRemove(hwnd, out _);          // nor of an old rename
                    }
                    else
                        ObservePlacement(hwnd);
                    // A window just appeared (CREATE) or became visible (SHOW; windows
                    // created with WS_VISIBLE never fire SHOW). Queue it so the watcher
                    // restores it BEFORE the full snapshot pass (which reads every
                    // window's title cross-process and can take tens of ms on a busy
                    // desktop), so a remembered-maximized window is maximized as soon
                    // as it has settled instead of waiting for the next full pass.
                    ShowQueue.Enqueue(hwnd);
                    _fullPassRequested = true;
                    _wakeEvent?.Set();
                }
                break;
            case EVENT_OBJECT_DESTROY:
            case EVENT_OBJECT_HIDE:
                if (idObject == OBJID_WINDOW)
                {
                    // Read before the window goes away: this is the only moment the
                    // placement and title of a window that closes between two polls
                    // are visible.
                    ObservePlacement(hwnd, withTitle: true);
                    _fullPassRequested = true;
                    _wakeEvent?.Set();
                }
                break;
            case EVENT_OBJECT_LOCATIONCHANGE:
                // Maximize/restore on Windows 11 arrives here rather than as
                // STATECHANGE. Record it but normally do not wake: moves and resizes
                // fire this constantly. A maximize->normal transition is different:
                // wake once so the watcher starts the sustained-normal clock, which
                // lets a later close be recorded as normal even when polling is off.
                // Only a top-level window that is on screen can be maximized or
                // restored. A child control moving fires this for every frame of a
                // drag or animation and has no placement worth reading.
                if (idObject == OBJID_WINDOW && IsWindowVisible(hwnd) && GetAncestor(hwnd, 2) == hwnd)
                {
                    // A move event only needs to know whether the window became
                    // maximized. Reading the full placement on every frame of a
                    // drag is the expensive part, so read one style flag first and
                    // do the full read only when that answer changes. A minimized
                    // window still needs the full read: "restore to maximized"
                    // lives in the placement flags, not in the style.
                    bool hasBefore = ObservedPlacement.TryGetValue(hwnd, out var before);
                    bool wasMax = hasBefore && before.Maximized;
                    bool maxNow = (GetWindowLong(hwnd, GWL_STYLE) & WS_MAXIMIZE) != 0;
                    bool iconic = !maxNow && IsIconic(hwnd);
                    if (!hasBefore || wasMax != maxNow || iconic)
                        ObservePlacement(hwnd);
                    else
                        ObservedPlacement[hwnd] = (maxNow, before.NormalBounds, DateTime.Now, before.Title);
                    if (ObservedPlacement.TryGetValue(hwnd, out var after) && wasMax != after.Maximized)
                    {
                        // Maximize or restore: refresh the snapshot even when every
                        // poll is disabled, so a later close is recorded correctly.
                        _fullPassRequested = true;
                        _wakeEvent?.Set();
                    }
                }
                break;
            case EVENT_OBJECT_NAMECHANGE:
                // Explorer first shows "File Explorer", then the folder name: retry the
                // immediate restore the moment the title settles instead of waiting for
                // the next poll, so a reopened maximized folder snaps without flashing.
                // Hidden windows are skipped: an app that keeps renaming a hidden helper
                // window was re-queueing it forever, and every queue item re-arms the
                // 50ms candidate poll, which pins the watcher at 20 wakes per second.
                if (idObject != OBJID_WINDOW) break;
                // A child's own title is not the top-level window's title, so it
                // must not invalidate every cached title or wake the watcher.
                if (GetAncestor(hwnd, 2) != hwnd) break;
                RenamedAt[hwnd] = DateTime.Now;
                // A hidden window can be renamed and then shown, so its cache entry
                // is invalidated too; only the wake is skipped while it is hidden.
                TitleGen.AddOrUpdate(hwnd, 1, (_, gen) => gen + 1);
                if (!IsWindowVisible(hwnd)) break;
                // Only a window we are still deciding about needs a wake. An old
                // window changing a tab or media title is refreshed by the next
                // poll from the title cache, which this event just invalidated.
                bool stillDeciding = ActiveCandidates.ContainsKey(hwnd)
                    || (ObservedPlacement.TryGetValue(hwnd, out var seen)
                        && DateTime.Now - seen.At <= TimeSpan.FromMilliseconds(
                            Math.Max(Timing.BaseSettleMs, Timing.SettleMs)));
                if (!stillDeciding) break;
                ShowQueue.Enqueue(hwnd); // cheap: drained on any later wake
                if (GetWindowThreadProcessId(hwnd, out uint namePid) == 0) break;
                var nameKey = (Hwnd: hwnd, Pid: namePid);
                long nowMs = Environment.TickCount64;
                if (ShouldWakeForRename(nowMs, NameWakeAt.TryGetValue(nameKey, out var last) ? last : 0))
                {
                    NameWakeAt[nameKey] = nowMs;
                    _wakeEvent?.Set();
                }
                else
                {
                    // Burst of renames: the items are queued, so one trailing wake
                    // processes all of them, including the final title.
                    try { _nameWakeTimer?.Change(NameWakeThrottleMs, Timeout.Infinite); }
                    catch (ObjectDisposedException) { }
                }
                break;
            case EVENT_OBJECT_STATECHANGE:
                // A maximize just before closing must be observed to record
                // "closed maximized" (other Windows versions report it here, with
                // idChild carrying the new state flags).
                if (idObject == OBJID_WINDOW)
                    ObservePlacement(hwnd);
                if ((idChild & (STATE_SYSTEM_MAXIMIZED | STATE_SYSTEM_MINIMIZED)) != 0)
                {
                    _fullPassRequested = true;
                    _wakeEvent?.Set();
                }
                break;
        }
    }

    // Windows broadcasts WM_DISPLAYCHANGE when the display resolution changes or
    // a monitor is plugged/unplugged; it shrinks maximized windows, so wake the
    // watcher to re-maximize them against the new work area. Also handles
    // TaskbarCreated (Explorer restart) which would otherwise leave the tray
    // icon invisible while the process keeps running.
    // Shared handler for shell change messages (TaskbarCreated, WM_DISPLAYCHANGE,
    // WM_SETTINGCHANGE): it used to exist as three near-copies, one per message
    // path, and they drifted. All three message paths call this now.
    private static void HandleShellChange(int msg)
    {
        if (_wmTaskbarCreated != 0 && msg == (int)_wmTaskbarCreated)
        {
            Log("TaskbarCreated received (Explorer restarted); recreating tray icon");
            try { RecreateTrayIcon(); } catch (Exception ex) { Log("tray recreate failed: " + ex.Message); }
            _wakeEvent?.Set();
        }
        else if (msg == WM_DISPLAYCHANGE)
        {
            _displayChanged = true;
            _wakeEvent?.Set();
        }
        else if (msg == WM_SETTINGCHANGE)
        {
            // Broadcast when Settings > Personalization > Colors changes
            // ("ImmersiveColorSet"): re-evaluate the follow-Windows theme.
            try { OnSystemThemeMaybeChanged(); } catch { }
        }
    }

    private sealed class DisplayChangeFilter : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            HandleShellChange(m.Msg);
            return false;
        }
    }

    private sealed class TaskbarForm : Form
    {
        public TaskbarForm()
        {
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            Opacity = 0;
            Visible = false;
            WindowState = FormWindowState.Minimized;
        }
        protected override void WndProc(ref Message m)
        {
            HandleShellChange(m.Msg);
            base.WndProc(ref m);
        }
        protected override void SetVisibleCore(bool value) { if (!IsHandleCreated) base.SetVisibleCore(false); else base.SetVisibleCore(value); }
    }

    private sealed class TaskbarNativeWindow : NativeWindow
    {
        public TaskbarNativeWindow()
        {
            var cp = new CreateParams
            {
                Caption = "WindowMaximizerMsg",
                Style = unchecked((int)0x80000000), // WS_POPUP
                ExStyle = 0x80, // WS_EX_TOOLWINDOW
                Parent = IntPtr.Zero,
            };
            CreateHandle(cp);
        }
        protected override void WndProc(ref Message m)
        {
            HandleShellChange(m.Msg);
            base.WndProc(ref m);
        }
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    // Called from the watcher thread when a restore gave up; marshals to the tray.
    private static void NotifyRestoreFailed(string key)
    {
        try
        {
            var form = _hiddenForm;
            if (form != null && form.InvokeRequired)
            {
                try { form.BeginInvoke(new Action<string>(NotifyRestoreFailed), key); } catch { }
                return;
            }
            _notifyIcon?.ShowBalloonTip(8000, "WindowMaximizer",
                $"Couldn't restore \"{key}\" to maximized. The window is likely running at a higher " +
                "privilege level (e.g. SYSTEM) that Windows blocks even from admin apps.",
                ToolTipIcon.Warning);
        }
        catch { }
    }

    private static Icon LoadIcon()
    {
        var icoPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
        if (File.Exists(icoPath))
            return new Icon(icoPath);
        var exePath = Environment.ProcessPath;
        if (exePath != null && File.Exists(exePath))
            return Icon.ExtractAssociatedIcon(exePath) ?? throw new InvalidOperationException("no icon in exe");
        throw new InvalidOperationException("icon not found");
    }

    private static void CreateTrayIcon()
    {
        _trayIcon?.Dispose();
        _trayIcon = LoadIcon();
        if (_notifyIcon != null) { try { _notifyIcon.Visible = false; _notifyIcon.Dispose(); } catch { } }
        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "WindowMaximizer",
            ContextMenuStrip = BuildMenu(),
            Visible = true,
        };
    }

    private static void RecreateTrayIcon()
    {
        // Must run on the UI thread (message pump). If called from
        // SystemEvents thread, marshal via the hidden form.
        if (_hiddenForm != null && _hiddenForm.InvokeRequired)
        {
            try { _hiddenForm.BeginInvoke(new Action(RecreateTrayIcon)); } catch { }
            return;
        }
        try
        {
            // If icon is already visible and Explorer just restarted, Windows
            // clears the icon. Toggle Visible to force re-add.
            if (_notifyIcon != null)
            {
                try { _notifyIcon.Visible = false; } catch { }
                try { _notifyIcon.Visible = true; return; } catch { }
            }
            CreateTrayIcon();
            Log("tray recreated");
        }
        catch (Exception ex) { Log("recreate tray failed: " + ex.Message); }
    }

    // Low-level mouse hook: recognizes a user Restore before the window demotes.
    // A caption click (Restore button, double-click) or a taskbar/system-menu
    // right-click stamps _userRestoreAt. The post-open re-assert then knows the
    // demote was the user's and leaves it alone. Only the first kind is explicit
    // enough to decide a close. No position history is stored.
    // Windows routes every mouse move and keystroke through this process while the
    // low-level hooks exist, so they are installed only while a restore grace is
    // live and removed shortly after. The show/hide/close event that may start a
    // grace always wakes the watcher, so installing them here adds no latency.
    private static void SyncRestoreHooks(bool want)
    {
        bool installed = _mouseHook != IntPtr.Zero || _keyboardHook != IntPtr.Zero;
        if (want)
        {
            Interlocked.Exchange(ref _restoreHooksOffAt, 0);
            if (installed) return;
            var form = _hiddenForm;
            if (form == null) return;
            // SetWindowsHookEx must run on a thread with a message pump.
            if (form.InvokeRequired)
            {
                try { form.BeginInvoke(new Action(InstallRestoreHooks)); } catch { }
                return;
            }
            InstallRestoreHooks();
            return;
        }
        if (!installed) return;
        if (Interlocked.Read(ref _restoreHooksOffAt) == 0)
        {
            // Grace just ended: keep listening a moment longer, so a gesture made at
            // the very end of the window is still seen, then drop the hooks.
            Interlocked.Exchange(ref _restoreHooksOffAt, Environment.TickCount64 + 2000);
            return;
        }
        if (Environment.TickCount64 < Interlocked.Read(ref _restoreHooksOffAt)) return;
        var target = _hiddenForm;
        if (target != null && target.InvokeRequired)
        {
            try { target.BeginInvoke(new Action(UninstallRestoreHooks)); } catch { }
            return;
        }
        UninstallRestoreHooks();
    }

    private static void InstallRestoreHooks()
    {
        InstallMouseHook();
        InstallKeyboardHook();
    }

    private static void UninstallRestoreHooks()
    {
        if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
    }

    private static void InstallMouseHook()
    {
        try
        {
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            _mouseProc = MouseHookProc;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero)
                Log("WARNING: mouse hook failed; a restore during the open grace may be undone");
        }
        catch (Exception ex) { Log("mouse hook failed: " + ex.Message); }
    }

    private static bool IsCaptionPoint(IntPtr hwnd, Point p)
    {
        if (!GetWindowRect(hwnd, out var r)) return false;
        int caption = SystemInformation.CaptionHeight + 8;
        return p.X >= r.left && p.X <= r.right && p.Y >= r.top && p.Y <= r.top + caption;
    }

    private static IntPtr RootAt(Point p)
    {
        var hit = WindowFromPoint(new POINT { x = p.X, y = p.Y });
        if (hit == IntPtr.Zero) return IntPtr.Zero;
        var root = GetAncestor(hit, 2); // GA_ROOT
        return root != IntPtr.Zero ? root : hit;
    }

    private static string ClassAt(Point p)
    {
        var root = RootAt(p);
        if (root == IntPtr.Zero) return "";
        var sb = new StringBuilder(64);
        GetClassName(root, sb, sb.Capacity);
        return sb.ToString();
    }

    // `strong` means the gesture itself restored the window (restore button,
    // double-click, Win+Down). A menu that merely contains Restore (caption or
    // taskbar right-click, Alt+Space, a click on a system-menu item) is not
    // explicit: the user may be closing the maximized window from that menu, and
    // that close must stay maximized. Menu stamps only stop the re-assert.
    private static void MarkUserRestore(IntPtr hwnd, bool strong = false)
    {
        if (strong)
        {
            Interlocked.Exchange(ref _explicitRestoreHwnd, hwnd.ToInt64());
            Interlocked.Exchange(ref _explicitRestoreAt, Environment.TickCount64);
        }
        Interlocked.Exchange(ref _userRestoreHwnd, hwnd.ToInt64());
        Interlocked.Exchange(ref _userRestoreAt, Environment.TickCount64);
    }

    // Only an explicit restore gesture may decide a close. WasUserRestore still
    // answers for the re-assert, where a menu stamp is enough to leave the
    // user's restore alone.
    private static bool WasExplicitRestore(IntPtr hwnd)
    {
        long at = Interlocked.Read(ref _explicitRestoreAt);
        if (at == 0 || Environment.TickCount64 - at > Timing.UserRestoreMs)
            return false;
        return Interlocked.Read(ref _explicitRestoreHwnd) == hwnd.ToInt64();
    }

    // A taskbar-wide stamp names no window, so it only speaks for windows that
    // were already on screen when the click landed (see WideStampCovers). Callers
    // that decide a fresh open pass the window's first-seen time; the others keep
    // the old wide answer, where any taskbar restore means "the user is driving".
    private static bool WasUserRestore(IntPtr hwnd, DateTime? firstSeen = null)
    {
        long at = Interlocked.Read(ref _userRestoreAt);
        if (at == 0 || Environment.TickCount64 - at > Timing.UserRestoreMs)
            return false;
        long target = Interlocked.Read(ref _userRestoreHwnd);
        if (target != 0)
            return target == hwnd.ToInt64();
        return firstSeen is not DateTime seen || WideStampCovers(Environment.TickCount64 - at,
            (long)(DateTime.Now - seen).TotalMilliseconds);
    }

    // A taskbar-wide restore stamp (a right-click on the taskbar, which names no
    // window) can only be about windows that already existed when it was made.
    // A window first seen after the click is a fresh open: without this, opening
    // an app from the taskbar right after a taskbar right-click silently skipped
    // its maximize and it opened normal despite a maximized record.
    internal static bool WideStampCovers(long stampAgeMs, long windowAgeMs) =>
        windowAgeMs >= stampAgeMs;

    private static void NoteUserAction(IntPtr hwnd)
    {
        // Called from the low-level hooks on EVERY mouse button and key press. Only
        // the window that input landed on matters, and that is a top-level window:
        // skip the window lookup for clicks on child controls (the common case), so
        // the hook holds up no input while it answers.
        if (hwnd == IntPtr.Zero)
        {
            var hit = GetForegroundWindow();
            var root = GetAncestor(hit, 2); // GA_ROOT
            hwnd = root != IntPtr.Zero ? root : hit;
        }
        Interlocked.Exchange(ref _userActionHwnd, hwnd.ToInt64());
        Interlocked.Exchange(ref _userActionAt, Environment.TickCount64);
    }

    // True when the user pressed a key or a mouse button after `when`. The
    // re-assert exists for an app that demotes itself while it is still coming
    // up; once the user is touching the machine, their restore is the intent,
    // whatever gesture they used (caption button, drag, Win+Down, taskbar menu).
    private static bool UserActedSince(DateTime when)
    {
        long at = Interlocked.Read(ref _userActionAt);
        if (at == 0) return false;
        long elapsed = (long)(DateTime.Now - when).TotalMilliseconds;
        return elapsed >= 0 && Environment.TickCount64 - at < elapsed;
    }

    // True when the user acted on this window after `when`. A click on the
    // desktop or the taskbar (launching the app, re-opening a folder) does not
    // count: only input that went to the window itself means the user is
    // driving it (caption button, drag, custom chrome, keyboard shortcut).
    private static bool UserActedOn(IntPtr hwnd, DateTime when) =>
        Interlocked.Read(ref _userActionHwnd) == hwnd.ToInt64() && UserActedSince(when);

    private static bool IsMaximizedWindow(IntPtr hwnd)
    {
        var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        return GetWindowPlacement(hwnd, ref placement)
            && (placement.showCmd == SW_SHOWMAXIMIZED
                || (placement.showCmd == SW_SHOWMINIMIZED
                    && (placement.flags & WPF_RESTORETOMAXIMIZED) != 0));
    }

    private static bool IsRestoreButtonPoint(IntPtr hwnd, Point p)
    {
        if (!GetWindowRect(hwnd, out var r)) return false;
        int caption = SystemInformation.CaptionHeight + 8;
        if (p.Y < r.top || p.Y > r.top + caption) return false;
        int button = SystemInformation.CaptionButtonSize.Width;
        if (button <= 0) button = 30;
        // Minimize, maximize/restore, close: the restore button is in the
        // right-hand strip, but not the close button itself.
        return p.X >= r.right - button * 3 && p.X <= r.right - button;
    }

    private static IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                int msg = (int)wParam;
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                var pt = new Point(info.pt.x, info.pt.y);
                if (msg == WM_LBUTTONDOWN || msg == WM_LBUTTONDBLCLK || msg == WM_RBUTTONDOWN)
                    NoteUserAction(IntPtr.Zero); // foreground window; the hook never sees mouse moves
                if (msg == WM_LBUTTONDOWN || msg == WM_LBUTTONDBLCLK)
                {
                    var fg = GetForegroundWindow();
                    var root = RootAt(pt);
                    bool menu = ClassAt(pt) == "#32768";
                    var target = menu ? fg : root;
                    // A caption button also works on a background window, where
                    // the foreground window is still the previous one: use the
                    // window under the pointer. Only a real restore gesture gets
                    // a stamp, a plain caption click (drag) must not.
                    if (target != IntPtr.Zero && IsMaximizedWindow(target)
                        && (menu || (IsCaptionPoint(root, pt)
                            && (msg == WM_LBUTTONDBLCLK || IsRestoreButtonPoint(root, pt)))))
                        MarkUserRestore(target, strong: !menu);
                }
                else if (msg == WM_RBUTTONDOWN)
                {
                    var fg = GetForegroundWindow();
                    var root = RootAt(pt);
                    string cls = ClassAt(pt);
                    if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                        MarkUserRestore(IntPtr.Zero); // taskbar hit: target unknown
                    else if (fg != IntPtr.Zero && cls == "#32768" && IsMaximizedWindow(fg))
                        MarkUserRestore(fg);
                    else if (root != IntPtr.Zero && IsCaptionPoint(root, pt) && IsMaximizedWindow(root))
                        MarkUserRestore(root); // title-bar menu has Restore
                }
            }
        }
        catch { }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static void InstallKeyboardHook()
    {
        try
        {
            if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
            _keyboardProc = KeyboardHookProc;
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, GetModuleHandle(null), 0);
            if (_keyboardHook == IntPtr.Zero)
                Log("WARNING: keyboard hook failed; a keyboard restore during the open grace may be undone");
        }
        catch (Exception ex) { Log("keyboard hook failed: " + ex.Message); }
    }

    private static IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                int msg = (int)wParam;
                if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                {
                    NoteUserAction(IntPtr.Zero); // foreground window
                    var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    bool winDown = ((GetAsyncKeyState(VK_LWIN) | GetAsyncKeyState(VK_RWIN)) & 0x8000) != 0;
                    bool altDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
                    // Win+Down restores a maximized window; Alt+Space opens the
                    // system menu, whose Restore item is reachable by keyboard.
                    if (info.vkCode == VK_DOWN && winDown)
                        MarkUserRestore(GetForegroundWindow(), strong: true);
                    else if (info.vkCode == VK_SPACE && altDown)
                        MarkUserRestore(GetForegroundWindow());
                }
            }
        }
        catch { }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private static void InstallWinEventHooks()
    {
        _winEventProc = WinEventProc;
        uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
        _winEventHook = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_HIDE,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        _winEventStateHook = SetWinEventHook(EVENT_OBJECT_STATECHANGE, EVENT_OBJECT_NAMECHANGE,
            IntPtr.Zero, _winEventProc, 0, 0, flags);
        if (_winEventHook == IntPtr.Zero || _winEventStateHook == IntPtr.Zero)
            Log("WARNING: SetWinEventHook failed; relying on the fallback poll only");
    }

    private static void UnhookWinEventHooks()
    {
        if (_winEventHook != IntPtr.Zero) { UnhookWinEvent(_winEventHook); _winEventHook = IntPtr.Zero; }
        if (_winEventStateHook != IntPtr.Zero) { UnhookWinEvent(_winEventStateHook); _winEventStateHook = IntPtr.Zero; }
    }

    // A rename wakes the watcher only when the previous accepted wake is old
    // enough. Repeats still queue the window, and a timer gives the last one a
    // wake, so throttling costs nothing but the redundant wake-ups.
    internal static bool ShouldWakeForRename(long nowMs, long lastMs, int throttleMs = NameWakeThrottleMs) =>
        lastMs == 0 || nowMs - lastMs >= throttleMs;

    private static void ForgetNameWakes(IntPtr hwnd)
    {
        foreach (var key in NameWakeAt.Keys.ToList())
            if (key.Hwnd == hwnd) NameWakeAt.TryRemove(key, out _);
    }

    private static void RehookWinEvent()
    {
        // SystemEvents raises PowerModeChanged on its own thread. A low-level
        // mouse hook must be installed on a thread with a message pump, so
        // marshal the whole rehook to the UI thread.
        if (_hiddenForm != null && _hiddenForm.InvokeRequired)
        {
            try { _hiddenForm.BeginInvoke(new Action(RehookWinEvent)); } catch { }
            return;
        }
        try
        {
            UnhookWinEventHooks();
            InstallWinEventHooks();
            Log(_winEventHook == IntPtr.Zero || _winEventStateHook == IntPtr.Zero
                ? "rehook WinEvent failed" : "rehook WinEvent ok (resume)");
        }
        catch (Exception ex) { Log("rehook failed: " + ex.Message); }
    }

    // ---- Theme (follow Windows + manual override) ----
    //
    // ThemeMode.System (default) reads HKCU\...\Personalize\AppsUseLightTheme
    // (0 = dark, 1 = light) so the tray menu matches Settings > Personalization
    // > Colors > "Choose your mode". Light/Dark override it. Stored as a plain
    // "ThemeMode" string value under RegRoot (window records use 40-char hex
    // digest names, so there is no collision).

    private enum ThemeMode { System, Light, Dark }

    private const string ThemeValueName = "ThemeMode";
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private static ThemeMode GetThemeMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegRoot);
            var raw = key?.GetValue(ThemeValueName) as string;
            if (Enum.TryParse<ThemeMode>(raw, ignoreCase: true, out var mode)
                && Enum.IsDefined(typeof(ThemeMode), mode))
                return mode;
        }
        catch { }
        return ThemeMode.System;
    }

    private static void SetThemeMode(ThemeMode mode)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegRoot);
            key.SetValue(ThemeValueName, mode.ToString(), RegistryValueKind.String);
            // Drop the cached read handle: RecordState caches RegRoot and only
            // expects DWORD hash values; reopen so a stale handle never hides
            // the new string value (and vice versa).
            try { _regRead?.Dispose(); } catch { }
            _regRead = null;
            Log($"theme -> {mode} (effective {(IsDarkEffective() ? "dark" : "light")})");
        }
        catch (Exception ex) { Log("theme save failed: " + ex.Message); }
    }

    private static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath);
            var v = key?.GetValue("AppsUseLightTheme");
            if (v is int i) return i == 0;
        }
        catch { }
        return false; // missing key = light
    }

    private static bool IsDarkEffective()
    {
        var mode = GetThemeMode();
        return mode == ThemeMode.Dark || (mode == ThemeMode.System && IsSystemDark());
    }

    private static void OnSystemThemeMaybeChanged()
    {
        try
        {
            // Manual Light/Dark never follows Windows; nothing to refresh.
            if (GetThemeMode() != ThemeMode.System) return;
            if (_hiddenForm != null && _hiddenForm.InvokeRequired)
            {
                try { _hiddenForm.BeginInvoke(new Action(OnSystemThemeMaybeChanged)); } catch { }
                return;
            }
            RefreshTheme();
        }
        catch { }
    }

    private static void RefreshTheme()
    {
        try
        {
            var menu = _notifyIcon?.ContextMenuStrip;
            if (menu == null) return;
            ApplyThemeToMenu(menu, IsDarkEffective());
        }
        catch { }
    }

    private static Font? _fluentFont;

    private static Font FluentFont()
    {
        if (_fluentFont != null) return _fluentFont;
        foreach (var name in new[] { "Segoe UI Variable Text", "Segoe UI Variable", "Segoe UI" })
        {
            try { _fluentFont = new Font(name, 9f, FontStyle.Regular, GraphicsUnit.Point); break; }
            catch { }
        }
        _fluentFont ??= SystemFonts.MenuFont ?? new Font("Segoe UI", 9f);
        return _fluentFont;
    }

    private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        int d = Math.Max(2, radius * 2);
        if (d > r.Width) d = r.Width;
        if (d > r.Height) d = r.Height;
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static void ApplyThemeToMenu(ContextMenuStrip menu, bool dark)
    {
        try
        {
            try { (menu.Renderer as IDisposable)?.Dispose(); } catch { }
            Color bg = dark ? Color.FromArgb(45, 45, 45) : Color.FromArgb(249, 249, 249);
            Color fg = dark ? Color.White : Color.FromArgb(27, 27, 27);
            menu.Renderer = new FluentMenuRenderer(dark);
            menu.BackColor = bg;
            menu.ForeColor = fg;
            menu.Font = FluentFont();
            menu.Padding = new Padding(4);
            try { menu.ShowImageMargin = false; } catch { }
            try { menu.ShowCheckMargin = true; } catch { }
            foreach (ToolStripItem item in menu.Items)
                ApplyThemeToItem(item, dark);
            // Round corners + Mica + immersive dark frame for the popup.
            ApplyFluentChrome(menu, dark);
            foreach (ToolStripItem item in menu.Items)
                if (item is ToolStripMenuItem mi && mi.HasDropDownItems)
                    StyleDropDown(mi.DropDown, dark);
        }
        catch { }
    }

    private static void StyleDropDown(ToolStripDropDown dropDown, bool dark)
    {
        try
        {
            Color bg = dark ? Color.FromArgb(45, 45, 45) : Color.FromArgb(249, 249, 249);
            Color fg = dark ? Color.White : Color.FromArgb(27, 27, 27);
            dropDown.BackColor = bg;
            dropDown.ForeColor = fg;
            dropDown.Font = FluentFont();
            dropDown.Padding = new Padding(4);
            try
            {
                if (dropDown is ToolStripDropDownMenu m)
                {
                    m.ShowImageMargin = false;
                    m.ShowCheckMargin = true;
                }
            }
            catch { }
            foreach (ToolStripItem sub in dropDown.Items)
                ApplyThemeToItem(sub, dark);
        }
        catch { }
        ApplyFluentChrome(dropDown, dark);
    }

    private static void ApplyThemeToItem(ToolStripItem item, bool dark)
    {
        try
        {
            Color bg = dark ? Color.FromArgb(45, 45, 45) : Color.FromArgb(249, 249, 249);
            Color fg = dark ? Color.White : Color.FromArgb(27, 27, 27);
            Color disabled = dark ? Color.FromArgb(160, 160, 160) : SystemColors.GrayText;
            if (item is ToolStripSeparator) return; // drawn by the renderer
            item.BackColor = bg;
            item.ForeColor = !item.Enabled ? disabled : fg;
            item.Font = FluentFont();
            try { item.Padding = new Padding(10, 5, 10, 5); } catch { }
            try { item.Margin = new Padding(0); } catch { }
            if (item is ToolStripMenuItem mi)
            {
                foreach (ToolStripItem sub in mi.DropDownItems)
                    ApplyThemeToItem(sub, dark);
                StyleDropDown(mi.DropDown, dark);
            }
        }
        catch { }
    }

    private static readonly ConditionalWeakTable<ToolStripDropDown, object> PendingChrome = new();

    private static void ApplyFluentChrome(ToolStripDropDown dropDown, bool dark)
    {
        void Apply()
        {
            try
            {
                if (!dropDown.IsHandleCreated) return;
                int useDark = dark ? 1 : 0;
                try { DwmSetWindowAttribute(dropDown.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int)); } catch { }
                try
                {
                    int corner = DWMWCP_ROUND;
                    DwmSetWindowAttribute(dropDown.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
                }
                catch { }
                try
                {
                    int backdrop = DWMSBT_TRANSIENTWINDOW;
                    DwmSetWindowAttribute(dropDown.Handle, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
                }
                catch { } // Win10: attribute unknown, ignore
                try { SetWindowTheme(dropDown.Handle, dark ? "DarkMode_Explorer" : null, null); } catch { }
            }
            catch { }
        }
        try
        {
            if (dropDown.IsHandleCreated)
                Apply();
            else if (PendingChrome.TryAdd(dropDown, new object()))
            {
                void Handler(object? s, EventArgs e)
                {
                    try { dropDown.HandleCreated -= Handler; } catch { }
                    PendingChrome.Remove(dropDown);
                    // Re-enter with the current theme; the handle now exists.
                    ApplyFluentChrome(dropDown, IsDarkEffective());
                }
                dropDown.HandleCreated += Handler;
            }
        }
        catch { }
    }

    private sealed class FluentColorTable : ProfessionalColorTable
    {
        private readonly bool _dark;
        public FluentColorTable(bool dark) { _dark = dark; }
        private Color Bg => _dark ? Color.FromArgb(45, 45, 45) : Color.FromArgb(249, 249, 249);
        private Color Hover => _dark ? Color.FromArgb(62, 62, 62) : Color.FromArgb(234, 234, 234);
        private Color Border => _dark ? Color.FromArgb(68, 68, 68) : Color.FromArgb(219, 219, 219);
        private Color Sep => _dark ? Color.FromArgb(70, 70, 70) : Color.FromArgb(224, 224, 224);
        public override Color ToolStripDropDownBackground => Bg;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Hover;
        public override Color MenuItemPressedGradientMiddle => Hover;
        public override Color MenuItemPressedGradientEnd => Hover;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuBorder => Border;
        public override Color ToolStripBorder => Color.Transparent;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color CheckBackground => Color.Transparent;
        public override Color CheckSelectedBackground => Color.Transparent;
        public override Color CheckPressedBackground => Color.Transparent;
        public override Color SeparatorDark => Sep;
        public override Color SeparatorLight => Sep;
        public override Color ButtonSelectedGradientBegin => Hover;
        public override Color ButtonSelectedGradientMiddle => Hover;
        public override Color ButtonSelectedGradientEnd => Hover;
        public override Color ButtonPressedGradientBegin => Hover;
        public override Color ButtonPressedGradientMiddle => Hover;
        public override Color ButtonPressedGradientEnd => Hover;
        public override Color GripDark => Border;
        public override Color GripLight => Border;
        public override Color OverflowButtonGradientBegin => Bg;
        public override Color OverflowButtonGradientMiddle => Bg;
        public override Color OverflowButtonGradientEnd => Bg;
        public override Color ToolStripGradientBegin => Bg;
        public override Color ToolStripGradientMiddle => Bg;
        public override Color ToolStripGradientEnd => Bg;
        public override Color StatusStripGradientBegin => Bg;
        public override Color StatusStripGradientEnd => Bg;
    }

    private sealed class FluentMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly bool _dark;
        public FluentMenuRenderer(bool dark) : base(new FluentColorTable(dark)) { _dark = dark; RoundedEdges = true; }
        private Color Bg => _dark ? Color.FromArgb(45, 45, 45) : Color.FromArgb(249, 249, 249);
        private Color Hover => _dark ? Color.FromArgb(62, 62, 62) : Color.FromArgb(234, 234, 234);
        private Color Text => _dark ? Color.White : Color.FromArgb(27, 27, 27);
        private Color Disabled => _dark ? Color.FromArgb(160, 160, 160) : SystemColors.GrayText;
        private Color Sep => _dark ? Color.FromArgb(70, 70, 70) : Color.FromArgb(224, 224, 224);

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            try
            {
                using var b = new SolidBrush(Bg);
                e.Graphics.FillRectangle(b, e.AffectedBounds);
            }
            catch { base.OnRenderToolStripBackground(e); }
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            // Let DWM draw the rounded Win11 border; suppress the square one.
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            // No gutter divider in the Win11 language (ShowImageMargin=false anyway).
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            try
            {
                if (!e.Item.Enabled) return;
                bool selected = e.Item.Selected ||
                    (e.Item is ToolStripMenuItem mi && mi.DropDown.Visible);
                if (!selected) return;
                var rect = new Rectangle(4, 1, Math.Max(0, e.Item.Width - 8), Math.Max(0, e.Item.Height - 2));
                if (rect.Width <= 0 || rect.Height <= 0) return;
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var path = RoundedRect(rect, 4);
                using var brush = new SolidBrush(Hover);
                e.Graphics.FillPath(brush, path);
            }
            catch { base.OnRenderMenuItemBackground(e); }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? Disabled : Text;
            e.TextFont = FluentFont();
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            // Fluent check: glyph only, no box. Drawn centered in the check area.
            try
            {
                var rc = e.ImageRectangle;
                if (rc.Width <= 0 || rc.Height <= 0)
                    rc = new Rectangle(10, e.Item.Height / 2 - 6, 12, 12);
                float cx = rc.X + rc.Width / 2f;
                float cy = rc.Y + rc.Height / 2f;
                using var pen = new Pen(!e.Item.Enabled ? Disabled : Text, 1.8f)
                {
                    StartCap = System.Drawing.Drawing2D.LineCap.Round,
                    EndCap = System.Drawing.Drawing2D.LineCap.Round,
                    LineJoin = System.Drawing.Drawing2D.LineJoin.Round,
                };
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                e.Graphics.DrawLines(pen, new[]
                {
                    new PointF(cx - 4.5f, cy + 0.5f),
                    new PointF(cx - 1f, cy + 3.5f),
                    new PointF(cx + 5f, cy - 4f),
                });
            }
            catch { base.OnRenderItemCheck(e); }
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            // Fluent chevron ">" instead of the WinForms triangle.
            try
            {
                var rc = e.ArrowRectangle;
                float cx = rc.X + rc.Width / 2f;
                float cy = rc.Y + rc.Height / 2f;
                using var pen = new Pen((e.Item?.Enabled ?? true) ? Text : Disabled, 1.6f)
                {
                    StartCap = System.Drawing.Drawing2D.LineCap.Round,
                    EndCap = System.Drawing.Drawing2D.LineCap.Round,
                    LineJoin = System.Drawing.Drawing2D.LineJoin.Round,
                };
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                e.Graphics.DrawLines(pen, new[]
                {
                    new PointF(cx - 2.5f, cy - 4f),
                    new PointF(cx + 1.5f, cy),
                    new PointF(cx - 2.5f, cy + 4f),
                });
            }
            catch { base.OnRenderArrow(e); }
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            try
            {
                int y = e.Item.Height / 2;
                int left = 12, right = e.Item.Width - 12;
                if (right <= left) return;
                using var pen = new Pen(Sep, 1f);
                e.Graphics.DrawLine(pen, left, y, right, y);
            }
            catch { base.OnRenderSeparator(e); }
        }
    }

    // The task is stored as UTF-16 XML in this file. Reading it directly keeps
    // the startup check and the autostart query from each spawning schtasks.exe.
    private static string AutoStartTaskXmlPath =>
        Path.Combine(Environment.SystemDirectory, "Tasks", AutoStartTaskName);

    internal static bool TaskXmlNeedsRepair(string xml) =>
        xml.Contains("<DisallowStartIfOnBatteries>true") ||
        xml.Contains("<StopIfGoingOnBatteries>true") ||
        xml.Contains("<StopOnIdleEnd>true") ||
        !xml.Contains("<ExecutionTimeLimit>PT0S") ||
        !xml.Contains("<UserId>");

    private static void EnsureAutoStartTaskHealthy()
    {
        if (!IsAutoStartEnabled()) return;
        try
        {
            string xml = File.ReadAllText(AutoStartTaskXmlPath, Encoding.Unicode);
            if (TaskXmlNeedsRepair(xml))
            {
                Log("stale task detected (battery/idle kill); repairing");
                if (SetAutoStart(true)) Log("task repaired");
                else Log("task repair failed");
            }
        }
        catch (Exception ex) { Log("task health check failed: " + ex.Message); }
    }

    // ---- Auto-start with Windows (elevated, via a logon scheduled task) ----

    private static bool IsAutoStartEnabled()
    {
        if (File.Exists(AutoStartTaskXmlPath))
            return true;
        // legacy: a Run value from before the scheduled-task switch
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) is string value && value.Length > 0;
    }

    // Explicit user choice (tray or CLI). Records an opt-out so the default-on
    // startup check does not turn autostart back on.
    private static bool SetAutoStartByUser(bool enable)
    {
        bool ok = SetAutoStart(enable);
        if (ok)
        {
            try { SetAutoStartOptOut(!enable); }
            catch (Exception ex) { Log("autostart opt-out not saved: " + ex.Message); }
        }
        return ok;
    }

    private static bool IsAutoStartOptedOut()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegRoot);
        return key?.GetValue(AutoStartOptOutValue) is int v && v != 0;
    }

    private static void SetAutoStartOptOut(bool optedOut)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RegRoot);
        if (optedOut) key.SetValue(AutoStartOptOutValue, 1, RegistryValueKind.DWord);
        else key.DeleteValue(AutoStartOptOutValue, false);
    }

    private static bool SetAutoStart(bool enable)
    {
        try
        {
            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (exe == null) return false;
                // Random name plus CreateNew: this runs elevated and schtasks reads
                // the file, so a predictable temp name would let another process
                // swap in its own task XML.
                var xmlPath = Path.Combine(Path.GetTempPath(),
                    $"{AutoStartTaskName}-{Guid.NewGuid():N}.xml");
                try
                {
                    // Close the file before schtasks opens it. schtasks opens the
                    // XML read-only without write sharing, so a handle we still hold
                    // fails the create with a sharing violation. The unpredictable
                    // name still stops another process swapping the file meanwhile.
                    using (var fs = new FileStream(xmlPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(fs, Encoding.Unicode))
                        writer.Write(BuildTaskXml(exe));
                    if (!RunSchTasks("/create", "/tn", AutoStartTaskName, "/xml", xmlPath, "/f"))
                        return false;
                }
                finally
                {
                    try { File.Delete(xmlPath); } catch { }
                }
                if (!RemoveRunValue())
                    Log("legacy Run value could not be removed (task still created)");
            }
            else
            {
                bool deleted = RunSchTasks("/delete", "/tn", AutoStartTaskName, "/f");
                // /delete also fails when the task was already absent. Only report
                // failure when the task still exists afterwards.
                if (!deleted && File.Exists(AutoStartTaskXmlPath))
                {
                    Log("autostart: scheduled task could not be deleted");
                    return false;
                }
                if (!RemoveRunValue() && IsAutoStartEnabled())
                {
                    Log("autostart: legacy Run value could not be removed");
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            Log("autostart: " + ex.Message);
            return false;
        }
    }

    private static string SchTasksExe
    {
        get
        {
            var dir = Environment.SystemDirectory;
            if (string.IsNullOrEmpty(dir))
                dir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            return Path.Combine(dir, "schtasks.exe");
        }
    }

    // Logon trigger, interactive (tray icon visible), highest privileges: starts
    // as administrator at sign-in with no UAC prompt.
    private static string BuildTaskXml(string exePath)
    {
        var cmd = exePath.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        // Scope the task to this user. Without an explicit UserId a logon trigger
        // can be evaluated for other users, and a task that starts elevated should
        // never be another user's logon side effect.
        string user = WindowsIdentity.GetCurrent().User?.Value is string sid && sid.Length > 0
            ? $"<UserId>{sid}</UserId>"
            : "";
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
               "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n" +
               $"  <Triggers><LogonTrigger><Enabled>true</Enabled>{user}</LogonTrigger></Triggers>\n" +
               $"  <Principals><Principal id=\"Author\">{user}<LogonType>InteractiveToken</LogonType>" +
               "<RunLevel>HighestAvailable</RunLevel></Principal></Principals>\n" +
               "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>" +
               "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
               "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
               "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>" +
               "<IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>" +
               "<StartWhenAvailable>false</StartWhenAvailable></Settings>\n" +
               $"  <Actions><Exec><Command>{cmd}</Command></Exec></Actions>\n" +
               "</Task>";
    }

    private static bool RunSchTasks(params string[] args)
    {
        bool ok = RunProcess(SchTasksExe, 15000, out _, out string err, args);
        if (!ok && err.Length > 0)
            Log("schtasks: " + err.Trim());
        return ok;
    }

    // Bounded process runner. Both pipes are drained concurrently, so a chatty
    // child can never fill a pipe and deadlock the wait.
    private static bool RunProcess(string exe, int timeoutMs,
        out string stdout, out string stderr, params string[] args)
    {
        stdout = "";
        stderr = "";
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return false;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                try { p.WaitForExit(2000); } catch { }
                return false;
            }
            try { Task.WaitAll(new Task[] { outTask, errTask }, 3000); } catch { }
            if (outTask.Status == TaskStatus.RanToCompletion) stdout = outTask.Result;
            if (errTask.Status == TaskStatus.RanToCompletion) stderr = errTask.Result;
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Log($"{Path.GetFileName(exe)}: {ex.Message}");
            return false;
        }
    }

    private static bool RemoveRunValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
            return key?.GetValue(RunValueName) == null;
        }
        catch { return false; }
    }

    // ---- Window watcher ----

    // Maximizes a window WITHOUT stealing keyboard focus. The previous
    // implementation used ShowWindow(SW_SHOWMAXIMIZED), whose activation yanked
    // keyboard focus away from whatever the user was typing in - every call here
    // can fire on a background window (retry loop, re-assert, a hidden window
    // re-showing). SetWindowPlacement applies the maximize without
    // activating; verified: the foreground window keeps focus through it.
    private static void MaximizeNoSteal(IntPtr hwnd)
    {
        var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hwnd, ref wp))
        {
            ShowWindow(hwnd, SW_SHOWMAXIMIZED); // placement unavailable: legacy path (activates)
            return;
        }
        wp.showCmd = SW_SHOWMAXIMIZED;
        SetWindowPlacement(hwnd, ref wp);
    }

    private static bool IsValidNormalRect(RECT rc) =>
        rc.right > rc.left && rc.bottom > rc.top;

    private static bool SameRect(RECT a, RECT b) =>
        a.left == b.left && a.top == b.top && a.right == b.right && a.bottom == b.bottom;

    private static bool IsRectOnScreen(RECT rc)
    {
        try
        {
            var r = Rectangle.FromLTRB(rc.left, rc.top, rc.right, rc.bottom);
            foreach (var s in Screen.AllScreens)
            {
                try
                {
                    if (s.WorkingArea.IntersectsWith(r))
                        return true;
                }
                catch { }
            }
            // No screen intersects: after a monitor unplug the saved coords would
            // land off-screen and strand the window; let the app pick a default.
            return false;
        }
        catch
        {
            return true; // screen query failed: don't block the restore
        }
    }

    // Restores a normal window's saved position/size WITHOUT stealing focus,
    // mirroring MaximizeNoSteal. A minimized-from-normal window keeps its
    // minimized state (only its restore bounds are updated) so we never yank
    // a minimized window up; a normal window gets its bounds applied.
    private static void RestoreNormalBoundsNoSteal(IntPtr hwnd, RECT rc)
    {
        if (IsDialogClass(GetText(hwnd, GetClassName)))
            return; // observe-only: see IsDialogClass - any write can blank the dialog
        if (!IsValidNormalRect(rc) || !IsRectOnScreen(rc))
            return;
        var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hwnd, ref wp))
            return;
        if (wp.showCmd == SW_SHOWMAXIMIZED)
            return; // maximized: the maximize path owns this window
        if (SameRect(wp.rcNormalPosition, rc))
            return; // already there: avoid flicker
        if (wp.showCmd == SW_SHOWMINIMIZED)
        {
            // Minimized (not from maximized - caller checked): update the bounds
            // it will restore to, but stay minimized.
            wp.rcNormalPosition = rc;
            SetWindowPlacement(hwnd, ref wp);
            return;
        }
        if (wp.showCmd != SW_SHOWNORMAL)
            return; // hidden/other: leave alone
        wp.showCmd = SW_SHOWNORMAL;
        wp.flags = 0;
        wp.rcNormalPosition = rc;
        SetWindowPlacement(hwnd, ref wp);
    }

    private static void WatcherLoop(bool verbose)
    {
        var previous = new Dictionary<IntPtr, WinInfo>();
        // Windows already open when the watcher starts are adopted as they are:
        // their record is applied only the next time they open. Restoring them on
        // launch would undo a restore the user made before the app restarted.
        bool seeded = false;
        // ---- main loop ----
        // key -> when to stop forcing it maximized (a window may fight back during startup)
        var restoreUntil = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        // Per key: when the retry loop last tried to maximize (throttled to 1/s, see
        // the restoreUntil block). Pruned alongside restoreUntil in the sweep below.
        var lastRestoreTry = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        // Closes are grouped per key for a few seconds: an app can close several
        // windows at once (e.g. Win11 Notepad owns several visible "Notepad"
        // windows). The window whose state changed most recently decides the
        // group's state (see lastStateAt below). Bounds carries that winner's
        // last normal position/size so a normal close also restores geometry.
        var pendingCloses = new Dictionary<string, (bool Maximized, DateTime At, DateTime ChangeAt, RECT Bounds, bool HasBounds)>(StringComparer.Ordinal);
        // Title-independent key of the window behind each pending close, so the
        // flush writes the fallback slot as well as the exact one.
        var closeFallback = new Dictionary<string, string?>(StringComparer.Ordinal);
        var closeGroupWindow = TimeSpan.FromMilliseconds(Timing.CloseGroupMs);
        // A close group is only trusted once it has been quiet this long: an app
        // closes its windows over several passes, and restoring from a partial
        // group would record the wrong state (or miss the user's un-maximize).
        var settleDelay = TimeSpan.FromMilliseconds(Timing.CloseSettleMs);
        // When a UWP app is closed, its frame can briefly revert to normal during the
        // teardown animation, so "last visible state" can lie. Remember when each window
        // was last seen maximized and treat a close within this window as maximized.
        var lastMaximizedAt = new Dictionary<IntPtr, DateTime>();
        // When each window TRANSITIONED to maximized. lastMaximizedAt is refreshed on
        // every pass, so it cannot answer "maximized recently"; this is the only thing
        // that can, and the fast placement poll keys off it.
        var maximizedSince = new Dictionary<IntPtr, DateTime>();
        // A window that has been maximized at least once since it opened. The
        // restore retry must stop even if the later fast pass misses the max
        // (for example, the user restores it immediately after opening).
        var everMaximized = new HashSet<IntPtr>();
        // Per window: its last observed state and when it last TRANSITIONED to
        // that state. The window whose state changed most recently is the one
        // the user last touched, so it decides the app's close state (Win11
        // Notepad opens several windows that don't mirror each other: the user
        // un-maximizes one while the others stay maximized).
        var lastStateAt = new Dictionary<IntPtr, (bool Maximized, DateTime At)>();
        var maximizeHistory = TimeSpan.FromMilliseconds(Timing.MaximizeHistoryMs);
        // UWP's close animation reverts the frame to normal for ~0.5s before it
        // is destroyed. A close is only "maximized via history" when that final
        // normal state is this brief; a deliberate un-maximize keeps the window
        // normal for longer and must record as a normal close.
        var teardownGrace = TimeSpan.FromMilliseconds(Timing.TeardownGraceMs);
        // After WSK maximizes a window (open-restore or re-assert), the app may
        // revert it to normal (e.g. re-activating an already-open single-instance
        // window drops it to normal). Re-assert maximize within this window so a
        // programmatic revert is undone. ponytail: a genuine user Restore is a
        // sustained normal (handled by the teardownGrace rule); if apps fight
        // longer, raise this.
        var reAssertGrace = TimeSpan.FromMilliseconds(Timing.OpenReassertMs);
        // A window that has been maximized keeps a "the user wants this maximized"
        // intent until the user explicitly un-maximizes it (the Restore button, or
        // Win+Down on a maximized window) or the window closes. It drives RESTORE
        // decisions: re-activating a minimized window (or opening a sibling) comes
        // back maximized no matter how long ago the maximize was. Separate from
        // lastMaximizedAt (the close-recording grace), so a deliberate
        // un-maximize + close still records normal.
        var intendedMaximized = new HashSet<IntPtr>();
        // When each window was last maximized BY WSK (open-restore or re-assert):
        // used to re-assert maximize if the app reverts a freshly-maximized window
        // to normal (single-instance re-activation), without fighting a real user Restore.
        var lastMaxAssert = new Dictionary<IntPtr, DateTime>();
        var openRestoreAt = new Dictionary<IntPtr, DateTime>(); // automatic open restore time
        // Sustained (not transient) un-maximize per window: a maximized window can
        // momentarily read "normal" during DWM/animation; only trust the un-maximize
        // once it has stayed normal past teardownGrace, so a blip can't corrupt the
        // recorded close state. Set on first non-max reading, cleared when it returns
        // to max or the window closes.
        var unMaximizedSince = new Dictionary<IntPtr, DateTime>();
        // Last showCmd per window: detects the minimized -> normal transition that
        // means "the window was re-activated", and the maximized -> normal one that
        // means "the user clicked Restore" (which ends the intent).
        var lastShowCmd = new Dictionary<IntPtr, int>();
        // When each window was first seen. A title CHANGE only re-evaluates the
        // restore while the window is young (Explorer first shows a generic "File
        // Explorer" title, then the folder name). Later title changes are browser
        // tab switches: re-evaluating then would re-maximize a window the user may
        // have already un-maximized.
        var firstSeenAt = new Dictionary<IntPtr, DateTime>();
        // When each window was last close-detected: a window that reappears within
        // reopenGrace (tray re-show, quick restart) is re-evaluated on every pass
        // until it restores, instead of only on its first sight (see the restore
        // block). Entries expire on their own; pruned with the hwndInstance sweep.
        var closedAt = new Dictionary<IntPtr, DateTime>();
        // A window first sighted maximized after an absence (the app restored its
        // own saved state) may self-demote to normal right after showing (AHK tray
        // double-click). Track when it reappeared maximized so the restore block
        // can re-maximize it if that happens within reAppearGrace.
        var reAppearMax = new Dictionary<IntPtr, DateTime>();
        var titleSettleWindow = TimeSpan.FromMilliseconds(Timing.TitleSettleMs);
        // Ordinary windows settle in the base/multi placement delay. Only a window
        // that actually renamed needs the long title-settle window.
        TimeSpan CandidateWindowFor(IntPtr hwnd) =>
            TimeSpan.FromMilliseconds(CandidateRetryWindowMs(
                RenamedAt.ContainsKey(hwnd), Timing.TitleSettleMs, Timing.BaseSettleMs, Timing.SettleMs));
        // How long after a window was close-detected a reappearance is still
        // re-evaluated for restore (spans the close-record flush delay, so a tray
        // re-show or fast restart right after closing is never missed).
        var reopenGrace = TimeSpan.FromMilliseconds(Timing.ReopenGraceMs);
        // How long after a window reappeared maximized a self-demote is still
        // re-maximized. ponytail: 2s fixed; long enough for the sub-second AHK
        // demote, short enough to not fight a user un-maximizing after reopen.
        var reAppearGrace = TimeSpan.FromMilliseconds(Timing.ReappearGraceMs);
        // Full-pass cadence while any window is recently closed: some tray-icon
        // apps re-show their window without a SHOW event reaching us (AHK
        // double-click), so the restore comes from the next full pass. Poll at
        // 250ms then, ~2s otherwise, so a re-showed window is maximized in a
        // quarter second instead of flashing normal for up to 2s.
        // Windows queued by the WinEvent callback that could not be decided yet
        // (not visible, or their title is still settling into a recorded key).
        // Re-checked every iteration until they resolve or age out.
        var restoreCandidates = new HashSet<IntPtr>();
        var candidateSince = new Dictionary<IntPtr, DateTime>();
        // Per hwnd: when the window was first seen on screen. Nothing is written to
        // it for SettleMs after this. Queue age is no use because apps create native
        // windows hidden and show them later.
        var visibleSince = new Dictionary<IntPtr, DateTime>();
        // Per hwnd: the (base key, instance index) assigned at first sight, kept until
        // the window closes or its base key changes (title settle). See WinInfo.Instance.
        var hwndInstance = new Dictionary<IntPtr, (string BaseKey, int Instance)>();
        // Last known normal position/size per hwnd, updated whenever a window is
        // seen in a normal (or minimized-from-normal) state. The snapshot only
        // runs every ~2s, so a move+close inside one interval would otherwise
        // record a stale rect; the fast pass keeps this fresh at 200ms while
        // any maximized intent is live.
        var lastNormalBounds = new Dictionary<IntPtr, RECT>();
        // Windows the user has moved/resized/snapped since they opened. Their
        // open-state record must never reposition or re-maximize them again.
        var arrangedWindows = new HashSet<IntPtr>();
        // A maximize->normal change whose restore rect moved is the user arranging
        // the window (drag, resize, snap), not the OS restoring it: a demotion
        // keeps the old normal rect. Compared before lastNormalBounds is refreshed.
        bool NormalRectChanged(IntPtr hwnd, RECT normal)
        {
            if (!lastNormalBounds.TryGetValue(hwnd, out var before)) return false;
            if (!IsValidNormalRect(before) || !IsValidNormalRect(normal)) return false;
            const int slack = 16; // ignore chrome/DPI rounding
            return Math.Abs(before.left - normal.left) > slack
                || Math.Abs(before.top - normal.top) > slack
                || Math.Abs(before.right - normal.right) > slack
                || Math.Abs(before.bottom - normal.bottom) > slack;
        }
        // Windows whose normal bounds were already restored after opening (one-shot):
        // without this the immediate path (re-checked every 50ms for 5s while the
        // title settles) would fight a user move made right after opening.
        var boundsRestored = new HashSet<IntPtr>();
        var restoreWarned = new HashSet<IntPtr>(); // windows already warned about a stuck restore
        int tick = 0;
        var nextFull = DateTime.MinValue;
        var nextPrune = DateTime.MinValue;
        // Full-pass diagnostics for the verbose heartbeat.
        var passStart = DateTime.Now;
        long lastPassMs = 0, maxPassMs = 0;

        while (true)
        {
            try
            {
                // Re-read every pass so a Timers change applies within a second
                // without restarting the watcher.
                closeGroupWindow = TimeSpan.FromMilliseconds(Timing.CloseGroupMs);
                settleDelay = TimeSpan.FromMilliseconds(Timing.CloseSettleMs);
                maximizeHistory = TimeSpan.FromMilliseconds(Timing.MaximizeHistoryMs);
                teardownGrace = TimeSpan.FromMilliseconds(Timing.TeardownGraceMs);
                reAssertGrace = TimeSpan.FromMilliseconds(Timing.OpenReassertMs);
                titleSettleWindow = TimeSpan.FromMilliseconds(Timing.TitleSettleMs);
                reopenGrace = TimeSpan.FromMilliseconds(Timing.ReopenGraceMs);
                reAppearGrace = TimeSpan.FromMilliseconds(Timing.ReappearGraceMs);

                // Fast targeted pass: while any window has a maximized intent, watch
                // its placement at 100ms so an un-maximize is observed promptly and a
                // minimized->normal re-activation of an intended window is caught.
                // Only a RECENT maximize needs it: lastMaximizedAt and intendedMaximized
                // keep every maximized window until it closes, so keying the poll off
                // them ran it at 5 Hz all day whenever one window stayed maximized.
                // A later un-maximize / re-activation arrives as a WinEvent wake.
                bool fast = false;
                foreach (var maxAt in maximizedSince.Values)
                    if (DateTime.Now - maxAt <= reAssertGrace + teardownGrace) { fast = true; break; }
                // The low-level mouse/keyboard hooks only detect a user gesture made
                // during a restore grace, so they are installed for that window only
                // (an open-restore counts too) and removed again after it.
                bool hooksWanted = fast;
                foreach (var openedAt in openRestoreAt.Values)
                    if (DateTime.Now - openedAt <= reAssertGrace + teardownGrace) { hooksWanted = true; break; }
                SyncRestoreHooks(hooksWanted);
                // Re-launch re-max only matters while a maximized window exists, so let
                // the 50ms poller sleep otherwise. Mirrors the same trigger as `fast`.
                // While any young window is undecided, iterate at the fast rate so its
                // title settle / visibility race resolves promptly. New windows pending
                // title settle poll fastest (50ms, brief) so a folder reopen snaps
                // ms after Explorer sets its title instead of flashing normal.
                // Only a VISIBLE candidate needs the fast recheck: a hidden helper
                // window that keeps being renamed stays a candidate for the whole
                // settle window and would otherwise pin the loop at 20 wakes/second
                // for nothing. When it does appear, its SHOW event wakes the loop.
                bool candidatePoll = Timing.IsEnabled("CandidatePollMs")
                    && restoreCandidates.Any(IsWindowVisible);
                bool fastPoll = (fast || closedAt.Count > 0 || reAppearMax.Count > 0)
                    && Timing.IsEnabled("FastPollMs");
                int waitMs = candidatePoll ? Timing.CandidatePollMs
                    : fastPoll ? Timing.FastPollMs
                    : Timing.IsEnabled("FallbackPollMs") ? Timing.FallbackPollMs
                    // Every poll disabled: a pending candidate still needs a recheck,
                    // otherwise the one settle-delayed attempt is the last one.
                    : restoreCandidates.Count > 0 && Timing.IsEnabled("CandidateFallbackMs")
                        ? Timing.CandidateFallbackMs
                    : Timeout.Infinite;
                bool signaled = _wakeEvent?.WaitOne(waitMs) ?? false;

                bool fullDue = DateTime.Now >= nextFull || _fullPassRequested;

                // Immediate restore path: windows that just appeared are restored
                // here, BEFORE the full snapshot pass, as soon as they have settled
                // (see PlacementSettleMs). A CREATE event fires while the window is still being
                // created (WS_VISIBLE applied right after) and titles can settle after
                // show, so an undecided window becomes a candidate and is re-checked
                // each iteration until it resolves or ages out (covering placement
                // and title settling, but targeted at just these windows so it
                // stays fast). A window that stays hidden (a deliberate hidden helper)
                // is never touched.
                while (ShowQueue.TryDequeue(out var shown))
                {
                    // No baseline yet: "just appeared" and "was already open" look
                    // the same until the first snapshot runs (see `seeded`).
                    if (!seeded) continue;
                    // Age a candidate from its FIRST sighting. A window that keeps
                    // renaming itself (a temperature label, a clock) fires NAMECHANGE
                    // forever; resetting the clock on each queue re-armed the 50ms
                    // poll for as long as that window lived.
                    bool knownCandidate = candidateSince.TryGetValue(shown, out var candSeen);
                    if (knownCandidate && !restoreCandidates.Contains(shown)
                        && DateTime.Now - candSeen > CandidateWindowFor(shown))
                    {
                        ActiveCandidates.TryRemove(shown, out _);
                        RenamedAt.TryRemove(shown, out _); // aged out; do not re-arm it
                        continue;
                    }
                    if (!knownCandidate)
                        candidateSince[shown] = DateTime.Now;
                    if (TryRestoreNow(shown, pendingCloses))
                    {
                        restoreCandidates.Add(shown);
                        ActiveCandidates[shown] = 0;
                    }
                    else
                    {
                        restoreCandidates.Remove(shown);
                        ActiveCandidates.TryRemove(shown, out _);
                        RenamedAt.TryRemove(shown, out _);
                    }
                }
                foreach (var hwnd in restoreCandidates.ToList())
                {
                    if (!candidateSince.TryGetValue(hwnd, out var candSince)
                        || DateTime.Now - candSince > CandidateWindowFor(hwnd))
                    {
                        restoreCandidates.Remove(hwnd);
                        ActiveCandidates.TryRemove(hwnd, out _);
                        RenamedAt.TryRemove(hwnd, out _);
                        continue;
                    }
                    if (TryRestoreNow(hwnd, pendingCloses))
                    {
                        restoreCandidates.Add(hwnd);
                        ActiveCandidates[hwnd] = 0;
                    }
                    else
                    {
                        restoreCandidates.Remove(hwnd);
                        ActiveCandidates.TryRemove(hwnd, out _);
                        RenamedAt.TryRemove(hwnd, out _);
                    }
                }

                if (fast && !fullDue)
                {
                    // lastMaximizedAt is not modified here, so it needs no snapshot.
                    // intendedMaximized is, so only that set is copied; the Union
                    // used to allocate a second list every 200 ms for nothing.
                    void FastPlacementCheck(IntPtr hwnd)
                    {
                        var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                        if (!GetWindowPlacement(hwnd, ref placement)) return; // gone; the full pass records the close
                        bool maximizedNow = placement.showCmd == SW_SHOWMAXIMIZED ||
                            (placement.showCmd == SW_SHOWMINIMIZED && (placement.flags & WPF_RESTORETOMAXIMIZED) != 0);
                        // rcNormalPosition is the rect the window would restore to,
                        // whether it is maximized or not: keep it fresh so a move+close
                        // inside one full-pass interval records the right rect, and so
                        // a snap shows up as a moved restore rect below.
                        bool userArranged = !_displayChanged && !maximizedNow
                            && intendedMaximized.Contains(hwnd)
                            && NormalRectChanged(hwnd, placement.rcNormalPosition);
                        if (IsValidNormalRect(placement.rcNormalPosition))
                            lastNormalBounds[hwnd] = placement.rcNormalPosition;
                        // A maximized window reading "normal" for a single fast tick is usually a
                        // transient (DWM/animation), not a real un-maximize. Track WHEN the non-max
                        // state began; only a sustained one (past teardownGrace) is a genuine
                        // un-maximize. ponytail: 0.65s sustained rule; a blip that returns to max is cancelled.
                        if (maximizedNow)
                        {
                            everMaximized.Add(hwnd);
                            unMaximizedSince.Remove(hwnd);
                            lastStateAt[hwnd] = (true, DateTime.Now);
                        }
                        else if (userArranged)
                        {
                            // Moved/resized/snapped by the user: that ends the maximize
                            // intent, and cancels any pending open-restore for this
                            // window (the record/reappear retries must not fight it).
                            lastStateAt[hwnd] = (false, DateTime.Now);
                            intendedMaximized.Remove(hwnd);
                            unMaximizedSince.Remove(hwnd);
                            reAppearMax.Remove(hwnd);
                            closedAt.Remove(hwnd);
                            arrangedWindows.Add(hwnd);
                            if (previous.TryGetValue(hwnd, out var arrangedPrev))
                                restoreUntil.Remove(arrangedPrev.Key);
                        }
                        else if (TryReAssertDemote(hwnd, maximizedNow))
                        {
                            // Put back by TryReAssertDemote.
                        }
                        else if (!unMaximizedSince.TryGetValue(hwnd, out var since))
                        {
                            // A maximized window went normal. Never put it back: a
                            // restore, from any input method, is final. The intent is
                            // cleared by the normal teardown below.
                            unMaximizedSince[hwnd] = DateTime.Now;
                        }
                        else if (DateTime.Now - since > teardownGrace)
                        {
                            lastStateAt[hwnd] = (false, since); // commit the un-maximize at its start
                            intendedMaximized.Remove(hwnd);
                            unMaximizedSince.Remove(hwnd);
                        }
                        if (lastShowCmd.TryGetValue(hwnd, out var prevCmd))
                        {
                            if (prevCmd == SW_SHOWMAXIMIZED && placement.showCmd == SW_SHOWNORMAL
                                && !unMaximizedSince.ContainsKey(hwnd)
                                && !(lastMaxAssert.TryGetValue(hwnd, out var lmaIntent)
                                     && DateTime.Now - lmaIntent <= reAssertGrace))
                                intendedMaximized.Remove(hwnd); // restored: intent ends
                        }
                        lastShowCmd[hwnd] = placement.showCmd;
                    }
                    foreach (var hwnd in lastMaximizedAt.Keys)
                        FastPlacementCheck(hwnd);
                    foreach (var hwnd in intendedMaximized.ToList())
                        if (!lastMaximizedAt.ContainsKey(hwnd))
                            FastPlacementCheck(hwnd);
                    continue;
                }

                passStart = DateTime.Now;
                _fullPassRequested = false;
                bool sessionFlush = _sessionFlushRequested;
                _sessionFlushRequested = false;
                var current = Snapshot(previous, hwndInstance);

                // Monitor configuration changed (resolution change, monitor
                // plugged/unplugged): Windows shrinks maximized windows or restores
                // them to normal. Re-apply maximized to every window whose last
                // known intent was maximized so they fill the new work area.
                bool displayChanged = _displayChanged;
                if (displayChanged)
                {
                    _displayChanged = false;
                    int reMaxed = 0;
                    foreach (var (hwnd, info) in current)
                    {
                        var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                        if (!GetWindowPlacement(hwnd, ref placement)) continue;
                        if (placement.showCmd == SW_SHOWMINIMIZED) continue; // don't yank minimized windows up
                        if (placement.showCmd == SW_SHOWMAXIMIZED
                            || intendedMaximized.Contains(hwnd))
                        {
                            MaximizeNoSteal(hwnd);
                            reMaxed++;
                        }
                    }
                    if (reMaxed > 0)
                        Log($"display change: re-maximized {reMaxed} window(s)");
                }

                if (verbose)
                {
                    foreach (var (hwnd, info) in current)
                        Log($"  open  {hwnd:X} pid={info.Pid} {info.Key} max={info.Maximized}");
                }

                // Detect windows that closed; stage their state for grouping.
                // A pid change on the same HWND value means the OS reused the handle
                // for a new process's window: the old window closed and a new one
                // opened. Without this the old close is never recorded and the new
                // window looks like a continuing one, so its restore is missed.
                foreach (var (hwnd, info) in previous)
                {
                    if (!current.ContainsKey(hwnd)
                        || (current.TryGetValue(hwnd, out var curNow) && curNow.Pid != info.Pid))
                    {
                        // The window the user last touched (latest state change)
                        // decides the close state, not "any maximized wins".
                        bool wasMaximized = info.Maximized;
                        DateTime changeAt = DateTime.MinValue;
                        if (lastStateAt.TryGetValue(hwnd, out var st))
                        {
                            wasMaximized = st.Maximized;
                            changeAt = st.At;
                        }
                        // The placement the WinEvent callback saw when the window last
                        // changed (maximize, hide, destroy) is fresher than anything a
                        // poll had time to see. If it says maximized and is newer than
                        // the last polled state, the window was maximized at close even
                        // though no pass observed it: record it as maximized instead of
                        // falling back to the stale "normal" reading below.
                        bool observedMax = false;
                        RECT observedBounds = default;
                        bool observedHasBounds = false;
                        string? observedTitle = null;
                        if (ObservedPlacement.TryRemove(hwnd, out var obs))
                        {
                            observedTitle = obs.Title;
                            if (!obs.Maximized && IsValidNormalRect(obs.NormalBounds))
                            {
                                observedBounds = obs.NormalBounds;
                                observedHasBounds = true;
                            }
                            if (obs.Maximized
                                && DateTime.Now - obs.At <= maximizeHistory
                                && (!lastStateAt.TryGetValue(hwnd, out var stObs) || obs.At >= stObs.At))
                            {
                                observedMax = true;
                                wasMaximized = true;
                                changeAt = DateTime.Now;
                            }
                            else if (!obs.Maximized && obs.At >= changeAt)
                            {
                                // A fresh normal reading from the same event source
                                // (restore, hide, destroy) beats a stale snapshot. The
                                // history check below still treats the sub-second UWP
                                // teardown blip as maximized.
                                wasMaximized = false;
                                changeAt = obs.At;
                            }
                        }
                        // A stamped restore click is authoritative unless a fresh max
                        // event says the window was put back. Without this, a restore
                        // followed by a quick close would keep the previous max snapshot.
                        if (!observedMax && WasExplicitRestore(hwnd))
                        {
                            wasMaximized = false;
                        }
                        // A maximized window that has been continuously non-maximized up to
                        // the moment of close (past teardownGrace) really is un-maximized; a
                        // brief blip that returned to max left no sustained entry and is
                        // ignored, so it still restores maximized next time.
                        else if (!observedMax && unMaximizedSince.TryGetValue(hwnd, out var um) && DateTime.Now - um > teardownGrace)
                            wasMaximized = false;
                        // Last seen normal but recently maximized: only trust the
                        // maximize if the final normal state is brief (UWP close
                        // animation reverts for ~0.5s); a deliberate un-maximize
                        // keeps the window normal longer and is a normal close.
                        else if (!WasExplicitRestore(hwnd)
                            && !wasMaximized && lastMaximizedAt.TryGetValue(hwnd, out var lastMax)
                            && DateTime.Now - lastMax <= maximizeHistory
                            && DateTime.Now - changeAt <= teardownGrace)
                            wasMaximized = true;
                        // A title changed after the last snapshot (browser tab, document
                        // name): record under the title read at close, or the reopen
                        // looks up a key that was never written.
                        string closeKey = info.Key;
                        string? titledKey = CloseKeyForNewTitle(info.Title, observedTitle,
                            info.Exe, info.Class, info.ExePath);
                        if (titledKey != null && !current.Any(kv => kv.Value.BaseKey == titledKey))
                            closeKey = titledKey;
                        if (!wasMaximized)
                            arrangedWindows.Add(hwnd); // remember the user closed it normal
                        lastMaximizedAt.Remove(hwnd);
                        maximizedSince.Remove(hwnd);
                        everMaximized.Remove(hwnd);
                        lastStateAt.Remove(hwnd);
                        intendedMaximized.Remove(hwnd);
                        lastShowCmd.Remove(hwnd);
                        firstSeenAt.Remove(hwnd);
                        restoreWarned.Remove(hwnd);
                        unMaximizedSince.Remove(hwnd);
                        openRestoreAt.Remove(hwnd);
                        boundsRestored.Remove(hwnd);
                        arrangedWindows.Remove(hwnd);
                        closedAt[hwnd] = DateTime.Now;
                        // Stage the normal position/size for a normal close: prefer the
                        // fresh fast-pass rect (move+close inside one full interval),
                        // else the last snapshot's rect. Maximized closes don't stage
                        // bounds - the maximize path owns the next open.
                        RECT stagedBounds = default;
                        bool stagedHasBounds = false;
                        if (!wasMaximized)
                        {
                            if (observedHasBounds)
                            { stagedBounds = observedBounds; stagedHasBounds = true; }
                            else if (lastNormalBounds.TryGetValue(hwnd, out var fresh) && IsValidNormalRect(fresh))
                            { stagedBounds = fresh; stagedHasBounds = true; }
                            else if (IsValidNormalRect(info.NormalBounds))
                            { stagedBounds = info.NormalBounds; stagedHasBounds = true; }
                        }
                        lastNormalBounds.Remove(hwnd);
                        if (pendingCloses.TryGetValue(closeKey, out var pc))
                        {
                            if (changeAt > pc.ChangeAt)
                                pendingCloses[closeKey] = (wasMaximized, DateTime.Now, changeAt, stagedBounds, stagedHasBounds);
                            else
                                pendingCloses[closeKey] = (pc.Maximized, DateTime.Now, pc.ChangeAt, pc.Bounds, pc.HasBounds);
                        }
                        else
                            pendingCloses[closeKey] = (wasMaximized, DateTime.Now, changeAt, stagedBounds, stagedHasBounds);
                        // Persist the group winner at once. The group is flushed up
                        // to CloseGroupMs later, so a process/session exit in that
                        // window would otherwise keep an older "maximized" record
                        // even though the user restored and closed the window. The
                        // group flush still has the last word.
                        var staged = pendingCloses[closeKey];
                        closeFallback[closeKey] = info.FallbackKey;
                        PersistCloseState(closeKey, staged.Maximized,
                            !staged.Maximized && staged.HasBounds ? staged.Bounds : null,
                            info.FallbackKey);
                        restoreUntil.Remove(closeKey);
                    }
                }

                // Flush close groups that stopped receiving new closes.
                foreach (var (key, pc) in pendingCloses.ToList())
                {
                    if (sessionFlush || DateTime.Now - pc.At >= closeGroupWindow)
                    {
                        pendingCloses.Remove(key);
                        closeFallback.Remove(key, out var closeFallbackKey);
                        RecordClosed(key, pc.Maximized, !HasLiveWindowFor(key, current),
                            closeFallbackKey, pc.HasBounds ? pc.Bounds : null);
                    }
                }
                if (sessionFlush) SessionFlushDone.Set();

                // Track when each window was last seen maximized (see maximizeHistory above).
                foreach (var (hwnd, info) in current)
                {
                    // A maximize->normal change whose restore rect moved is the user
                    // arranging the window, so a pending maximize is cancelled. A window
                    // still waiting for its open decision resizes itself on startup;
                    // that is not the user, so ignore it until decided.
                    bool userArranged = !displayChanged && !info.Maximized
                        && !restoreCandidates.Contains(hwnd)
                        && NormalRectChanged(hwnd, info.NormalBounds);
                    if (IsValidNormalRect(info.NormalBounds))
                        lastNormalBounds[hwnd] = info.NormalBounds;
                    if (info.Maximized)
                    {
                        everMaximized.Add(hwnd);
                        if (!previous.ContainsKey(hwnd))
                            openRestoreAt[hwnd] = DateTime.Now; // opened maximized by itself
                        lastMaximizedAt[hwnd] = DateTime.Now;
                        // Record the transition only, not "still maximized": the fast
                        // poll must end a couple of seconds after the maximize.
                        if (!previous.TryGetValue(hwnd, out var prevMaxState) || !prevMaxState.Maximized)
                            maximizedSince[hwnd] = DateTime.Now;
                        intendedMaximized.Add(hwnd);
                        unMaximizedSince.Remove(hwnd);
                        lastStateAt[hwnd] = (true, DateTime.Now);
                    }
                    else if (userArranged)
                    {
                        lastStateAt[hwnd] = (false, DateTime.Now);
                        intendedMaximized.Remove(hwnd);
                        unMaximizedSince.Remove(hwnd);
                        reAppearMax.Remove(hwnd);
                        closedAt.Remove(hwnd);
                        arrangedWindows.Add(hwnd);
                        restoreUntil.Remove(info.Key);
                    }
                    else
                    {
                        // Treat a non-max reading as a real un-maximize only once it has
                        // lasted past teardownGrace; the fast pass already times it via
                        // unMaximizedSince, and a single snapshot blip is ignored here.
                        if (TryReAssertDemote(hwnd, info.Maximized))
                        {
                            // Put back by TryReAssertDemote.
                        }
                        else if (!unMaximizedSince.TryGetValue(hwnd, out var since))
                        {
                            // A maximized window went normal. Never put it back: a
                            // restore is final regardless of how it was triggered.
                            unMaximizedSince[hwnd] = DateTime.Now;
                        }
                        else if (DateTime.Now - since > teardownGrace)
                        {
                            lastStateAt[hwnd] = (false, since);
                            intendedMaximized.Remove(hwnd);
                        }
                        if (lastMaximizedAt.TryGetValue(hwnd, out var lastMax) && DateTime.Now - lastMax > maximizeHistory)
                            lastMaximizedAt.Remove(hwnd);
                    }

                    if (lastShowCmd.TryGetValue(hwnd, out var prevCmd))
                    {
                        if (prevCmd == SW_SHOWMAXIMIZED && info.ShowCmd == SW_SHOWNORMAL
                            && !unMaximizedSince.ContainsKey(hwnd)
                            && !(lastMaxAssert.TryGetValue(hwnd, out var lmaIntent2)
                                 && DateTime.Now - lmaIntent2 <= reAssertGrace))
                            intendedMaximized.Remove(hwnd); // restored: intent ends
                    }
                    lastShowCmd[hwnd] = info.ShowCmd;
                    if (!firstSeenAt.ContainsKey(hwnd))
                        firstSeenAt[hwnd] = DateTime.Now;
                }

                // Detect windows that opened; restore them if their key was closed maximized.
                foreach (var (hwnd, info) in current)
                {
                    // Only when the window (or its key) is new: after the first
                    // adoption the path key exists and this would just open the
                    // registry on every pass for every window.
                    if (!previous.TryGetValue(hwnd, out var prevAdopt)
                        || prevAdopt.Pid != info.Pid
                        || prevAdopt.BaseKey != info.BaseKey)
                    {
                        RenamedAt[hwnd] = DateTime.Now;
                        AdoptLegacyRecord(info.Key, info.LegacyKey);
                    }
                    // Flush a pending close for this key now, so a quick restart is
                    // restored too, but only once the group has settled. A partial
                    // group (multi-window apps close over several passes) would
                    // record the wrong state.
                    if (pendingCloses.TryGetValue(info.Key, out var pc))
                    {
                        if (DateTime.Now - pc.At >= settleDelay)
                        {
                            pendingCloses.Remove(info.Key);
                            closeFallback.Remove(info.Key, out var closeFallbackKey);
                            RecordClosed(info.Key, pc.Maximized, !HasLiveWindowFor(info.Key, current),
                                closeFallbackKey, pc.HasBounds ? pc.Bounds : null);
                            if (pc.Maximized)
                                restoreUntil[info.Key] = Timing.RestoreDeadline(); // quick restart: restore now
                        }
                        else
                            continue; // still settling: don't restore on a stale record yet
                    }
                    if (!seeded) continue; // first pass only adopts what is already open
                    if (info.Maximized)
                    {
                        restoreUntil.Remove(info.Key); // already maximized, nothing to do
                        // A reused HWND (new pid) showing maximized is a new window whose
                        // app restored its own state, not a continuing one: watch for a
                        // self-demote like any other reappearance.
                        if (!previous.ContainsKey(hwnd)
                            || (previous.TryGetValue(hwnd, out var prevMax) && prevMax.Pid != info.Pid))
                            reAppearMax[hwnd] = DateTime.Now; // reappeared max; watch for self-demote
                        continue;
                    }
                    // Window possibly still being built: any placement write now can
                    // blank it. A single-window app settles quickly; a multi-window
                    // app gets the full delay (see BaseSettleMs). Skip this pass until
                    // this window has had its delay.
                    int settle = SettleFor(hwnd, info.Pid, current);
                    if (settle > 0
                        && (!firstSeenAt.TryGetValue(hwnd, out var seenAtNow)
                            || DateTime.Now - seenAtNow < TimeSpan.FromMilliseconds(settle)))
                    {
                        // A window whose show event was dropped (or first seen on
                        // this snapshot) would otherwise never be restored: this pass
                        // adopts it into `previous` before the settle ends, so the
                        // ordinary new-window gate will reject it next pass. Keep it
                        // on the immediate path, which retries until it settles.
                        if (ShouldStartRestoreCandidate(previous.ContainsKey(hwnd),
                            restoreCandidates.Contains(hwnd)))
                        {
                            restoreCandidates.Add(hwnd);
                            // First sighting only: the full pass runs again in 2s and
                            // must not push the age forward each time.
                            if (!candidateSince.ContainsKey(hwnd))
                                candidateSince[hwnd] = DateTime.Now;
                        }
                        continue;
                    }
                    if (restoreUntil.ContainsKey(info.Key))
                    {
                        if (arrangedWindows.Contains(hwnd) || UserRestored(hwnd))
                        {
                            restoreUntil.Remove(info.Key); // the user restored it: stop retrying
                            continue;
                        }
                        // If it was maximized at any point since opening (the user may
                        // have since un-maximized it), the restore already worked: stop.
                        if (lastMaximizedAt.ContainsKey(hwnd) || everMaximized.Contains(hwnd))
                        {
                            restoreUntil.Remove(info.Key);
                            continue;
                        }
                        // Retries never stop, but warn once if the window has refused to
                        // maximize for a long time (it may need elevation).
                        if (!restoreWarned.Contains(hwnd)
                            && firstSeenAt.TryGetValue(hwnd, out var openedLong)
                            && DateTime.Now - openedLong >= Timing.RestoreWarnAfter)
                        {
                            restoreWarned.Add(hwnd);
                            Log($"restore still failing for {info.Key} (window has not stayed maximized; it may run elevated). Still retrying.");
                            NotifyRestoreFailed(info.Key);
                        }
                        // A window that just opened often overrides the first maximize:
                        // the app is still building and shows itself normal again a
                        // moment later (WPF, Electron, Qt). Retry quickly while the
                        // window is new so it fills the screen as soon as the app
                        // accepts it, then fall back to the configured gap.
                        int retryGap = Timing.RestoreRetryMs;
                        if (retryGap > 0
                            && firstSeenAt.TryGetValue(hwnd, out var openedYoung)
                            && DateTime.Now - openedYoung < TimeSpan.FromMilliseconds(Timing.OpenReassertMs))
                            retryGap = Math.Min(retryGap, 250);
                        if (!lastRestoreTry.TryGetValue(info.Key, out var lastTry)
                            || DateTime.Now - lastTry >= TimeSpan.FromMilliseconds(retryGap))
                        {
                            lastRestoreTry[info.Key] = DateTime.Now;
                            lastMaxAssert[hwnd] = DateTime.Now;
                            openRestoreAt[hwnd] = DateTime.Now;
                            MaximizeNoSteal(hwnd);
                        }
                    }
                    // Restore only when the window just opened (isNew): once the user
                    // un-maximizes an already-open window we must not fight them.
                    // Also restore when a sibling of the same key is currently maximized
                    // (or minimized from maximized): the close-record only knows windows
                    // that closed, but a minimized sibling never closed (maximize a
                    // folder, minimize it, reopen it -> the new window should still
                    // come back maximized).
                    // Explorer shows a generic "File Explorer" title before the
                    // folder name, so only that title settle is re-evaluated against
                    // the new key (while the window is young). Browser tab/document
                    // title changes are content updates, not a reopen: re-evaluating
                    // them would re-maximize a window the user already snapped or
                    // restored.
                    // A window close-detected within reopenGrace (a tray-icon app
                    // re-showing its hidden window, or any re-open) is re-evaluated
                    // on every pass until it restores: the one-shot first-sight
                    // restore can miss the exact reappearance (record not flushed
                    // yet, cloak at show, dropped event) and would otherwise leave
                    // the window normal forever despite the record saying maximized.
                    else if (!arrangedWindows.Contains(hwnd)
                        && !WasUserRestore(hwnd, firstSeenAt.TryGetValue(hwnd, out var stampSeen)
                            ? stampSeen : null)
                        && (!previous.ContainsKey(hwnd)
                            || (previous.TryGetValue(hwnd, out var prevNew) && prevNew.Pid != info.Pid)
                            || IsTitleSettle(hwnd, info.Exe, info.Class, info.BaseKey)
                            || (closedAt.TryGetValue(hwnd, out var closedWhen) && DateTime.Now - closedWhen <= reopenGrace
                                && !(lastMaxAssert.TryGetValue(hwnd, out var lastRestored) && DateTime.Now - lastRestored <= reAssertGrace)))
                        && (RestoreRecordState(info, out _) == 1
                            // Sibling rule only when this window has no close record
                            // of its own: an explicit normal close must reopen
                            // normal, always, even while a sibling stays maximized.
                            || (RestoreRecordState(info, out _) < 0
                                && current.Any(kv => kv.Key != hwnd && kv.Value.BaseKey == info.BaseKey
                                    && (kv.Value.Maximized || intendedMaximized.Contains(kv.Key))))))
                    {
                        restoreUntil[info.Key] = Timing.RestoreDeadline();
                        Log($"restored {hwnd:X} {info.Key}");
                        lastMaxAssert[hwnd] = DateTime.Now;
                        openRestoreAt[hwnd] = DateTime.Now;
                        MaximizeNoSteal(hwnd);
                    }
                    // Normal position/size: a window closed normal reopens with its
                    // saved bounds. A maximized close record takes precedence above,
                    // so reaching here means "should stay normal".
                    // Same isNew/reopen gating as the maximize path so a later
                    // resize by the user is never fought.
                    else if (!boundsRestored.Contains(hwnd)
                        && !arrangedWindows.Contains(hwnd)
                        && (!previous.ContainsKey(hwnd)
                            || (previous.TryGetValue(hwnd, out var prevNorm) && prevNorm.Pid != info.Pid)
                            || IsTitleSettle(hwnd, info.Exe, info.Class, info.BaseKey)
                            || (closedAt.TryGetValue(hwnd, out var closedWhenN) && DateTime.Now - closedWhenN <= reopenGrace
                                && !(lastMaxAssert.TryGetValue(hwnd, out var lastRestoredN) && DateTime.Now - lastRestoredN <= reAssertGrace)))
                        && RestoreRecordState(info, out _) == 0
                        && RestoreNormalBounds(info, out var savedBounds)
                        && !SameRect(info.NormalBounds, savedBounds))
                    {
                        Log($"restored {hwnd:X} {info.Key} bounds {savedBounds.left},{savedBounds.top},{savedBounds.right},{savedBounds.bottom} (normal{(IsDialogClass(info.Class) ? ", observe-only" : "")})");
                        if (!IsDialogClass(info.Class))
                            RestoreNormalBoundsNoSteal(hwnd, savedBounds);
                        boundsRestored.Add(hwnd);
                    }
                }

                previous = current;
                seeded = true;
                // Once a minute, on the first full pass after the last one, drop the
                // close records of apps that have not closed a window in a while.
                if (DateTime.Now >= nextPrune)
                {
                    nextPrune = DateTime.Now.AddMilliseconds(MaintenanceMs);
                    PruneCloseRecords();
                }

                // Free instance slots for windows that vanished without a full pass
                // (created and destroyed between polls): a burned slot would drift the
                // index upward forever. Windows in `current` keep their assignment.
                foreach (var h in hwndInstance.Keys.ToList())
                    if (!current.ContainsKey(h))
                        hwndInstance.Remove(h);
                foreach (var h in boundsRestored.ToList())
                    if (!current.ContainsKey(h))
                        boundsRestored.Remove(h);
                foreach (var h in everMaximized.ToList())
                    if (!current.ContainsKey(h))
                        everMaximized.Remove(h);
                foreach (var h in closedAt.Keys.ToList())
                    if (DateTime.Now - closedAt[h] > reopenGrace)
                        closedAt.Remove(h);
                // maximizedSince only feeds the fast-poll window; entries past it can
                // never re-arm the poll, so they are dropped with the same rule.
                foreach (var h in maximizedSince.Keys.ToList())
                    if (DateTime.Now - maximizedSince[h] > reAssertGrace + teardownGrace)
                        maximizedSince.Remove(h);
                foreach (var h in reAppearMax.Keys.ToList())
                    if (DateTime.Now - reAppearMax[h] > reAppearGrace)
                        reAppearMax.Remove(h);
                foreach (var k in lastRestoreTry.Keys.ToList())
                    if (!restoreUntil.ContainsKey(k))
                        lastRestoreTry.Remove(k);
                // lastMaxAssert: every read is gated by reAssertGrace, so entries older
                // than that can never fire - drop them instead of growing forever.
                foreach (var h in lastMaxAssert.Keys.ToList())
                    if (DateTime.Now - lastMaxAssert[h] > reAssertGrace)
                        lastMaxAssert.Remove(h);
                // candidateSince: entries for windows neither live nor being watched
                // (created and destroyed between full passes) would otherwise leak.
                foreach (var h in candidateSince.Keys.ToList())
                    if (!restoreCandidates.Contains(h) && !current.ContainsKey(h))
                        candidateSince.Remove(h);
                foreach (var h in ActiveCandidates.Keys.ToList())
                    if (!restoreCandidates.Contains(h))
                        ActiveCandidates.TryRemove(h, out _);
                foreach (var h in visibleSince.Keys.ToList())
                    if (!current.ContainsKey(h))
                        visibleSince.Remove(h);
                if (Timing.IsEnabled("StateCleanupMs"))
                {
                    long nameCutoff = Environment.TickCount64 - Timing.StateCleanupMs;
                    foreach (var k in NameWakeAt.Keys.ToList())
                        if (!NameWakeAt.TryGetValue(k, out var at) || at < nameCutoff)
                            NameWakeAt.TryRemove(k, out _);
                    foreach (var h in RenamedAt.Keys.ToList())
                        if (!RenamedAt.TryGetValue(h, out var renamedAt)
                            || renamedAt < DateTime.Now - TimeSpan.FromMilliseconds(Timing.StateCleanupMs))
                            RenamedAt.TryRemove(h, out _);
                }
                foreach (var h in TitleCache.Keys.ToList())
                    if (!current.ContainsKey(h))
                        TitleCache.TryRemove(h, out _);
                foreach (var h in TitleGen.Keys.ToList())
                    if (!current.ContainsKey(h))
                        TitleGen.TryRemove(h, out _);
                // ObservedPlacement: only a reading younger than maximizeHistory can
                // decide a close, so older entries (filtered-out tool/owned windows,
                // a handle whose close was never detected) can never fire - drop them
                // instead of growing forever.
                bool pruneObserved = Timing.IsEnabled("StateCleanupMs");
                foreach (var h in ObservedPlacement.Keys.ToList())
                    if (pruneObserved && ObservedPlacement.TryGetValue(h, out var op)
                        && DateTime.Now - op.At > TimeSpan.FromMilliseconds(Timing.StateCleanupMs))
                        ObservedPlacement.TryRemove(h, out _);

                // Schedule the next full pass here (not at the top): the counts for
                // closedAt/reAppearMax updated during THIS pass must decide the
                // cadence of the NEXT pass, so a window that just reappeared (max or
                // recently closed) is re-polled in a quarter second, not up to 2s.
                // A demote pending intent (unMaximized + intended overlap, brief 0.65s
                // window) also needs the fast cadence so a same-folder sibling or
                // delayed activation arriving ~500ms after the demote is seen before
                // the sustained clear. New windows pending restore (candidates) need
                // it too, otherwise a rapid 2nd/3rd reopen waits the 2s fallback for
                // its sibling to appear in the snapshot (the "wait 3s" effect).
                bool demotePending = false;
                foreach (var h in unMaximizedSince.Keys)
                    if (intendedMaximized.Contains(h)) { demotePending = true; break; }
                bool reopenPending = closedAt.Count > 0 || reAppearMax.Count > 0
                    || demotePending || restoreCandidates.Count > 0;
                int fullMs = reopenPending && Timing.IsEnabled("ReopenPollMs") ? Timing.ReopenPollMs
                    : Timing.IsEnabled("FallbackPollMs") ? Timing.FallbackPollMs
                    : -1;
                nextFull = fullMs >= 0 ? DateTime.Now.AddMilliseconds(fullMs) : DateTime.MaxValue;

                // Routine heartbeat: only in --verbose mode, so the log stays
                // event-only (and small) during normal use.
                lastPassMs = (long)(DateTime.Now - passStart).TotalMilliseconds;
                if (lastPassMs > maxPassMs) maxPassMs = lastPassMs;
                if (++tick % 30 == 0 && verbose)
                    Log($"tick windows={current.Count} restorePending={restoreUntil.Count} " +
                        $"passMs={lastPassMs}/max{maxPassMs} " +
                        $"heapMb={GC.GetTotalMemory(false) / (1024 * 1024)}");
            }
            catch (Exception ex)
            {
                Log($"ERROR: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // True only for Explorer's generic "File Explorer" -> folder-name change,
        // which happens while the window is opening. Other title changes (browser
        // tabs, document saves, terminal prompts) are content updates: running the
        // open-restore logic for them would undo a user snap or explicit Restore,
        // because the close record still says "maximized" until the window closes.
        bool IsTitleSettle(IntPtr hwnd, string exe, string cls, string baseKey)
        {
            // Any window whose title changes before we have acted on it is treated
            // as still settling into its real title - not just Explorer folders.
            // Apps such as Tauri/Electron first show a short or generic title and
            // then the full one a moment later (Cline shows "Cline" then
            // "Cline v0.0.51"); without this the restore decision runs on the
            // provisional title and misses the record stored under the final one.
            // Once we have restored or the user has snapped/restored the window,
            // title changes are left alone so a routine content update (browser
            // tab, document save) cannot re-trigger an open restore.
            if (arrangedWindows.Contains(hwnd))
                return false;
            if (lastMaxAssert.ContainsKey(hwnd))
                return false;
            return previous.TryGetValue(hwnd, out var old)
                && old.BaseKey != baseKey;
        }

        // The immediate path only decides windows that are opening or reopening.
        // Show/name-change events also fire for windows that are already open, so a
        // known window is re-evaluated only for a recent re-show or Explorer's title
        // settle; otherwise any event could re-maximize a snapped window.
        bool IsRestoreCandidate(IntPtr hwnd, uint pid, string baseKey, string exe, string cls)
        {
            if (arrangedWindows.Contains(hwnd))
                return false; // user snapped/moved it: never re-run open-restore
            if (!previous.TryGetValue(hwnd, out var old) || old.Pid != pid)
                return true; // new window (or the handle was reused by a new process)
            // A window that just opened is in restoreCandidates while it waits out
            // its settle. The full pass adopts it into `previous` before that wait
            // ends, and without this it would cancel the open restore the moment the
            // settle expires, so the window would open normal despite a maximized
            // record.
            if (restoreCandidates.Contains(hwnd)
                && firstSeenAt.TryGetValue(hwnd, out var openedYoung)
                && DateTime.Now - openedYoung <= CandidateWindowFor(hwnd))
                return true;
            if (closedAt.TryGetValue(hwnd, out var closedWhen) && DateTime.Now - closedWhen <= reopenGrace)
                return true; // re-shown after a close (tray app, quick restart)
            return IsTitleSettle(hwnd, exe, cls, baseKey);
        }

        // True when the user, not the app, put this window back to normal: a
        // restore gesture, or input on the window itself after our maximize
        // (drag, keyboard shortcut, custom chrome with no caption buttons we
        // recognize). Input that never reached the window (the launch click on
        // the desktop or taskbar) does not count.
        bool UserRestored(IntPtr hwnd)
        {
            if (WasUserRestore(hwnd))
                return true;
            if (openRestoreAt.TryGetValue(hwnd, out var openedAt) && UserActedOn(hwnd, openedAt))
                return true;
            return lastMaxAssert.TryGetValue(hwnd, out var assertedAt) && UserActedOn(hwnd, assertedAt);
        }

        // A window opened from a maximized close record can demote itself moments
        // later while it is still starting (LuaTools/WPF does this on show). Put it
        // back during the short open-settle window. A window that was maximized
        // and is demoted later without any input on it (the shell re-opening a
        // folder) is put back too, for as long as the maximize intent lives. The
        // user's own restore always wins and is left alone.
        bool TryReAssertDemote(IntPtr hwnd, bool maximizedNow)
        {
            if (maximizedNow)
                return false;
            if (arrangedWindows.Contains(hwnd))
                return false; // closed normal: don't re-max a window the user closed as normal
            bool opened = openRestoreAt.TryGetValue(hwnd, out var openedAt)
                && DateTime.Now - openedAt <= reAssertGrace;
            // The user put the window back to normal (caption button, double
            // click, drag, Win+Down, taskbar menu). Their restore is final: mark
            // the window arranged so the reopen gate and the restore retries stop
            // too, and never re-assert it. Only for a window that was maximized
            // or is on its open restore: a click while some other, never-maximized
            // window opens must not cancel that window's own restore.
            bool maxIntent = opened || intendedMaximized.Contains(hwnd)
                || lastMaximizedAt.ContainsKey(hwnd) || everMaximized.Contains(hwnd);
            if (maxIntent && UserRestored(hwnd))
            {
                arrangedWindows.Add(hwnd);
                return false;
            }
            // A window the shell demoted long after it opened: re-opening a
            // folder from the desktop re-uses its window and puts it back to
            // normal. Put it back while this window is still the one we last
            // maximized and WSK did not restore its normal bounds itself.
            if (!opened && (!intendedMaximized.Contains(hwnd) || boundsRestored.Contains(hwnd)))
                return false;
            var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (!GetWindowPlacement(hwnd, ref placement) || placement.showCmd != SW_SHOWNORMAL)
                return false; // minimized (or already moving): not a demote
            lastMaxAssert[hwnd] = DateTime.Now;
            unMaximizedSince.Remove(hwnd);
            lastStateAt[hwnd] = (true, DateTime.Now);
            Log($"re-assert {hwnd:X} (demoted to normal without a user restore)");
            MaximizeNoSteal(hwnd);
            return true;
        }

        // How long this window must be on screen before a placement write. An app
        // with another visible window of its own process is in a multi-window
        // transition (tabs moved to a new window, a split, a dialog stack) and gets
        // the full settle; a lone window gets the short base. `windows` is the last
        // snapshot: previous for the fast path, current for the full pass.
        int SettleFor(IntPtr hwnd, uint pid, Dictionary<IntPtr, WinInfo> windows)
        {
            int multi = SettleMs;
            int baseMs = BaseSettleMs;
            if (multi <= 0 && baseMs <= 0) return 0;
            foreach (var kv in windows)
            {
                if (kv.Key != hwnd && kv.Value.Pid == pid)
                    return multi > 0 ? multi : baseMs; // mid-transition
            }
            // A lone window always gets the single-window value. A disabled
            // base falls back to the multi value rather than disabling settle.
            return baseMs > 0 ? baseMs : multi;
        }

        // Fast-path restore for a window that just appeared (see the queue drain at
        // the top of the loop). Mirrors the Snapshot filter and restores straight
        // from the record, so the ShowWindow happens after the window has settled
        // instead of after a full pass. Returns true when the window
        // should keep being watched (not visible yet, or its title may still be
        // settling into a recorded key); false when decided (restored, or skipped
        // for good). Local function: reads pendingCloses on the same thread, so no
        // locking is needed.
        bool TryRestoreNow(IntPtr hwnd, Dictionary<string, (bool Maximized, DateTime At, DateTime ChangeAt, RECT Bounds, bool HasBounds)> pending)
        {
            try
            {

                if (GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == (uint)Environment.ProcessId)
                    return false;
                if (arrangedWindows.Contains(hwnd))
                    return false; // user snapped/moved it: never re-run open-restore
                if (!IsWindowVisible(hwnd))
                    return true; // not visible yet: keep watching
                // Only top-level windows are restorable (Snapshot enumerates top-level
                // only). A child window that repaints its text fires NAMECHANGE and was
                // queued here forever: it never settles into a snapshot, so its clock
                // reset every pass and pinned the loop at the 50ms candidate rate.
                if (GetAncestor(hwnd, 2) != hwnd) return false; // GA_ROOT
                if (!IsTrackableWindow(hwnd, out var cls)) return false; // owned dialog, tool window, ignored class

                // Window possibly still being built: keep watching, write nothing yet.
                // The clock starts at the first visible sighting, not when the window
                // was queued: apps create their native windows hidden and show them
                // later, and the transitory window only exists for that moment.
                // Single-window apps settle quickly; a process with other windows is
                // in a transition and gets the full delay.
                if (!visibleSince.TryGetValue(hwnd, out var windowVisible))
                {
                    windowVisible = DateTime.Now;
                    visibleSince[hwnd] = windowVisible;
                    candidateSince[hwnd] = windowVisible;
                }
                int settle = SettleFor(hwnd, pid, previous);
                if (settle > 0
                    && DateTime.Now - windowVisible < TimeSpan.FromMilliseconds(settle))
                    return true;

                var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                if (!GetWindowPlacement(hwnd, ref placement)) return false;
                // Baseline before the restore: lets the full pass tell a user snap
                // (restore rect moved) from an app demotion (rect unchanged) even
                // when the snap happens before the first snapshot.
                if (IsValidNormalRect(placement.rcNormalPosition))
                    lastNormalBounds[hwnd] = placement.rcNormalPosition;
                bool maximized = placement.showCmd == SW_SHOWMAXIMIZED ||
                    (placement.showCmd == SW_SHOWMINIMIZED && (placement.flags & WPF_RESTORETOMAXIMIZED) != 0);
                if (maximized)
                {
                    // Opened maximized by itself (shortcut Run=Maximized or app
                    // state). Treat it like an open restore so a self-demote during
                    // startup is put back within the same short grace.
                    openRestoreAt[hwnd] = DateTime.Now;
                    reAppearMax[hwnd] = DateTime.Now; // app restored its own state; watch for self-demote
                    return false;
                }

                var exe = GetProcessName(pid, out var exePath);
                if (exe.Equals("unknown.exe", StringComparison.OrdinalIgnoreCase))
                    return false;
                var title = CachedWindowTitle(hwnd, pid);
                // Explorer shows generic "File Explorer" first, then the folder name
                // (~300-500ms, Explorer internal). For a generic/empty title use the
                // shell window location (available ms after creation, before the title)
                // to get the real folder at once instead of flashing normal: parse the
                // file URL to the expected "Name - File Explorer" key and decide from
                // that (record/sibling, same as below). Unknown locations (shell GUIDs,
                // drive roots, COM hiccups) fall back to waiting for the title.
                if ((title.Length == 0 || title == "File Explorer")
                    && exe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) && cls == "CabinetWClass")
                {
                    var expected = TryGetExplorerExpectedKey(hwnd, exe, exePath, cls);
                    if (expected.HasValue)
                    {
                        var (expTitle, expBase, expKey, expLegacyKey) = expected.Value;
                        // Do not adopt the legacy record from the provisional
                        // folder key: Explorer's final title can differ from
                        // "name - File Explorer" (localized shells, special names),
                        // and deleting the old record here would lose it. The
                        // actual title path adopts it below.
                        bool expRestore;
                        if (pending.TryGetValue(expKey, out var epc))
                            expRestore = epc.Maximized;
                        else
                        {
                            var erec = RecordState(expKey, expLegacyKey);
                            if (erec == 1)
                                expRestore = true;
                            else if (erec == 0)
                                expRestore = false;
                            else
                            {
                                expRestore = false;
                                foreach (var (oh, oinfo) in previous)
                                {
                                    if (oh == hwnd || oinfo.BaseKey != expBase) continue;
                                    if (oinfo.Maximized || intendedMaximized.Contains(oh))
                                    { expRestore = true; break; }
                                }
                            }
                        }
                        if (expRestore)
                        {
                            Log($"restored {hwnd:X} {expKey} (immediate, via location for '{expTitle}')");
                            lastMaxAssert[hwnd] = DateTime.Now;
                            openRestoreAt[hwnd] = DateTime.Now;
                            MaximizeNoSteal(hwnd);
                            return false;
                        }
                        // Expected says normal (or unknown with no maximized sibling):
                        // fall through to title watching below so a normal folder never
                        // flashes maximized. (Return true = keep watching for settle.)
                        return true;
                    }
                }
                // An empty title may be a transient read failure (busy thread) on a
                // window that will get a title, or a genuinely untitled window. Either
                // way, don't decide on the shared exe|class key here: the full pass
                // re-evaluates once the title settles (or restores untitled windows
                // from their class record). This stops a not-yet-titled window from
                // matching a stale record left under exe|class by another window.
                if (title.Length == 0)
                    return true;
                var baseKey = BuildBaseKey(exe, cls, title, exePath);
                // Never tracked before now, so treat it as just appeared: a
                // taskbar-wide stamp from before it opened is not about it.
                if (WasUserRestore(hwnd, firstSeenAt.TryGetValue(hwnd, out var seenAtOpen)
                    ? seenAtOpen : DateTime.Now))
                    return false;
                if (!IsRestoreCandidate(hwnd, pid, baseKey, exe, cls))
                    return false;
                var winInfo = new WinInfo
                {
                    Pid = pid,
                    Exe = exe,
                    ExePath = exePath,
                    Class = cls,
                    Title = title,
                    Maximized = false,
                    ShowCmd = placement.showCmd,
                    NormalBounds = placement.rcNormalPosition,
                    Instance = AssignInstance(hwnd, baseKey, hwndInstance),
                };
                var key = winInfo.Key;
                var legacyKey = winInfo.LegacyKey;
                AdoptLegacyRecord(key, legacyKey);
                // A close group may still be settling (the record is written only
                // once it settles). Trust the group's own staged state - the same
                // signal the full pass will eventually flush - so a quick restart
                // after closing maximized is restored immediately, while a quick
                // restart after closing NORMAL is correctly left alone (using the
                // stale record here would re-introduce the stuck-record bug).
                bool shouldRestore;
                if (pending.TryGetValue(key, out var pc))
                    shouldRestore = pc.Maximized;
                else
                {
                    var rec = RestoreRecordState(winInfo, out _);
                    if (rec < 0)
                    {
                        // No record: a same-folder sibling that is currently maximized
                        // (or wants to be) still means "open maximized" (mirrors the
                        // full pass sibling rule). Otherwise the title may still settle
                        // into a recorded key, so keep watching.
                        foreach (var (oh, oinfo) in previous)
                        {
                            if (oh == hwnd || oinfo.BaseKey != baseKey) continue;
                            if (oinfo.Maximized || intendedMaximized.Contains(oh))
                            {
                                Log($"restored {hwnd:X} {key} (immediate, sibling maximized)");
                                lastMaxAssert[hwnd] = DateTime.Now;
                                openRestoreAt[hwnd] = DateTime.Now;
                                restoreUntil[key] = Timing.RestoreDeadline();
                                MaximizeNoSteal(hwnd);
                                return false;
                            }
                        }
                        return true;
                    }
                    shouldRestore = rec == 1;
                }
                if (!shouldRestore)
                {
                    // Normal position/size: pending staged bounds win over the
                    // flushed record (quick restart before the close group
                    // flushes). Maximized already returned above, so reaching
                    // here means "should stay normal". One-shot per hwnd: after
                    // the first restore a user move must win, not be fought
                    // for the 5s title-settle window. Dialogs are move-only
                    // (see IsDialogClass), so position alone decides "already
                    // there" for them.
                    if (boundsRestored.Contains(hwnd))
                        return false;
                    RECT nb = default;
                    bool hasNb = false;
                    if (pending.TryGetValue(key, out var pcb) && !pcb.Maximized && pcb.HasBounds)
                    { nb = pcb.Bounds; hasNb = true; }
                    else if (RestoreNormalBounds(winInfo, out var rb))
                    { nb = rb; hasNb = true; }
                    if (hasNb)
                    {
                        bool isDialog = IsDialogClass(cls);
                        bool alreadyThere = isDialog
                            ? (placement.rcNormalPosition.left == nb.left && placement.rcNormalPosition.top == nb.top)
                            : SameRect(placement.rcNormalPosition, nb);
                        if (alreadyThere)
                        {
                            boundsRestored.Add(hwnd);
                            return false; // already there: no flicker, no log spam
                        }
                        if (isDialog)
                            Log($"skipped {hwnd:X} {key} bounds {nb.left},{nb.top},{nb.right},{nb.bottom} (immediate, dialog observe-only)");
                        else
                        {
                            Log($"restored {hwnd:X} {key} bounds {nb.left},{nb.top},{nb.right},{nb.bottom} (immediate, normal)");
                            RestoreNormalBoundsNoSteal(hwnd, nb);
                        }
                        boundsRestored.Add(hwnd);
                    }
                    return false;
                }
                Log($"restored {hwnd:X} {key} (immediate)");
                lastMaxAssert[hwnd] = DateTime.Now;
                openRestoreAt[hwnd] = DateTime.Now;
                restoreUntil[key] = Timing.RestoreDeadline(); // keep trying if the app overrides the first maximize
                MaximizeNoSteal(hwnd);
                return false;
            }
            catch
            {
                return false; // the fast path must never take the watcher down
            }
        }

        // Expected folder key for a still-generic Explorer window, via the shell
        // window location (ms after creation, before Explorer sets the title).
        // Returns null when unavailable (not yet registered/navigated, shell GUID,
        // drive root, COM hiccup): caller falls back to waiting for the title.
        // Local function: watcher thread only, shares hwndInstance for the
        // provisional instance slot (same slot the title path will reuse when the
        // title settles, since the base key matches).
        (string Title, string BaseKey, string Key, string LegacyKey)?
            TryGetExplorerExpectedKey(IntPtr hwnd, string exe, string exePath, string cls)
        {
            string? expTitle = RequestExplorerFolderTitle(hwnd);
            if (expTitle == null) return null;
            string expBase = BuildBaseKey(exe, cls, expTitle, exePath);
            string expLegacyBase = BuildBaseKey(exe, cls, expTitle);
            int inst = AssignInstance(hwnd, expBase, hwndInstance);
            string expKey = inst <= 1 ? expBase : $"{expBase}|#{inst}";
            string expLegacyKey = inst <= 1 ? expLegacyBase : $"{expLegacyBase}|#{inst}";
            return (expTitle, expBase, expKey, expLegacyKey);
        }
    }

    // Assigns the per-window instance index: reuse the window's own assignment while
    // its base key is unchanged (stable for its lifetime), else the smallest free
    // index among live siblings of the same base key. Instance 1 = plain key (the
    // primary window); siblings get |#2, |#3, ... so two same-title windows keep
    // separate records. A closed window's slot is freed by the caller pruning
    // hwndInstance, so a reopened window reclaims it and finds its own record.
    internal static int AssignInstance(IntPtr hwnd, string baseKey,
        Dictionary<IntPtr, (string BaseKey, int Instance)> hwndInstance)
    {
        if (hwndInstance.TryGetValue(hwnd, out var cur) && cur.BaseKey == baseKey)
            return cur.Instance;
        var taken = new HashSet<int>();
        foreach (var (h, a) in hwndInstance)
            if (h != hwnd && a.BaseKey == baseKey) taken.Add(a.Instance);
        int idx = 1;
        while (taken.Contains(idx)) idx++;
        hwndInstance[hwnd] = (baseKey, idx);
        return idx;
    }

    internal static bool ShouldStartRestoreCandidate(bool wasPresentInPrevious, bool alreadyCandidate) =>
        !wasPresentInPrevious && !alreadyCandidate;

    // Only a window that actually renamed gets the long title-settle window.
    // Everything else settles in the base/multi placement delay.
    internal static int CandidateRetryWindowMs(bool titleSettling, int titleSettleMs, int baseSettleMs, int multiSettleMs) =>
        Math.Max(baseSettleMs, Math.Max(multiSettleMs, titleSettling ? titleSettleMs : 0));

    // Shared trackable predicate: used by both Snapshot and TryRestoreNow so the
    // filter (owned dialogs, tool windows, hidden/cloaked, tray/explorer roots)
    // stays identical in the two paths.
    private static bool IsTrackableWindow(IntPtr hwnd, out string cls)
    {
        cls = "";
        if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return false;       // owned window (dialog, popup)
        if ((GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return false;
        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;
        // Read the class only after the cheap filters reject the windows that
        // never need it. Callers reuse this value instead of reading it again.
        cls = GetText(hwnd, GetClassName);
        return cls.Length > 0 && !IgnoredClasses.Contains(cls);
    }

    private static Dictionary<IntPtr, WinInfo> Snapshot(Dictionary<IntPtr, WinInfo> previous,
        Dictionary<IntPtr, (string BaseKey, int Instance)> hwndInstance)
    {
        uint selfPid = (uint)Environment.ProcessId;

        // Phase 1: enumerate live windows WITHOUT assigning instances. Assignment
        // needs the full live set first: a window that closed since the last pass
        // must free its slot before a reopened window claims one, or a fast
        // close+reopen within one poll interval lands on |#2 and misses its |#1
        // record (random "forgot" misses).
        var entries = new List<(IntPtr Hwnd, uint Pid, string Exe, string ExePath, string Class, string Title, string BaseKey, bool Maximized, int ShowCmd, RECT NormalBounds)>();

        EnumWindows((hwnd, _) =>
        {
            try
            {
                if (GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == selfPid)
                    return true;
                if (!IsWindowVisible(hwnd))
                    return true;
                if (!IsTrackableWindow(hwnd, out var cls))
                    return true; // owned dialog, tool window, cloaked UWP, ignored class

                var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                bool maximized = false;
                int showCmd = 0;
                RECT normalBounds = default;
                if (GetWindowPlacement(hwnd, ref placement))
                {
                    showCmd = placement.showCmd;
                    maximized = placement.showCmd == SW_SHOWMAXIMIZED ||
                                (placement.showCmd == SW_SHOWMINIMIZED && (placement.flags & WPF_RESTORETOMAXIMIZED) != 0);
                    normalBounds = placement.rcNormalPosition;
                }

                // Reuse the exe name for windows we already track: the poll shouldn't
                // open a Process handle per window per pass.
                string exe, exePath;
                if (previous.TryGetValue(hwnd, out var prev) && prev.Pid == pid)
                {
                    exe = prev.Exe;
                    exePath = prev.ExePath;
                }
                else
                {
                    exe = GetProcessName(pid, out exePath);
                }
                // A protected process gives no path. Sharing one "unknown.exe"
                // key would merge unrelated windows, so leave it untracked.
                if (exe.Equals("unknown.exe", StringComparison.OrdinalIgnoreCase))
                    return true;
                int nameGen = TitleGen.TryGetValue(hwnd, out var gen) ? gen : 0;
                string title;
                bool haveCached = TitleCache.TryGetValue(hwnd, out var cached) && cached.Pid == pid;
                if (haveCached && cached.Gen == nameGen)
                {
                    title = cached.Title;
                }
                else
                {
                    title = GetWindowTextSafe(hwnd);
                    // A transient empty title read (SendMessageTimeout timing out on a busy
                    // thread) must not collapse the window onto the shared exe|class key: that
                    // would merge it with unrelated windows (and their records). Keep the last
                    // non-empty title we saw for this window instead. Pid-gated so an HWND
                    // value reused by a new process never inherits the old title.
                    if (title.Length == 0 && prev != null && prev.Pid == pid && prev.Title.Length > 0)
                        title = prev.Title;
                    if (title.Length > 0)
                        TitleCache[hwnd] = (pid, title, nameGen);
                }
                entries.Add((hwnd, pid, exe, exePath, cls, title,
                    BuildBaseKey(exe, cls, title, exePath), maximized, showCmd, normalBounds));
            }
            catch { }
            return true;
        }, IntPtr.Zero);

        // Phase 2: free slots of windows that are gone before assigning, so a
        // reopened window reclaims its freed slot instead of drifting to |#2.
        var live = new HashSet<IntPtr>(entries.Select(e => e.Hwnd));
        foreach (var h in hwndInstance.Keys.ToList())
            if (!live.Contains(h))
                hwndInstance.Remove(h);

        // Phase 3: assign. Windows continuing from the last pass keep their slot
        // (stable across z-order churn); new or retitled windows take the smallest
        // free slot among live siblings. The immediate path's provisional assignment
        // (made while a dead sibling still occupied its slot) is overridden here for
        // windows not in `previous`, so the full pass is authoritative.
        var takenByBase = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (previous.ContainsKey(e.Hwnd)
                && hwndInstance.TryGetValue(e.Hwnd, out var cur)
                && cur.BaseKey == e.BaseKey)
            {
                if (!takenByBase.TryGetValue(e.BaseKey, out var s))
                    takenByBase[e.BaseKey] = s = new HashSet<int>();
                s.Add(cur.Instance);
            }
        }
        var result = new Dictionary<IntPtr, WinInfo>();
        foreach (var e in entries)
        {
            int instance;
            if (previous.ContainsKey(e.Hwnd)
                && hwndInstance.TryGetValue(e.Hwnd, out var cur)
                && cur.BaseKey == e.BaseKey)
            {
                instance = cur.Instance;
            }
            else
            {
                if (!takenByBase.TryGetValue(e.BaseKey, out var taken))
                    takenByBase[e.BaseKey] = taken = new HashSet<int>();
                instance = 1;
                while (taken.Contains(instance)) instance++;
                taken.Add(instance);
            }
            hwndInstance[e.Hwnd] = (e.BaseKey, instance);
            result[e.Hwnd] = new WinInfo
            {
                Pid = e.Pid,
                Exe = e.Exe,
                ExePath = e.ExePath,
                Class = e.Class,
                Title = e.Title,
                Maximized = e.Maximized,
                ShowCmd = e.ShowCmd,
                NormalBounds = e.NormalBounds,
                Instance = instance,
            };
        }

        return result;
    }

    private static string GetProcessName(uint pid, out string exePath)
    {
        exePath = "";
        IntPtr hProcess = OpenProcess(PROC_QUERY_LIMITED_INFO, false, pid);
        if (hProcess == IntPtr.Zero) return "unknown.exe";
        try
        {
            int capacity = 1024;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var sb = new StringBuilder(capacity);
                uint size = (uint)capacity;
                if (QueryFullProcessImageName(hProcess, 0, sb, ref size))
                {
                    exePath = sb.ToString();
                    return Path.GetFileName(exePath);
                }
                if (size <= (uint)capacity) break;
                capacity = (int)Math.Min(size, 32768);
            }
            return "unknown.exe";
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    private static string GetText(IntPtr hwnd, Func<IntPtr, StringBuilder, int, int> getter)
    {
        var sb = new StringBuilder(256);
        getter(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    // Title for repeated reads of the same window (candidate polls, snapshots):
    // one cached title per window, re-read only when a NAMECHANGE invalidated it.
    // The cross-process SendMessageTimeout is what makes a snapshot expensive.
    private static string CachedWindowTitle(IntPtr hwnd, uint pid)
    {
        int gen = TitleGen.TryGetValue(hwnd, out var counter) ? counter : 0;
        if (TitleCache.TryGetValue(hwnd, out var cached) && cached.Pid == pid && cached.Gen == gen)
            return cached.Title;
        var title = GetWindowTextSafe(hwnd);
        if (title.Length > 0)
            TitleCache[hwnd] = (pid, title, gen);
        return title;
    }

    // Bounded replacement for GetWindowText: never blocks on a hung window.
    private static string GetWindowTextSafe(IntPtr hwnd)
    {
        var sb = new StringBuilder(1024);
        uint textTimeout = Timing.IsEnabled("TextTimeoutMs") ? Timing.TextTimeoutMs : 0;
        SendMessageTimeout(hwnd, WM_GETTEXT, (IntPtr)sb.Capacity, sb, SMTO_ABORTIFHUNG, textTimeout, out _);
        return sb.ToString();
    }

    internal static string RegValueName(string key)
    {
        // Registry value names cannot contain backslashes; use a stable hex digest.
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
    }

    // Companion value: "<target-name>:seen" holds the last write time as a
    // QWORD. It gives every record an age without changing its key or value.
    private const string SeenSuffix = ":seen";
    private static string SeenValueName(string valueName) => valueName + SeenSuffix;

    private static void MarkSeen(RegistryKey reg, string valueName)
    {
        reg.SetValue(SeenValueName(valueName), DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            RegistryValueKind.QWord);
    }

    // Cached read handle: RecordState runs on every restore check (hot while a
    // window title settles), and OpenSubKey per call was the hot path. Opened
    // lazily on first read; the app is RegRoot's only writer and never deletes
    // it, so the handle stays valid for the process lifetime. Any failure falls
    // back to one fresh open. Read only from the watcher thread.
    private static RegistryKey? _regRead;

    // Move a record written before path-aware keys onto the new path key the first
    // time a matching window is seen. The old key has no path segment, so it cannot
    // be migrated at startup without guessing; adopting it here keeps two same-named
    // executables from sharing one record after the upgrade. The first window to
    // match claims it; there is no better answer for an ambiguous old key.
    internal static void AdoptLegacyRecord(string key, string? legacyKey)
    {
        if (legacyKey == null || legacyKey == key) return;
        try
        {
            using var reg = Registry.CurrentUser.CreateSubKey(RegRoot);
            if (reg == null) return;
            string name = RegValueName(key);
            string oldName = RegValueName(legacyKey);
            if (reg.GetValue(name) is int) return; // this path already has its own record
            if (reg.GetValue(oldName) is not int state) return;
            reg.SetValue(name, state, RegistryValueKind.DWord);
            MarkSeen(reg, name);
            string boundsName = BoundsValueName(key);
            string oldBoundsName = BoundsValueName(legacyKey);
            if (reg.GetValue(boundsName) is not string
                && reg.GetValue(oldBoundsName) is string bounds)
            {
                reg.SetValue(boundsName, bounds, RegistryValueKind.String);
                MarkSeen(reg, boundsName);
            }
            reg.DeleteValue(oldName, false);
            reg.DeleteValue(SeenValueName(oldName), false);
            reg.DeleteValue(oldBoundsName, false);
            reg.DeleteValue(SeenValueName(oldBoundsName), false);
            Log($"migrated {key} from legacy {legacyKey}");
        }
        catch (Exception ex)
        {
            Log("state migration failed: " + ex.Message);
        }
    }

    // 1 = record says maximized, 0 = record says normal, -1 = no record.
    private static int RecordState(string key, string? legacyKey = null)
    {
        string name = RegValueName(key);
        string? legacyName = legacyKey == null ? null : RegValueName(legacyKey);
        return ReadRegRecord(name, legacyName) is int i ? i : -1;
    }

    internal static int RecordStateForTest(string key, string? legacyKey, string? fallbackKey)
    {
        int exact = RecordState(key, legacyKey);
        if (exact >= 0 || fallbackKey == null) return exact;
        return RecordState(fallbackKey);
    }

    // Exact title state always wins. The title-independent fallback is only
    // consulted when the exact key has never been recorded.
    private static int RestoreRecordState(WinInfo info, out string recordKey)
    {
        int exact = RecordState(info.Key, info.LegacyKey);
        if (exact >= 0 || info.FallbackKey == null)
        {
            recordKey = info.Key;
            return exact;
        }
        int fallback = RecordState(info.FallbackKey);
        recordKey = fallback >= 0 ? info.FallbackKey : info.Key;
        return fallback;
    }

    private static bool RestoreNormalBounds(WinInfo info, out RECT bounds)
    {
        int exact = RecordState(info.Key, info.LegacyKey);
        if (exact == 0)
            return TryGetNormalBounds(info.Key, out bounds, info.LegacyKey);
        if (exact < 0 && info.FallbackKey != null && RecordState(info.FallbackKey) == 0)
            return TryGetNormalBounds(info.FallbackKey, out bounds);
        bounds = default;
        return false;
    }

    // Shared record reader for state and bounds: one open/cache/refresh path
    // instead of two (RecordState used to duplicate the open logic that
    // TryGetNormalBoundsCore repeats). Returns null when there is no record.
    private static object? ReadRegRecord(string valueName, string? legacyName)
    {
        try
        {
            if (_regRead == null)
            {
                _regRead = Registry.CurrentUser.OpenSubKey(RegRoot);
                if (_regRead == null) return null; // no key yet: no records exist
            }
            if (_regRead.GetValue(valueName) is object v) return v;
            return legacyName != null && _regRead.GetValue(legacyName) is object lv ? lv : null;
        }
        catch
        {
            // key deleted underneath us or hive hiccup: drop the cache, try once fresh.
            try { _regRead?.Dispose(); } catch { }
            _regRead = null;
            try
            {
                using var fresh = Registry.CurrentUser.OpenSubKey(RegRoot);
                if (fresh?.GetValue(valueName) is object v2) return v2;
                if (legacyName != null && fresh is not null && fresh.GetValue(legacyName) is object lv2)
                    return lv2;
            }
            catch { }
        }
        return null;
    }

    // A path-aware key carries the path hash in the second segment:
    // exe|pathHash|class|title. Old path-free keys have no hash, so they keep
    // the old name-only behavior.
    internal static (string Exe, string? PathHash) ShortcutScope(string key)
    {
        int first = key.IndexOf('|');
        if (first < 0) return (key, null);
        int second = key.IndexOf('|', first + 1);
        if (second < 0) return (key[..first], null);
        string hash = key[(first + 1)..second];
        bool isHash = hash.Length == 12 && hash.All(c =>
            (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        return (key[..first], isHash ? hash : null);
    }

    // Key shapes: legacy exe|class[|title], path-aware exe|hash|class[|title].
    // The second segment says where the class is; counting segments mistakes an
    // untitled path-aware key for a legacy one and reads the hash as the class.
    internal static bool IsDialogKey(string key)
    {
        var parts = key.Split('|');
        int classIndex = ShortcutScope(key).PathHash != null ? 2 : 1;
        return parts.Length > classIndex && IsDialogClass(parts[classIndex]);
    }

    private static bool HasLiveWindowFor(string key, Dictionary<IntPtr, WinInfo> current)
    {
        var (exe, pathHash) = ShortcutScope(key);
        foreach (var kv in current)
        {
            if (!string.Equals(kv.Value.Exe, exe, StringComparison.OrdinalIgnoreCase))
                continue;
            if (pathHash == null
                || string.Equals(PathHash(kv.Value.ExePath), pathHash, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // The snapshot's title can be one poll old. When the close event carried a
    // different title, this returns the key to record under so the next launch
    // finds it; null means keep the snapshot key.
    internal static string? CloseKeyForNewTitle(string snapshotTitle, string? observedTitle,
        string exe, string cls, string? exePath)
    {
        if (string.IsNullOrEmpty(observedTitle)
            || string.Equals(observedTitle, snapshotTitle, StringComparison.Ordinal))
            return null;
        return BuildBaseKey(exe, cls, observedTitle, exePath);
    }

    private static void RecordClosed(string key, bool maximized, bool syncShortcut = true,
        string? fallbackKey = null, RECT? bounds = null)
    {
        try
        {
            // State and bounds go in one write session (see WriteCloseRecord), and
            // the "closed <key>" line carries the bounds instead of a second line.
            WriteCloseRecord(key, maximized, bounds, fallbackKey, boundsLog: false);
            string boundsText = bounds is RECT rc
                ? $" bounds {rc.left},{rc.top},{rc.right},{rc.bottom}"
                : "";
            Log($"closed {key}{boundsText} ({(maximized ? "maximized" : "normal")})");
            // A shortcut is per app, not per window. Changing it while another
            // window of the same app is still open would make that window's next
            // launch use the wrong state. Only the last live window sets it.
            // Shortcut scanning is COM and filesystem work, so it runs on its own
            // thread; a slow OneDrive/Start Menu scan must not stall window tracking.
            if (syncShortcut)
                ShortcutSyncQueue.TryAdd((key, maximized));
        }
        catch (Exception ex)
        {
            // A failed write must not abort the whole watcher pass (that would drop
            // other windows' state too).
            Log("close record failed: " + ex.Message);
        }
    }

    // Immediate close write (no log, no shortcut sync): the close group is
    // flushed later, and a process/session exit in between must not lose the
    // latest state. The group flush stays authoritative.
    // State (and bounds for a normal close) in one key open and one registry
    // flush. The close used to write the same record twice - once on the spot and
    // again when the group settled - and bounds in a third call, so every window
    // close was 4-8 value writes for the same answer.
    internal static void PersistCloseState(string key, bool maximized, RECT? bounds = null,
        string? fallbackKey = null)
    {
        try
        {
            WriteCloseRecord(key, maximized, bounds, fallbackKey, boundsLog: false);
        }
        catch (Exception ex)
        {
            Log("close record failed: " + ex.Message);
        }
    }

    private static bool WriteCloseRecord(string key, bool maximized, RECT? bounds,
        string? fallbackKey, bool boundsLog = true)
    {
        try
        {
            using var keyHandle = Registry.CurrentUser.CreateSubKey(RegRoot);
            string stateName = RegValueName(key);
            keyHandle.SetValue(stateName, maximized ? 1 : 0, RegistryValueKind.DWord);
            MarkSeen(keyHandle, stateName);
            if (fallbackKey != null && fallbackKey != key)
            {
                string fallbackName = RegValueName(fallbackKey);
                keyHandle.SetValue(fallbackName, maximized ? 1 : 0, RegistryValueKind.DWord);
                MarkSeen(keyHandle, fallbackName);
            }
            // Bounds only describe the normal (restore) position; a maximized close
            // has none to record.
            if (bounds is not RECT rc || !IsValidNormalRect(rc)) return true;
            string raw = $"{rc.left},{rc.top},{rc.right},{rc.bottom}";
            string boundsName = BoundsValueName(key);
            keyHandle.SetValue(boundsName, raw, RegistryValueKind.String);
            MarkSeen(keyHandle, boundsName);
            if (fallbackKey != null && fallbackKey != key)
            {
                string fallbackBounds = BoundsValueName(fallbackKey);
                keyHandle.SetValue(fallbackBounds, raw, RegistryValueKind.String);
                MarkSeen(keyHandle, fallbackBounds);
            }
            if (boundsLog) Log($"closed {key} bounds {raw} (normal)");
            return true;
        }
        catch (Exception ex)
        {
            Log("close record failed: " + ex.Message);
            return false;
        }
    }

    private static string BoundsValueName(string key) => RegValueName(key + "|bounds");

    // At most once a minute, so an idle walk of the key is not a cost per pass.
    private const int MaintenanceMs = 60000;

    // Close records are the only thing that grows without a bound: every distinct
    // app/class/title ever closed leaves a state value, a bounds value and a
    // ":seen" stamp. A record unused for RecordKeepDays is dropped. Records
    // written before the stamp existed have none; they cannot be dated, so they
    // are dropped one full period after their app next closes (that write gives
    // them a stamp). Nothing here touches the Settings values - see IsRecordName.
    private static void PruneCloseRecords()
    {
        int keepDays = Timing.RecordKeepDays;
        if (keepDays == int.MaxValue) return;
        long cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - keepDays * 86400L;
        int removed = 0;
        try
        {
            // The cache is opened read-only; a delete needs write access.
            using var reg = Registry.CurrentUser.OpenSubKey(RegRoot, writable: true);
            if (reg == null) return;
            removed = PruneKey(reg, cutoff);
            if (removed > 0) Log($"pruned {removed} close record(s) unused for {keepDays} day(s)");
        }
        catch (Exception ex) { Log("record prune failed: " + ex.Message); }
    }

    internal static int PruneKey(RegistryKey reg, long cutoff)
    {
        int removed = 0;
        foreach (string name in reg.GetValueNames())
        {
            if (!IsRecordName(name) || !IsStaleRecord(reg, name, cutoff)) continue;
            reg.DeleteValue(name, false);
            removed++;
        }
        return removed;
    }

    // Record values are the lowercase hex digests of RegValueName (40 chars) and
    // their ":seen" stamps. Settings names are words, so they never match.
    internal static bool IsRecordName(string name) => name.EndsWith(SeenSuffix, StringComparison.Ordinal)
        ? name.Length == 40 + SeenSuffix.Length && IsHex(name.AsSpan(0, 40))
        : name.Length == 40 && IsHex(name);

    // A record is stale when its own stamp is older than the cutoff. A plain
    // "|bounds" value is written right after its state value, so its stamp is
    // fresh whenever the record is in use. A value with no stamp at all stays.
    private static bool IsStaleRecord(RegistryKey reg, string name, long cutoff)
    {
        string stamp = name.EndsWith(SeenSuffix, StringComparison.Ordinal) ? name : SeenValueName(name);
        return reg.GetValue(stamp) is long seen && seen < cutoff;
    }

    private static bool IsHex(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }

    private static bool TryGetNormalBounds(string key, out RECT rc, string? legacyKey = null)
    {
        if (TryGetNormalBoundsCore(BoundsValueName(key), out rc)) return true;
        return legacyKey != null && TryGetNormalBoundsCore(BoundsValueName(legacyKey), out rc);
    }

    private static bool TryGetNormalBoundsCore(string valueName, out RECT rc)
    {
        rc = default;
        try
        {
            string? raw = ReadRegRecord(valueName, null) as string;
            if (string.IsNullOrEmpty(raw))
                return false;
            var parts = raw.Split(',');
            if (parts.Length != 4)
                return false;
            if (!int.TryParse(parts[0], out int l) || !int.TryParse(parts[1], out int t)
                || !int.TryParse(parts[2], out int r) || !int.TryParse(parts[3], out int b))
                return false;
            var cand = new RECT { left = l, top = t, right = r, bottom = b };
            if (!IsValidNormalRect(cand))
                return false;
            rc = cand;
            return true;
        }
        catch
        {
            return false;
        }
    }

}
