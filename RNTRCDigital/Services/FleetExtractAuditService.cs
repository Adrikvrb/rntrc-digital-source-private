using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using RNTRCDigital.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace RNTRCDigital.Services;

internal sealed class FleetExtractAuditService
{
    private static readonly Regex PlatePattern = new(
        @"\b(?<plate>[A-Z]{3}-[0-9A-Z]{4})/(?<state>[A-Z]{2})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RenavamPattern = new(
        @"\b(?<renavam>\d{9,11})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VehicleTypePattern = new(
        @"\b(?<type>AUTOMOTOR|IMPLEMENTO)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FleetTotalPattern = new(
        @"TOTAL\s+DE\s+VE[ÍI]CULOS\s+(?<total>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly HistoryStorageService _historyStorageService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _localSnapshotPath;
    private readonly string _localAvailabilityGapPath;
    private readonly bool _useSharedStorage;
    private readonly string? _sharedAuditRootOverride;

    public FleetExtractAuditService(
        HistoryStorageService historyStorageService,
        string? localSnapshotPath = null,
        bool useSharedStorage = true)
        : this(historyStorageService, localSnapshotPath, useSharedStorage, null)
    {
    }

    internal FleetExtractAuditService(
        HistoryStorageService historyStorageService,
        string? localSnapshotPath,
        bool useSharedStorage,
        string? sharedAuditRootOverride)
    {
        _historyStorageService = historyStorageService;
        var localRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Coopertral",
            "RNTRCDigital",
            "AuditoriaFrota");
        _localSnapshotPath = localSnapshotPath ?? Path.Combine(localRoot, "frota-atual.json");
        _localAvailabilityGapPath = Path.Combine(
            Path.GetDirectoryName(_localSnapshotPath) ?? localRoot,
            "extrato-indisponivel.json");
        _useSharedStorage = useSharedStorage;
        _sharedAuditRootOverride = sharedAuditRootOverride;
    }

