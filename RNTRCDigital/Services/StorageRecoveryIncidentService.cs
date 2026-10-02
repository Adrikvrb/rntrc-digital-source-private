using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RNTRCDigital.Services;

internal sealed class StorageRecoveryIncidentService
{
    private const int MaximumDisplayedIncidents = 100;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _sync = new();
    private readonly HashSet<string> _reportedThisSession = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _localDataRoot;
    private readonly string _deviceId;
    private readonly Func<string?> _sharedRoot;

    public event Action<StorageRecoveryIncident>? IncidentReported;

    public StorageRecoveryIncidentService(string localDataRoot, string deviceId, Func<string?> sharedRoot)
    {
        _localDataRoot = localDataRoot;
        _deviceId = deviceId;
        _sharedRoot = sharedRoot;
    }

    public void Report(
        string category,
        string originalPath,
        string backupPath,
        int? activeReadableRecords,
        int? backupRecords,
        int? damagedRecords,
        string reason)
    {
        try
        {
            var activeWriteUtc = TryGetLastWriteUtc(originalPath);
            var backupWriteUtc = TryGetLastWriteUtc(backupPath) ?? DateTime.UtcNow;
            var identity = string.Join("|",
                Path.GetFullPath(originalPath).ToUpperInvariant(),
                Path.GetFullPath(backupPath).ToUpperInvariant(),
                activeWriteUtc?.Ticks ?? 0,
                backupWriteUtc.Ticks);
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
            var incident = new StorageRecoveryIncident(
                id,
                DateTime.UtcNow,
                category,
                originalPath,
                backupPath,
                activeWriteUtc,
                backupWriteUtc,
                activeReadableRecords,
                backupRecords,
                damagedRecords,
                string.IsNullOrWhiteSpace(reason)
                    ? "O arquivo principal não pôde ser utilizado."
                    : reason.Trim(),
                Environment.MachineName);

            var notify = false;
            lock (_sync)
            {
                notify = _reportedThisSession.Add(incident.Id);
                AppendIncidentIfMissing(_localDataRoot, incident);
                var sharedRoot = _sharedRoot();
                if (!string.IsNullOrWhiteSpace(sharedRoot))
                    AppendIncidentIfMissing(sharedRoot, incident);
            }
            if (notify) IncidentReported?.Invoke(incident);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A recuperação do dado não pode falhar porque o registro do incidente ficou indisponível.
        }
    }

