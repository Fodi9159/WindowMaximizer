internal static partial class Program {
    // ---- Logging ----

    private static readonly object LogLock = new();
    private static string? _logPath;

    private static void Log(string line)
    {
        try
        {
            lock (LogLock)
            {
                _logPath ??= ResolveLogPath();
                if (_logPath != null)
                {
                    // Rotate once at the cap instead of reading and rewriting the
                    // whole file under the log lock. One old file is kept, so total
                    // disk cost stays bounded at roughly twice LogCapBytes.
                    var fi = new FileInfo(_logPath);
                    if (fi.Exists && fi.Length > LogCapBytes)
                    {
                        try { File.Move(_logPath, _logPath + ".old", overwrite: true); }
                        catch { }
                    }
                    File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
                }
            }
        }
        catch
        {
            // logging must never take the watcher down
        }
    }

    private const long LogCapBytes = 2 * 1024 * 1024;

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
