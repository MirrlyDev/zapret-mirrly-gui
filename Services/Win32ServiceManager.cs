using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ZapretMirrlyGUI.Services;

public static class Win32ServiceManager
{
    // Access Rights
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SC_MANAGER_CREATE_SERVICE = 0x0002;
    private const uint SC_MANAGER_ALL_ACCESS = 0xF003F;

    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_ALL_ACCESS = 0xF01FF;

    // Service Types & Start Options
    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_AUTO_START = 0x00000002;
    private const uint SERVICE_ERROR_NORMAL = 0x00000001;

    // Controls
    private const uint SERVICE_CONTROL_STOP = 0x00000001;

    // Service Status Codes
    private const uint SERVICE_STOPPED = 0x00000001;
    private const uint SERVICE_START_PENDING = 0x00000002;
    private const uint SERVICE_STOP_PENDING = 0x00000003;
    private const uint SERVICE_RUNNING = 0x00000004;

    private const uint SERVICE_CONFIG_DESCRIPTION = 1;
    private const int ERROR_SERVICE_ALREADY_RUNNING = 1056;
    private const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;

    public sealed record ServiceOperationResult(bool Success, int Win32ErrorCode, string? ErrorMessage);

    public sealed record ServiceStatusSnapshot(
        bool Installed,
        uint CurrentState,
        string StatusName,
        uint Win32ExitCode,
        uint ServiceSpecificExitCode);

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_DESCRIPTION
    {
        public string lpDescription;
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr hSCManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "CreateServiceW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateService(
        IntPtr hSCManager,
        string serviceName,
        string displayName,
        uint desiredAccess,
        uint serviceType,
        uint startType,
        uint errorControl,
        string binaryPathName,
        string? loadOrderGroup,
        IntPtr lpdwTagId,
        string? dependencies,
        string? serviceStartName,
        string? password);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, ref SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr hService);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, ref SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(IntPtr hService, uint dwInfoLevel, ref SERVICE_DESCRIPTION lpInfo);

    public static string? GetServiceBinaryPath(string serviceName)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"System\CurrentControlSet\Services\{serviceName}");
            var raw = key?.GetValue("ImagePath")?.ToString();
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return Environment.ExpandEnvironmentVariables(raw.Trim());
        }
        catch (Exception ex)
        {
            AppLogger.Debug("Win32ServiceManager", $"Не удалось прочитать ImagePath службы {serviceName}", ex);
            return null;
        }
    }

    public static bool IsServiceInstalled(string serviceName)
    {
        IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;

        try
        {
            IntPtr svc = OpenService(scm, serviceName, SERVICE_QUERY_STATUS);
            if (svc != IntPtr.Zero)
            {
                CloseServiceHandle(svc);
                return true;
            }
            return false;
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static string FormatWin32Error(int errorCode)
    {
        try
        {
            return $"{new Win32Exception(errorCode).Message} (Win32 {errorCode})";
        }
        catch (Exception ex)
        {
            AppLogger.Debug("Win32ServiceManager", $"Не удалось получить описание ошибки Win32 {errorCode}", ex);
            return $"Win32 error {errorCode}";
        }
    }

    public static ServiceStatusSnapshot QueryServiceStatusDetailed(string serviceName)
    {
        IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return new ServiceStatusSnapshot(false, 0, "UNKNOWN", (uint)err, 0);
        }

        try
        {
            IntPtr svc = OpenService(scm, serviceName, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                string name = err == ERROR_SERVICE_DOES_NOT_EXIST ? "NOT_INSTALLED" : "UNKNOWN";
                return new ServiceStatusSnapshot(false, 0, name, (uint)err, 0);
            }

            try
            {
                SERVICE_STATUS status = new();
                if (QueryServiceStatus(svc, ref status))
                {
                    string statusName = status.dwCurrentState switch
                    {
                        SERVICE_RUNNING => "RUNNING",
                        SERVICE_START_PENDING => "START_PENDING",
                        SERVICE_STOP_PENDING => "STOP_PENDING",
                        SERVICE_STOPPED => "STOPPED",
                        _ => $"STATE_{status.dwCurrentState}"
                    };
                    return new ServiceStatusSnapshot(
                        Installed: true,
                        CurrentState: status.dwCurrentState,
                        StatusName: statusName,
                        Win32ExitCode: status.dwWin32ExitCode,
                        ServiceSpecificExitCode: status.dwServiceSpecificExitCode);
                }

                int queryErr = Marshal.GetLastWin32Error();
                return new ServiceStatusSnapshot(true, 0, "UNKNOWN", (uint)queryErr, 0);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static string GetServiceStatusName(string serviceName)
    {
        var snap = QueryServiceStatusDetailed(serviceName);
        if (!snap.Installed)
            return "Не установлена";

        return snap.CurrentState switch
        {
            SERVICE_RUNNING => "RUNNING",
            SERVICE_START_PENDING => "START_PENDING",
            SERVICE_STOP_PENDING => "STOP_PENDING",
            SERVICE_STOPPED => "Отключен",
            _ => "Не установлена"
        };
    }

    public static ServiceOperationResult CreateWinwsServiceDetailed(string serviceName, string displayName, string binaryPathWithArgs, string description)
    {
        IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return new ServiceOperationResult(false, err, $"OpenSCManager: {FormatWin32Error(err)}");
        }

        try
        {
            IntPtr svc = CreateService(
                scm,
                serviceName,
                displayName,
                SERVICE_ALL_ACCESS,
                SERVICE_WIN32_OWN_PROCESS,
                SERVICE_AUTO_START,
                SERVICE_ERROR_NORMAL,
                binaryPathWithArgs,
                null,
                IntPtr.Zero,
                null,
                null,
                null);

            if (svc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return new ServiceOperationResult(false, err, $"CreateService: {FormatWin32Error(err)}");
            }

            try
            {
                if (!string.IsNullOrEmpty(description))
                {
                    SERVICE_DESCRIPTION sd = new() { lpDescription = description };
                    ChangeServiceConfig2(svc, SERVICE_CONFIG_DESCRIPTION, ref sd);
                }
                return new ServiceOperationResult(true, 0, null);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static bool CreateWinwsService(string serviceName, string displayName, string binaryPathWithArgs, string description)
        => CreateWinwsServiceDetailed(serviceName, displayName, binaryPathWithArgs, description).Success;

    public static ServiceOperationResult StartWin32ServiceDetailed(string serviceName)
    {
        IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return new ServiceOperationResult(false, err, $"OpenSCManager: {FormatWin32Error(err)}");
        }

        try
        {
            IntPtr svc = OpenService(scm, serviceName, SERVICE_START | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return new ServiceOperationResult(false, err, $"OpenService: {FormatWin32Error(err)}");
            }

            try
            {
                if (StartService(svc, 0, IntPtr.Zero))
                    return new ServiceOperationResult(true, 0, null);

                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_SERVICE_ALREADY_RUNNING)
                    return new ServiceOperationResult(true, err, null);

                return new ServiceOperationResult(false, err, $"StartService: {FormatWin32Error(err)}");
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static bool StartWin32Service(string serviceName)
        => StartWin32ServiceDetailed(serviceName).Success;

    public static bool StopWin32Service(string serviceName)
    {
        IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;

        try
        {
            IntPtr svc = OpenService(scm, serviceName, SERVICE_STOP | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return false;

            try
            {
                SERVICE_STATUS status = new();
                return ControlService(svc, SERVICE_CONTROL_STOP, ref status);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static bool RemoveWin32Service(string serviceName)
    {
        IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero) return false;

        try
        {
            IntPtr svc = OpenService(scm, serviceName, SERVICE_ALL_ACCESS);
            if (svc == IntPtr.Zero) return false;

            try
            {
                SERVICE_STATUS status = new();
                ControlService(svc, SERVICE_CONTROL_STOP, ref status);
                return DeleteService(svc);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }
}
