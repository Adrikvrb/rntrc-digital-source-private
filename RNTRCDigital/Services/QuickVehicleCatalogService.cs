using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

internal sealed class QuickVehicleCatalogService
{
    private static readonly Regex PlatePattern = new(
        "^[A-Z]{3}(?:[0-9]{4}|[0-9][A-Z][0-9]{2})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] Header =
    [
        "ID", "DATA_HORA", "DISPOSITIVO", "COMPUTADOR", "USUARIO_WINDOWS",
        "USUARIO_GOV_BR", "ACAO", "PLACA", "RENAVAM", "PLACA_ANTERIOR", "FONTE"
    ];
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HistoryStorageService _historyStorageService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _localCatalogRoot;

    public QuickVehicleCatalogService(HistoryStorageService historyStorageService)
    {
        _historyStorageService = historyStorageService;
        _localCatalogRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Coopertral",
            "RNTRCDigital",
            "CadastroVeiculos");
        Directory.CreateDirectory(_localCatalogRoot);
    }

    public async Task<IReadOnlyList<QuickVehicleCatalogEntry>> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var history = await _historyStorageService.LoadRangeAsync(
                HistoryStorageService.HistoryStartDate,
                DateTime.Today);
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                _historyStorageService.RefreshSharedConnection();
                var sharedRoot = _historyStorageService.SharedRoot;
                var sharedCatalogRoot = sharedRoot is null
                    ? null
                    : Path.Combine(sharedRoot, "CadastroVeiculos");

                if (sharedCatalogRoot is not null)
                {
                    SynchronizeLocalEvents(sharedCatalogRoot);
                }

                var events = ReadEvents(_localCatalogRoot);
                if (sharedCatalogRoot is not null)
                {
                    ReadEvents(sharedCatalogRoot, events);
                }