    public Task<IReadOnlyList<StorageRecoveryIncident>> LoadAsync(
        CancellationToken cancellationToken = default) => Task.Run<IReadOnlyList<StorageRecoveryIncident>>(() =>
    {
        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentSharedRoot = _sharedRoot();
            if (!string.IsNullOrWhiteSpace(currentSharedRoot))
            {
                try
                {
                    foreach (var localIncident in ReadIncidents(_localDataRoot))
                        AppendIncidentIfMissing(currentSharedRoot, localIncident);
                    foreach (var sharedIncident in ReadIncidents(currentSharedRoot))
                        AppendIncidentIfMissing(_localDataRoot, sharedIncident);
                    foreach (var localAcknowledgement in ReadAcknowledgements(_localDataRoot))
                        AppendAcknowledgementIfMissing(currentSharedRoot, localAcknowledgement);
                    foreach (var sharedAcknowledgement in ReadAcknowledgements(currentSharedRoot))
                        AppendAcknowledgementIfMissing(_localDataRoot, sharedAcknowledgement);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A cópia local continua disponível; uma próxima consulta repetirá a sincronização.
                }
            }
            var roots = GetAvailableRoots();
            var acknowledgements = roots
                .SelectMany(ReadAcknowledgements)
                .GroupBy(item => item.IncidentId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderByDescending(item => item.AcknowledgedAtUtc).First(),
                    StringComparer.OrdinalIgnoreCase);

            return roots
                .SelectMany(ReadIncidents)
                .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(item => item.DetectedAtUtc).First())
                .Select(incident => acknowledgements.TryGetValue(incident.Id, out var acknowledgement)
                    ? incident with
                    {
                        AcknowledgedAtUtc = acknowledgement.AcknowledgedAtUtc,
                        AcknowledgedBy = acknowledgement.AcknowledgedBy
                    }
                    : incident)
                .Select(incident => ResolveObsoleteAvailabilityIncident(incident, roots))
                .OrderByDescending(item => item.DetectedAtUtc)
                .Take(MaximumDisplayedIncidents)
                .ToArray();
        }
    }, cancellationToken);

    public Task AcknowledgeAsync(
        IEnumerable<string> incidentIds,
        string acknowledgedBy,
        CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var ids = incidentIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (ids.Length == 0) return;

        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var acknowledgements = ids.Select(id => new StorageRecoveryAcknowledgement(
                id,
                DateTime.UtcNow,
                string.IsNullOrWhiteSpace(acknowledgedBy) ? "Administrador" : acknowledgedBy.Trim(),
                Environment.MachineName)).ToArray();
            foreach (var root in GetAvailableRoots())
            {
                try
                {
                    foreach (var acknowledgement in acknowledgements)
                        AppendAcknowledgementIfMissing(root, acknowledgement);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Mantém a confirmação na raiz disponível e sincroniza a outra posteriormente.
                }
            }
        }
    }, cancellationToken);

    private IReadOnlyList<string> GetAvailableRoots()
    {
        var roots = new List<string> { _localDataRoot };
        var sharedRoot = _sharedRoot();
        if (!string.IsNullOrWhiteSpace(sharedRoot) &&
            !roots.Contains(sharedRoot, StringComparer.OrdinalIgnoreCase))
            roots.Add(sharedRoot);
        return roots;
    }

    private static StorageRecoveryIncident ResolveObsoleteAvailabilityIncident(
        StorageRecoveryIncident incident,
        IReadOnlyList<string> roots)
    {
        if (incident.IsAcknowledged ||
            !incident.Category.Equals(
                "Controle de indisponibilidade do extrato",
                StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(incident.OriginalPath).Equals(
                "extrato-indisponivel.json",
                StringComparison.OrdinalIgnoreCase) ||
            !incident.Reason.Contains("não foi encontrado", StringComparison.OrdinalIgnoreCase))
            return incident;

        foreach (var root in roots)
        {
            foreach (var snapshotPath in new[]
                     {
                         Path.Combine(root, "Controle", "AuditoriaFrota", "frota-atual.json"),
                         Path.Combine(root, "AuditoriaFrota", "frota-atual.json")
                     })
            {
                var capturedAt = TryReadSnapshotCapturedAt(snapshotPath);
                if (capturedAt.HasValue &&
                    capturedAt.Value.ToUniversalTime() >= incident.BackupLastWriteUtc)
                {
                    return incident with
                    {
                        AcknowledgedAtUtc = capturedAt.Value.ToUniversalTime(),
                        AcknowledgedBy = "Sistema — extrato posterior confirmado"
                    };
                }
            }
        }

        return incident;
    }

    private static DateTime? TryReadSnapshotCapturedAt(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = document.RootElement;
            if ((root.TryGetProperty("capturedAt", out var capturedAt) ||
                 root.TryGetProperty("CapturedAt", out capturedAt)) &&
                capturedAt.TryGetDateTime(out var value))
                return value;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Outra cópia local ou compartilhada ainda pode confirmar a resolução.
        }

        return null;
    }

    private void AppendIncidentIfMissing(string root, StorageRecoveryIncident incident)
    {
        var directory = GetIncidentDirectory(root);
        if (ReadIncidents(root).Any(item => item.Id.Equals(incident.Id, StringComparison.OrdinalIgnoreCase)))
            return;
        AppendLine(
            directory,
            $"incidentes_{SanitizeFileName(Environment.MachineName)}_{_deviceId[..8]}.jsonl",
            JsonSerializer.Serialize(incident, JsonOptions));
    }

    private void AppendAcknowledgementIfMissing(string root, StorageRecoveryAcknowledgement acknowledgement)
    {
        var directory = GetIncidentDirectory(root);
        if (ReadAcknowledgements(root).Any(item =>
                item.IncidentId.Equals(acknowledgement.IncidentId, StringComparison.OrdinalIgnoreCase)))
            return;
        AppendLine(
            directory,
            $"analisados_{SanitizeFileName(Environment.MachineName)}_{_deviceId[..8]}.jsonl",
            JsonSerializer.Serialize(acknowledgement, JsonOptions));
    }

    private static void AppendLine(string directory, string fileName, string content)
    {
        Directory.CreateDirectory(directory);
        var path = DurableStorageFile.GetWritableSegmentPath(Path.Combine(directory, fileName), hasHeader: false);
        DurableStorageFile.PrepareForAppend(path);
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.WriteLine(content);
    }

    private static IEnumerable<StorageRecoveryIncident> ReadIncidents(string root) =>
        ReadJsonLines<StorageRecoveryIncident>(root, "incidentes_*.jsonl");

    private static IEnumerable<StorageRecoveryAcknowledgement> ReadAcknowledgements(string root) =>
        ReadJsonLines<StorageRecoveryAcknowledgement>(root, "analisados_*.jsonl");

    private static IEnumerable<T> ReadJsonLines<T>(string root, string pattern)
    {
        var directory = GetIncidentDirectory(root);
        if (!Directory.Exists(directory)) yield break;
        string[] files;
        try { files = Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        foreach (var file in files)
        {
            string[] lines;
            try { lines = File.ReadAllLines(file, Encoding.UTF8); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                T? item;
                try { item = JsonSerializer.Deserialize<T>(line, JsonOptions); }
                catch (JsonException) { continue; }
                if (item is not null) yield return item;
            }
        }
    }

    private static string GetIncidentDirectory(string root) =>
        Path.Combine(root, "Controle", "IncidentesArmazenamento");

    private static DateTime? TryGetLastWriteUtc(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "computador" : sanitized;
    }
}

