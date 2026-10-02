using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RNTRCDigital.Services;

internal static class DurableStorageFile
{
    internal const int MaximumDataLinesPerFile = 5_000;
    private const int MaximumBackupsPerFile = 20;

    public static string GetWritableSegmentPath(
        string basePath,
        bool hasHeader,
        int maximumDataLines = MaximumDataLinesPerFile,
        int requiredDataLines = 1)
    {
        if (maximumDataLines < 1) throw new ArgumentOutOfRangeException(nameof(maximumDataLines));
        if (requiredDataLines < 1 || requiredDataLines > maximumDataLines)
            throw new ArgumentOutOfRangeException(nameof(requiredDataLines));
        for (var part = 1; ; part++)
        {
            var candidate = GetSegmentPath(basePath, part);
            if (File.Exists(GetRecoveryMarkerPath(candidate)))
                continue;
            if (!File.Exists(candidate) ||
                CountDataLines(candidate, hasHeader, maximumDataLines) + requiredDataLines <= maximumDataLines)
                return candidate;
            CreateBackup(candidate, force: false);
        }
    }

    public static void PrepareForAppend(string path)
    {
        if (File.Exists(path) && new FileInfo(path).Length > 0)
            CreateBackup(path, force: false);
    }

    public static void PreserveCurrentVersion(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path)) CreateBackup(path, force: false);
    }

    public static void DeleteWithBackups(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        TryDelete(path);
        TryDelete(GetRecoveryMarkerPath(path));

        var backupDirectory = GetBackupDirectory(path);
        if (!Directory.Exists(backupDirectory)) return;
        try
        {
            foreach (var backup in Directory.EnumerateFiles(
                         backupDirectory,
                         Path.GetFileName(path) + ".*.bak",
                         SearchOption.TopDirectoryOnly))
                TryDelete(backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // O OneDrive pode estar sincronizando; a próxima limpeza repetirá a remoção.
        }
    }

    public static void MarkRecoveryRequired(string path)
    {
        try
        {
            var markerPath = GetRecoveryMarkerPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(markerPath) ?? string.Empty);
            File.WriteAllText(markerPath, DateTime.UtcNow.ToString("O"), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leitura pelo backup continua funcionando mesmo se o marcador não puder ser criado.
        }
    }

    public static bool TryRestoreTextFromBackup(string path, string backupPath)
    {
        try
        {
            WriteTextAtomically(path, File.ReadAllText(backupPath, Encoding.UTF8), new UTF8Encoding(false));
            TryDelete(GetRecoveryMarkerPath(path));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void WriteTextAtomically(string path, string content, Encoding? encoding = null)
    {
        var directory = Path.GetDirectoryName(path) ??
            throw new InvalidOperationException("O diretório do arquivo não foi identificado.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, content, encoding ?? new UTF8Encoding(false));
            if (File.Exists(path) && new FileInfo(path).Length > 0) CreateBackup(path, force: true);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    public static IEnumerable<string> EnumerateRecoveryCandidates(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) yield break;
        if (File.Exists(path)) yield return path;
        var backupDirectory = GetBackupDirectory(path);
        if (!Directory.Exists(backupDirectory)) yield break;
        string[] backups;
        try
        {
            backups = Directory.EnumerateFiles(backupDirectory, Path.GetFileName(path) + ".*.bak")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ThenByDescending(candidate => candidate, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var backup in backups) yield return backup;
    }

    public static IReadOnlyList<string> EnumerateRecoverableFiles(
        string root,
        string searchPattern,
        SearchOption searchOption)
    {
        var files = new HashSet<string>(
            Directory.EnumerateFiles(root, searchPattern, searchOption),
            StringComparer.OrdinalIgnoreCase);
        var extension = Path.GetExtension(searchPattern);
        if (string.IsNullOrWhiteSpace(extension)) return files.ToArray();

        var marker = extension + ".";
        foreach (var backupDirectory in Directory.EnumerateDirectories(root, "Backups", searchOption))
        {
            var activeDirectory = Directory.GetParent(backupDirectory)?.FullName;
            if (string.IsNullOrWhiteSpace(activeDirectory)) continue;
            foreach (var backup in Directory.EnumerateFiles(backupDirectory, "*.bak", SearchOption.TopDirectoryOnly))
            {
                var backupName = Path.GetFileName(backup);
                var markerIndex = backupName.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (markerIndex < 0) continue;
                var activeName = backupName[..(markerIndex + extension.Length)];
                files.Add(Path.Combine(activeDirectory, activeName));
            }
        }
        return files.ToArray();
    }

    private static string GetSegmentPath(string basePath, int part)
    {
        if (part == 1) return basePath;
        var directory = Path.GetDirectoryName(basePath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(basePath);
        return Path.Combine(directory, $"{stem}_parte-{part:000}{Path.GetExtension(basePath)}");
    }

    private static int CountDataLines(string path, bool hasHeader, int maximumDataLines)
    {
        try
        {
            var lines = File.ReadLines(path, Encoding.UTF8).Take(maximumDataLines + 2).Count();
            return Math.Max(0, lines - (hasHeader && lines > 0 ? 1 : 0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return int.MaxValue;
        }
    }

    private static void CreateBackup(string path, bool force)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length == 0) return;
            var backupDirectory = GetBackupDirectory(path);
            Directory.CreateDirectory(backupDirectory);
            var prefix = Path.GetFileName(path) + ".";
            if (!force)
            {
                var todayPrefix = prefix + DateTime.UtcNow.ToString("yyyyMMdd") + "-";
                if (Directory.EnumerateFiles(backupDirectory, todayPrefix + "*.bak").Any()) return;
            }
            var backupPath = Path.Combine(
                backupDirectory,
                $"{prefix}{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.{Guid.NewGuid():N}.bak");
            File.Copy(path, backupPath, overwrite: false);
            PruneBackups(path, backupDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A próxima gravação tenta novamente sem impedir a operação principal.
        }
    }

    private static void PruneBackups(string path, string backupDirectory)
    {
        foreach (var oldBackup in Directory.EnumerateFiles(
                         backupDirectory, Path.GetFileName(path) + ".*.bak")
                     .OrderByDescending(File.GetLastWriteTimeUtc)
                     .ThenByDescending(candidate => candidate, StringComparer.OrdinalIgnoreCase)
                     .Skip(MaximumBackupsPerFile))
            TryDelete(oldBackup);
    }

    private static string GetBackupDirectory(string path) =>
        Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "Backups");

    private static string GetRecoveryMarkerPath(string path) => path + ".recovery-required";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A próxima manutenção tentará novamente.
        }
    }
}
