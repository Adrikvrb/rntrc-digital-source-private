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

    public FleetExtractAuditService(
        HistoryStorageService historyStorageService,
        string? localSnapshotPath = null,
        bool useSharedStorage = true)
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
                var previous = LoadMostRecentSnapshot();
                var availabilityGap = LoadAvailabilityGap();
                if (previous is null)
                {
                    return new FleetAuditPreparation(
                        new RntrcFleetAuditResult(
                            Parsed: true,
                            BaselineCreated: true,
                            CurrentVehicleCount: current.Vehicles.Count,
                            PreviousVehicleCount: 0,
                            UnexpectedRemovals: [],
                            ExpectedRemovals: [],
                            ComparisonCoverageWarning: BuildComparisonCoverageWarning(
                                availabilityGap, previousSnapshot: null, current.CapturedAt)),
                        current);
                }

                var currentKeys = current.Vehicles
                    .Select(GetVehicleKey)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var successfulExclusionKeys = vehicleResults
                    .Where(result =>
                        result.Succeeded &&
                        result.Vehicle.OperationType == OperationType.Exclude)
                    .Select(result => GetVehicleKey(result.Vehicle.Plate, result.Vehicle.Renavam))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var removed = previous.Vehicles
                    .Where(vehicle => !currentKeys.Contains(GetVehicleKey(vehicle)))
                    .OrderBy(vehicle => vehicle.Plate, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var expected = removed
                    .Where(vehicle => successfulExclusionKeys.Contains(GetVehicleKey(vehicle)))
                    .ToArray();
                var unexpected = removed
                    .Where(vehicle => !successfulExclusionKeys.Contains(GetVehicleKey(vehicle)))
                    .ToArray();

                return new FleetAuditPreparation(
                    new RntrcFleetAuditResult(
                        Parsed: true,
                        BaselineCreated: false,
                        CurrentVehicleCount: current.Vehicles.Count,
                        PreviousVehicleCount: previous.Vehicles.Count,
                        UnexpectedRemovals: unexpected,
                        ExpectedRemovals: expected,
                        ComparisonCoverageWarning: BuildComparisonCoverageWarning(
                            availabilityGap, previous, current.CapturedAt)),
                    current);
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
                    ErrorMessage: ex.Message),
                null);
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
                var existing = LoadAvailabilityGap();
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
                        return "O período sem extrato foi registrado neste computador; o OneDrive não aceitou a atualização agora.";
                    }
                }
                return "O período sem emissão de extrato foi registrado para o próximo comparativo.";
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> CommitAsync(StoredFleetSnapshot snapshot)
    {
        await _gate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                _historyStorageService.RefreshSharedConnection();
                var sharedPath = GetSharedSnapshotPath();
                if (sharedPath is null)
                {
                    WriteSnapshotAtomically(_localSnapshotPath, snapshot);
                    TryDeleteAvailabilityGap(_localAvailabilityGapPath);
                    return "A fotografia da frota foi atualizada somente neste computador; o OneDrive não estava disponível.";
                }

                try
                {
                    WriteSnapshotAtomically(sharedPath, snapshot);
                    WriteSnapshotAtomically(_localSnapshotPath, snapshot);
                    TryDeleteAvailabilityGap(GetSharedAvailabilityGapPath());
                    TryDeleteAvailabilityGap(_localAvailabilityGapPath);
                    return "A fotografia compartilhada da frota foi atualizada.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    WriteSnapshotAtomically(_localSnapshotPath, snapshot);
                    TryDeleteAvailabilityGap(_localAvailabilityGapPath);
                    return "A fotografia da frota foi salva localmente, mas o OneDrive não aceitou a atualização agora.";
                }
            });
        }
        finally
        {
            _gate.Release();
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

    private StoredFleetSnapshot? LoadMostRecentSnapshot()
    {
        var snapshots = new List<StoredFleetSnapshot>();
        var sharedPath = GetSharedSnapshotPath();
        if (sharedPath is not null) TryLoadSnapshot(sharedPath, snapshots);
        TryLoadSnapshot(_localSnapshotPath, snapshots);
        return snapshots
            .OrderByDescending(snapshot => snapshot.CapturedAt)
            .FirstOrDefault();
    }

    private string? GetSharedSnapshotPath() =>
        !_useSharedStorage || _historyStorageService.SharedRoot is null
            ? null
            : Path.Combine(
                _historyStorageService.SharedRoot,
                "Controle",
                "AuditoriaFrota",
                "frota-atual.json");

    private string? GetSharedAvailabilityGapPath() =>
        !_useSharedStorage || _historyStorageService.SharedRoot is null
            ? null
            : Path.Combine(
                _historyStorageService.SharedRoot,
                "Controle",
                "AuditoriaFrota",
                "extrato-indisponivel.json");

    private ExtractAvailabilityGap? LoadAvailabilityGap()
    {
        var gaps = new List<ExtractAvailabilityGap>();
        TryLoadAvailabilityGap(GetSharedAvailabilityGapPath(), gaps);
        TryLoadAvailabilityGap(_localAvailabilityGapPath, gaps);
        if (gaps.Count == 0) return null;
        return new ExtractAvailabilityGap(
            gaps.Min(gap => gap.StartedAt),
            gaps.Max(gap => gap.LastFailureAt),
            gaps.OrderByDescending(gap => gap.LastFailureAt).First().Reason);
    }

    private static void TryLoadAvailabilityGap(string? path, ICollection<ExtractAvailabilityGap> gaps)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            var gap = JsonSerializer.Deserialize<ExtractAvailabilityGap>(File.ReadAllText(path), JsonOptions);
            if (gap is not null) gaps.Add(gap);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Um marcador inválido não impede a leitura do extrato nem altera a fotografia anterior.
        }
    }

    private static string? BuildComparisonCoverageWarning(
        ExtractAvailabilityGap? gap,
        StoredFleetSnapshot? previousSnapshot,
        DateTime currentCapturedAt)
    {
        if (gap is null) return null;
        var culture = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
        var period = $"{gap.StartedAt.ToString("g", culture)} até {currentCapturedAt.ToString("g", culture)}";
        if (previousSnapshot is null)
        {
            return "ATENÇÃO: a ANTT ficou sem emitir o extrato no período de " + period +
                   ". Esta é a primeira fotografia disponível depois da indisponibilidade; confira os dados com atenção.";
        }
        return "ATENÇÃO: a ANTT ficou sem emitir o extrato no período de " + period +
               ". O comparativo usa como base o último extrato disponível de " +
               previousSnapshot.CapturedAt.ToString("g", culture) +
               " e pode reunir alterações de todo esse intervalo. Analise as diferenças com atenção.";
    }

    private static void TryLoadSnapshot(string path, ICollection<StoredFleetSnapshot> snapshots)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var snapshot = JsonSerializer.Deserialize<StoredFleetSnapshot>(
                File.ReadAllText(path),
                JsonOptions);
            if (snapshot is { Vehicles.Count: > 0 })
            {
                snapshots.Add(snapshot);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Uma cópia inválida ou ainda sincronizando não substitui a fotografia íntegra disponível.
        }
    }

    private static void WriteSnapshotAtomically(string path, StoredFleetSnapshot snapshot)
    {
        var directory = Path.GetDirectoryName(path) ??
            throw new InvalidOperationException("A pasta da fotografia da frota não foi encontrada.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(snapshot, JsonOptions));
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
                // O arquivo temporário será substituído na próxima atualização.
            }
        }
    }

    private static void WriteAvailabilityGapAtomically(string path, ExtractAvailabilityGap gap)
    {
        var directory = Path.GetDirectoryName(path) ??
            throw new InvalidOperationException("A pasta de auditoria da frota não foi encontrada.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(gap, JsonOptions));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch { }
        }
    }

    private static void TryDeleteAvailabilityGap(string? path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // O próximo extrato tentará limpar novamente o marcador compartilhado.
        }
    }

    private static string GetVehicleKey(RntrcFleetVehicle vehicle) =>
        GetVehicleKey(vehicle.Plate, vehicle.Renavam);

    private static string GetVehicleKey(string plate, string renavam) =>
        $"{NormalizePlate(plate)}|{new string((renavam ?? string.Empty).Where(char.IsDigit).ToArray()).PadLeft(11, '0')}";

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
    StoredFleetSnapshot? Snapshot);
