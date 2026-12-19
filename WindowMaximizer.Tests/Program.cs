using System;
using System.Collections.Generic;

internal static class TestProgram
{
    private static int _failed;

    private static void Check(bool ok, string name)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
        if (!ok) _failed++;
    }

    private static void Equal<T>(T actual, T expected, string name)
    {
        bool ok = EqualityComparer<T>.Default.Equals(actual, expected);
        Check(ok, ok ? name : $"{name} (expected {expected}, got {actual})");
    }

    private static int Main()
    {
        // The test project references the built DLL instead of rebuilding the
        // tray exe, so make a stale build visible instead of passing silently.
        string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", ".."));
        string source = Path.Combine(repo, "WindowMaximizer", "Program.cs");
        string dll = Path.Combine(repo, "WindowMaximizer", "bin", "Release",
            "net10.0-windows", "WindowMaximizer.dll");
        if (File.Exists(source) && File.Exists(dll)
            && File.GetLastWriteTimeUtc(source) > File.GetLastWriteTimeUtc(dll))
        {
            Console.WriteLine("FAIL WindowMaximizer.dll is older than Program.cs; build it first.");
            return 1;
        }

        const string wpf = "HwndWrapper[LuaTools;;0123abcd-1234-5678-9abc-def012345678]";
        Equal(Program.StableClass(wpf), "HwndWrapper[LuaTools;]", "WPF per-launch GUID is stripped");
        Equal(Program.StableClass("Notepad"), "Notepad", "ordinary class is unchanged");
        Equal(Program.StableClass("Avalonia-0123abcd-1234-5678-9abc-def012345678"), "Avalonia",
            "Avalonia per-launch GUID is stripped");
        Equal(Program.StableClass("Avalonia-Foo"), "Avalonia-Foo", "non-GUID Avalonia class is unchanged");

        Equal(Program.BuildBaseKey("app.exe", wpf, ""), "app.exe|HwndWrapper[LuaTools;]",
            "untitled key excludes title");
        Equal(Program.BuildBaseKey("explorer.exe", "CabinetWClass", "Docs - File Explorer"),
            "explorer.exe|CabinetWClass|Docs - File Explorer", "titled key includes title");

        string pathA = Program.BuildBaseKey("app.exe", "Class", "Title", @"C:\Apps\A\app.exe");
        string pathB = Program.BuildBaseKey("app.exe", "Class", "Title", @"C:\Apps\B\app.exe");
        Check(pathA != pathB, "same exe name in different folders gets a different key");
        Equal(Program.PathHash(@"C:\Apps\A\app.exe"), Program.PathHash(@"c:\apps\a\APP.EXE"),
            "path hash ignores case");
        Equal(Program.PathHash(@"C:\Apps\A\app.exe").Length, 12, "path hash is short");

        var pathScope = Program.ShortcutScope("app.exe|0123456789ab|Class|Title");
        Equal(pathScope.Exe, "app.exe", "shortcut scope keeps the exe");
        Equal(pathScope.PathHash, "0123456789ab", "shortcut scope reads the path hash");
        var legacyScope = Program.ShortcutScope("app.exe|Class|Title");
        Equal(legacyScope.Exe, "app.exe", "legacy shortcut scope keeps the exe");
        Check(legacyScope.PathHash == null, "legacy shortcut scope has no path hash");

        Check(Program.IsDialogKey("app.exe|0123456789ab|#32770"),
            "untitled path key spots a dialog");
        Check(Program.IsDialogKey("app.exe|0123456789ab|#32770|Save As"),
            "titled path key spots a dialog");
        Check(Program.IsDialogKey("app.exe|#32770|Save As"),
            "legacy key spots a dialog");
        Check(!Program.IsDialogKey("app.exe|0123456789ab|Notepad"),
            "ordinary path key is not a dialog");

        Equal(Program.CloseKeyForNewTitle("Old", "New", "app.exe", "Class", null),
            "app.exe|Class|New", "close uses the title read at close");
        Check(Program.CloseKeyForNewTitle("Same", "Same", "app.exe", "Class", null) == null,
            "unchanged title keeps the snapshot key");
        Check(Program.CloseKeyForNewTitle("Old", null, "app.exe", "Class", null) == null,
            "missing close title keeps the snapshot key");
        Equal(Program.CloseKeyForNewTitle("Old", "New", "app.exe", "Class", @"C:\Apps\app.exe"),
            Program.BuildBaseKey("app.exe", "Class", "New", @"C:\Apps\app.exe"),
            "changed title keeps the path-aware key");

        LegacyMigrationCheck();
        LegacyMigrationKeepsNewerRecord();

        string a = Program.RegValueName("app.exe|Class|Title");
        string b = Program.RegValueName("app.exe|Class|Title");
        string c = Program.RegValueName("app.exe|Class|Other");
        Equal(a, b, "registry value name is stable");
        Equal(a.Length, 40, "registry value name is SHA-1 length");
        Check(a != c, "different keys produce different registry names");
        Check(a == a.ToLowerInvariant(), "registry value name is lowercase hex");

        var map = new Dictionary<IntPtr, (string BaseKey, int Instance)>();
        IntPtr h1 = (IntPtr)1, h2 = (IntPtr)2, h3 = (IntPtr)3;
        Equal(Program.AssignInstance(h1, "k", map), 1, "first instance is plain slot");
        Equal(Program.AssignInstance(h2, "k", map), 2, "second instance gets #2");
        Equal(Program.AssignInstance(h1, "k", map), 1, "existing window keeps its slot");
        Equal(Program.AssignInstance(h3, "k", map), 3, "third instance gets #3");
        Equal(Program.AssignInstance(h2, "other", map), 1, "a new base key starts at 1");

        Check(Program.ShouldStartRestoreCandidate(wasPresentInPrevious: false, alreadyCandidate: false),
            "unsettled window first seen in a later pass becomes a restore candidate");
        Check(!Program.ShouldStartRestoreCandidate(wasPresentInPrevious: true, alreadyCandidate: false),
            "window already seen in previous pass is not a new candidate");
        Check(!Program.ShouldStartRestoreCandidate(wasPresentInPrevious: false, alreadyCandidate: true),
            "existing restore candidate is not restarted");
        Equal(Program.CandidateRetryWindowMs(titleSettling: false, titleSettleMs: 5000, baseSettleMs: 150, multiSettleMs: 500), 500,
            "ordinary candidate retry window is the placement settle");
        Equal(Program.CandidateRetryWindowMs(titleSettling: true, titleSettleMs: 5000, baseSettleMs: 150, multiSettleMs: 500), 5000,
            "a renamed candidate retry window covers title settle");
        Equal(Program.CandidateRetryWindowMs(titleSettling: false, titleSettleMs: 0, baseSettleMs: 150, multiSettleMs: 500), 500,
            "a disabled title settle does not shorten the multi-window settle");
        Check(!Program.WideStampCovers(stampAgeMs: 300, windowAgeMs: 100),
            "taskbar restore stamp does not cover a window that appeared after the click");
        Check(Program.WideStampCovers(stampAgeMs: 300, windowAgeMs: 900),
            "taskbar restore stamp covers a window that was already open");

        Check(Program.ShouldAutoStart(enabled: false, optedOut: false),
            "first run enables automatic startup");
        Check(!Program.ShouldAutoStart(enabled: false, optedOut: true),
            "explicit autostart opt-out is respected");
        Check(!Program.ShouldAutoStart(enabled: true, optedOut: false),
            "existing autostart task is left alone");
        const string goodTask = "<Settings><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
            "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
            "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings><UserId>S-1-5-21</UserId>";
        Check(!Program.TaskXmlNeedsRepair(goodTask), "a healthy task is left alone");
        Check(Program.TaskXmlNeedsRepair(goodTask.Replace("false", "true")),
            "a battery-kill task is repaired");
        Check(Program.TaskXmlNeedsRepair(goodTask.Replace("<UserId>S-1-5-21</UserId>", "")),
            "a task without a user is repaired");

        string dynamicA = Program.TitleFallbackKey("browser.exe", "BrowserWindow", "Inbox - Browser",
            @"C:\Apps\browser.exe")!;
        string dynamicB = Program.TitleFallbackKey("browser.exe", "BrowserWindow", "Docs - Browser",
            @"C:\Apps\browser.exe")!;
        Equal(dynamicA, dynamicB, "dynamic-title fallback key is independent of the title");
        Check(dynamicA != Program.BuildBaseKey("browser.exe", "BrowserWindow", "Inbox - Browser",
            @"C:\Apps\browser.exe"), "dynamic-title fallback cannot collide with a real title key");
        Check(Program.TitleFallbackKey("explorer.exe", "CabinetWClass", "Docs - File Explorer",
            @"C:\Windows\explorer.exe") == null, "Explorer folders keep title-only identity");
        Check(Program.TitleFallbackKey("ApplicationFrameHost.exe", "ApplicationFrameWindow", "Calculator",
            @"C:\Windows\System32\ApplicationFrameHost.exe") == null,
            "UWP apps keep title-only identity");
        Check(Program.TitleFallbackKey("app.exe", "Class", "", @"C:\Apps\app.exe") == null,
            "untitled windows do not use dynamic-title fallback");

        var work = new Program.RECT { left = 0, top = 0, right = 1536, bottom = 816 };
        Check(Program.RectFillsWorkArea(new Program.RECT { left = -7, top = -7, right = 1543, bottom = 823 }, work),
            "maximized rect with border overhang fills work area");
        Check(!Program.RectFillsWorkArea(new Program.RECT { left = 287, top = 71, right = 1327, bottom = 791 }, work),
            "stuck pseudo-maximized rect does not count as maximized");
        Check(!Program.RectFillsWorkArea(new Program.RECT { left = -200, top = -200, right = 1800, bottom = 1100 }, work),
            "rect far larger than the work area is rejected");

        DynamicFallbackRecordCheck();
        ExactNormalWinsOverFallbackMaximizedCheck();
        RecordNameCheck();
        TitleRecordCacheCheck();
        PruneKeyCheck();
        Check(Program.ShouldWakeForRename(1000, 0), "first rename wakes the watcher");
        Check(!Program.ShouldWakeForRename(1100, 1000), "a rapid repeat rename is throttled");
        Check(Program.ShouldWakeForRename(1200, 1000), "a later rename wakes again");
        Check(!Program.ShouldWakeForRename(1000, 9000), "a backwards clock does not wake");

        Console.WriteLine(_failed == 0 ? "All checks passed." : $"{_failed} check(s) failed.");
        return _failed == 0 ? 0 : 1;
    }

    private const string RegRoot = @"Software\WindowMaximizer";

    // The prune deletes whatever IsRecordName accepts, so the setting values in
    // the same key must never be accepted as records.
    private static void RecordNameCheck()
    {
        string digest = Program.RegValueName("app|Class|Title");
        Check(Program.IsRecordName(digest), "a digest is a record name");
        Check(Program.IsRecordName(digest + ":seen"), "a seen stamp is a record name");

        Check(!Program.IsRecordName("FastPollMs"), "a timer name is not a record name");
        Check(!Program.IsRecordName("FastPollMsEnabled"), "a timer switch is not a record name");
        Check(!Program.IsRecordName("StateStamp"), "the prune stamp is not a record name");
        Check(!Program.IsRecordName("Theme"), "the theme value is not a record name");
        Check(!Program.IsRecordName(digest.ToUpperInvariant()), "digests are lowercase");
        Check(!Program.IsRecordName(digest + ":seen:hover"), "a stray suffix is not a record name");
        Check(!Program.IsRecordName(digest + ":titles"), "a title index is not a record name");
    }

    // Dynamic-title apps must not leave one permanent registry value per title.
    private static void TitleRecordCacheCheck()
    {
        const string root = RegRoot + @"\TitleCacheCheck";
        string fallbackKey = "cacheapp.exe|Class|" + Guid.NewGuid().ToString("N");
        try
        {
            using (var reg = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(root))
            {
                for (int i = 0; i < 20; i++)
                {
                    string key = $"cacheapp.exe|Class|title{i}";
                    reg!.SetValue(Program.RegValueName(key), i % 2, Microsoft.Win32.RegistryValueKind.DWord);
                    Program.TrackExactRecord(reg!, fallbackKey, key);
                }
                var names = reg!.GetValueNames();
                Equal(names.Length, 17, "exact title records are capped at 16 plus one index");
                Check(!names.Contains(Program.RegValueName("cacheapp.exe|Class|title0")),
                    "the oldest title record is removed");
                Check(names.Contains(Program.RegValueName("cacheapp.exe|Class|title19")),
                    "the newest title record stays");
            }
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(root, false);
        }
    }

    // End to end against a scratch key: a stale record and its stamp go, fresh
    // records stay, a record with no stamp stays, and the setting values beside
    // them survive.
    private static void PruneKeyCheck()
    {
        const string root = RegRoot + @"\PruneCheck";
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string stale = Program.RegValueName("stale|Class|Title");
        string fresh = Program.RegValueName("fresh|Class|Title");
        string legacy = Program.RegValueName("legacy|Class|Title");
        try
        {
            using (var reg = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(root))
            {
                long old = now - 40L * 86400;
                reg!.SetValue(stale, 1, Microsoft.Win32.RegistryValueKind.DWord);
                reg.SetValue(stale + ":seen", old, Microsoft.Win32.RegistryValueKind.QWord);

                reg.SetValue(fresh, 0, Microsoft.Win32.RegistryValueKind.DWord);
                reg.SetValue(fresh + ":seen", now, Microsoft.Win32.RegistryValueKind.QWord);
                reg.SetValue(legacy, 1, Microsoft.Win32.RegistryValueKind.DWord);
                reg.SetValue("FastPollMs", 200, Microsoft.Win32.RegistryValueKind.DWord);
            }
            int removed;
            using (var reg = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(root, true))
                removed = Program.PruneKey(reg!, now - 30L * 86400);
            using (var reg = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(root, true))
            {
                Equal(2, removed, "the stale state and its stamp are pruned");
                Check(reg!.GetValue(stale) == null && reg.GetValue(stale + ":seen") == null,
                    "a record older than the keep time is gone");
                Check(reg.GetValue(fresh) is int, "a recently used record stays");
                Check(reg.GetValue(legacy) is int, "a record with no stamp stays");
                Check(reg.GetValue("FastPollMs") is int, "setting values are never pruned");
            }
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(root, false);
        }
    }

    private static void DynamicFallbackRecordCheck()
    {
        string id = Guid.NewGuid().ToString("N");
        string title = id + " - Browser";
        string key = Program.BuildBaseKey("testfallback.exe", "Class", title, @"C:\Apps\testfallback.exe");
        string fallback = Program.TitleFallbackKey("testfallback.exe", "Class", title, @"C:\Apps\testfallback.exe")!;
        string name = Program.RegValueName(key);
        string fallbackName = Program.RegValueName(fallback);
        try
        {
            Program.PersistCloseState(key, true, fallbackKey: fallback);
            using (var reg = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegRoot))
                Equal(reg!.GetValue(fallbackName) as int?, 1, "a titled close also writes title-independent fallback state");
        }
        finally
        {
            using var reg = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegRoot);
            foreach (string value in new[] { name, fallbackName }) reg?.DeleteValue(value, false);
        }
    }

    private static void ExactNormalWinsOverFallbackMaximizedCheck()
    {
        string id = Guid.NewGuid().ToString("N");
        string key = $"testfallback-{id}|Class|Title";
        string fallback = $"testfallback-{id}|Class|{Program.TitleFallbackMarker}";
        string name = Program.RegValueName(key);
        string fallbackName = Program.RegValueName(fallback);
        try
        {
            using (var reg = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegRoot))
            {
                reg!.SetValue(name, 0, Microsoft.Win32.RegistryValueKind.DWord);
                reg.SetValue(fallbackName, 1, Microsoft.Win32.RegistryValueKind.DWord);
            }
            Equal(Program.RecordStateForTest(key, null, fallback), 0,
                "an exact normal close record wins over fallback maximized");
        }
        finally
        {
            using var reg = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegRoot);
            foreach (string value in new[] { name, fallbackName }) reg?.DeleteValue(value, false);
        }
    }

    private static void LegacyMigrationCheck()
    {
        string id = Guid.NewGuid().ToString("N");
        string key = "testmig-" + id + "|Class|Title";
        string legacy = "testmig-" + id + "|Class";
        string name = Program.RegValueName(key);
        string oldName = Program.RegValueName(legacy);

        try
        {
            using (var reg = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegRoot))
            {
                reg!.SetValue(oldName, 1, Microsoft.Win32.RegistryValueKind.DWord);
            }
            Program.AdoptLegacyRecord(key, legacy);
            using (var reg = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegRoot))
            {
                Equal(reg!.GetValue(name) as int?, 1, "legacy record moves to the path key");
                Check(reg.GetValue(oldName) == null, "migrated legacy state is removed");

            }
        }
        finally
        {
            using var reg = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegRoot);
            foreach (string value in new[] { name, oldName })
                reg?.DeleteValue(value, false);
        }
    }

    private static void LegacyMigrationKeepsNewerRecord()
    {
        string id = Guid.NewGuid().ToString("N");
        string key = "testmig-" + id + "|Class|Title";
        string legacy = "testmig-" + id + "|Class";
        string name = Program.RegValueName(key);
        string oldName = Program.RegValueName(legacy);
        try
        {
            using (var reg = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegRoot))
            {
                reg!.SetValue(name, 0, Microsoft.Win32.RegistryValueKind.DWord);
                reg.SetValue(oldName, 1, Microsoft.Win32.RegistryValueKind.DWord);
            }
            Program.AdoptLegacyRecord(key, legacy);
            using (var reg = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegRoot))
                Equal(reg!.GetValue(name) as int?, 0, "an existing path record wins over the legacy one");
        }
        finally
        {
            using var reg = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegRoot);
            foreach (string value in new[] { name, oldName })
                reg?.DeleteValue(value, false);
        }
    }
}
