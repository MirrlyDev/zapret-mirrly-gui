using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Xml;
using Microsoft.Win32;

namespace ZapretMirrlyGUI.Services;

internal static class WindowsAutostartManager
{
    public const string TaskName = "ZapretMirrlyGUI_Autostart";
    public const string AutostartArg = "--autostart";
    public const string LegacyRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string LegacyRunValueName = "ZapretMirrlyGUI";
    private const string TaskCacheRegSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree\" + TaskName;

    internal static Action<string>? DiagnosticLog;

    private static void LogDiag(string context, Exception ex)
    {
        string msg = $"{context} ({ex.GetType().Name}: {ex.Message})";
        var handler = DiagnosticLog;
        if (handler != null)
            handler(msg);
        else
            Trace.WriteLine($"[Autostart] {msg}");
    }

    private sealed class Utf16StringWriter : StringWriter
    {
        public override Encoding Encoding => Encoding.Unicode;
    }

    private static string GetSchtasksPath()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");
    }

    public static bool IsTaskRegistered()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(TaskCacheRegSubKey);
            if (key != null)
                return true;
        }
        catch (Exception ex)
        {
            LogDiag($"Registry query failed for {TaskCacheRegSubKey}", ex);
        }

        var (exitCode, _, _) = RunSchtasks($"/Query /TN \"{TaskName}\"", timeoutMs: 6000);
        return exitCode == 0;
    }

    public static bool HasLegacyRunEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunSubKey, writable: false);
            return key?.GetValue(LegacyRunValueName) != null;
        }
        catch (Exception ex)
        {
            LogDiag($"Registry query failed for {LegacyRunSubKey}", ex);
            return false;
        }
    }

    public static bool IsAutostartEnabled()
    {
        return IsTaskRegistered() || HasLegacyRunEntry();
    }

    public static void RemoveLegacyRunEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunSubKey, writable: true);
            key?.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            LogDiag($"Failed to delete legacy Run value {LegacyRunValueName}", ex);
        }
    }

    public static string BuildTaskXml(string exePath, string userSid, string arguments = AutostartArg)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            throw new ArgumentException("Executable path must not be empty.", nameof(exePath));

        if (!Path.IsPathRooted(exePath))
            throw new ArgumentException("Executable path must be rooted.", nameof(exePath));

        foreach (char c in exePath)
        {
            if (char.IsControl(c))
                throw new ArgumentException("Executable path contains invalid control characters.", nameof(exePath));
        }

        string fullExe = Path.GetFullPath(exePath);
        string workingDir = Path.GetDirectoryName(fullExe) ?? "";
        string safeUser = string.IsNullOrWhiteSpace(userSid)
            ? $"{Environment.UserDomainName}\\{Environment.UserName}"
            : userSid.Trim();
        string safeArgs = arguments ?? "";

        var settings = new XmlWriterSettings
        {
            Encoding = Encoding.Unicode,
            Indent = true,
            OmitXmlDeclaration = false
        };

        using var sw = new Utf16StringWriter();
        using (var writer = XmlWriter.Create(sw, settings))
        {
            const string ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            writer.WriteStartDocument();
            writer.WriteStartElement("Task", ns);
            writer.WriteAttributeString("version", "1.2");

            writer.WriteStartElement("RegistrationInfo", ns);
            writer.WriteElementString("Description", ns, "Starts Zapret Mirrly GUI silently in the background with administrator privileges at user logon.");
            writer.WriteEndElement();

            writer.WriteStartElement("Triggers", ns);
            writer.WriteStartElement("LogonTrigger", ns);
            writer.WriteElementString("Enabled", ns, "true");
            writer.WriteElementString("UserId", ns, safeUser);
            writer.WriteElementString("Delay", ns, "PT5S");
            writer.WriteEndElement();
            writer.WriteEndElement();

            writer.WriteStartElement("Principals", ns);
            writer.WriteStartElement("Principal", ns);
            writer.WriteAttributeString("id", "Author");
            writer.WriteElementString("UserId", ns, safeUser);
            writer.WriteElementString("LogonType", ns, "InteractiveToken");
            writer.WriteElementString("RunLevel", ns, "HighestAvailable");
            writer.WriteEndElement();
            writer.WriteEndElement();

            writer.WriteStartElement("Settings", ns);
            writer.WriteElementString("MultipleInstancesPolicy", ns, "IgnoreNew");
            writer.WriteElementString("DisallowStartIfOnBatteries", ns, "false");
            writer.WriteElementString("StopIfGoingOnBatteries", ns, "false");
            writer.WriteElementString("AllowHardTerminate", ns, "true");
            writer.WriteElementString("StartWhenAvailable", ns, "true");
            writer.WriteElementString("RunOnlyIfNetworkAvailable", ns, "false");
            writer.WriteStartElement("IdleSettings", ns);
            writer.WriteElementString("StopOnIdleEnd", ns, "false");
            writer.WriteElementString("RestartOnIdle", ns, "false");
            writer.WriteEndElement();
            writer.WriteElementString("AllowStartOnDemand", ns, "true");
            writer.WriteElementString("Enabled", ns, "true");
            writer.WriteElementString("Hidden", ns, "false");
            writer.WriteElementString("RunOnlyIfIdle", ns, "false");
            writer.WriteElementString("WakeToRun", ns, "false");
            writer.WriteElementString("ExecutionTimeLimit", ns, "PT0S");
            writer.WriteElementString("Priority", ns, "7");
            writer.WriteEndElement();

            writer.WriteStartElement("Actions", ns);
            writer.WriteAttributeString("Context", "Author");
            writer.WriteStartElement("Exec", ns);
            writer.WriteElementString("Command", ns, fullExe);
            if (!string.IsNullOrWhiteSpace(safeArgs))
                writer.WriteElementString("Arguments", ns, safeArgs);
            if (!string.IsNullOrWhiteSpace(workingDir))
                writer.WriteElementString("WorkingDirectory", ns, workingDir);
            writer.WriteEndElement();
            writer.WriteEndElement();

            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return sw.ToString();
    }

    public static bool TrySetAutostart(string? exePath, bool enable, out string? error)
    {
        error = null;
        RemoveLegacyRunEntry();

        if (!enable)
        {
            if (!IsTaskRegistered())
                return true;

            var (delCode, delOut, delErr) = RunSchtasks($"/Delete /TN \"{TaskName}\" /F", timeoutMs: 10000);
            if (delCode == 0 || !IsTaskRegistered())
                return true;

            error = FirstNonEmpty(delErr, delOut, $"schtasks exited with code {delCode}");
            return false;
        }

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            error = "Executable path does not exist.";
            return false;
        }

        string? userSid = null;
        try
        {
            userSid = WindowsIdentity.GetCurrent().User?.Value;
        }
        catch (Exception ex)
        {
            LogDiag("Failed to read current WindowsIdentity SID", ex);
        }

        string effectiveUser = string.IsNullOrWhiteSpace(userSid)
            ? $"{Environment.UserDomainName}\\{Environment.UserName}"
            : userSid!;

        string xml;
        try
        {
            xml = BuildTaskXml(exePath!, effectiveUser, AutostartArg);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        string tempXmlPath = Path.Combine(Path.GetTempPath(), $"zmg_task_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXmlPath, xml, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
            var (exitCode, stdOut, stdErr) = RunSchtasks($"/Create /F /TN \"{TaskName}\" /XML \"{tempXmlPath}\"", timeoutMs: 12000);
            if (exitCode == 0)
                return true;

            error = FirstNonEmpty(stdErr, stdOut, $"schtasks exited with code {exitCode}");
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempXmlPath))
                    File.Delete(tempXmlPath);
            }
            catch (Exception ex)
            {
                LogDiag($"Failed to remove temp task XML {tempXmlPath}", ex);
            }
        }
    }

    public static bool RemoveAutostart(out string? error)
    {
        return TrySetAutostart(null, enable: false, out error);
    }

    public static bool MigrateLegacyRunEntryIfPresent(string? currentExePath)
    {
        if (!HasLegacyRunEntry())
            return false;

        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
            return false;

        return TrySetAutostart(currentExePath, enable: true, out _);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunSchtasks(string arguments, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = GetSchtasksPath(),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return (-1, "", "Failed to start schtasks.exe");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            bool exited = proc.WaitForExit(timeoutMs);
            if (!exited)
            {
#if NET5_0_OR_GREATER
                try { proc.Kill(entireProcessTree: true); }
                catch (Exception ex) { LogDiag("Failed to kill timed-out schtasks.exe process tree", ex); }
#else
                try { proc.Kill(); }
                catch (Exception ex) { LogDiag("Failed to kill timed-out schtasks.exe", ex); }
#endif
                try { proc.WaitForExit(2000); }
                catch (Exception ex) { LogDiag("WaitForExit after schtasks.exe kill failed", ex); }
            }

            string stdOut = "";
            string stdErr = "";
            try { if (stdoutTask.Wait(2000)) stdOut = stdoutTask.Result; }
            catch (Exception ex) { LogDiag("Failed to drain schtasks.exe stdout", ex); }
            try { if (stderrTask.Wait(2000)) stdErr = stderrTask.Result; }
            catch (Exception ex) { LogDiag("Failed to drain schtasks.exe stderr", ex); }

            if (!exited)
                return (-2, stdOut.Trim(), "schtasks.exe timed out");

            return (proc.ExitCode, stdOut.Trim(), stdErr.Trim());
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v!.Trim();
        }
        return "Unknown error";
    }
}
