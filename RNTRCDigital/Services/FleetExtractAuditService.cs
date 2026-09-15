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
                if (previous is null)
                {
                    return new FleetAuditPreparation(
                        new RntrcFleetAuditResult(
                            Parsed: true,
                            BaselineCreated: true,
                            CurrentVehicleCount: current.Vehicles.Count,
                            PreviousVehicleCount: 0,
                            UnexpectedRemovals: [],
                            ExpectedRemovals: []),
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
                        ExpectedRemovals: expected),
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
                    return "A fotografia da frota foi atualizada somente neste computador; o OneDrive não estava disponível.";
                }

                try
                {
                    WriteSnapshotAtomically(sharedPath, snapshot);
                    WriteSnapshotAtomically(_localSnapshotPath, snapshot);
                    return "A fotografia compartilhada da frota foi atualizada.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    WriteSnapshotAtomically(_localSnapshotPath, snapshot);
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
        var sharedPath = GetSharedSnapshotPath();
        if (sharedPath is not null)
        {
            var sharedSnapshots = new List<StoredFleetSnapshot>();
            TryLoadSnapshot(sharedPath, sharedSnapshots);
            return sharedSnapshots
                .OrderByDescending(snapshot => snapshot.CapturedAt)
                .FirstOrDefault();
        }

        var localSnapshots = new List<StoredFleetSnapshot>();
        TryLoadSnapshot(_localSnapshotPath, localSnapshots);
        return localSnapshots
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

    private static string GetVehicleKey(RntrcFleetVehicle vehicle) =>
        GetVehicleKey(vehicle.Plate, vehicle.Renavam);

    private static string GetVehicleKey(string plate, string renavam) =>
        $"{NormalizePlate(plate)}|{new string((renavam ?? string.Empty).Where(char.IsDigit).ToArray()).PadLeft(11, '0')}";

    private static string NormalizePlate(string value) =>
        new string((value ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
}

internal sealed record StoredFleetSnapshot(
    DateTime CapturedAt,
    List<RntrcFleetVehicle> Vehicles);

internal sealed record FleetAuditPreparation(
    RntrcFleetAuditResult Result,
    StoredFleetSnapshot? Snapshot);
