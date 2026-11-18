using System.Globalization;
using System.IO;
using System.Text;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

internal sealed class VehicleMovementAnalysisService
{
    public VehicleMovementReport Analyze(
        IReadOnlyList<OperationRecord> records,
        DateTime startDate,
        DateTime endDate)
    {
        var start = startDate.Date;
        var endExclusive = endDate.Date.AddDays(1);
        var events = records
            .Where(record => record.CreatedAt >= start && record.CreatedAt < endExclusive)
            .Select(TryCreateEvent)
            .Where(item => item is not null)
            .Cast<VehicleMovementEvent>()
            .OrderByDescending(item => item.OccurredAt)
            .ToArray();

        var summaries = events
            .GroupBy(item => NormalizePlate(item.Plate), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var orderedEvents = group.OrderByDescending(item => item.OccurredAt).ToArray();
                var renavam = orderedEvents
                    .Select(item => NormalizeRenavam(item.Renavam))
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
                return new VehicleMovementSummary(
                    Rank: 0,
                    Plate: group.Key,
                    Renavam: renavam,
                    InclusionCount: orderedEvents.Count(item => item.Kind == VehicleMovementKind.Inclusion),
                    UnexpectedEntryCount: orderedEvents.Count(item => item.Kind == VehicleMovementKind.UnexpectedEntry),
                    ExclusionCount: orderedEvents.Count(item => item.Kind == VehicleMovementKind.Exclusion),
                    UnexpectedExitCount: orderedEvents.Count(item => item.Kind == VehicleMovementKind.UnexpectedExit),
                    LastMovementAt: orderedEvents[0].OccurredAt,
                    Events: orderedEvents);
            })
            .OrderByDescending(summary => summary.TotalMovements)
            .ThenByDescending(summary => summary.ExitCount)
            .ThenByDescending(summary => summary.LastMovementAt)
            .ThenBy(summary => summary.Plate, StringComparer.OrdinalIgnoreCase)
            .Select((summary, index) => summary with { Rank = index + 1 })
            .ToArray();

        return new VehicleMovementReport(start, endDate.Date, summaries, events);
    }

    public async Task ExportCsvAsync(
        string path,
        VehicleMovementReport report,
        CancellationToken cancellationToken = default)
    {
        var summariesByPlate = report.Summaries.ToDictionary(
            summary => NormalizePlate(summary.Plate),
            StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>
        {
            string.Join(';', new[]
            {
                "DATA_HORA", "PLACA", "RENAVAM", "MOVIMENTACAO", "ORIGEM",
                "INCLUSOES_RETORNOS_NO_PERIODO", "EXCLUSOES_SOLICITADAS_NO_PERIODO",
                "ENTRADAS_NAO_PREVISTAS_NO_PERIODO", "TOTAL_ENTRADAS_NO_PERIODO",
                "SAIDAS_NAO_PREVISTAS_NO_PERIODO", "TOTAL_SAIDAS_NO_PERIODO",
                "TOTAL_MOVIMENTACOES_NO_PERIODO", "USUARIO_GOV_BR", "COMPUTADOR", "MENSAGEM"
            })
        };

        foreach (var movement in report.Events.OrderBy(item => item.OccurredAt))
        {
            var summary = summariesByPlate[NormalizePlate(movement.Plate)];
            lines.Add(string.Join(';', new[]
            {
                movement.OccurredAt.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.GetCultureInfo("pt-BR")),
                movement.Plate,
                movement.Renavam,
                movement.KindLabel,
                movement.OriginLabel,
                summary.InclusionCount.ToString(CultureInfo.InvariantCulture),
                summary.ExclusionCount.ToString(CultureInfo.InvariantCulture),
                summary.UnexpectedEntryCount.ToString(CultureInfo.InvariantCulture),
                summary.EntryCount.ToString(CultureInfo.InvariantCulture),
                summary.UnexpectedExitCount.ToString(CultureInfo.InvariantCulture),
                summary.ExitCount.ToString(CultureInfo.InvariantCulture),
                summary.TotalMovements.ToString(CultureInfo.InvariantCulture),
                movement.GovUserName,
                movement.ComputerName,
                movement.Message
            }.Select(EscapeCsv)));
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllLinesAsync(path, lines, new UTF8Encoding(true), cancellationToken);
    }

    private static VehicleMovementEvent? TryCreateEvent(OperationRecord record)
    {
        if (record.Status != OperationStatus.Success)
        {
            return null;
        }

        var plate = NormalizePlate(record.Plate);
        if (plate.Length != 7)
        {
            return null;
        }

        var operation = NormalizeText(record.OperationLabel);
        VehicleMovementKind? kind = operation switch
        {
            var value when value.Contains("ENTRADA NAO PREVISTA", StringComparison.Ordinal) =>
                VehicleMovementKind.UnexpectedEntry,
            var value when value.Contains("SAIDA NAO PREVISTA", StringComparison.Ordinal) =>
                VehicleMovementKind.UnexpectedExit,
            var value when value.Contains("EXCLUSAO", StringComparison.Ordinal) =>
                VehicleMovementKind.Exclusion,
            var value when value.Contains("INCLUSAO", StringComparison.Ordinal) =>
                VehicleMovementKind.Inclusion,
            _ => null
        };
        if (kind is null)
        {
            return null;
        }

        return new VehicleMovementEvent(
            record.Id,
            plate,
            NormalizeRenavam(record.Renavam),
            record.CreatedAt,
            kind.Value,
            record.Message ?? string.Empty,
            record.GovUserName,
            record.ComputerName);
    }

    private static string NormalizeText(string? value)
    {
        var decomposed = (value ?? string.Empty).Normalize(NormalizationForm.FormD);
        return new string(decomposed
                .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                .ToArray())
            .Normalize(NormalizationForm.FormC)
            .ToUpperInvariant();
    }

    private static string NormalizePlate(string? value) =>
        new string((value ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());

    private static string NormalizeRenavam(string? value) =>
        new string((value ?? string.Empty).Where(char.IsDigit).ToArray());

    private static string EscapeCsv(string? value)
    {
        var text = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@')
        {
            text = "'" + text;
        }

        return text.IndexOfAny([';', '"']) >= 0
            ? $"\"{text.Replace("\"", "\"\"")}\""
            : text;
    }
}

