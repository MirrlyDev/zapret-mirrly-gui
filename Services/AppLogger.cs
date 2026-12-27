using System;
using System.IO;
using System.Threading;

namespace ZapretMirrlyGUI.Services;

public static class AppLogger
{
    private const long MaxLogFileBytes = 2 * 1024 * 1024;
    private static readonly object _fileLock = new();
    private static readonly string _logsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ZapretMirrlyGUI",
        "logs");
    private static readonly string _logFilePath = Path.Combine(_logsDir, "app.log");
    private static readonly string _rotatedLogFilePath = Path.Combine(_logsDir, "app.log.1");

    [ThreadStatic]
    private static bool _suppressRawMirror;

    public static string LogFilePath => _logFilePath;

    public static void Info(string category, string message, bool mirrorToUi = false)
    {
        WriteStructured("INFO", category, message, ex: null, mirrorToUi: mirrorToUi);
    }

    public static void Warn(string category, string message, Exception? ex = null, bool mirrorToUi = false)
    {
        WriteStructured("WARN", category, message, ex: ex, mirrorToUi: mirrorToUi);
    }

    public static void Error(string category, string message, Exception? ex = null, bool mirrorToUi = true)
    {
        WriteStructured("ERROR", category, message, ex: ex, mirrorToUi: mirrorToUi);
    }

    public static void Debug(string category, string message, Exception? ex = null)
    {
        string suffix = ex != null ? $" ({ex.GetType().Name}: {ex.Message})" : "";
        System.Diagnostics.Debug.WriteLine($"[DEBUG] [{category}] {message}{suffix}");
    }

    public static void WriteRawLine(string formattedLine)
    {
        if (_suppressRawMirror || string.IsNullOrWhiteSpace(formattedLine))
            return;

        string line = formattedLine.Length >= 8 && formattedLine[2] == ':' && formattedLine[5] == ':'
            ? $"[{DateTime.Now:yyyy-MM-dd} {formattedLine[..8]}] {formattedLine[9..]}"
            : $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {formattedLine}";

        AppendToFile(line);
    }

    private static void WriteStructured(string level, string category, string message, Exception? ex, bool mirrorToUi)
    {
        string cat = string.IsNullOrWhiteSpace(category) ? "App" : category.Trim();
        string suffix = ex != null ? $" ({ex.GetType().Name}: {ex.Message})" : "";
        string fileLine = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{cat}] {message}{suffix}";

        AppendToFile(fileLine);
        System.Diagnostics.Debug.WriteLine(fileLine);

        if (mirrorToUi)
        {
            string uiTag = cat.ToUpperInvariant();
            string uiMsg = level == "INFO"
                ? $"[{uiTag}] {message}{suffix}"
                : $"[{uiTag} {level}] {message}{suffix}";

            bool prev = _suppressRawMirror;
            _suppressRawMirror = true;
            try
            {
                ZapretService.Log(uiMsg);
            }
            catch (Exception uiEx)
            {
                System.Diagnostics.Debug.WriteLine($"[AppLogger] Failed to mirror log to UI: {uiEx.GetType().Name}: {uiEx.Message}");
            }
            finally
            {
                _suppressRawMirror = prev;
            }
        }
    }

    private static void AppendToFile(string line)
    {
        try
        {
            lock (_fileLock)
            {
                Directory.CreateDirectory(_logsDir);
                RotateIfNeededLocked();
                File.AppendAllText(_logFilePath, line + Environment.NewLine, ListFileHelper.Utf8NoBom);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AppLogger] Disk log write failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void RotateIfNeededLocked()
    {
        if (!File.Exists(_logFilePath))
            return;

        var info = new FileInfo(_logFilePath);
        if (info.Length < MaxLogFileBytes)
            return;

        if (File.Exists(_rotatedLogFilePath))
            File.Delete(_rotatedLogFilePath);

        File.Move(_logFilePath, _rotatedLogFilePath, overwrite: true);
    }
}