                return BuildCatalog(null, history, events.Values);
            }, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    // A base vinculada mostra exclusivamente a última fotografia confirmada
    // pelo extrato da ANTT; alterações manuais e histórico não a modificam.
    public async Task<IReadOnlyList<QuickVehicleCatalogEntry>> LoadAnttBaseAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                _historyStorageService.RefreshSharedConnection();
                var snapshot = new FleetExtractAuditService(_historyStorageService)
                    .LoadLatestAvailableSnapshot();
                return BuildCatalog(snapshot, [], []);
            }, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<string> SaveManualAsync(
        string plate,
        string renavam,
        string govUserName,
        string? previousPlate = null,
        CancellationToken cancellationToken = default) =>
        SaveEventAsync(
            QuickVehicleCatalogAction.Upsert,
            plate,
            renavam,
            govUserName,
            previousPlate,
            "Edição manual",
            cancellationToken);

    public Task<string> DeactivateAsync(
        QuickVehicleCatalogEntry entry,
        string govUserName,
        CancellationToken cancellationToken = default) =>
        SaveEventAsync(
            QuickVehicleCatalogAction.Deactivate,
            entry.Plate,
            entry.Renavam,
            govUserName,
            entry.Plate,
            "Desativação manual",
            cancellationToken);

    private async Task<string> SaveEventAsync(
        QuickVehicleCatalogAction action,
        string plate,
        string renavam,
        string govUserName,
        string? previousPlate,
        string source,
        CancellationToken cancellationToken)
    {
        var normalizedPlate = NormalizePlate(plate);
        var normalizedRenavam = NormalizeRenavam(renavam);
        if (!IsValidVehicle(normalizedPlate, normalizedRenavam))
        {
            throw new InvalidDataException("Informe uma placa válida e um RENAVAM com 11 dígitos.");
        }

        var catalogEvent = new QuickVehicleCatalogEvent(
            Guid.NewGuid().ToString("N"),
            DateTime.Now,
            _historyStorageService.DeviceId,
            Environment.MachineName,
            Environment.UserName,
            string.IsNullOrWhiteSpace(govUserName) ? "Conta gov.br" : govUserName.Trim(),
            action,
            normalizedPlate,
            normalizedRenavam,
            NormalizePlate(previousPlate),
            source);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                AppendEventWithRetry(_localCatalogRoot, catalogEvent);
                _historyStorageService.RefreshSharedConnection();
                if (_historyStorageService.SharedRoot is null)
                {
                    return "Alteração salva neste computador; será sincronizada quando o OneDrive estiver disponível.";
                }

                try
                {
                    AppendEventWithRetry(
                        Path.Combine(_historyStorageService.SharedRoot, "CadastroVeiculos"),
                        catalogEvent);
                    return "Cadastro compartilhado atualizado no OneDrive.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return "Alteração salva neste computador; a sincronização será repetida automaticamente.";
                }
            }, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SynchronizeLocalEvents(string sharedCatalogRoot)
    {
        var localEvents = ReadEvents(_localCatalogRoot);
        if (localEvents.Count == 0)
        {
            return;
        }

        var sharedEvents = ReadEvents(sharedCatalogRoot);
        foreach (var catalogEvent in localEvents.Values.OrderBy(item => item.CreatedAt))
        {
            if (sharedEvents.ContainsKey(catalogEvent.Id))
            {
                continue;
            }

            try
            {
                AppendEventWithRetry(sharedCatalogRoot, catalogEvent);
                sharedEvents[catalogEvent.Id] = catalogEvent;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }
        }
    }

    private static IReadOnlyList<QuickVehicleCatalogEntry> BuildCatalog(
        StoredFleetSnapshot? snapshot,
        IReadOnlyList<OperationRecord> history,
        IEnumerable<QuickVehicleCatalogEvent> catalogEvents)
    {
        var mutations = new List<CatalogMutation>();
        if (snapshot is not null)
        {
            mutations.AddRange(snapshot.Vehicles.Select(vehicle => new CatalogMutation(
                snapshot.CapturedAt,
                0,
                QuickVehicleCatalogAction.Upsert,
                NormalizePlate(vehicle.Plate),
                NormalizeRenavam(vehicle.Renavam),
                string.Empty,
                "Extrato RNTRC",
                "Extrato oficial da frota")));
        }

        mutations.AddRange(history
            .Where(record =>
                record.Status == OperationStatus.Success &&
                (record.OperationLabel.Contains("Inclus", StringComparison.OrdinalIgnoreCase) ||
                 record.OperationLabel.Contains("Exclus", StringComparison.OrdinalIgnoreCase)))
            .Select(record => new CatalogMutation(
                record.CreatedAt,
                1,
                // O cadastro rápido guarda os dados de veículos já confirmados, inclusive
                // depois da exclusão na ANTT. Só a desativação manual remove o atalho.
                QuickVehicleCatalogAction.Upsert,
                NormalizePlate(record.Plate),
                NormalizeRenavam(record.Renavam),
                string.Empty,
                record.UserLabel,
                record.OperationLabel.Contains("Inclus", StringComparison.OrdinalIgnoreCase)
                    ? "Inclusão confirmada"
                    : "Exclusão confirmada")));

        mutations.AddRange(catalogEvents.Select(item => new CatalogMutation(
            item.CreatedAt,
            2,
            item.Action,
            NormalizePlate(item.Plate),
            NormalizeRenavam(item.Renavam),
            NormalizePlate(item.PreviousPlate),
            item.GovUserName,
            item.Source)));

        var entries = new Dictionary<string, QuickVehicleCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var mutation in mutations
                     .OrderBy(item => item.CreatedAt)
                     .ThenBy(item => item.Priority))
        {
            if (!IsValidVehicle(mutation.Plate, mutation.Renavam))
            {
                continue;
            }

            if (mutation.Action == QuickVehicleCatalogAction.Deactivate)
            {
                entries.Remove(mutation.Plate);
                foreach (var conflictingPlate in entries.Values
                             .Where(entry => string.Equals(
                                 entry.Renavam,
                                 mutation.Renavam,
                                 StringComparison.Ordinal))
                             .Select(entry => entry.Plate)
                             .ToArray())
                {
                    entries.Remove(conflictingPlate);
                }
                continue;
            }

            if (!string.IsNullOrWhiteSpace(mutation.PreviousPlate) &&
                !string.Equals(mutation.PreviousPlate, mutation.Plate, StringComparison.OrdinalIgnoreCase))
            {
                entries.Remove(mutation.PreviousPlate);
            }

            foreach (var conflictingPlate in entries.Values
                         .Where(entry =>
                             !string.Equals(entry.Plate, mutation.Plate, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(entry.Renavam, mutation.Renavam, StringComparison.Ordinal))
                         .Select(entry => entry.Plate)
                         .ToArray())
            {
                entries.Remove(conflictingPlate);
            }

            entries[mutation.Plate] = new QuickVehicleCatalogEntry(
                mutation.Plate,
                mutation.Renavam,
                mutation.CreatedAt,
                mutation.UpdatedBy,
                mutation.Source);
        }

        return entries.Values
            .OrderBy(entry => entry.Plate, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void AppendEventWithRetry(string root, QuickVehicleCatalogEvent catalogEvent)
    {
        const int maximumAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                AppendEvent(root, catalogEvent);
                return;
            }
            catch (Exception ex) when (
                (ex is IOException or UnauthorizedAccessException) &&
                attempt < maximumAttempts)
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    private void AppendEvent(string root, QuickVehicleCatalogEvent catalogEvent)
    {
        Directory.CreateDirectory(root);
        var computer = SanitizeFileName(catalogEvent.ComputerName);
        var deviceSuffix = catalogEvent.DeviceId.Length >= 8
            ? catalogEvent.DeviceId[..8]
            : catalogEvent.DeviceId;
        var path = DurableStorageFile.GetWritableSegmentPath(
            Path.Combine(root, $"cadastro_{computer}_{deviceSuffix}.csv"),
            hasHeader: true);
        var writeHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
        DurableStorageFile.PrepareForAppend(path);
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        if (writeHeader)
        {
            writer.WriteLine(string.Join(';', Header));
        }

        writer.WriteLine(string.Join(';', new[]
        {
            catalogEvent.Id,
            catalogEvent.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            catalogEvent.DeviceId,
            catalogEvent.ComputerName,
            catalogEvent.WindowsUser,
            NormalizeSingleLine(catalogEvent.GovUserName),
            catalogEvent.Action.ToString(),
            catalogEvent.Plate,
            catalogEvent.Renavam,
            catalogEvent.PreviousPlate,
            NormalizeSingleLine(catalogEvent.Source)
        }.Select(EscapeCsv)));
    }

    private Dictionary<string, QuickVehicleCatalogEvent> ReadEvents(string root) =>
        ReadEvents(root, new Dictionary<string, QuickVehicleCatalogEvent>(StringComparer.OrdinalIgnoreCase));

    private Dictionary<string, QuickVehicleCatalogEvent> ReadEvents(
        string root,
        Dictionary<string, QuickVehicleCatalogEvent> events)
    {
        if (!Directory.Exists(root))
        {
            return events;
        }

        string[] files;
        try
        {
            files = DurableStorageFile.EnumerateRecoverableFiles(
                root,
                "*.csv",
                SearchOption.TopDirectoryOnly).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return events;
        }

        foreach (var path in files)
        {
            int? activeReadableRecords = File.Exists(path) ? 0 : null;
            int? activeDamagedRecords = null;
            var activeFailure = File.Exists(path)
                ? "O arquivo principal do cadastro rápido não contém registros válidos."
                : "O arquivo principal do cadastro rápido não foi encontrado.";
            foreach (var candidate in DurableStorageFile.EnumerateRecoveryCandidates(path))
            {
                var validLines = 0;
                var invalidLines = 0;
                var candidateIsOriginal = string.Equals(
                    candidate, path, StringComparison.OrdinalIgnoreCase);
                try
                {
                    foreach (var line in File.ReadLines(candidate, Encoding.UTF8).Skip(1))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var fields = ParseCsvLine(line);
                        if (fields.Count != Header.Length ||
                            string.IsNullOrWhiteSpace(fields[0]) ||
                            !DateTime.TryParse(fields[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var createdAt) ||
                            !Enum.TryParse<QuickVehicleCatalogAction>(fields[6], true, out var action))
                        {
                            invalidLines++;
                            continue;
                        }

                        validLines++;
                        events[fields[0]] = new QuickVehicleCatalogEvent(
                            fields[0], createdAt, fields[2], fields[3], fields[4], fields[5],
                            action, fields[7], fields[8], fields[9], fields[10]);
                    }

                    if (candidateIsOriginal)
                    {
                        activeReadableRecords = validLines;
                        activeDamagedRecords = invalidLines > 0 ? invalidLines : null;
                        if (invalidLines == 0 && (validLines > 0 || new FileInfo(candidate).Length == 0))
                        {
                            DurableStorageFile.PreserveCurrentVersion(path);
                            break;
                        }
                        activeFailure = invalidLines > 0
                            ? $"O arquivo principal do cadastro rápido contém {invalidLines:N0} linha(s) ilegível(is)."
                            : "O arquivo principal do cadastro rápido não contém registros válidos.";
                        continue;
                    }

                    if (invalidLines > 0 || validLines == 0) continue;
                    DurableStorageFile.MarkRecoveryRequired(path);
                    _historyStorageService.ReportStorageRecovery(
                        "Cadastro rápido de placas",
                        path,
                        candidate,
                        activeReadableRecords,
                        validLines,
                        activeDamagedRecords,
                        activeFailure);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (candidateIsOriginal)
                        activeFailure = "O arquivo principal do cadastro rápido não pôde ser lido: " + ex.Message;
                }
            }
        }

        return events;
    }

    private static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                }
                else
                {
                    quoted = !quoted;
                }
                continue;
            }

            if (character == ';' && !quoted)
            {
                fields.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(character);
        }

        fields.Add(current.ToString());
        return fields;
    }

    private static string NormalizePlate(string? value) =>
        new string((value ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());

    private static string NormalizeRenavam(string? value) =>
        new string((value ?? string.Empty).Where(char.IsDigit).ToArray());

    private static bool IsValidVehicle(string plate, string renavam) =>
        PlatePattern.IsMatch(plate) && renavam.Length == 11;

    private static string NormalizeSingleLine(string? value) =>
        (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string EscapeCsv(string? value)
    {
        var text = value ?? string.Empty;
        return text.IndexOfAny([';', '"', '\r', '\n']) >= 0
            ? $"\"{text.Replace("\"", "\"\"")}\""
            : text;
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(value
            .Select(character => invalid.Contains(character) ? '_' : character)
            .ToArray());
        return string.IsNullOrWhiteSpace(sanitized) ? "COMPUTADOR" : sanitized;
    }

    private sealed record CatalogMutation(
        DateTime CreatedAt,
        int Priority,
        QuickVehicleCatalogAction Action,
        string Plate,
        string Renavam,
        string PreviousPlate,
        string UpdatedBy,
        string Source);
}

internal enum QuickVehicleCatalogAction
{
    Upsert,
    Deactivate
}

internal sealed record QuickVehicleCatalogEvent(
    string Id,
    DateTime CreatedAt,
    string DeviceId,
    string ComputerName,
    string WindowsUser,
    string GovUserName,
    QuickVehicleCatalogAction Action,
    string Plate,
    string Renavam,
    string PreviousPlate,
    string Source);
