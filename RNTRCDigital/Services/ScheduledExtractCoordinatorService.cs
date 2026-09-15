using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

internal sealed class ScheduledExtractCoordinatorService
{
    private static readonly TimeSpan PresenceFreshness = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan RegularSlotWindow = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ElectionSyncDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PrioritySpacing = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan SamePrioritySpacing = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan InitialElectionDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RecentExtractCoverageWindow = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SharedCleanupInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan CompletedSlotDetailRetention = TimeSpan.FromHours(2);
    private static readonly TimeSpan AbandonedPresenceRetention = TimeSpan.FromHours(2);
    private static readonly TimeSpan ExpiredOrderMarkerRetention = TimeSpan.FromDays(30);
    private const int ScheduledSlotRetentionDays = 7;
    private static readonly TimeSpan[] DailySlots =
    [
        TimeSpan.FromHours(1),
        TimeSpan.FromHours(11),
        TimeSpan.FromHours(16)
    ];
    private static readonly Regex DiacriticPattern = new("\\p{Mn}+", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HistoryStorageService _historyStorageService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _lastPresenceWriteUtc = DateTime.MinValue;
    private DateTime _lastSharedCleanupUtc = DateTime.MinValue;

    public ScheduledExtractCoordinatorService(HistoryStorageService historyStorageService)
    {
        _historyStorageService = historyStorageService;
    }

    public async Task<ScheduledExtractLease?> TryAcquireDueSlotAsync(
        DateTime now,
        string govUserName,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!await HistoryStorageService.EnsureOneDriveRunningAsync(cancellationToken))
            {
                return null;
            }

            _historyStorageService.RefreshSharedConnection();
            var sharedRoot = _historyStorageService.SharedRoot;
            if (sharedRoot is null)
            {
                return null;
            }

            CleanupSharedControlFilesIfDue(sharedRoot, now.Date, DateTime.UtcNow);
            await WritePresenceIfDueAsync(sharedRoot, govUserName, cancellationToken);
            var scheduledAt = DailySlots
                .Select(slot => now.Date + slot)
                .Where(candidate =>
                    now >= candidate &&
                    (candidate.TimeOfDay == TimeSpan.FromHours(1) ||
                     now - candidate <= RegularSlotWindow))
                .OrderByDescending(candidate => candidate)
                .FirstOrDefault();
            if (scheduledAt == default)
            {
                return null;
            }

            var records = await _historyStorageService.LoadDateAsync(now.Date);
            var slotKey = scheduledAt.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
            var slotRoot = Path.Combine(sharedRoot, "Controle", "Agendamentos", slotKey);
            if (HasSuccessfulCompletionAtOrAfter(sharedRoot, scheduledAt, records))
            {
                return null;
            }

            var coveringExtract = FindSuccessfulExtractCoveringSlot(records, scheduledAt);
            if (coveringExtract is not null)
            {
                MarkSlotCoveredByRecentExtract(slotRoot, slotKey, scheduledAt, coveringExtract);
                return null;
            }

            var ownFailedResults = ReadJsonFiles<ScheduledExtractResult>(
                    Path.Combine(slotRoot, "results"))
                .Where(result =>
                    !result.Succeeded &&
                    string.Equals(
                        result.DeviceId,
                        _historyStorageService.DeviceId,
                        StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(result => result.FinishedAtUtc)
                .ToArray();
            if (ownFailedResults.Length >= 3 ||
                ownFailedResults.FirstOrDefault() is { } lastFailure &&
                DateTime.UtcNow - lastFailure.FinishedAtUtc < FailureRetryDelay)
            {
                return null;
            }

            var sessions = ReadActiveSessions(sharedRoot, DateTime.UtcNow);
            var ownSession = CreatePresence(govUserName);
            if (sessions.All(session =>
                    !string.Equals(session.DeviceId, ownSession.DeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                sessions.Add(ownSession);
            }

            var orderedSessions = sessions
                .OrderBy(GetPriorityGroup)
                .ThenBy(session => NormalizeIdentity(session.GovUserName))
                .ThenBy(session => NormalizeIdentity(session.WindowsUser))
                .ThenBy(session => session.DeviceId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var ownPriority = GetPriorityGroup(ownSession);
            var samePrioritySessions = orderedSessions
                .Where(session => GetPriorityGroup(session) == ownPriority)
                .ToArray();
            var ownRank = Array.FindIndex(
                samePrioritySessions,
                session => string.Equals(
                    session.DeviceId,
                    _historyStorageService.DeviceId,
                    StringComparison.OrdinalIgnoreCase));
            ownRank = Math.Max(0, ownRank);
            var eligibleAt = scheduledAt + InitialElectionDelay +
                TimeSpan.FromTicks(PrioritySpacing.Ticks * ownPriority) +
                TimeSpan.FromTicks(SamePrioritySpacing.Ticks * ownRank) +
                GetStableDeviceElectionOffset(ownSession.DeviceId);
            if (now < eligibleAt)
            {
                return null;
            }

            var activeClaims = ReadActiveClaims(slotRoot, DateTime.UtcNow);
            if (activeClaims.Count > 0)
            {
                return null;
            }

            var claim = new ScheduledExtractClaim(
                Guid.NewGuid().ToString("N"),
                slotKey,
                _historyStorageService.DeviceId,
                Environment.MachineName,
                Environment.UserName,
                govUserName,
                GetPriorityGroup(ownSession),
                DateTime.UtcNow);
            WriteJsonAtomically(
                Path.Combine(slotRoot, "claims", $"{claim.ClaimId}.json"),
                claim);

            await Task.Delay(ElectionSyncDelay, cancellationToken);
            _historyStorageService.RefreshSharedConnection();
            var refreshedRecords = await _historyStorageService.LoadDateAsync(scheduledAt.Date);
            if (HasSuccessfulCompletionAtOrAfter(sharedRoot, scheduledAt, refreshedRecords))
            {
                WriteResult(slotRoot, claim, succeeded: false, "Outro computador concluiu este horário.");
                return null;
            }

            var recentlySentExtract = FindSuccessfulExtractCoveringSlot(
                refreshedRecords,
                scheduledAt,
                DateTime.Now);
            if (recentlySentExtract is not null)
            {
                MarkSlotCoveredByRecentExtract(slotRoot, slotKey, scheduledAt, recentlySentExtract);
                WriteResult(slotRoot, claim, succeeded: false, "Outro extrato já cobriu este horário.");
                return null;
            }

            activeClaims = ReadActiveClaims(slotRoot, DateTime.UtcNow);
            var winner = activeClaims
                .OrderBy(activeClaim => activeClaim.Priority)
                .ThenBy(activeClaim => activeClaim.StartedAtUtc)
                .ThenBy(activeClaim => activeClaim.DeviceId, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (winner is null ||
                !string.Equals(winner.ClaimId, claim.ClaimId, StringComparison.OrdinalIgnoreCase))
            {
                WriteResult(slotRoot, claim, succeeded: false, "A reserva foi cedida a uma conta de maior prioridade.");
                return null;
            }

            var isCatchUp =
                scheduledAt.TimeOfDay == TimeSpan.FromHours(1) &&
                now - scheduledAt > RegularSlotWindow;
            return new ScheduledExtractLease(slotKey, scheduledAt, slotRoot, claim, isCatchUp);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CompleteAsync(
        ScheduledExtractLease lease,
        bool succeeded,
        string message,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            WriteResult(lease.SlotRoot, lease.Claim, succeeded, message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ScheduledExtractPresence>> GetActiveSessionsAsync(
        string govUserName,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _historyStorageService.RefreshSharedConnection();
            var sharedRoot = _historyStorageService.SharedRoot;
            if (sharedRoot is null)
            {
                return [];
            }

            CleanupSharedControlFilesIfDue(sharedRoot, DateTime.Today, DateTime.UtcNow);
            await WritePresenceIfDueAsync(sharedRoot, govUserName, cancellationToken);
            return await Task.Run(
                () => (IReadOnlyList<ScheduledExtractPresence>)ReadActiveSessions(
                        sharedRoot,
                        DateTime.UtcNow)
                    .OrderByDescending(session => session.LastSeenUtc)
                    .ThenBy(session => session.GovUserName, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(session => session.ComputerName, StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void RemoveOwnPresence()
    {
        try
        {
            _historyStorageService.RefreshSharedConnection();
            var sharedRoot = _historyStorageService.SharedRoot;
            if (sharedRoot is null)
            {
                return;
            }

            var path = Path.Combine(
                sharedRoot,
                "Controle",
                "Agendamentos",
                "Presencas",
                $"{_historyStorageService.DeviceId}.json");
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Uma presença abandonada expira automaticamente após alguns minutos.
        }
        finally
        {
            _lastPresenceWriteUtc = DateTime.MinValue;
        }
    }

    private async Task WritePresenceIfDueAsync(
        string sharedRoot,
        string govUserName,
        CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - _lastPresenceWriteUtc < TimeSpan.FromMinutes(1))
        {
            return;
        }

        var presence = CreatePresence(govUserName);
        await Task.Run(
            () => WriteJsonAtomically(
                Path.Combine(
                    sharedRoot,
                    "Controle",
                    "Agendamentos",
                    "Presencas",
                    $"{presence.DeviceId}.json"),
                presence),
            cancellationToken);
        _lastPresenceWriteUtc = DateTime.UtcNow;
    }

    private ScheduledExtractPresence CreatePresence(string govUserName) =>
        new(
            _historyStorageService.DeviceId,
            Environment.MachineName,
            Environment.UserName,
            govUserName,
            DateTime.UtcNow);

    private static List<ScheduledExtractPresence> ReadActiveSessions(
        string sharedRoot,
        DateTime nowUtc)
    {
        var directory = Path.Combine(
            sharedRoot,
            "Controle",
            "Agendamentos",
            "Presencas");
        return ReadJsonFiles<ScheduledExtractPresence>(directory)
            .Where(session => nowUtc - session.LastSeenUtc <= PresenceFreshness)
            .GroupBy(session => session.DeviceId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(session => session.LastSeenUtc).First())
            .ToList();
    }

    private static List<ScheduledExtractClaim> ReadActiveClaims(
        string slotRoot,
        DateTime nowUtc)
    {
        var claims = ReadJsonFiles<ScheduledExtractClaim>(Path.Combine(slotRoot, "claims"));
        var results = ReadJsonFiles<ScheduledExtractResult>(Path.Combine(slotRoot, "results"))
            .GroupBy(result => result.ClaimId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(result => result.FinishedAtUtc).First(),
                StringComparer.OrdinalIgnoreCase);
        return claims
            .Where(claim =>
                nowUtc - claim.StartedAtUtc <= ClaimLifetime &&
                !results.ContainsKey(claim.ClaimId))
            .ToList();
    }

    private static bool HasSuccessfulCompletion(string slotRoot)
    {
        var canonicalCompletion = ReadJsonFile<ScheduledExtractResult>(
            Path.Combine(slotRoot, "completion.json"));
        return canonicalCompletion?.Succeeded == true ||
               ReadJsonFiles<ScheduledExtractResult>(Path.Combine(slotRoot, "results"))
                   .Any(result => result.Succeeded);
    }

    private static bool HasSuccessfulCompletionAtOrAfter(
        string sharedRoot,
        DateTime scheduledAt,
        IReadOnlyCollection<OperationRecord>? historyRecords = null)
    {
        var applicableSlots = DailySlots
            .Where(slot => slot >= scheduledAt.TimeOfDay)
            .ToArray();
        var hasCompletionMarker = applicableSlots
            .Select(slot => scheduledAt.Date + slot)
            .Select(candidate => Path.Combine(
                sharedRoot,
                "Controle",
                "Agendamentos",
                candidate.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)))
            .Any(HasSuccessfulCompletion);
        return hasCompletionMarker ||
               historyRecords?.Any(record =>
                   IsSuccessfulScheduledExtract(record, scheduledAt.Date, applicableSlots)) == true;
    }

    private static bool IsSuccessfulScheduledExtract(
        OperationRecord record,
        DateTime scheduledDate,
        IReadOnlyCollection<TimeSpan> applicableSlots)
    {
        if (record.Status != OperationStatus.Success ||
            record.CreatedAt.Date != scheduledDate ||
            !NormalizeIdentity(record.OperationLabel)
                .Contains("ATUALIZACAO PROGRAMADA", StringComparison.Ordinal))
        {
            return false;
        }

        return applicableSlots.Any(slot => string.Equals(
            record.Plate,
            $"ROTINA {(scheduledDate + slot):HH:mm}",
            StringComparison.OrdinalIgnoreCase));
    }

    private static OperationRecord? FindSuccessfulExtractCoveringSlot(
        IEnumerable<OperationRecord> records,
        DateTime scheduledAt,
        DateTime? coverageEndsAt = null)
    {
        var coverageStartsAt = scheduledAt - RecentExtractCoverageWindow;
        var coverageEnd = coverageEndsAt ?? scheduledAt;
        return records
            .Where(record =>
                record.Status == OperationStatus.Success &&
                record.CreatedAt >= coverageStartsAt &&
                record.CreatedAt <= coverageEnd &&
                IsSuccessfulExtractEmail(record))
            .OrderByDescending(record => record.CreatedAt)
            .FirstOrDefault();
    }

    private static bool IsSuccessfulExtractEmail(OperationRecord record)
    {
        var message = string.Concat(
            NormalizeIdentity(record.Message).Where(char.IsLetterOrDigit));
        return message.Contains("EXTRATO", StringComparison.Ordinal) &&
               message.Contains("ENVIADO", StringComparison.Ordinal) &&
               (message.Contains("EMAIL", StringComparison.Ordinal) ||
                message.Contains("OUTLOOK", StringComparison.Ordinal) ||
                message.Contains("GMAIL", StringComparison.Ordinal));
    }

    private void MarkSlotCoveredByRecentExtract(
        string slotRoot,
        string slotKey,
        DateTime scheduledAt,
        OperationRecord coveringExtract)
    {
        var reference = string.IsNullOrWhiteSpace(coveringExtract.Id)
            ? Guid.NewGuid().ToString("N")
            : coveringExtract.Id;
        var result = new ScheduledExtractResult(
            $"covered-{reference}",
            slotKey,
            _historyStorageService.DeviceId,
            true,
            DateTime.UtcNow,
            $"O horário das {scheduledAt:HH:mm} já foi coberto pelo extrato enviado às {coveringExtract.CreatedAt:HH:mm}.");
        WriteJsonAtomically(Path.Combine(slotRoot, "completion.json"), result);
    }

    private static int GetPriorityGroup(ScheduledExtractPresence session)
    {
        var identity = NormalizeIdentity(
            $"{session.WindowsUser} {session.GovUserName} {session.ComputerName}");
        if (identity.Contains("CADASTRO", StringComparison.Ordinal))
        {
            return 0;
        }

        return identity.Contains("ADRIK", StringComparison.Ordinal) ? 1 : 2;
    }

    private static TimeSpan GetStableDeviceElectionOffset(string deviceId)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var character in deviceId ?? string.Empty)
            {
                hash ^= character;
                hash *= 16777619u;
            }

            return TimeSpan.FromMinutes(hash % 6);
        }
    }

    private static string NormalizeIdentity(string? value)
    {
        var decomposed = (value ?? string.Empty)
            .Normalize(System.Text.NormalizationForm.FormD);
        return DiacriticPattern.Replace(decomposed, string.Empty)
            .ToUpperInvariant();
    }

    private void CleanupSharedControlFilesIfDue(
        string sharedRoot,
        DateTime localToday,
        DateTime nowUtc)
    {
        if (nowUtc - _lastSharedCleanupUtc < SharedCleanupInterval)
        {
            return;
        }

        // A manutenção é deliberadamente oportunista. Problemas momentâneos do OneDrive
        // não podem bloquear a eleição nem o envio programado do extrato.
        _lastSharedCleanupUtc = nowUtc;
        CleanupScheduledSlots(sharedRoot, localToday, nowUtc);
        CleanupAbandonedPresences(sharedRoot, nowUtc);
        CleanupExpiredOrderMarkers(sharedRoot, nowUtc);
        CleanupLegacyFleetSnapshots(sharedRoot);
    }

    private static void CleanupScheduledSlots(
        string sharedRoot,
        DateTime localToday,
        DateTime nowUtc)
    {
        var schedulingRoot = Path.Combine(sharedRoot, "Controle", "Agendamentos");
        if (!Directory.Exists(schedulingRoot))
        {
            return;
        }

        try
        {
            foreach (var slotDirectory in Directory.EnumerateDirectories(schedulingRoot))
            {
                var slotName = Path.GetFileName(slotDirectory);
                if (!DateTime.TryParseExact(
                        slotName,
                        "yyyyMMdd-HHmm",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var scheduledAt))
                {
                    continue;
                }

                if (scheduledAt.Date < localToday.AddDays(-ScheduledSlotRetentionDays))
                {
                    TryDeleteDirectory(slotDirectory);
                    continue;
                }

                var completion = ReadJsonFile<ScheduledExtractResult>(
                    Path.Combine(slotDirectory, "completion.json"));
                if (completion?.Succeeded == true &&
                    nowUtc - completion.FinishedAtUtc >= CompletedSlotDetailRetention)
                {
                    // Depois da confirmação, somente completion.json é necessário para
                    // impedir duplicidade. Reservas e resultados intermediários são descartáveis.
                    TryDeleteDirectory(Path.Combine(slotDirectory, "claims"));
                    TryDeleteDirectory(Path.Combine(slotDirectory, "results"));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A próxima passagem tentará novamente após a sincronização do OneDrive.
        }
    }

    private static void CleanupAbandonedPresences(string sharedRoot, DateTime nowUtc)
    {
        var presenceDirectory = Path.Combine(
            sharedRoot,
            "Controle",
            "Agendamentos",
            "Presencas");
        if (!Directory.Exists(presenceDirectory))
        {
            return;
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(presenceDirectory, "*.json"))
            {
                var presence = ReadJsonFile<ScheduledExtractPresence>(path);
                var lastSeenUtc = presence?.LastSeenUtc ?? File.GetLastWriteTimeUtc(path);
                if (lastSeenUtc <= nowUtc &&
                    nowUtc - lastSeenUtc >= AbandonedPresenceRetention)
                {
                    TryDeleteFile(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Presenças antigas já são ignoradas funcionalmente e poderão ser limpas depois.
        }
    }

    private static void CleanupExpiredOrderMarkers(string sharedRoot, DateTime nowUtc)
    {
        var markerDirectory = Path.Combine(
            sharedRoot,
            "Controle",
            "PedidosEmCadastramento",
            "Ativo");
        if (!Directory.Exists(markerDirectory))
        {
            return;
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(markerDirectory, "*.json"))
            {
                var marker = ReadJsonFile<ActiveOrderOwnershipMarker>(path);
                var openedAtUtc = marker?.OpenedAtUtc ?? File.GetLastWriteTimeUtc(path);
                if (openedAtUtc <= nowUtc &&
                    nowUtc - openedAtUtc >= ExpiredOrderMarkerRetention)
                {
                    TryDeleteFile(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Marcadores vencidos são ignorados e poderão ser removidos na próxima passagem.
        }
    }

    private static void CleanupLegacyFleetSnapshots(string sharedRoot)
    {
        var auditDirectory = Path.Combine(sharedRoot, "Controle", "AuditoriaFrota");
        if (!Directory.Exists(auditDirectory))
        {
            return;
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(
                         auditDirectory,
                         "frota-atual-*.json",
                         SearchOption.TopDirectoryOnly))
            {
                TryDeleteFile(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Somente o legado por máquina é removido; frota-atual.json nunca entra no padrão.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Limpeza de melhor esforço: o OneDrive pode estar usando o arquivo neste instante.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Limpeza de melhor esforço: uma próxima execução repetirá a tentativa.
        }
    }

    private static IReadOnlyList<T> ReadJsonFiles<T>(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var records = new List<T>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                try
                {
                    var record = JsonSerializer.Deserialize<T>(
                        File.ReadAllText(path),
                        JsonOptions);
                    if (record is not null)
                    {
                        records.Add(record);
                    }
                }
                catch (Exception ex) when (
                    ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    // O OneDrive pode estar terminando de sincronizar o arquivo.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        return records;
    }

    private static T? ReadJsonFile<T>(string path)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return default;
        }
    }

    private static void WriteResult(
        string slotRoot,
        ScheduledExtractClaim claim,
        bool succeeded,
        string message)
    {
        var result = new ScheduledExtractResult(
            claim.ClaimId,
            claim.SlotKey,
            claim.DeviceId,
            succeeded,
            DateTime.UtcNow,
            message);
        WriteJsonAtomically(
            Path.Combine(slotRoot, "results", $"{claim.ClaimId}.json"),
            result);
        if (succeeded)
        {
            WriteJsonAtomically(Path.Combine(slotRoot, "completion.json"), result);
        }
    }

    private static void WriteJsonAtomically<T>(string path, T value)
    {
        var directory = Path.GetDirectoryName(path) ??
            throw new InvalidOperationException("A pasta de coordenação não foi encontrada.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(value, JsonOptions));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch
            {
                // O arquivo temporário será substituído na próxima tentativa.
            }
        }
    }
}

internal sealed record ScheduledExtractPresence(
    string DeviceId,
    string ComputerName,
    string WindowsUser,
    string GovUserName,
    DateTime LastSeenUtc);

internal sealed record ScheduledExtractClaim(
    string ClaimId,
    string SlotKey,
    string DeviceId,
    string ComputerName,
    string WindowsUser,
    string GovUserName,
    int Priority,
    DateTime StartedAtUtc);

internal sealed record ScheduledExtractResult(
    string ClaimId,
    string SlotKey,
    string DeviceId,
    bool Succeeded,
    DateTime FinishedAtUtc,
    string Message);

internal sealed record ScheduledExtractLease(
    string SlotKey,
    DateTime ScheduledAt,
    string SlotRoot,
    ScheduledExtractClaim Claim,
    bool IsCatchUp);
