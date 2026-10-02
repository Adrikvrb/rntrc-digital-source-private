using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

internal sealed class AccessValidationReportService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly HistoryStorageService _historyStorageService;
    private readonly string _seenStatePath;
    private readonly SemaphoreSlim _stateGate = new(1, 1);

    public AccessValidationReportService(HistoryStorageService historyStorageService)
        : this(
            historyStorageService,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Coopertral",
                "RNTRCDigital",
                "Controle",
                "validacoes-acesso-vistas.json"))
    {
    }

    internal AccessValidationReportService(
        HistoryStorageService historyStorageService,
        string seenStatePath)
    {
        _historyStorageService = historyStorageService;
        _seenStatePath = seenStatePath;
    }

    public async Task<IReadOnlyList<AccessValidationIncident>> LoadAsync()
    {
        var recordsTask = _historyStorageService.LoadRangeAsync(
            HistoryStorageService.HistoryStartDate,
            DateTime.Today);
        var seenIdsTask = LoadSeenIdsAsync();
        await Task.WhenAll(recordsTask, seenIdsTask);

        var seenIds = await seenIdsTask;
        return (await recordsTask)
            .Where(IsValidationRecord)
            .OrderByDescending(record => record.CreatedAt)
            .ThenByDescending(record => record.Id, StringComparer.OrdinalIgnoreCase)
            .Select(record => new AccessValidationIncident(
                record,
                GetIdentity(record),
                !seenIds.Contains(GetIdentity(record))))
            .ToArray();
    }

    public async Task MarkSeenAsync(IEnumerable<AccessValidationIncident> incidents)
    {
        var identities = incidents
            .Select(incident => incident.Identity)
            .Where(identity => !string.IsNullOrWhiteSpace(identity))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (identities.Length == 0)
        {
            return;
        }

        await _stateGate.WaitAsync();
        try
        {
            var seenIds = await LoadSeenIdsCoreAsync();
            foreach (var identity in identities)
            {
                seenIds.Add(identity);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_seenStatePath)!);
            var state = new AccessValidationSeenState(
                seenIds.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray());
            var temporaryPath = _seenStatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(
                    temporaryPath,
                    JsonSerializer.Serialize(state, JsonOptions),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temporaryPath, _seenStatePath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }
                }
                catch
                {
                    // O estado principal ja foi preservado ou sera regravado na proxima leitura.
                }
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public static bool IsValidationRecord(OperationRecord record)
    {
        if (record.Status != OperationStatus.Error)
        {
            return false;
        }

        var plate = Normalize(record.Plate);
        var operation = Normalize(record.OperationLabel);
        return plate is "VALIDACAO" or "ACESSO NEGADO" ||
               operation is "VALIDACAO DE ACESSO GOVBR" or "TENTATIVA DE ACESSO GOVBR";
    }

    private async Task<HashSet<string>> LoadSeenIdsAsync()
    {
        await _stateGate.WaitAsync();
        try
        {
            return await LoadSeenIdsCoreAsync();
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private async Task<HashSet<string>> LoadSeenIdsCoreAsync()
    {
        try
        {
            if (!File.Exists(_seenStatePath))
            {
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            var json = await File.ReadAllTextAsync(_seenStatePath);
            var state = JsonSerializer.Deserialize<AccessValidationSeenState>(json);
            return new HashSet<string>(
                state?.SeenIds ?? [],
                StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string GetIdentity(OperationRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.Id))
        {
            return record.Id.Trim();
        }

        var source = string.Join(
            "|",
            record.Plate,
            record.OperationLabel,
            record.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            record.GovUserName,
            record.Message);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
    }

    private static string Normalize(string? value)
    {
        var decomposed = (value ?? string.Empty).Normalize(NormalizationForm.FormD);
        var normalizedCharacters = new string(decomposed
            .Where(character =>
                CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            .Select(character => char.IsLetterOrDigit(character) ? char.ToUpperInvariant(character) : ' ')
            .ToArray());
        return string.Join(' ', normalizedCharacters
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private sealed record AccessValidationSeenState(string[] SeenIds);
}

internal sealed record AccessValidationIncident(
    OperationRecord Record,
    string Identity,
    bool IsNew)
{
    public string Title => string.Equals(
        NormalizePlate(Record.Plate),
        "ACESSO NEGADO",
        StringComparison.OrdinalIgnoreCase)
            ? "Conta sem permissão para o CNPJ da Coopertral"
            : "Não foi possível validar a autorização";

    public string TypeLabel => Record.OperationLabel;
    public string TimeLabel => Record.CreatedAt.ToString("dd/MM/yyyy 'às' HH:mm");
    public string UserLabel => Record.UserLabel;
    public string Message => Record.Message ?? "O portal não informou detalhes adicionais.";
    public string OriginLabel =>
        string.IsNullOrWhiteSpace(Record.ComputerName) && string.IsNullOrWhiteSpace(Record.WindowsUser)
            ? "Origem não registrada"
            : $"Computador {ValueOrFallback(Record.ComputerName)} • Windows {ValueOrFallback(Record.WindowsUser)}";
    public string StatusLabel => IsNew ? "NOVO" : "VISTO";

    private static string NormalizePlate(string? value) =>
        string.Join(' ', (value ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static string ValueOrFallback(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "não identificado" : value.Trim();
}