internal sealed record StorageRecoveryIncident(
    string Id,
    DateTime DetectedAtUtc,
    string Category,
    string OriginalPath,
    string BackupPath,
    DateTime? OriginalLastWriteUtc,
    DateTime BackupLastWriteUtc,
    int? ActiveReadableRecords,
    int? BackupRecords,
    int? DamagedRecords,
    string Reason,
    string ComputerName)
{
    public DateTime? AcknowledgedAtUtc { get; init; }
    public string AcknowledgedBy { get; init; } = string.Empty;

    [JsonIgnore] public bool IsAcknowledged => AcknowledgedAtUtc.HasValue;
    [JsonIgnore] public string StatusLabel => IsAcknowledged ? "ANALISADO" : "REQUER ANÁLISE";
    [JsonIgnore] public string Title => $"{Category} — {Path.GetFileName(OriginalPath)}";
    [JsonIgnore] public string DetectedAtLabel =>
        $"Detectado em {DetectedAtUtc.ToLocalTime():dd/MM/yyyy 'às' HH:mm} no computador {ComputerName}.";
    [JsonIgnore] public string RecoveryWindowLabel =>
        $"Última cópia válida: {BackupLastWriteUtc.ToLocalTime():dd/MM/yyyy 'às' HH:mm}. " +
        $"Período que exige conferência: dessa data até {DetectedAtUtc.ToLocalTime():dd/MM/yyyy 'às' HH:mm}.";

    [JsonIgnore]
    public string ImpactLabel
    {
        get
        {
            var impact = DamagedRecords is > 0
                ? $"Foram encontradas {DamagedRecords.Value:N0} linha(s) ilegível(is), que podem corresponder a registros afetados."
                : "Não foi possível calcular uma quantidade exata de registros afetados.";
            if (ActiveReadableRecords.HasValue)
                impact += $" O arquivo principal ainda possuía {ActiveReadableRecords.Value:N0} registro(s) legível(is).";
            if (BackupRecords.HasValue)
                impact += $" A cópia usada contém {BackupRecords.Value:N0} registro(s).";
            return impact;
        }
    }

    [JsonIgnore] public string AcknowledgementLabel => IsAcknowledged
        ? $"Analisado por {AcknowledgedBy} em {AcknowledgedAtUtc!.Value.ToLocalTime():dd/MM/yyyy 'às' HH:mm}."
        : "O administrador ainda precisa conferir este período e os registros envolvidos.";
}

internal sealed record StorageRecoveryAcknowledgement(
    string IncidentId,
    DateTime AcknowledgedAtUtc,
    string AcknowledgedBy,
    string ComputerName);
