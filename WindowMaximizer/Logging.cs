using System.Text;
using Microsoft.Win32;

internal static partial class Program {
    // ---- Logging ----

    // Logging can be switched off from the tray menu. The setting is a DWORD
    // "Logging" under RegRoot (missing = on), and off really means no file
    // writes: Log returns before touching the writer.
    private static volatile bool _loggingEnabled = true;
    private const string LoggingValueName = "Logging";

    private static readonly object LogLock = new();
    private static string? _logPath;
    // One writer kept open for the process lifetime. The old code opened, appended
    // and closed the file per line (plus a stat for the size), so a busy pass paid
    // two filesystem round-trips per log line. The stream is flushed every
    // LogFlushMs instead, and a crash loses at most that much.
    private static StreamWriter? _logWriter;
    private static long _logWritten;
    private static long _logFlushedAt;

    private static void Log(string line)
    {
        if (!_loggingEnabled) return;
        try
        {
            lock (LogLock)
            {
                if (!EnsureLogWriter()) return;
                _logWriter!.Write('[');
                _logWriter.Write(DateTime.Now.ToString("HH:mm:ss"));
                _logWriter.Write("] ");
                _logWriter.WriteLine(line);
                _logWritten += line.Length + 12; // rough; only the rotate threshold uses it
                long now = Environment.TickCount64;
                bool due = now - _logFlushedAt >= LogFlushMs;
                if (due || _logWritten >= LogCapBytes) FlushLocked();
            }
        }
        catch
        {
            // logging must never take the watcher down
            try { _logWriter?.Dispose(); } catch { }
            _logWriter = null;
        }
    }

    // Called from ApplicationExit: a pending line must reach the disk.
    private static void FlushLog()
    {
        try { lock (LogLock) FlushLocked(); } catch { }
    }

    private static void FlushLocked()
    {
        _logFlushedAt = Environment.TickCount64;
        try { _logWriter?.Flush(); } catch { }
        if (_logWritten < LogCapBytes) return;
        // Rotate at the cap. One old file is kept, so the total stays bounded at
        // about twice LogCapBytes without reading and rewriting the whole file.
        try
        {
            _logWriter?.Dispose();
            _logWriter = null;
            if (_logPath != null)
            {
                File.Move(_logPath, _logPath + ".old", overwrite: true);
                _logWritten = 0;
            }
        }
        catch { }
    }

    private static bool EnsureLogWriter()
    {
        if (_logWriter != null) return true;
        _logPath ??= ResolveLogPath();
        if (_logPath == null) return false;
        try
        {
            var fi = new FileInfo(_logPath);
            // A file over the cap (one left by the old per-line writer) is rotated
            // before the new writer starts, so it never appends to a full one.
            if (fi.Exists && fi.Length > LogCapBytes)
            {
                try { File.Move(_logPath, _logPath + ".old", overwrite: true); } catch { }
            }
            fi.Refresh();
            _logWritten = fi.Exists ? fi.Length : 0;
            // Buffer through the stream; FileShare.ReadWrite so a tail or a copy works
            // while the app holds it.
            var stream = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _logWriter = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = false };
            return true;
        }
        catch
        {
            _logWriter = null;
            _logPath = null;
            return false;
        }
    }

    private const long LogCapBytes = 2 * 1024 * 1024;
    private const long LogFlushMs = 3000;

    private static bool ReadLoggingSetting()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegRoot);
            return !(key?.GetValue(LoggingValueName) is int v && v == 0);
        }
        catch { return true; }
    }

    // Live toggle from the tray menu. Turning off releases the file handle so
    // nothing touches the disk afterwards; turning on starts a fresh writer.
    private static void SetLoggingEnabled(bool on)
    {
        if (on == _loggingEnabled) return;
        if (on)
        {
            _loggingEnabled = true;
            Log("logging -> on");
        }
        else
        {
            Log("logging -> off");
            _loggingEnabled = false;
        }
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegRoot);
            key.SetValue(LoggingValueName, on ? 1 : 0, RegistryValueKind.DWord);
        }
        catch { }
        if (!on)
        {
            lock (LogLock)
            {
                try { _logWriter?.Flush(); } catch { }
                try { _logWriter?.Dispose(); } catch { }
                _logWriter = null;
            }
        }
    }

    private static string? ResolveLogPath()
    {
        // %LOCALAPPDATA% first (the standard place for per-user app data); the exe
        // folder is only a fallback for locked-down installs.
        foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                    AppContext.BaseDirectory })
        {
            try
            {
                var path = Path.Combine(dir, "WindowMaximizer.log");
                File.AppendAllText(path, "");
                return path;
            }
            catch
            {
                // try the next location
            }
        }
        return null;
    }
}