    public async Task<FleetAuditPreparation> PrepareAsync(
        string pdfPath,
        IReadOnlyList<RntrcVehicleEmailResult> vehicleResults)
    {
        try
        {
            var current = await Task.Run(() => ParseSnapshot(pdfPath));
            await _gate.WaitAsync();
            try
            {
                _historyStorageService.RefreshSharedConnection();
                var sharedPrevious = LoadMostRecentSharedSnapshot();
                var localPrevious = LoadLocalSnapshot();
                var previous = SelectNewestSnapshot(sharedPrevious, localPrevious);
                var availabilityGap = LoadAvailabilityGap(previous);
                RntrcFleetAuditResult audit;
                if (previous is null)
                {
                    audit = new RntrcFleetAuditResult(
                        Parsed: true,
                        BaselineCreated: true,
                        CurrentVehicleCount: current.Vehicles.Count,
                        PreviousVehicleCount: 0,
                        UnexpectedRemovals: [],
                        ExpectedRemovals: [],
                        ComparisonCoverageWarning: BuildComparisonCoverageWarning(
                            availabilityGap, previousSnapshot: null, current.CapturedAt),
                        DetectedAdditions: [],
                        UnexpectedAdditions: [],
                        ExpectedAdditions: []);
                }
                else
                {
                    var currentKeys = current.Vehicles
                        .Select(GetVehicleKey)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var previousKeys = previous.Vehicles
                        .Select(GetVehicleKey)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var successfulExclusionKeys = vehicleResults
                        .Where(result =>
                            result.Succeeded &&
                            result.Vehicle.OperationType == OperationType.Exclude)
                        .Select(result => GetVehicleKey(result.Vehicle.Plate, result.Vehicle.Renavam))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var successfulInclusionKeys = vehicleResults
                        .Where(result =>
                            result.Succeeded &&
                            result.Vehicle.OperationType == OperationType.Include)
                        .Select(result => GetVehicleKey(result.Vehicle.Plate, result.Vehicle.Renavam))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var removed = previous.Vehicles
                        .Where(vehicle => !currentKeys.Contains(GetVehicleKey(vehicle)))
                        .OrderBy(vehicle => vehicle.Plate, StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    var expected = removed
                        .Where(vehicle => successfulExclusionKeys.Contains(GetVehicleKey(vehicle)))
                        .ToArray();
                    var comparisonBaselines = new[] { sharedPrevious, localPrevious }
                        .Where(snapshot => snapshot is not null)
                        .Select(snapshot => snapshot!.Vehicles
                            .Select(GetVehicleKey)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase))
                        .ToArray();
                    var unexpected = removed
                        .Where(vehicle => !successfulExclusionKeys.Contains(GetVehicleKey(vehicle)))
                        // Só é uma retirada nova quando o veículo ainda constava nas duas
                        // referências disponíveis. Se o mestre ou esta máquina já conhecia
                        // a ausência, ela não deve voltar em outro e-mail.
                        .Where(vehicle => comparisonBaselines.All(keys =>
                            keys.Contains(GetVehicleKey(vehicle))))
                        .ToArray();
                    var additions = current.Vehicles
                        .Where(vehicle => !previousKeys.Contains(GetVehicleKey(vehicle)))
                        .OrderBy(vehicle => vehicle.Plate, StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    var expectedAdditions = additions
                        .Where(vehicle => successfulInclusionKeys.Contains(GetVehicleKey(vehicle)))
                        .ToArray();
                    var unexpectedAdditions = additions
                        .Where(vehicle => !successfulInclusionKeys.Contains(GetVehicleKey(vehicle)))
                        // A mesma proteção aplicada às saídas impede que uma fotografia
                        // local atrasada anuncie novamente uma entrada já conhecida por outra máquina.
                        .Where(vehicle => comparisonBaselines.All(keys =>
                            !keys.Contains(GetVehicleKey(vehicle))))
                        .ToArray();

                    audit = new RntrcFleetAuditResult(
                        Parsed: true,
                        BaselineCreated: false,
                        CurrentVehicleCount: current.Vehicles.Count,
                        PreviousVehicleCount: previous.Vehicles.Count,
                        UnexpectedRemovals: unexpected,
                        ExpectedRemovals: expected,
                        ComparisonCoverageWarning: BuildComparisonCoverageWarning(
                            availabilityGap, previous, current.CapturedAt),
                        DetectedAdditions: additions,
                        DetectedRemovalCount: removed.Length,
                        UnexpectedAdditions: unexpectedAdditions,
                        ExpectedAdditions: expectedAdditions);
                }

                // Todo PDF válido atualiza imediatamente a fotografia local e a fonte
                // compartilhada. O envio do e-mail não controla mais a base da comparação.
                var commit = CommitSnapshotCore(current);
                return new FleetAuditPreparation(
                    audit,
                    current,
                    commit.SharedSynchronized,
                    commit.Message);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            return new FleetAuditPreparation(
                new RntrcFleetAuditResult(
                    Parsed: false,
                    BaselineCreated: false,
                    CurrentVehicleCount: 0,
                    PreviousVehicleCount: 0,
                    UnexpectedRemovals: [],
                    ExpectedRemovals: [],
                    ErrorMessage: ex.Message,
                    DetectedAdditions: [],
                    UnexpectedAdditions: [],
                    ExpectedAdditions: []),
                null,
                false,
                string.Empty);
        }
    }
    public async Task<string> MarkExtractUnavailableAsync(string? reason)
    {
        await _gate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                _historyStorageService.RefreshSharedConnection();
                var now = DateTime.Now;
                var existing = LoadAvailabilityGap(LoadMostRecentSnapshot());
                var gap = new ExtractAvailabilityGap(
                    existing?.StartedAt ?? now,
                    now,
                    SafeError.Sanitize(reason).Trim());
                WriteAvailabilityGapAtomically(_localAvailabilityGapPath, gap);
                var sharedPath = GetSharedAvailabilityGapPath();
                if (sharedPath is not null)
                {
                    try { WriteAvailabilityGapAtomically(sharedPath, gap); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return "A tentativa sem extrato válido foi registrada neste computador; o OneDrive não aceitou a atualização agora.";
                    }
                }
                return "A tentativa sem extrato válido foi registrada para o próximo comparativo.";
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> CommitAsync(StoredFleetSnapshot snapshot) =>
        (await CommitDetailedAsync(snapshot)).Message;

    public async Task<FleetSnapshotCommitResult> CommitDetailedAsync(StoredFleetSnapshot snapshot)
    {
        await _gate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                _historyStorageService.RefreshSharedConnection();
                return CommitSnapshotCore(snapshot);
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    private FleetSnapshotCommitResult CommitSnapshotCore(StoredFleetSnapshot snapshot)
    {
        WriteSnapshotIfNewer(_localSnapshotPath, snapshot);
        TryDeleteAvailabilityGap(_localAvailabilityGapPath);

        var sharedPath = GetSharedSnapshotPath();
        var devicePath = GetSharedDeviceSnapshotPath();
        if (sharedPath is null || devicePath is null)
        {
            return new FleetSnapshotCommitResult(
                "A fotografia da frota foi atualizada neste computador; a fonte mestre será sincronizada quando o OneDrive estiver disponível.",
                SharedSynchronized: !_useSharedStorage);
        }

        try
        {
            // Cada computador mantém sua própria fotografia compartilhada. Isso impede
            // que uma gravação atrasada elimine a fotografia mais recente de outro usuário.
            WriteSnapshotIfNewer(devicePath, snapshot);
            var latest = LoadMostRecentSnapshot() ?? snapshot;
            WriteSnapshotIfNewer(sharedPath, latest);
            TryDeleteAvailabilityGap(GetSharedAvailabilityGapPath());
            return new FleetSnapshotCommitResult(
                "A fotografia mestre compartilhada da frota foi atualizada.",
                SharedSynchronized: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FleetSnapshotCommitResult(
                "A fotografia da frota foi salva localmente, mas a fonte mestre não pôde ser sincronizada agora.",
                SharedSynchronized: false);
        }
    }
    private static StoredFleetSnapshot ParseSnapshot(string pdfPath)
    {
        if (!File.Exists(pdfPath))
        {
            throw new FileNotFoundException("O PDF do extrato não foi encontrado para a conferência.", pdfPath);
        }

        var text = new System.Text.StringBuilder();
        using (var document = PdfDocument.Open(pdfPath))
        {
            foreach (var page in document.GetPages())
            {
                text.AppendLine(ContentOrderTextExtractor.GetText(page));
            }
        }

        var content = text.ToString();
        var plateMatches = PlatePattern.Matches(content);
        var vehicles = new Dictionary<string, RntrcFleetVehicle>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < plateMatches.Count; index++)
        {
            var plateMatch = plateMatches[index];
            var segmentStart = plateMatch.Index + plateMatch.Length;
            var segmentEnd = index + 1 < plateMatches.Count
                ? plateMatches[index + 1].Index
                : Math.Min(content.Length, segmentStart + 1200);
            var segment = content[segmentStart..segmentEnd];
            var renavamMatch = RenavamPattern.Match(segment);
            if (!renavamMatch.Success)
            {
                throw new InvalidDataException(
                    $"O RENAVAM da placa {plateMatch.Groups["plate"].Value} não foi reconhecido no extrato.");
            }

            var typeMatch = VehicleTypePattern.Match(segment);
            var vehicle = new RntrcFleetVehicle(
                NormalizePlate(plateMatch.Groups["plate"].Value),
                renavamMatch.Groups["renavam"].Value.PadLeft(11, '0'),
                plateMatch.Groups["state"].Value.ToUpperInvariant(),
                typeMatch.Success ? typeMatch.Groups["type"].Value.ToUpperInvariant() : string.Empty);
            vehicles[GetVehicleKey(vehicle)] = vehicle;
        }

        if (vehicles.Count == 0)
        {
            throw new InvalidDataException(
                "A tabela de veículos não foi reconhecida. O formato do extrato da ANTT pode ter mudado.");
        }

        var totalMatch = FleetTotalPattern.Match(content);
        if (totalMatch.Success &&
            int.TryParse(totalMatch.Groups["total"].Value, out var declaredTotal) &&
            declaredTotal != vehicles.Count)
        {
            throw new InvalidDataException(
                $"A ANTT informou {declaredTotal} veículos, mas somente {vehicles.Count} foram reconhecidos. A fotografia anterior foi preservada.");
        }

        return new StoredFleetSnapshot(
            DateTime.Now,
            vehicles.Values
                .OrderBy(vehicle => vehicle.Plate, StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    internal StoredFleetSnapshot? LoadLatestAvailableSnapshot()
    {
        _historyStorageService.RefreshSharedConnection();
        return LoadMostRecentSnapshot();
    }

    private StoredFleetSnapshot? LoadMostRecentSnapshot()
    {
        var shared = LoadMostRecentSharedSnapshot();
        var local = LoadLocalSnapshot();
        return SelectNewestSnapshot(shared, local);
    }

    private StoredFleetSnapshot? LoadMostRecentSharedSnapshot()
    {
        var snapshots = new List<StoredFleetSnapshot>();
        var sharedPath = GetSharedSnapshotPath();
        if (sharedPath is not null) TryLoadSnapshot(sharedPath, snapshots);
        foreach (var deviceSnapshotPath in EnumerateSharedDeviceSnapshotPaths())
            TryLoadSnapshot(deviceSnapshotPath, snapshots);

        var latest = snapshots
            .OrderByDescending(snapshot => snapshot.CapturedAt)
            .FirstOrDefault();
        if (latest is not null && sharedPath is not null)
        {
            try
            {
                // Repara a cópia mestre caso o OneDrive tenha aplicado por último uma
                // gravação mais antiga. As cópias individuais continuam sendo a proteção.
                WriteSnapshotIfNewer(sharedPath, latest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A cópia individual mais recente ainda será usada nesta conferência.
            }
        }
        return latest;
    }

    private StoredFleetSnapshot? LoadLocalSnapshot()
    {
        var snapshots = new List<StoredFleetSnapshot>();
        TryLoadSnapshot(_localSnapshotPath, snapshots);
        return snapshots
            .OrderByDescending(snapshot => snapshot.CapturedAt)
            .FirstOrDefault();
    }

    private static StoredFleetSnapshot? SelectNewestSnapshot(
        StoredFleetSnapshot? shared,
        StoredFleetSnapshot? local) =>
        new[] { shared, local }
            .Where(snapshot => snapshot is not null)
            .OrderByDescending(snapshot => snapshot!.CapturedAt)
            .FirstOrDefault();

    private string? GetSharedAuditRoot() =>
        !_useSharedStorage
            ? null
            : _sharedAuditRootOverride ?? _historyStorageService.SharedRoot;
    private string? GetSharedSnapshotPath() =>
        !_useSharedStorage || GetSharedAuditRoot() is null
            ? null
            : Path.Combine(
                GetSharedAuditRoot()!,
                "Controle",
                "AuditoriaFrota",
                "frota-atual.json");

    private string? GetSharedDeviceSnapshotPath()
    {
        if (!_useSharedStorage || GetSharedAuditRoot() is null) return null;
        var deviceSuffix = _historyStorageService.DeviceId.Length >= 8
            ? _historyStorageService.DeviceId[..8]
            : _historyStorageService.DeviceId;
        return Path.Combine(
            GetSharedAuditRoot()!,
            "Controle",
            "AuditoriaFrota",
            "Dispositivos",
            $"frota_{SanitizeFileName(Environment.MachineName)}_{SanitizeFileName(deviceSuffix)}.json");
    }

    private IEnumerable<string> EnumerateSharedDeviceSnapshotPaths()
    {
        if (!_useSharedStorage || GetSharedAuditRoot() is null) return [];
        var directory = Path.Combine(
            GetSharedAuditRoot()!,
            "Controle",
            "AuditoriaFrota",
            "Dispositivos");
        try
        {
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "frota_*.json", SearchOption.TopDirectoryOnly).ToArray()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
    private string? GetSharedAvailabilityGapPath() =>
        !_useSharedStorage || GetSharedAuditRoot() is null
            ? null
            : Path.Combine(
                GetSharedAuditRoot()!,
                "Controle",
                "AuditoriaFrota",
                "extrato-indisponivel.json");

    private ExtractAvailabilityGap? LoadAvailabilityGap(StoredFleetSnapshot? latestSnapshot = null)
    {
        var gaps = new List<ExtractAvailabilityGap>();
        TryLoadAvailabilityGap(GetSharedAvailabilityGapPath(), gaps, latestSnapshot);
        TryLoadAvailabilityGap(_localAvailabilityGapPath, gaps, latestSnapshot);
        if (gaps.Count == 0) return null;
        return new ExtractAvailabilityGap(
            gaps.Min(gap => gap.StartedAt),
            gaps.Max(gap => gap.LastFailureAt),
            gaps.OrderByDescending(gap => gap.LastFailureAt).First().Reason);
    }

    private void TryLoadAvailabilityGap(
        string? path,
        ICollection<ExtractAvailabilityGap> gaps,
        StoredFleetSnapshot? latestSnapshot)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var activeFailure = File.Exists(path)
            ? "O marcador principal de indisponibilidade do extrato não contém dados válidos."
            : "O marcador principal de indisponibilidade do extrato não foi encontrado.";
        foreach (var candidate in DurableStorageFile.EnumerateRecoveryCandidates(path))
        {
            var candidateIsOriginal = string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase);
            try
            {
                var gap = JsonSerializer.Deserialize<ExtractAvailabilityGap>(
                    File.ReadAllText(candidate), JsonOptions);
                if (gap is not null)
                {
                    if (latestSnapshot is not null &&
                        latestSnapshot.CapturedAt >= gap.LastFailureAt)
                    {
                        // Uma fotografia válida posterior encerrou este período. Os backups
                        // do marcador temporário não representam perda de dados.
                        DurableStorageFile.DeleteWithBackups(path);
                        return;
                    }

                    if (candidateIsOriginal)
                    {
                        DurableStorageFile.PreserveCurrentVersion(path);
                    }
                    else
                    {
                        _historyStorageService.ReportStorageRecovery(
                            "Controle de indisponibilidade do extrato",
                            path,
                            candidate,
                            null,
                            1,
                            null,
                            activeFailure);
                        DurableStorageFile.TryRestoreTextFromBackup(path, candidate);
                    }
                    gaps.Add(gap);
                    return;
                }
                if (candidateIsOriginal)
                    activeFailure = "O marcador principal de indisponibilidade do extrato está vazio.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                if (candidateIsOriginal)
                    activeFailure = "O marcador principal de indisponibilidade não pôde ser interpretado: " + ex.Message;
            }
        }
    }

    private static string? BuildComparisonCoverageWarning(
        ExtractAvailabilityGap? gap,
        StoredFleetSnapshot? previousSnapshot,
        DateTime currentCapturedAt)
    {
        if (gap is null) return null;
        var culture = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
        var failedAttempts = gap.StartedAt == gap.LastFailureAt
            ? "em " + gap.StartedAt.ToString("g", culture)
            : "entre " + gap.StartedAt.ToString("g", culture) +
              " e " + gap.LastFailureAt.ToString("g", culture);
        var currentExtract = currentCapturedAt.ToString("g", culture);
        if (previousSnapshot is null)
        {
            return "ATENÇÃO: o aplicativo não conseguiu obter um extrato válido " + failedAttempts +
                   ". O extrato atual foi obtido em " + currentExtract +
                   " e é a primeira fotografia disponível para conferência.";
        }
        return "ATENÇÃO: o aplicativo não conseguiu obter um extrato válido " + failedAttempts +
               ". O extrato atual foi obtido em " + currentExtract +
               ". O comparativo usa como base o último extrato confirmado de " +
               previousSnapshot.CapturedAt.ToString("g", culture) +
               " e pode reunir alterações ocorridas desde essa base. Analise as diferenças com atenção.";
    }

    private void TryLoadSnapshot(string path, ICollection<StoredFleetSnapshot> snapshots)
    {
        var activeFailure = File.Exists(path)
            ? "A fotografia principal da frota não contém veículos válidos."
            : "A fotografia principal da frota não foi encontrada.";
        foreach (var candidate in DurableStorageFile.EnumerateRecoveryCandidates(path))
        {
            var candidateIsOriginal = string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase);
            try
            {
                var snapshot = JsonSerializer.Deserialize<StoredFleetSnapshot>(
                    File.ReadAllText(candidate),
                    JsonOptions);
                if (snapshot is { Vehicles.Count: > 0 })
                {
                    if (candidateIsOriginal)
                    {
                        DurableStorageFile.PreserveCurrentVersion(path);
                    }
                    else
                    {
                        _historyStorageService.ReportStorageRecovery(
                            "Fotografia da frota",
                            path,
                            candidate,
                            null,
                            snapshot.Vehicles.Count,
                            null,
                            activeFailure);
                        DurableStorageFile.TryRestoreTextFromBackup(path, candidate);
                    }
                    snapshots.Add(snapshot);
                    return;
                }
                if (candidateIsOriginal)
                    activeFailure = "A fotografia principal da frota está vazia ou incompleta.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                if (candidateIsOriginal)
                    activeFailure = "A fotografia principal da frota não pôde ser interpretada: " + ex.Message;
            }
        }
    }

    private void WriteSnapshotIfNewer(string path, StoredFleetSnapshot snapshot)
    {
        var existingSnapshots = new List<StoredFleetSnapshot>();
        TryLoadSnapshot(path, existingSnapshots);
        var existing = existingSnapshots
            .OrderByDescending(item => item.CapturedAt)
            .FirstOrDefault();
        if (existing is not null && existing.CapturedAt >= snapshot.CapturedAt)
            return;
        WriteSnapshotAtomically(path, snapshot);
    }
    private static void WriteSnapshotAtomically(string path, StoredFleetSnapshot snapshot)
    {
        DurableStorageFile.WriteTextAtomically(
            path,
            JsonSerializer.Serialize(snapshot, JsonOptions));
    }

    private static void WriteAvailabilityGapAtomically(string path, ExtractAvailabilityGap gap)
    {
        DurableStorageFile.WriteTextAtomically(
            path,
            JsonSerializer.Serialize(gap, JsonOptions));
    }

    private static void TryDeleteAvailabilityGap(string? path) =>
        DurableStorageFile.DeleteWithBackups(path);

    private static string GetVehicleKey(RntrcFleetVehicle vehicle) =>
        GetVehicleKey(vehicle.Plate, vehicle.Renavam);

    private static string GetVehicleKey(string plate, string renavam) =>
        $"{NormalizePlate(plate)}|{new string((renavam ?? string.Empty).Where(char.IsDigit).ToArray()).PadLeft(11, '0')}";

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var sanitized = new string((value ?? string.Empty)
            .Select(character => invalid.Contains(character) ? '_' : character)
            .ToArray()).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "computador" : sanitized;
    }
    private static string NormalizePlate(string value) =>
        new string((value ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
}

public sealed record StoredFleetSnapshot(
    DateTime CapturedAt,
    List<RntrcFleetVehicle> Vehicles);

internal sealed record ExtractAvailabilityGap(
    DateTime StartedAt,
    DateTime LastFailureAt,
    string Reason);

internal sealed record FleetAuditPreparation(
    RntrcFleetAuditResult Result,
    StoredFleetSnapshot? Snapshot,
    bool SnapshotCommitted = false,
    string SnapshotCommitMessage = "");

public sealed record FleetSnapshotCommitResult(
    string Message,
    bool SharedSynchronized);
