using System.Collections.Concurrent;

internal static partial class Program {
    // ---- Shortcut Run-state sync ----
    //
    // The native mechanism: a shortcut (.lnk) whose Properties > Run is set to
    // "Maximized" makes Windows open the app maximized from its very first
    // frame - no flash, no fight. When an app is recorded closing maximized we
    // point its launcher shortcut there (and back to Normal on a normal close),
    // so the two mechanisms agree. Apps with no findable/editable shortcut
    // (UWP frames, Explorer, exes launched directly, launcher-borne games)
    // simply keep using the registry restore above.

    private static object? _shellObj;
    private static dynamic ShellCom => _shellObj ??=
        Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)
        ?? throw new InvalidOperationException("WScript.Shell unavailable");

    // Explorer folder lookup uses Shell.Application on its own STA thread.
    // Explorer can hang inside the COM call, so the watcher waits at most
    // Timing.ShellLookupMs and then falls back to the folder title. The worker
    // keeps the hung call off the watcher thread. Two timeouts in a row disable
    // the fast path for the rest of the session; one slow first COM call (STA
    // warmup) does not.
    private sealed class ShellLookupRequest
    {
        public required IntPtr Hwnd;
        // TaskCompletionSource instead of ManualResetEventSlim: waiting on a
        // ManualResetEventSlim creates a kernel event per Explorer window open,
        // and nothing ever disposes it. A Task is collected with the request.
        public readonly TaskCompletionSource<bool> Done =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? ExpectedTitle;
    }

    private static readonly BlockingCollection<ShellLookupRequest> ShellLookupQueue = new();
    private static Thread? _shellLookupThread;
    private static int _shellLookupStuck;
    private static int _shellLookupTimeouts;
    private static long _shellLookupRetryAt;

    private static void StartShellLookupWorker()
    {
        if (_shellLookupThread != null) return;
        _shellLookupThread = new Thread(() =>
        {
            dynamic? app = null;
            try { app = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!); }
            catch (Exception ex) { Log("explorer lookup init failed: " + ex.Message); }
            foreach (var request in ShellLookupQueue.GetConsumingEnumerable())
            {
                try
                {
                    app ??= Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
                    request.ExpectedTitle = FindExplorerFolderTitle(app, request.Hwnd);
                }
                catch (Exception ex)
                {
                    Log("explorer lookup failed: " + ex.Message);
                    request.ExpectedTitle = null;
                }
                finally
                {
                    request.Done.TrySetResult(true);
                }
            }
        })
        { IsBackground = true, Name = "ExplorerLookup" };
        try { _shellLookupThread.SetApartmentState(ApartmentState.STA); } catch { }
        _shellLookupThread.Start();
    }

    private static string? FindExplorerFolderTitle(dynamic app, IntPtr hwnd)
    {
        int want;
        try { want = hwnd.ToInt32(); }
        catch { return null; } // 64-bit HWND overflow: fall back to the title
        foreach (var win in app.Windows())
        {
            int h;
            try { h = (int)win.HWND; }
            catch { continue; }
            if (h != want) continue;
            string? loc;
            try { loc = (string)win.LocationURL; }
            catch { return null; }
            if (string.IsNullOrEmpty(loc) || !loc.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                return null; // shell GUID / not navigated yet: wait for the title
            string local;
            try { local = new Uri(loc).LocalPath; }
            catch { return null; }
            string name = Path.GetFileName(local.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrEmpty(name) ? null : name + " - File Explorer"; // drive root: title differs
        }
        return null; // not registered yet: retry on the next poll
    }

    private static string? RequestExplorerFolderTitle(IntPtr hwnd)
    {
        int timeout = Timing.ShellLookupMs;
        if (timeout <= 0) return null;
        long now = Environment.TickCount64;
        if (Volatile.Read(ref _shellLookupStuck) != 0)
        {
            int retry = Timing.ShellLookupRetryMs;
            if (retry <= 0 || now < Interlocked.Read(ref _shellLookupRetryAt)) return null;
            Interlocked.Exchange(ref _shellLookupStuck, 0);
            Interlocked.Exchange(ref _shellLookupTimeouts, 0);
        }
        StartShellLookupWorker();
        var request = new ShellLookupRequest { Hwnd = hwnd };
        if (!ShellLookupQueue.TryAdd(request)) return null;
        if (request.Done.Task.Wait(timeout))
        {
            Interlocked.Exchange(ref _shellLookupTimeouts, 0);
            return request.ExpectedTitle;
        }
        int failed = Interlocked.Increment(ref _shellLookupTimeouts);
        if (failed >= 2 && Interlocked.Exchange(ref _shellLookupStuck, 1) == 0)
        {
            int retry = Timing.ShellLookupRetryMs;
            Interlocked.Exchange(ref _shellLookupRetryAt, retry > 0 ? now + retry : long.MaxValue);
            Log(retry > 0
                ? $"explorer lookup timed out twice; retrying in {retry} ms"
                : $"explorer lookup timed out twice; fast folder lookup disabled until restart (last wait {timeout} ms)");
        }
        return null;
    }

    // Bounded: a hung shell scan must not turn every close into unbounded
    // memory. Dropped updates are re-sent on the next close of that app.
    private static readonly BlockingCollection<(string Key, bool Maximized)> ShortcutSyncQueue = new(256);
    private static Thread? _shortcutSyncThread;

    private static void StartShortcutSyncWorker()
    {
        if (_shortcutSyncThread != null) return;
        _shortcutSyncThread = new Thread(() =>
        {
            foreach (var item in ShortcutSyncQueue.GetConsumingEnumerable())
            {
                try { SyncShortcutRunState(item.Key, item.Maximized); }
                catch (Exception ex) { Log("shortcut sync failed: " + ex.Message); }
            }
        })
        { IsBackground = true, Name = "ShortcutSync" };
        try { _shortcutSyncThread.SetApartmentState(ApartmentState.STA); } catch { }
        _shortcutSyncThread.Start();
    }

    private static readonly object LnkLock = new();
    // scope (exe plus path hash when available) -> shortcut path. A miss is
    // retried after a few minutes so a newly created shortcut starts working
    // without restarting the tray. The path scope stops two same-named programs
    // from sharing one shortcut.
    private static readonly Dictionary<string, (string? Path, DateTime At)> LnkForExe = new(StringComparer.OrdinalIgnoreCase);

    private static void SyncShortcutRunState(string key, bool maximized)
    {
        try
        {
            var (exe, pathHash) = ShortcutScope(key);
            string scope = exe + "|" + (pathHash ?? "");
            // Hosts that carry other apps' windows: their "shortcut" isn't the app's.
            if (exe.Equals(UwpFrameExe, StringComparison.OrdinalIgnoreCase)
                || exe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                return;
            if (IsDialogKey(key))
                return;

            string? lnk;
            lock (LnkLock)
            {
                bool stale = !LnkForExe.TryGetValue(scope, out var cached)
                    || (cached.Path == null && DateTime.UtcNow - cached.At > TimeSpan.FromMinutes(5));
                if (stale)
                {
                    lnk = FindShortcutForExe(exe, pathHash);
                    LnkForExe[scope] = (lnk, DateTime.UtcNow);
                }
                else
                    lnk = cached.Path;
            }
            if (lnk == null) return;

            dynamic link = ShellCom.CreateShortcut(lnk);
            int want = maximized ? SW_SHOWMAXIMIZED : SW_SHOWNORMAL;
            if ((int)link.WindowStyle != want)
            {
                link.WindowStyle = want;
                link.Save();
                Log($"shortcut {Path.GetFileName(lnk)} Run -> {(maximized ? "maximized" : "normal")}");
            }
        }
        catch (Exception ex)
        {
            Log("shortcut sync failed: " + ex.Message);
        }
    }

    private static string? FindShortcutForExe(string exe, string? pathHash)
    {
        string? match = null;
        string? matchTarget = null;
        foreach (var dir in ShortcutDirs())
        {
            foreach (var lnk in SafeEnumerateLnks(dir))
            {
                try
                {
                    dynamic link = ShellCom.CreateShortcut(lnk);
                    string target = ((string)link.TargetPath).Trim();
                    if (!string.Equals(Path.GetFileName(target), exe, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string full;
                    try { full = Path.GetFullPath(target); } catch { full = target; }
                    // Path-aware state must not make a name-only shortcut
                    // lookup edit a different program that shares the exe name.
                    if (pathHash != null
                        && !string.Equals(PathHash(full), pathHash, StringComparison.Ordinal))
                        continue;
                    if (match == null)
                    {
                        match = lnk;
                        matchTarget = full;
                    }
                    else if (!string.Equals(full, matchTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        // Two different programs share this exe name. Guessing one
                        // would change the wrong program's launch state forever.
                        Log($"shortcut sync skipped for {exe}: more than one target with that name");
                        return null;
                    }
                }
                catch { } // unreadable .lnk: skip it
            }
        }
        return match;
    }

    private static IEnumerable<string> ShortcutDirs()
    {
        foreach (var d in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
        })
        {
            if (Directory.Exists(d)) yield return d;
        }
    }

    private static IEnumerable<string> SafeEnumerateLnks(string dir)
    {
        // ponytail: IgnoreInaccessible skips locked subfolders instead of aborting
        // the whole scan (the old try/catch lost every lnk before the error).
        try
        {
            return Directory.EnumerateFiles(dir, "*.lnk", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
            });
        }
        catch { return Enumerable.Empty<string>(); }
    }


}
