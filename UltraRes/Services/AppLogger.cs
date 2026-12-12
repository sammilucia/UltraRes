using System;
using System.Diagnostics;
using System.IO;

namespace UltraRes.Services;

/// <summary>
/// Simple file logger that writes to %APPDATA%\UltraRes\{fileName}.
/// Thread-safe via lock. Overwrites the log on each app start.
/// The tray app and the game launcher write separate files.
/// </summary>
public static class AppLogger
{
    private static readonly object _lock = new();
    private static StreamWriter? _writer;
    private static bool _initialized;

    public static void Init(string fileName = "ultrares.log", bool append = false)
    {
        if (_initialized) return;
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "UltraRes");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, fileName);
            // Start fresh if appending would let the file grow without bound
            if (append && File.Exists(path) && new FileInfo(path).Length > 1024 * 1024)
                append = false;
            var stream = new FileStream(path, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            _writer = new StreamWriter(stream) { AutoFlush = true };
            _initialized = true;
            Info("Logger", "UltraRes log started");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AppLogger] Failed to init: {ex.Message}");
        }
    }

    public static void Info(string tag, string message)
    {
        Write("INFO", tag, message);
    }

    public static void Warn(string tag, string message)
    {
        Write("WARN", tag, message);
    }

    public static void Error(string tag, string message)
    {
        Write("ERROR", tag, message);
    }

    public static void Shutdown()
    {
        lock (_lock)
        {
            _writer?.Flush();
            _writer?.Dispose();
            _writer = null;
            _initialized = false;
        }
    }

    private static void Write(string level, string tag, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{tag}] {message}";
        Debug.WriteLine(line);
        lock (_lock)
        {
            _writer?.WriteLine(line);
        }
    }
}