internal enum VehicleMovementKind
{
    Inclusion,
    UnexpectedEntry,
    Exclusion,
    UnexpectedExit
}

internal sealed record VehicleMovementEvent(
    string Id,
    string Plate,
    string Renavam,
    DateTime OccurredAt,
    VehicleMovementKind Kind,
    string Message,
    string GovUserName,
    string ComputerName)
{
    public string DateLabel => OccurredAt.ToString("dd/MM/yyyy 'às' HH:mm");

    public string KindLabel => Kind switch
    {
        VehicleMovementKind.Inclusion => "INCLUSÃO / RETORNO",
        VehicleMovementKind.UnexpectedEntry => "ENTRADA NÃO PREVISTA",
        VehicleMovementKind.Exclusion => "EXCLUSÃO SOLICITADA",
        _ => "SAÍDA NÃO PREVISTA"
    };

    public string OriginLabel => Kind switch
    {
        VehicleMovementKind.Inclusion => "Pedido de inclusão concluído",
        VehicleMovementKind.UnexpectedEntry => "Detectada pela comparação dos extratos",
        VehicleMovementKind.Exclusion => "Pedido de exclusão concluído",
        _ => "Detectada pela comparação dos extratos"
    };

    public string UserLabel => string.IsNullOrWhiteSpace(GovUserName)
        ? "Conta gov.br não registrada"
        : GovUserName;
}

internal sealed record VehicleMovementSummary(
    int Rank,
    string Plate,
    string Renavam,
    int InclusionCount,
    int UnexpectedEntryCount,
    int ExclusionCount,
    int UnexpectedExitCount,
    DateTime LastMovementAt,
    IReadOnlyList<VehicleMovementEvent> Events)
{
    public int EntryCount => InclusionCount + UnexpectedEntryCount;
    public int ExitCount => ExclusionCount + UnexpectedExitCount;
    public int TotalMovements => EntryCount + ExitCount;
    public string RankLabel => $"#{Rank}";
    public string RenavamLabel => string.IsNullOrWhiteSpace(Renavam) ? "RENAVAM não registrado" : $"RENAVAM {Renavam}";
    public string LastMovementLabel => $"Última movimentação em {LastMovementAt:dd/MM/yyyy HH:mm}";
}

internal sealed record VehicleMovementReport(
    DateTime StartDate,
    DateTime EndDate,
    IReadOnlyList<VehicleMovementSummary> Summaries,
    IReadOnlyList<VehicleMovementEvent> Events);
