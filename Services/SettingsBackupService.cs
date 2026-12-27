using System;
using System.IO;
using System.IO.Compression;

namespace ZapretMirrlyGUI.Services;

public sealed record BackupImportResult(
    bool Success,
    bool RestoredSettings,
    int RestoredListsCount,
    string Message);

public static class SettingsBackupService
{
    public static BackupImportResult ImportBackupZip(
        string zipPath,
        string? targetSettingsPathOverride = null,
        string? targetListsDirOverride = null)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return new BackupImportResult(
                false,
                false,
                0,
                LocalizationService.T("Выбранный файл архива не найден.", "Selected archive file was not found."));
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"zapret_import_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            string tempRootFull = Path.GetFullPath(tempDir);
            if (!tempRootFull.EndsWith(Path.DirectorySeparatorChar))
                tempRootFull += Path.DirectorySeparatorChar;

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.FullName))
                        continue;

                    string destinationPath = Path.GetFullPath(Path.Combine(tempDir, entry.FullName));
                    if (!destinationPath.StartsWith(tempRootFull, StringComparison.OrdinalIgnoreCase))
                    {
                        return new BackupImportResult(
                            false,
                            false,
                            0,
                            LocalizationService.T(
                                "Архив содержит недопустимые пути и был отклонён.",
                                "Archive contains invalid paths and was rejected."));
                    }

                    if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\"))
                    {
                        Directory.CreateDirectory(destinationPath);
                        continue;
                    }

                    string? entryParent = Path.GetDirectoryName(destinationPath);
                    if (!string.IsNullOrEmpty(entryParent))
                        Directory.CreateDirectory(entryParent);

                    entry.ExtractToFile(destinationPath, overwrite: true);
                }
            }

            string backupSettingsPath = Path.Combine(tempDir, "settings.json");
            bool hasSettings = File.Exists(backupSettingsPath);

            string backupListsDir = Path.Combine(tempDir, "lists");
            string[] listFiles = Directory.Exists(backupListsDir)
                ? Directory.GetFiles(backupListsDir, "*", SearchOption.TopDirectoryOnly)
                : Array.Empty<string>();

            if (!hasSettings && listFiles.Length == 0)
            {
                ZapretService.Log("[BACKUP WARNING] Импорт отклонён: в архиве нет settings.json и непустой папки lists.");
                return new BackupImportResult(
                    false,
                    false,
                    0,
                    LocalizationService.T(
                        "Архив не содержит настроек (settings.json) или файлов списков (lists).",
                        "Archive does not contain settings (settings.json) or list files (lists)."));
            }

            // Validate settings.json completely before modifying live settings or lists
            if (hasSettings && !SettingsManager.TryValidateSettingsFile(backupSettingsPath, out _, out string validationError))
            {
                ZapretService.Log($"[BACKUP ERROR] Импорт отклонён (невалидный settings.json): {validationError}");
                return new BackupImportResult(
                    false,
                    false,
                    0,
                    LocalizationService.T(
                        $"Импорт отменён: {validationError}",
                        $"Import cancelled: {validationError}"));
            }

            bool restoredSettings = false;
            if (hasSettings)
            {
                if (!SettingsManager.TryReplaceSettingsFromValidatedFile(backupSettingsPath, out string replaceError, targetSettingsPathOverride))
                {
                    ZapretService.Log($"[BACKUP ERROR] Не удалось заменить settings.json при импорте: {replaceError}");
                    return new BackupImportResult(
                        false,
                        false,
                        0,
                        replaceError);
                }
                restoredSettings = true;
            }

            int restoredListsCount = 0;
            if (listFiles.Length > 0)
            {
                string targetLists = targetListsDirOverride ?? ZapretService.FindListsDirectory();
                Directory.CreateDirectory(targetLists);

                foreach (var srcFile in listFiles)
                {
                    string fileName = Path.GetFileName(srcFile);
                    string dstFile = Path.Combine(targetLists, fileName);
                    string tmpDst = Path.Combine(targetLists, $"{fileName}.tmp.{Guid.NewGuid():N}");
                    try
                    {
                        using (var srcStream = new FileStream(srcFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                        using (var dstStream = new FileStream(tmpDst, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            srcStream.CopyTo(dstStream);
                            dstStream.Flush(flushToDisk: true);
                        }

                        SettingsManager.AtomicReplaceFile(tmpDst, dstFile);
                        restoredListsCount++;
                    }
                    catch
                    {
                        try
                        {
                            if (File.Exists(tmpDst))
                                File.Delete(tmpDst);
                        }
                        catch (Exception cleanupEx)
                        {
                            AppLogger.Warn("Backup", $"Не удалось удалить временный файл {tmpDst}", cleanupEx);
                        }
                        throw;
                    }
                }

                if (targetListsDirOverride == null)
                {
                    ListFileHelper.RepairAllListsInDirectory(targetLists);
                }
            }

            string successMessage;
            if (restoredSettings && restoredListsCount > 0)
            {
                successMessage = LocalizationService.T(
                    $"Настройки и списки восстановлены ({restoredListsCount} ф.)",
                    $"Settings and lists restored ({restoredListsCount} files)");
            }
            else if (restoredSettings)
            {
                successMessage = LocalizationService.T(
                    "Настройки восстановлены",
                    "Settings restored");
            }
            else
            {
                successMessage = LocalizationService.T(
                    $"Списки восстановлены ({restoredListsCount} ф.)",
                    $"Lists restored ({restoredListsCount} files)");
            }

            ZapretService.Log($"[BACKUP] {successMessage}");
            return new BackupImportResult(true, restoredSettings, restoredListsCount, successMessage);
        }
        catch (InvalidDataException ex)
        {
            string msg = LocalizationService.T(
                $"Файл не является корректным ZIP-архивом: {ex.Message}",
                $"File is not a valid ZIP archive: {ex.Message}");
            ZapretService.Log($"[BACKUP ERROR] {msg}");
            return new BackupImportResult(false, false, 0, msg);
        }
        catch (Exception ex)
        {
            string msg = LocalizationService.T(
                $"Ошибка восстановления: {ex.Message}",
                $"Restore error: {ex.Message}");
            ZapretService.Log($"[BACKUP ERROR] {msg}");
            return new BackupImportResult(false, false, 0, msg);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Backup", $"Не удалось удалить временную папку импорта {tempDir}", ex);
            }
        }
    }
}
