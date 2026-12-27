using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ZapretMirrlyGUI.Services;

public enum SystemCheckStatus
{
    Pass,
    Warn,
    Fail
}

public enum ConflictKind
{
    BypassService,
    OrphanDriver,
    ExternalProcess,
    VendorService,
    VpnService
}

public sealed class StartupConflictItem : INotifyPropertyChanged
{
    private bool _isSelected = true;
    private bool _resolutionFailed;
    private string _resolutionError = "";
    private string _resolutionManualHint = "";

    public string Id { get; init; } = "";
    public string TargetName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string CategoryLabel { get; init; } = "";
    public string Detail { get; init; } = "";
    public string ActionHint { get; init; } = "";
    public ConflictKind Kind { get; init; }
    public bool IsHardConflict { get; init; } = true;
    public int[] ProcessIds { get; init; } = Array.Empty<int>();

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public bool ResolutionFailed
    {
        get => _resolutionFailed;
        set
        {
            if (_resolutionFailed == value) return;
            _resolutionFailed = value;
            OnPropertyChanged();
        }
    }

    public string ResolutionError
    {
        get => _resolutionError;
        set
        {
            if (_resolutionError == value) return;
            _resolutionError = value;
            OnPropertyChanged();
        }
    }

    public string ResolutionManualHint
    {
        get => _resolutionManualHint;
        set
        {
            if (_resolutionManualHint == value) return;
            _resolutionManualHint = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record ConflictResolutionItemResult(StartupConflictItem Item, bool Success, string Message, string ManualHint);

public record SystemCheckItem(
    string Id,
    string Title,
    SystemCheckStatus Status,
    string Summary,
    string Detail);

public static class SystemDiagnosticsService
{
    private static readonly string[] ConflictingBypassServices =
    {
        "GoodbyeDPI", "discordfix_zapret", "winws1", "winws2"
    };

    private static readonly string[] ConflictingExternalProcesses =
    {
        "goodbyedpi", "byedpi", "ciadpi", "winws", "winws2", "AdguardSvc", "Adguard", "TracSrvWrapper", "EPWD"
    };

    private static bool IsManagedZapretService()
    {
        try
        {
            var imagePath = Win32ServiceManager.GetServiceBinaryPath("zapret");
            if (string.IsNullOrWhiteSpace(imagePath)) return false;
            var serviceRoot = ServiceStagingManager.ServiceRoot.TrimEnd('\\', '/');
            return imagePath.Contains(serviceRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("SystemDiagnostics", "Не удалось проверить принадлежность службы zapret", ex);
            return false;
        }
    }

    private static bool IsServiceActiveState(string? status)
        => (status ?? "").ToUpperInvariant() is "RUNNING" or "START_PENDING" or "STOP_PENDING";

    private static bool IsServiceActive(ServiceController svc)
    {
        try
        {
            svc.Refresh();
            return svc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending or ServiceControllerStatus.StopPending;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("SystemDiagnostics", $"Не удалось обновить статус службы {svc.ServiceName}", ex);
            return false;
        }
    }

    private static string? TryGetProcessExecutablePath(Process proc)
    {
        try
        {
            return proc.MainModule?.FileName;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("SystemDiagnostics", "Не удалось прочитать MainModule.FileName процесса", ex);
            return null;
        }
    }

    public static Task<List<StartupConflictItem>> DetectStartupConflictsAsync()
    {
        return Task.Run(() =>
        {
            var conflicts = new List<StartupConflictItem>();
            var seenServiceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var coveredProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            ServiceController[] allServices = Array.Empty<ServiceController>();
            try { allServices = ServiceController.GetServices(); }
            catch (Exception ex) { AppLogger.Warn("SystemDiagnostics", "Не удалось перечислить службы Windows при поиске конфликтов", ex); }

            bool localWinwsRunning = ZapretService.IsRunning;
            int? localWinwsPid = ZapretService.ActiveProcessId;
            bool zapretInstalled = Win32ServiceManager.IsServiceInstalled("zapret");
            bool ourZapretService = zapretInstalled && IsManagedZapretService();
            string zapretStatus = zapretInstalled ? Win32ServiceManager.GetServiceStatusName("zapret") : "NOT_INSTALLED";
            bool zapretActive = IsServiceActiveState(zapretStatus);
            string serviceRoot = ServiceStagingManager.ServiceRoot.TrimEnd('\\', '/');

            // 1. Conflicting third-party DPI bypass services (Stop + Delete)
            foreach (var svcName in ConflictingBypassServices)
            {
                if (!Win32ServiceManager.IsServiceInstalled(svcName)) continue;
                seenServiceNames.Add(svcName);
                string status = Win32ServiceManager.GetServiceStatusName(svcName);
                bool active = IsServiceActiveState(status);
                conflicts.Add(new StartupConflictItem
                {
                    Id = $"svc:{svcName}",
                    TargetName = svcName,
                    DisplayName = svcName,
                    CategoryLabel = LocalizationService.T("Служба обхода", "Bypass service"),
                    Detail = active
                        ? LocalizationService.T($"Активна ({ZapretService.FormatServiceStatusRu(status)}) — конфликтует с WinDivert/winws2.", $"Active ({ZapretService.FormatServiceStatusRu(status)}) — conflicts with WinDivert/winws2.")
                        : LocalizationService.T("Установлена в системе — может запускаться автоматически и мешать winws2.", "Installed in system — may autostart and interfere with winws2."),
                    ActionHint = active
                        ? LocalizationService.T("Остановка и удаление службы", "Stop and remove service")
                        : LocalizationService.T("Удаление службы", "Remove service"),
                    Kind = ConflictKind.BypassService,
                    IsHardConflict = true,
                    IsSelected = true
                });
            }

            // 2. External zapret service (or dual instance with local GUI winws2.exe)
            if (zapretInstalled && (!ourZapretService || (zapretActive && localWinwsRunning)))
            {
                seenServiceNames.Add("zapret");
                string? imagePath = Win32ServiceManager.GetServiceBinaryPath("zapret");
                string detail = !ourZapretService
                    ? LocalizationService.T(
                        $"Сторонняя служба zapret ({ZapretService.FormatServiceStatusRu(zapretStatus)}){(string.IsNullOrEmpty(imagePath) ? "" : $": {imagePath}")}.",
                        $"External zapret service ({ZapretService.FormatServiceStatusRu(zapretStatus)}){(string.IsNullOrEmpty(imagePath) ? "" : $": {imagePath}")}.")
                    : LocalizationService.T(
                        "Служба zapret запущена одновременно с локальным процессом winws2.exe.",
                        "The zapret service is running alongside the local winws2.exe process.");
                conflicts.Add(new StartupConflictItem
                {
                    Id = "svc:zapret",
                    TargetName = "zapret",
                    DisplayName = !ourZapretService
                        ? LocalizationService.T("zapret (сторонняя служба)", "zapret (external service)")
                        : LocalizationService.T("zapret (дублирующая служба)", "zapret (duplicate service)"),
                    CategoryLabel = LocalizationService.T("Служба обхода", "Bypass service"),
                    Detail = detail,
                    ActionHint = LocalizationService.T("Остановка и удаление службы", "Stop and remove service"),
                    Kind = ConflictKind.BypassService,
                    IsHardConflict = true,
                    IsSelected = true
                });
            }

            // 3. Orphan WinDivert drivers (only when neither local winws2 nor our managed service is active)
            if (!localWinwsRunning && !(ourZapretService && zapretActive))
            {
                foreach (var driverName in new[] { "WinDivert", "WinDivert14" })
                {
                    string drvStatus = Win32ServiceManager.GetServiceStatusName(driverName);
                    if (!IsServiceActiveState(drvStatus)) continue;
                    seenServiceNames.Add(driverName);
                    conflicts.Add(new StartupConflictItem
                    {
                        Id = $"drv:{driverName}",
                        TargetName = driverName,
                        DisplayName = driverName,
                        CategoryLabel = LocalizationService.T("Драйвер", "Driver"),
                        Detail = LocalizationService.T(
                            $"Драйвер перехвата пакетов активен ({ZapretService.FormatServiceStatusRu(drvStatus)}) без активного winws2.exe.",
                            $"Packet driver is active ({ZapretService.FormatServiceStatusRu(drvStatus)}) without an active winws2.exe."),
                        ActionHint = LocalizationService.T("Остановка и выгрузка драйвера", "Stop and unload driver"),
                        Kind = ConflictKind.OrphanDriver,
                        IsHardConflict = true,
                        IsSelected = true
                    });
                }
            }

            // 4. Running vendor filtering services (Stop only, never delete!)
            foreach (var svc in allServices)
            {
                try
                {
                    string name = svc.ServiceName;
                    string display = svc.DisplayName;
                    if (seenServiceNames.Contains(name)) continue;
                    if (!IsServiceActive(svc)) continue;

                    bool isAdguard = name.Equals("AdguardSvc", StringComparison.OrdinalIgnoreCase);
                    bool isKiller = name.Contains("Killer", StringComparison.OrdinalIgnoreCase) || display.Contains("Killer", StringComparison.OrdinalIgnoreCase);
                    bool isIntelConn = (name.Contains("Intel", StringComparison.OrdinalIgnoreCase) && name.Contains("Connectivity", StringComparison.OrdinalIgnoreCase) && name.Contains("Network", StringComparison.OrdinalIgnoreCase)) ||
                                       (display.Contains("Intel", StringComparison.OrdinalIgnoreCase) && display.Contains("Connectivity", StringComparison.OrdinalIgnoreCase) && display.Contains("Network", StringComparison.OrdinalIgnoreCase));
                    bool isCheckPoint = name.Equals("TracSrvWrapper", StringComparison.OrdinalIgnoreCase) || name.Equals("EPWD", StringComparison.OrdinalIgnoreCase);
                    bool isSmartByte = name.Contains("SmartByte", StringComparison.OrdinalIgnoreCase) || display.Contains("SmartByte", StringComparison.OrdinalIgnoreCase);

                    if (isAdguard || isKiller || isIntelConn || isCheckPoint || isSmartByte)
                    {
                        seenServiceNames.Add(name);
                        if (isAdguard) coveredProcessNames.Add("adguardsvc");
                        if (isCheckPoint) coveredProcessNames.Add(name);

                        string reason = isAdguard
                            ? LocalizationService.T("Фильтрация трафика AdGuard конфликтует с Discord и WinDivert.", "AdGuard traffic filtering conflicts with Discord and WinDivert.")
                            : isCheckPoint
                                ? LocalizationService.T("Сетевой фильтр Check Point блокирует работу WinDivert.", "Check Point network filter conflicts with WinDivert.")
                                : LocalizationService.T("Служба сетевой оптимизации конфликтует с перехватом WinDivert.", "Network optimizer service conflicts with WinDivert capture.");

                        conflicts.Add(new StartupConflictItem
                        {
                            Id = $"vsvc:{name}",
                            TargetName = name,
                            DisplayName = string.IsNullOrWhiteSpace(display) ? name : $"{display} ({name})",
                            CategoryLabel = LocalizationService.T("Служба фильтрации", "Filter service"),
                            Detail = reason,
                            ActionHint = LocalizationService.T("Остановка службы (без удаления)", "Stop service (keep installed)"),
                            Kind = ConflictKind.VendorService,
                            IsHardConflict = true,
                            IsSelected = true
                        });
                        continue;
                    }

                    // 5. Running third-party VPN services (Stop only, unchecked by default so user decides!)
                    bool isVpn = (name.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
                                  display.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
                                  name.Equals("HappService", StringComparison.OrdinalIgnoreCase) ||
                                  display.Contains("HappService", StringComparison.OrdinalIgnoreCase)) &&
                                 !name.Contains("Zapret", StringComparison.OrdinalIgnoreCase);

                    if (isVpn)
                    {
                        seenServiceNames.Add(name);
                        conflicts.Add(new StartupConflictItem
                        {
                            Id = $"vpn:{name}",
                            TargetName = name,
                            DisplayName = string.IsNullOrWhiteSpace(display) ? name : $"{display} ({name})",
                            CategoryLabel = "VPN",
                            Detail = LocalizationService.T(
                                "Активная VPN-служба может перехватывать трафик и конфликтовать с обходом DPI. Отметьте, если хотите остановить.",
                                "Active VPN service may intercept traffic and conflict with DPI bypass. Check to stop it."),
                            ActionHint = LocalizationService.T("Остановка службы (без удаления)", "Stop service (keep installed)"),
                            Kind = ConflictKind.VpnService,
                            IsHardConflict = false,
                            IsSelected = false
                        });
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("SystemDiagnostics", "Ошибка проверки конфликтующей службы", ex);
                }
            }

            // 6. Conflicting running processes (excluding our own winws2.exe and processes already represented by a service row)
            foreach (var procName in ConflictingExternalProcesses)
            {
                if (coveredProcessNames.Contains(procName)) continue;

                var matching = new List<(int Pid, string? Path)>();
                try
                {
                    foreach (var proc in Process.GetProcessesByName(procName))
                    {
                        using (proc)
                        {
                            try
                            {
                                if (proc.HasExited) continue;
                                int pid = proc.Id;
                                if (localWinwsPid.HasValue && pid == localWinwsPid.Value) continue;

                                string? exePath = TryGetProcessExecutablePath(proc);
                                if (procName.Equals("winws2", StringComparison.OrdinalIgnoreCase) &&
                                    ourZapretService && zapretActive &&
                                    !string.IsNullOrEmpty(exePath) &&
                                    exePath.StartsWith(serviceRoot, StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }

                                matching.Add((pid, exePath));
                            }
                            catch (Exception ex)
                            {
                                AppLogger.Debug("SystemDiagnostics", $"Ошибка инспекции процесса {procName}", ex);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("SystemDiagnostics", $"Не удалось перечислить процессы {procName}", ex);
                }

                if (matching.Count == 0) continue;

                string pidsText = string.Join(", ", matching.Select(m => m.Pid));
                string? firstPath = matching.Select(m => m.Path).FirstOrDefault(p => !string.IsNullOrEmpty(p));
                string procDetail = string.IsNullOrEmpty(firstPath)
                    ? LocalizationService.T($"Запущен процесс (PID: {pidsText}).", $"Running process (PID: {pidsText}).")
                    : LocalizationService.T($"PID: {pidsText} — {firstPath}", $"PID: {pidsText} — {firstPath}");

                conflicts.Add(new StartupConflictItem
                {
                    Id = $"proc:{procName}",
                    TargetName = procName,
                    DisplayName = $"{procName}.exe",
                    CategoryLabel = LocalizationService.T("Процесс", "Process"),
                    Detail = procDetail,
                    ActionHint = LocalizationService.T("Завершение процесса", "Terminate process"),
                    Kind = ConflictKind.ExternalProcess,
                    IsHardConflict = true,
                    IsSelected = true,
                    ProcessIds = matching.Select(m => m.Pid).ToArray()
                });
            }

            foreach (var svc in allServices)
            {
                try { svc.Dispose(); }
                catch (Exception ex) { AppLogger.Debug("SystemDiagnostics", "svc.Dispose failed", ex); }
            }

            return conflicts
                .OrderBy(c => c.Kind switch
                {
                    ConflictKind.BypassService => 0,
                    ConflictKind.OrphanDriver => 1,
                    ConflictKind.ExternalProcess => 2,
                    ConflictKind.VendorService => 3,
                    _ => 4
                })
                .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        });
    }

    public static Task<List<ConflictResolutionItemResult>> ResolveStartupConflictsAsync(IEnumerable<StartupConflictItem> items)
    {
        var list = items.ToList();
        return Task.Run(() =>
        {
            var results = new List<ConflictResolutionItemResult>(list.Count);
            foreach (var item in list)
            {
                results.Add(ResolveSingleConflict(item));
            }
            return results;
        });
    }

    private static ConflictResolutionItemResult ResolveSingleConflict(StartupConflictItem item)
    {
        try
        {
            if (item.Kind is ConflictKind.BypassService or ConflictKind.OrphanDriver)
            {
                bool isExternalZapret = item.Kind == ConflictKind.BypassService &&
                                        item.TargetName.Equals("zapret", StringComparison.OrdinalIgnoreCase);

                Win32ServiceManager.RemoveWin32Service(item.TargetName);
                ZapretService.ExecuteCommand("sc.exe", $"stop {item.TargetName}");
                ZapretService.ExecuteCommand("sc.exe", $"delete {item.TargetName}");

                if (isExternalZapret)
                {
                    ZapretService.KillAllWinwsProcesses();
                }

                bool stillRunning = false;
                bool stillInstalled = false;
                for (int i = 0; i < 20; i++)
                {
                    string st = Win32ServiceManager.GetServiceStatusName(item.TargetName);
                    stillRunning = IsServiceActiveState(st);
                    stillInstalled = Win32ServiceManager.IsServiceInstalled(item.TargetName);
                    if (!stillRunning && (item.Kind == ConflictKind.OrphanDriver || !stillInstalled))
                        break;
                    System.Threading.Thread.Sleep(200);
                }

                if (stillRunning || (item.Kind == ConflictKind.BypassService && stillInstalled))
                {
                    string msg = stillRunning
                        ? LocalizationService.T("Служба или драйвер продолжает работать.", "Service or driver is still running.")
                        : LocalizationService.T("Служба всё ещё зарегистрирована (помечена к удалению или защищена).", "Service is still registered (pending deletion or protected).");
                    string hint = item.Kind == ConflictKind.OrphanDriver
                        ? LocalizationService.T("Закройте программы, использующие WinDivert (другой zapret, GoodbyeDPI, VPN), или перезагрузите ПК.", "Close apps holding WinDivert (another zapret, GoodbyeDPI, VPN) or reboot Windows.")
                        : LocalizationService.T($"Остановите и удалите '{item.TargetName}' вручную через services.msc или консоль администратора: sc stop {item.TargetName} && sc delete {item.TargetName}.", $"Stop and delete '{item.TargetName}' manually via services.msc or admin terminal: sc stop {item.TargetName} && sc delete {item.TargetName}.");
                    return new ConflictResolutionItemResult(item, false, msg, hint);
                }

                return new ConflictResolutionItemResult(item, true, LocalizationService.T("Остановлено и удалено.", "Stopped and removed."), "");
            }

            if (item.Kind is ConflictKind.VendorService or ConflictKind.VpnService)
            {
                bool stopCallOk = Win32ServiceManager.StopWin32Service(item.TargetName);
                if (!stopCallOk)
                {
                    ZapretService.ExecuteCommand("sc.exe", $"stop {item.TargetName}");
                }

                bool stillRunning = false;
                for (int i = 0; i < 25; i++)
                {
                    string st = Win32ServiceManager.GetServiceStatusName(item.TargetName);
                    stillRunning = IsServiceActiveState(st);
                    if (!stillRunning) break;
                    System.Threading.Thread.Sleep(200);
                }

                if (stillRunning)
                {
                    string hint = item.TargetName.Equals("AdguardSvc", StringComparison.OrdinalIgnoreCase)
                        ? LocalizationService.T("Закройте AdGuard из трея или приостановите защиту в его настройках.", "Exit AdGuard from the system tray or pause protection in AdGuard settings.")
                        : item.Kind == ConflictKind.VpnService
                            ? LocalizationService.T("Отключите VPN в его приложении или остановите службу вручную в services.msc.", "Disconnect the VPN in its client or stop the service manually in services.msc.")
                            : LocalizationService.T($"Остановите службу '{item.TargetName}' вручную в services.msc (возможна самозащита или зависимость).", $"Stop '{item.TargetName}' manually in services.msc (self-protection or dependency may block stopping).");
                    return new ConflictResolutionItemResult(
                        item,
                        false,
                        LocalizationService.T("Не удалось остановить службу автоматически.", "Could not stop service automatically."),
                        hint);
                }

                return new ConflictResolutionItemResult(item, true, LocalizationService.T("Служба остановлена.", "Service stopped."), "");
            }

            if (item.Kind == ConflictKind.ExternalProcess)
            {
                int? localWinwsPid = ZapretService.ActiveProcessId;
                var targets = item.ProcessIds.Length > 0
                    ? item.ProcessIds
                    : Process.GetProcessesByName(item.TargetName).Select(p => { using (p) return p.Id; }).ToArray();

                foreach (var pid in targets)
                {
                    if (localWinwsPid.HasValue && pid == localWinwsPid.Value) continue;
                    try
                    {
                        using var proc = Process.GetProcessById(pid);
                        if (!proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                            try { proc.WaitForExit(3000); }
                            catch (Exception ex) { AppLogger.Debug("SystemDiagnostics", $"WaitForExit failed for {item.TargetName}", ex); }
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("SystemDiagnostics", $"Не удалось завершить конфликтующий процесс {item.TargetName}", ex);
                    }
                }

                bool stillAlive = false;
                try
                {
                    foreach (var proc in Process.GetProcessesByName(item.TargetName))
                    {
                        using (proc)
                        {
                            try
                            {
                                if (!proc.HasExited && (!localWinwsPid.HasValue || proc.Id != localWinwsPid.Value))
                                {
                                    stillAlive = true;
                                    break;
                                }
                            }
                            catch (Exception ex)
                            {
                                AppLogger.Debug("SystemDiagnostics", $"Не удалось проверить активность процесса {item.TargetName}", ex);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("SystemDiagnostics", $"Не удалось перепроверить процессы {item.TargetName}", ex);
                }

                if (stillAlive)
                {
                    string hint = LocalizationService.T(
                        $"Закройте '{item.DisplayName}' вручную через трей или Диспетчер задач.",
                        $"Close '{item.DisplayName}' manually from the system tray or Task Manager.");
                    return new ConflictResolutionItemResult(
                        item,
                        false,
                        LocalizationService.T("Процесс продолжает работать (возможна самозащита или автоперезапуск).", "Process is still running (self-protection or auto-restart)."),
                        hint);
                }

                return new ConflictResolutionItemResult(item, true, LocalizationService.T("Процесс завершён.", "Process terminated."), "");
            }

            return new ConflictResolutionItemResult(item, false, LocalizationService.T("Неизвестный тип конфликта.", "Unknown conflict type."), "");
        }
        catch (Exception ex)
        {
            return new ConflictResolutionItemResult(
                item,
                false,
                ex.Message,
                LocalizationService.T("Закройте или остановите этот элемент вручную.", "Close or stop this item manually."));
        }
    }

    public static async Task<(List<SystemCheckItem> Checks, List<string> Logs)> RunAllChecksAsync()
    {
        return await Task.Run(async () =>
        {
            var checks = new List<SystemCheckItem>();
            var logs = new List<string>();
            var root = ZapretService.FindZapretRoot();

            ServiceController[] allServices = Array.Empty<ServiceController>();
            try { allServices = ServiceController.GetServices(); }
            catch (Exception ex) { AppLogger.Warn("SystemDiagnostics", "Не удалось перечислить службы Windows при системной проверке", ex); }

            // 1. Zapret root & winws2.exe / lua
            var winws2Path = Path.Combine(root, "bin", "winws2.exe");
            var luaDir = Path.Combine(root, "lua");
            bool hasCore = File.Exists(winws2Path) && Directory.Exists(luaDir);
            checks.Add(new SystemCheckItem(
                "zapret_core",
                LocalizationService.T("Файлы ядра zapret2 (winws2.exe + lua)", "zapret2 core files (winws2.exe + lua)"),
                hasCore ? SystemCheckStatus.Pass : SystemCheckStatus.Fail,
                hasCore ? LocalizationService.T("Установлено", "Installed") : LocalizationService.T("Не найдено", "Not found"),
                hasCore ? LocalizationService.T($"Каталог: {root}", $"Directory: {root}") : LocalizationService.T($"Не найден winws2.exe или lua в {root}", $"winws2.exe or lua missing in {root}")));
            logs.Add(hasCore ? $"[PASS] winws2.exe + lua: {root}" : $"[FAIL] winws2.exe / lua missing in {root}");

            // 2. Cyrillic characters in path
            bool hasCyrillic = Regex.IsMatch(root, @"[\u0430-\u044F\u0410-\u042F\u0451\u0401]");
            checks.Add(new SystemCheckItem(
                "cyrillic_path",
                LocalizationService.T("Проверка пути на кириллицу", "Non-ASCII / Cyrillic path check"),
                hasCyrillic ? SystemCheckStatus.Warn : SystemCheckStatus.Pass,
                hasCyrillic ? LocalizationService.T("Есть кириллица", "Cyrillic chars") : LocalizationService.T("Путь чист", "Clean path"),
                hasCyrillic
                    ? LocalizationService.T($"Путь '{root}' содержит кириллицу — рекомендуется перенести в папку без кириллицы.", $"Path '{root}' contains Cyrillic characters — consider moving to an ASCII-only folder.")
                    : LocalizationService.T("Путь не содержит кириллических символов.", "Path contains no Cyrillic characters.")));
            logs.Add(hasCyrillic ? $"[WARN] Cyrillic path: {root}" : "[PASS] Path check passed.");

            // 3. OneDrive folder check (personal, consumer, work/school — Flowseal d3c6c47 parity)
            bool inOneDrive = IsPathInsideOneDrive(
                root,
                Environment.GetEnvironmentVariable("OneDrive"),
                Environment.GetEnvironmentVariable("OneDriveConsumer"),
                Environment.GetEnvironmentVariable("OneDriveCommercial"));
            checks.Add(new SystemCheckItem(
                "onedrive",
                LocalizationService.T("Расположение вне папки OneDrive", "Outside OneDrive folder"),
                inOneDrive ? SystemCheckStatus.Fail : SystemCheckStatus.Pass,
                inOneDrive ? LocalizationService.T("Внутри OneDrive", "Inside OneDrive") : LocalizationService.T("Ок", "OK"),
                inOneDrive
                    ? LocalizationService.T("Zapret расположен внутри OneDrive, что может нарушать загрузку драйвера.", "Zapret is inside OneDrive, which may interfere with driver loading.")
                    : LocalizationService.T("Папка zapret не находится в OneDrive.", "zapret folder is not inside OneDrive.")));
            logs.Add(inOneDrive ? "[FAIL] Zapret is inside OneDrive." : "[PASS] OneDrive check passed.");

            // 4. WinDivert64.sys presence
            var binDir = Path.Combine(root, "bin");
            bool hasSys = Directory.Exists(binDir) && Directory.GetFiles(binDir, "*.sys").Length > 0;
            checks.Add(new SystemCheckItem(
                "windivert_sys",
                LocalizationService.T("Файл драйвера WinDivert64.sys", "WinDivert64.sys driver file"),
                hasSys ? SystemCheckStatus.Pass : SystemCheckStatus.Fail,
                hasSys ? LocalizationService.T("Найден", "Found") : LocalizationService.T("Отсутствует", "Missing"),
                hasSys
                    ? LocalizationService.T("Драйвер перехвата пакетов присутствует в папке bin.", "Packet capture driver is present in bin folder.")
                    : LocalizationService.T("Файл *.sys не найден в папке bin (возможно заблокирован антивирусом).", "*.sys driver file not found in bin (possibly quarantined by antivirus).")));
            logs.Add(hasSys ? "[PASS] WinDivert64.sys found." : "[FAIL] WinDivert64.sys missing in bin.");

            // 5. Base Filtering Engine (BFE)
            bool bfeRunning = Win32ServiceManager.GetServiceStatusName("BFE") == "RUNNING";
            checks.Add(new SystemCheckItem(
                "bfe",
                LocalizationService.T("Служба базовой фильтрации (BFE)", "Base Filtering Engine (BFE)"),
                bfeRunning ? SystemCheckStatus.Pass : SystemCheckStatus.Fail,
                bfeRunning ? LocalizationService.T("Запущена", "Running") : LocalizationService.T("Отключена", "Stopped"),
                bfeRunning
                    ? LocalizationService.T("BFE активна и готова к работе с WinDivert.", "BFE is active and ready for WinDivert.")
                    : LocalizationService.T("Служба BFE не запущена — запуск WinDivert невозможен.", "BFE service is not running — WinDivert cannot start.")));
            logs.Add(bfeRunning ? "[PASS] Base Filtering Engine (BFE) active." : "[FAIL] Base Filtering Engine is not running.");

            // 6. System Proxy check
            bool proxyEnabled = false;
            string proxyServer = "";
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
                if (key != null)
                {
                    var val = key.GetValue("ProxyEnable");
                    proxyEnabled = val != null && Convert.ToInt32(val) == 1;
                    proxyServer = key.GetValue("ProxyServer")?.ToString() ?? "";
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SystemDiagnostics", "Не удалось прочитать настройки системного прокси Windows", ex);
            }
            checks.Add(new SystemCheckItem(
                "system_proxy",
                LocalizationService.T("Системный прокси-сервер Windows", "Windows system proxy"),
                proxyEnabled ? SystemCheckStatus.Warn : SystemCheckStatus.Pass,
                proxyEnabled ? LocalizationService.T("Включен", "Enabled") : LocalizationService.T("Отключен", "Disabled"),
                proxyEnabled
                    ? LocalizationService.T($"Активен системный прокси: {proxyServer}. Убедитесь, что он не перехватывает трафик ошибочно.", $"System proxy enabled: {proxyServer}. Verify it does not intercept traffic unexpectedly.")
                    : LocalizationService.T("Системный прокси не используется.", "System proxy is disabled.")));
            logs.Add(proxyEnabled ? $"[WARN] System proxy enabled: {proxyServer}" : "[PASS] System proxy disabled.");

            // 7. TCP Timestamps
            bool timestampsEnabled = CheckTcpTimestamps();
            checks.Add(new SystemCheckItem(
                "tcp_timestamps",
                LocalizationService.T("Метки времени TCP (Timestamps)", "TCP Timestamps"),
                timestampsEnabled ? SystemCheckStatus.Pass : SystemCheckStatus.Warn,
                timestampsEnabled ? LocalizationService.T("Включены", "Enabled") : LocalizationService.T("Отключены", "Disabled"),
                timestampsEnabled
                    ? LocalizationService.T("TCP timestamps активны в сетевом стеке Windows.", "TCP timestamps are enabled in Windows TCP stack.")
                    : LocalizationService.T("TCP timestamps отключены. Нажмите «Устранить конфликты и драйвер» для включения.", "TCP timestamps disabled. Click 'Fix conflicts and driver' to enable.")));
            logs.Add(timestampsEnabled ? "[PASS] TCP timestamps enabled." : "[WARN] TCP timestamps disabled.");

            // 8. AdGuard (AdguardSvc.exe)
            bool adguardFound = Process.GetProcessesByName("AdguardSvc").Length > 0;
            checks.Add(new SystemCheckItem(
                "adguard",
                "AdGuard (AdguardSvc.exe)",
                adguardFound ? SystemCheckStatus.Fail : SystemCheckStatus.Pass,
                adguardFound ? LocalizationService.T("Обнаружен", "Detected") : LocalizationService.T("Не обнаружен", "Clear"),
                adguardFound
                    ? LocalizationService.T("Процесс AdguardSvc.exe может вызывать сбои Discord и WinDivert.", "AdguardSvc.exe may interfere with Discord and WinDivert.")
                    : LocalizationService.T("Конфликтующий процесс AdGuard не найден.", "No conflicting AdGuard process detected.")));
            logs.Add(adguardFound ? "[FAIL] AdguardSvc.exe detected." : "[PASS] AdGuard check passed.");

            // 9. Killer network services
            var killerServices = FindServicesMatching(allServices, name => name.Contains("Killer", StringComparison.OrdinalIgnoreCase));
            checks.Add(new SystemCheckItem(
                "killer",
                LocalizationService.T("Службы Killer Network", "Killer Network services"),
                killerServices.Count > 0 ? SystemCheckStatus.Fail : SystemCheckStatus.Pass,
                killerServices.Count > 0 ? LocalizationService.T("Конфликт", "Conflict") : LocalizationService.T("Чисто", "Clear"),
                killerServices.Count > 0
                    ? LocalizationService.T($"Обнаружены службы: {string.Join(", ", killerServices)}.", $"Detected services: {string.Join(", ", killerServices)}.")
                    : LocalizationService.T("Конфликтующие службы Killer не найдены.", "No conflicting Killer services found.")));
            logs.Add(killerServices.Count > 0 ? $"[FAIL] Killer services: {string.Join(", ", killerServices)}" : "[PASS] Killer check passed.");

            // 10. Intel Connectivity Network Service
            var intelServices = FindServicesMatching(allServices, name =>
                name.Contains("Intel", StringComparison.OrdinalIgnoreCase) &&
                name.Contains("Connectivity", StringComparison.OrdinalIgnoreCase) &&
                name.Contains("Network", StringComparison.OrdinalIgnoreCase));
            checks.Add(new SystemCheckItem(
                "intel_connectivity",
                "Intel Connectivity Network Service",
                intelServices.Count > 0 ? SystemCheckStatus.Fail : SystemCheckStatus.Pass,
                intelServices.Count > 0 ? LocalizationService.T("Конфликт", "Conflict") : LocalizationService.T("Чисто", "Clear"),
                intelServices.Count > 0
                    ? LocalizationService.T($"Обнаружены службы: {string.Join(", ", intelServices)}.", $"Detected services: {string.Join(", ", intelServices)}.")
                    : LocalizationService.T("Конфликтующие службы Intel Connectivity не найдены.", "No conflicting Intel Connectivity services found.")));
            logs.Add(intelServices.Count > 0 ? $"[FAIL] Intel Connectivity services: {string.Join(", ", intelServices)}" : "[PASS] Intel Connectivity check passed.");

            // 11. Check Point (TracSrvWrapper, EPWD)
            var checkpointServices = new[] { "TracSrvWrapper", "EPWD" }
                .Where(Win32ServiceManager.IsServiceInstalled)
                .ToList();
            checks.Add(new SystemCheckItem(
                "checkpoint",
                "Check Point (TracSrvWrapper / EPWD)",
                checkpointServices.Count > 0 ? SystemCheckStatus.Fail : SystemCheckStatus.Pass,
                checkpointServices.Count > 0 ? LocalizationService.T("Конфликт", "Conflict") : LocalizationService.T("Чисто", "Clear"),
                checkpointServices.Count > 0
                    ? LocalizationService.T($"Обнаружены службы Check Point: {string.Join(", ", checkpointServices)}.", $"Check Point services found: {string.Join(", ", checkpointServices)}.")
                    : LocalizationService.T("Службы Check Point не обнаружены.", "No Check Point services detected.")));
            logs.Add(checkpointServices.Count > 0 ? $"[FAIL] Check Point services: {string.Join(", ", checkpointServices)}" : "[PASS] Check Point check passed.");

            // 12. SmartByte
            var smartByteServices = FindServicesMatching(allServices, name => name.Contains("SmartByte", StringComparison.OrdinalIgnoreCase));
            checks.Add(new SystemCheckItem(
                "smartbyte",
                LocalizationService.T("Службы SmartByte", "SmartByte services"),
                smartByteServices.Count > 0 ? SystemCheckStatus.Fail : SystemCheckStatus.Pass,
                smartByteServices.Count > 0 ? LocalizationService.T("Конфликт", "Conflict") : LocalizationService.T("Чисто", "Clear"),
                smartByteServices.Count > 0
                    ? LocalizationService.T($"Обнаружены службы: {string.Join(", ", smartByteServices)}.", $"Detected services: {string.Join(", ", smartByteServices)}.")
                    : LocalizationService.T("Службы SmartByte не обнаружены.", "No SmartByte services found.")));
            logs.Add(smartByteServices.Count > 0 ? $"[FAIL] SmartByte services: {string.Join(", ", smartByteServices)}" : "[PASS] SmartByte check passed.");

            // 13. VPN services (VPN / HappService)
            var vpnServices = FindServicesMatching(allServices, name =>
                name.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("HappService", StringComparison.OrdinalIgnoreCase));
            checks.Add(new SystemCheckItem(
                "vpn_services",
                LocalizationService.T("Сторонние VPN-службы", "Third-party VPN services"),
                vpnServices.Count > 0 ? SystemCheckStatus.Warn : SystemCheckStatus.Pass,
                vpnServices.Count > 0 ? LocalizationService.T($"Найдено ({vpnServices.Count})", $"Found ({vpnServices.Count})") : LocalizationService.T("Не найдено", "None"),
                vpnServices.Count > 0
                    ? LocalizationService.T($"Найдены службы VPN: {string.Join(", ", vpnServices)}. Некоторые VPN конфликтуют с zapret.", $"VPN services detected: {string.Join(", ", vpnServices)}. Some VPNs conflict with zapret.")
                    : LocalizationService.T("Конфликтующие службы VPN не найдены.", "No conflicting VPN services found.")));
            logs.Add(vpnServices.Count > 0 ? $"[WARN] VPN services: {string.Join(", ", vpnServices)}" : "[PASS] VPN services check passed.");

            // 14. Secure DNS (per-adapter DoH verification)
            var dnsAdapter = DnsProbeService.InspectSelectedOrPrimaryAdapter();
            if (dnsAdapter == null)
            {
                checks.Add(new SystemCheckItem(
                    "secure_dns",
                    LocalizationService.T("Шифрованный DNS (DoH в Windows)", "Encrypted DNS (Windows DoH)"),
                    SystemCheckStatus.Warn,
                    LocalizationService.T("Адаптер не найден", "No adapter"),
                    LocalizationService.T(
                        "Активный физический сетевой адаптер не обнаружен. Выберите адаптер в разделе «Настройки -> DNS и DoH».",
                        "No active physical network adapter found. Select an adapter in Settings -> DNS & DoH.")));
                logs.Add("[WARN] Windows DoH check: no active physical adapter found.");
            }
            else
            {
                var dohStatus = dnsAdapter.DohStatus;
                SystemCheckStatus dohCheckStatus = dohStatus.State == AdapterDohVerificationState.Active
                    ? SystemCheckStatus.Pass
                    : SystemCheckStatus.Warn;
                string dohSummary = dohStatus.State switch
                {
                    AdapterDohVerificationState.Active => LocalizationService.T("Активен", "Active"),
                    AdapterDohVerificationState.Partial => LocalizationService.T("Частично", "Partial"),
                    _ => LocalizationService.T("Не настроен", "Not set")
                };
                string dohDetail = LocalizationService.T(
                    $"Адаптер «{dnsAdapter.Name}» • IPv4: {dnsAdapter.FormatIpv4Summary()} • {dohStatus.Summary}",
                    $"Adapter \"{dnsAdapter.Name}\" • IPv4: {dnsAdapter.FormatIpv4Summary()} • {dohStatus.Summary}");
                checks.Add(new SystemCheckItem(
                    "secure_dns",
                    LocalizationService.T("Шифрованный DNS (DoH в Windows)", "Encrypted DNS (Windows DoH)"),
                    dohCheckStatus,
                    dohSummary,
                    dohDetail));
                logs.Add(dohCheckStatus == SystemCheckStatus.Pass
                    ? $"[PASS] Windows DoH verified on '{dnsAdapter.Name}' ({dnsAdapter.InterfaceGuid}): {dohStatus.Summary}"
                    : $"[WARN] Windows DoH on '{dnsAdapter.Name}' ({dnsAdapter.InterfaceGuid}): {dohStatus.Summary}");
            }

            // 14b. Live DNS hijacking / NXDOMAIN spoofing probe (UDP/53 -> NSDI + TCP/53 + DoH reachability)
            try
            {
                var dnsReport = await DnsProbeService.ProbeAsync();
                logs.AddRange(dnsReport.Logs);

                var reachableDoh = dnsReport.DohResults
                    .Where(d => d.IsReachable)
                    .Select(d => d.Provider.Hostname)
                    .ToList();
                string dohHint = reachableDoh.Count > 0
                    ? LocalizationService.T($"Доступные DoH: {string.Join(", ", reachableDoh)}.", $"Reachable DoH: {string.Join(", ", reachableDoh)}.")
                    : LocalizationService.T("Ни один проверенный DoH не ответил (запустите winws2.exe или используйте туннель/VPN).", "No tested DoH endpoint responded (start winws2.exe or use a VPN/tunnel).");

                bool tcpWorked = dnsReport.TcpFallbackResults.Any(r =>
                    r.ReceivedResponse && r.RCode == 0 && r.Addresses.Count > 0 && r.Addresses.All(ip => !DnsProbeService.IsBogusOrStubIp(ip)));
                string tcpNote = tcpWorked
                    ? LocalizationService.T(" TCP/53 ответил без подмены.", " TCP/53 answered cleanly.")
                    : "";

                (SystemCheckStatus dnsStatus, string dnsSummary, string dnsDetail) = dnsReport.Verdict switch
                {
                    DnsSpoofVerdict.SpoofedNxdomain => (
                        SystemCheckStatus.Fail,
                        LocalizationService.T("Подмена NXDOMAIN", "NXDOMAIN spoofing"),
                        LocalizationService.T(
                            $"Перехват UDP/53: {string.Join(", ", dnsReport.UdpResults.Where(r => r.IsNxdomain).Select(r => r.Domain))} -> NXDOMAIN (НСДИ/ТСПУ).{tcpNote} {dohHint}",
                            $"UDP/53 hijack: {string.Join(", ", dnsReport.UdpResults.Where(r => r.IsNxdomain).Select(r => r.Domain))} -> NXDOMAIN.{tcpNote} {dohHint}")),
                    DnsSpoofVerdict.SpoofedBogusIp => (
                        SystemCheckStatus.Fail,
                        LocalizationService.T("Подмена IP", "IP spoofing"),
                        LocalizationService.T(
                            $"UDP/53 вернул подменённый локальный/служебный IP.{tcpNote} {dohHint}",
                            $"UDP/53 returned a spoofed local/stub IP.{tcpNote} {dohHint}")),
                    DnsSpoofVerdict.EmptyAnswer => (
                        SystemCheckStatus.Warn,
                        LocalizationService.T("Пустой ответ", "Empty answer"),
                        LocalizationService.T(
                            $"UDP/53 вернул пустой ответ (возможна фильтрация DNS).{tcpNote} {dohHint}",
                            $"UDP/53 returned an empty answer (possible DNS filtering).{tcpNote} {dohHint}")),
                    DnsSpoofVerdict.AuthoritativeFlagOnly => (
                        SystemCheckStatus.Warn,
                        LocalizationService.T("Признаки перехвата", "Intercept sign"),
                        LocalizationService.T(
                            $"Публичный UDP/53 ответил с флагом AA=1 (возможен прозрачный прокси DNS). {dohHint}",
                            $"Public UDP/53 replied with AA=1 flag (possible transparent DNS proxy). {dohHint}")),
                    DnsSpoofVerdict.UdpBlockedOrTimeout => (
                        SystemCheckStatus.Warn,
                        LocalizationService.T("Нет ответа UDP/53", "No UDP/53 reply"),
                        LocalizationService.T(
                            $"Открытый UDP/53 не ответил (блокировка порта 53 или нет сети).{tcpNote} {dohHint}",
                            $"Plain UDP/53 did not respond (port 53 blocked or offline).{tcpNote} {dohHint}")),
                    _ => (
                        SystemCheckStatus.Pass,
                        LocalizationService.T("Подмены нет", "Clean"),
                        LocalizationService.T(
                            $"Открытый UDP/53 вернул корректные IP для youtube.com и discord.com. {dohHint}",
                            $"Plain UDP/53 returned valid IPs for youtube.com and discord.com. {dohHint}"))
                };

                checks.Add(new SystemCheckItem(
                    "dns_nxdomain_spoof",
                    LocalizationService.T("Подмена DNS (UDP/53 / NXDOMAIN)", "DNS spoofing (UDP/53 / NXDOMAIN)"),
                    dnsStatus,
                    dnsSummary,
                    dnsDetail));
                logs.Add(dnsStatus == SystemCheckStatus.Pass
                    ? "[PASS] UDP/53 DNS spoofing check passed."
                    : $"[{(dnsStatus == SystemCheckStatus.Fail ? "FAIL" : "WARN")}] {dnsDetail}");
            }
            catch (Exception ex)
            {
                checks.Add(new SystemCheckItem(
                    "dns_nxdomain_spoof",
                    LocalizationService.T("Подмена DNS (UDP/53 / NXDOMAIN)", "DNS spoofing (UDP/53 / NXDOMAIN)"),
                    SystemCheckStatus.Warn,
                    LocalizationService.T("Ошибка проверки", "Probe failed"),
                    LocalizationService.T($"Не удалось выполнить DNS-проверку: {ex.Message}", $"Could not run DNS probe: {ex.Message}")));
                logs.Add($"[WARN] DNS probe error: {ex.Message}");
            }

            // 15. Hosts file check (youtube.com / youtu.be)
            bool hostsConflict = false;
            string hostsDetail = LocalizationService.T(
                "Файл hosts не содержит конфликтующих записей YouTube.",
                "hosts file contains no conflicting YouTube entries.");
            try
            {
                var hostsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");
                if (File.Exists(hostsFile))
                {
                    var content = File.ReadAllText(hostsFile);
                    if (content.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                        content.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
                    {
                        hostsConflict = true;
                        hostsDetail = LocalizationService.T(
                            "В hosts найдены записи youtube.com или youtu.be, которые могут блокировать доступ к YouTube.",
                            "youtube.com or youtu.be entries found in hosts; this can break YouTube access.");
                    }
                }
            }
            catch (Exception ex)
            {
                hostsDetail = LocalizationService.T($"Не удалось прочитать hosts: {ex.Message}", $"Could not read hosts: {ex.Message}");
            }
            checks.Add(new SystemCheckItem(
                "hosts_file",
                LocalizationService.T("Системный файл hosts (YouTube)", "System hosts file (YouTube)"),
                hostsConflict ? SystemCheckStatus.Warn : SystemCheckStatus.Pass,
                hostsConflict ? LocalizationService.T("Есть записи", "Has entries") : LocalizationService.T("Чист", "Clean"),
                hostsDetail));
            logs.Add(hostsConflict ? $"[WARN] {hostsDetail}" : "[PASS] hosts check passed.");

            // 16. WinDivert orphan, dual zapret instance, & conflicting bypass services
            bool localWinwsActive = ZapretService.IsRunning;
            bool winwsActive = Process.GetProcessesByName("winws2").Length > 0 || Process.GetProcessesByName("winws").Length > 0;
            string zapretSvcState = Win32ServiceManager.GetServiceStatusName("zapret");
            bool dualZapretConflict = localWinwsActive && string.Equals(zapretSvcState, "RUNNING", StringComparison.OrdinalIgnoreCase);
            string wdState = Win32ServiceManager.GetServiceStatusName("WinDivert");
            string wd14State = Win32ServiceManager.GetServiceStatusName("WinDivert14");
            bool wdOrphan = !winwsActive && (wdState is "RUNNING" or "STOP_PENDING" || wd14State is "RUNNING" or "STOP_PENDING");
            var bypassConflicts = ConflictingBypassServices.Where(Win32ServiceManager.IsServiceInstalled).ToList();

            SystemCheckStatus conflictStatus = (wdOrphan || dualZapretConflict || bypassConflicts.Count > 0)
                ? SystemCheckStatus.Fail
                : SystemCheckStatus.Pass;
            string conflictSummary = (wdOrphan || dualZapretConflict || bypassConflicts.Count > 0)
                ? LocalizationService.T("Обнаружен конфликт", "Conflict detected")
                : LocalizationService.T("Чисто", "Clear");
            var conflictDetails = new List<string>();
            if (dualZapretConflict)
                conflictDetails.Add(LocalizationService.T("Одновременно запущены служба zapret и локальный процесс winws2.exe", "Both zapret Windows service and local winws2.exe are running"));
            if (wdOrphan)
                conflictDetails.Add(LocalizationService.T($"WinDivert активен ({wdState}) без запущенного winws2.exe", $"WinDivert active ({wdState}) without running winws2.exe"));
            if (bypassConflicts.Count > 0)
                conflictDetails.Add(LocalizationService.T($"Конфликтующие службы: {string.Join(", ", bypassConflicts)}", $"Conflicting services: {string.Join(", ", bypassConflicts)}"));
            string conflictDetailText = conflictDetails.Count > 0
                ? string.Join("; ", conflictDetails)
                : LocalizationService.T("Зависших драйверов WinDivert и конфликтующих служб обхода не обнаружено.", "No orphan WinDivert drivers or conflicting bypass services detected.");

            checks.Add(new SystemCheckItem(
                "windivert_conflicts",
                LocalizationService.T("Драйвер WinDivert и сторонние обходы", "WinDivert driver & third-party bypasses"),
                conflictStatus,
                conflictSummary,
                conflictDetailText));
            logs.Add(conflictStatus == SystemCheckStatus.Pass ? "[PASS] No WinDivert conflicts detected." : $"[FAIL] {conflictDetailText}");

            var uwpReport = UnigramLoopbackService.Inspect();
            if (uwpReport.HasUnigram)
            {
                bool uwpOk = uwpReport.AllExempt;
                string blockedNames = string.Join(", ", uwpReport.Packages.Where(p => !p.Exempt).Select(p => p.PackageFamily));
                checks.Add(new SystemCheckItem(
                    "unigram_loopback",
                    LocalizationService.T("Пакет Unigram (UWP)", "Unigram package (UWP)"),
                    uwpOk ? SystemCheckStatus.Pass : SystemCheckStatus.Warn,
                    uwpOk ? LocalizationService.T("Доступ разрешён", "Loopback OK") : LocalizationService.T("Заблокирован AppContainer", "Blocked by AppContainer"),
                    uwpOk
                        ? LocalizationService.T($"Исключение AppContainer LoopbackExempt активно для Unigram ({uwpReport.Packages.Count}).", $"Windows AppContainer LoopbackExempt active for Unigram ({uwpReport.Packages.Count}).")
                        : LocalizationService.T($"Windows AppContainer блокирует локальный прокси для Unigram ({blockedNames}). Нажмите «Устранить конфликты и драйвер».", $"Windows AppContainer blocks local proxy for Unigram ({blockedNames}). Click Fix Conflicts below.")));
                logs.Add(uwpOk
                    ? $"[PASS] Unigram UWP LoopbackExempt enabled ({uwpReport.Packages.Count})."
                    : $"[WARN] Unigram UWP blocked by AppContainer: {blockedNames}");
            }

            return (checks, logs);
        });
    }

    public static Task<List<string>> FixConflictsAsync()
    {
        return Task.Run(() =>
        {
            var logs = new List<string>();

            // Enable TCP timestamps if missing
            if (!CheckTcpTimestamps())
            {
                ZapretService.EnableTcpTimestamps();
                logs.Add("[FIX] TCP Timestamps включены.");
            }

            // Remove conflicting bypass services (Flowseal v2.0.0 list)
            foreach (var svc in ConflictingBypassServices)
            {
                if (Win32ServiceManager.IsServiceInstalled(svc))
                {
                    bool removed = Win32ServiceManager.RemoveWin32Service(svc);
                    if (!removed)
                    {
                        ZapretService.ExecuteCommand("sc.exe", $"stop {svc}");
                        ZapretService.ExecuteCommand("sc.exe", $"delete {svc}");
                    }
                    logs.Add($"[FIX] Служба '{svc}' остановлена и удалена.");
                }
            }

            // Remove orphan WinDivert if winws2/winws are not running
            bool winwsActive = Process.GetProcessesByName("winws2").Length > 0 || Process.GetProcessesByName("winws").Length > 0;
            if (!winwsActive)
            {
                foreach (var wd in new[] { "WinDivert", "WinDivert14" })
                {
                    if (Win32ServiceManager.IsServiceInstalled(wd))
                    {
                        Win32ServiceManager.RemoveWin32Service(wd);
                        ZapretService.ExecuteCommand("sc.exe", $"stop {wd}");
                        ZapretService.ExecuteCommand("sc.exe", $"delete {wd}");
                        logs.Add($"[FIX] Драйвер '{wd}' выгружен.");
                    }
                }
            }

            // Grant AppContainer loopback exemption if Unigram UWP is installed and blocked
            var uwpReport = UnigramLoopbackService.Inspect();
            if (uwpReport.NeedsExemption)
            {
                bool fixedUwp = UnigramLoopbackService.EnsureLoopbackExempt(out var uwpDetail);
                logs.Add(fixedUwp ? $"[FIX] {uwpDetail}" : $"[WARN] {uwpDetail}");
            }

            if (logs.Count == 0)
            {
                logs.Add("[INFO] Активных конфликтов для автоматического исправления не найдено.");
            }

            return logs;
        });
    }

    public static Task<List<string>> ClearAllDiscordCachesAsync()
    {
        return Task.Run(() =>
        {
            var logs = new List<string>();
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var targets = new[]
            {
                (Process: "Discord", Name: "Discord", Dir: Path.Combine(appData, "discord")),
                (Process: "DiscordPTB", Name: "Discord PTB", Dir: Path.Combine(appData, "discordptb")),
                (Process: "DiscordCanary", Name: "Discord Canary", Dir: Path.Combine(appData, "discordcanary")),
                (Process: "DiscordDevelopment", Name: "Discord Development", Dir: Path.Combine(appData, "discorddevelopment"))
            };

            bool anyFound = false;
            foreach (var item in targets)
            {
                if (!Directory.Exists(item.Dir)) continue;
                anyFound = true;

                foreach (var proc in Process.GetProcessesByName(item.Process))
                {
                    try
                    {
                        proc.Kill(true);
                        logs.Add($"[INFO] Процесс {item.Name} завершен.");
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("SystemDiagnostics", $"Не удалось завершить процесс Discord ({item.Name})", ex);
                    }
                }

                foreach (var sub in new[] { "Cache", "Code Cache", "GPUCache" })
                {
                    var path = Path.Combine(item.Dir, sub);
                    if (!Directory.Exists(path)) continue;
                    try
                    {
                        Directory.Delete(path, true);
                        logs.Add($"[FIX] Удалено: {item.Name}\\{sub}");
                    }
                    catch (Exception ex)
                    {
                        logs.Add($"[WARN] Не удалось удалить {item.Name}\\{sub}: {ex.Message}");
                    }
                }
            }

            if (!anyFound)
            {
                logs.Add("[INFO] Установки Discord (Stable / PTB / Canary / Development) не найдены.");
            }

            return logs;
        });
    }

    private static List<string> FindServicesMatching(ServiceController[] services, Func<string, bool> predicate)
    {
        var matches = new List<string>();
        foreach (var svc in services)
        {
            try
            {
                if (predicate(svc.ServiceName) || predicate(svc.DisplayName))
                {
                    matches.Add(svc.ServiceName);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("SystemDiagnostics", $"Не удалось проверить совпадение службы {svc.ServiceName}", ex);
            }
        }
        return matches.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static bool IsPathInsideOneDrive(string? path, params string?[] oneDriveRoots)
    {
        if (string.IsNullOrWhiteSpace(path) || oneDriveRoots == null)
            return false;

        string normalizedPath = path.Replace('/', '\\').TrimEnd('\\') + "\\";
        foreach (var rawRoot in oneDriveRoots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
                continue;

            string normalizedRoot = rawRoot.Replace('/', '\\').TrimEnd('\\') + "\\";
            if (normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool CheckTcpTimestamps()
    {
        return ZapretService.AreTcpTimestampsEnabled();
    }

    public static bool CheckWindowsDohEnabled(string? interfaceGuid = null)
    {
        return DnsProbeService.CheckAdapterDohEnabled(interfaceGuid);
    }
}
