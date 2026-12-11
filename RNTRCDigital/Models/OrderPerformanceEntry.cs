using System.Globalization;
using System.Text.RegularExpressions;

namespace RNTRCDigital.Models;

public sealed record OrderPerformanceEntry(
    string MeasurementId,
    string Category,
    DateTime StartedAt,
    DateTime? FinishedAt,
    TimeSpan? Duration,
    int ItemCount,
    bool IsCompleted,
    bool Succeeded,
    string ResultSummary,
    string GovUserName,
    string ComputerName)
{
    private static readonly Regex HeaderPattern = new(
        @"Medição:\s*(?<id>[^.]+)\.\s*Tipo:\s*(?<category>.*?)\.\s*Início:\s*(?<start>\d{2}/\d{2}/\d{4}\s+\d{2}:\d{2}:\d{2}\.\d{3})\.",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FinishPattern = new(
        @"Fim:\s*(?<finish>\d{2}/\d{2}/\d{4}\s+\d{2}:\d{2}:\d{2}\.\d{3})\.",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DurationPattern = new(
        @"Duração total:\s*(?<duration>\d+:\d{2}:\d{2}\.\d{3})\.",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ItemsPattern = new(
        @"Itens:\s*(?<items>\d+)\.",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ResultPattern = new(
        @"Resultado:\s*(?<result>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private const string TimestampFormat = "dd/MM/yyyy HH:mm:ss.fff";

    public string StartedAtLabel => StartedAt.ToString("dd/MM/yyyy 'às' HH:mm:ss");
    public string FinishedAtLabel => FinishedAt?.ToString("dd/MM/yyyy 'às' HH:mm:ss") ?? "Não registrada";
    public string DurationLabel => Duration.HasValue ? FormatDuration(Duration.Value) : "—";
    public string ItemCountLabel => ItemCount == 1 ? "1 item" : $"{ItemCount} itens";
    public string StatusLabel => !IsCompleted ? "EM ABERTO" : Succeeded ? "CONCLUÍDO" : "COM ERRO";
    public string UserLabel => string.IsNullOrWhiteSpace(GovUserName)
        ? "Usuário gov.br não registrado"
        : GovUserName;
    public string OriginLabel => string.IsNullOrWhiteSpace(ComputerName)
        ? UserLabel
        : $"{UserLabel} • {ComputerName}";

    public static bool IsPerformanceRecord(OperationRecord record) =>
        (record.Plate.StartsWith("PEDIDO —", StringComparison.OrdinalIgnoreCase) ||
         record.Plate.StartsWith("EXTRATO —", StringComparison.OrdinalIgnoreCase)) &&
        record.Message?.Contains("Medição:", StringComparison.OrdinalIgnoreCase) == true &&
        (IsOpeningOperationLabel(record.OperationLabel) ||
         record.OperationLabel.StartsWith("Conclusão em ", StringComparison.OrdinalIgnoreCase));

    private static bool IsOpeningOperationLabel(string operationLabel) =>
        string.Equals(operationLabel, "Abertura do pedido", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(operationLabel, "Início da solicitação", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<OrderPerformanceEntry> BuildFromRecords(
        IEnumerable<OperationRecord> records)
    {
        var parsed = records
            .Where(IsPerformanceRecord)
            .Select(record => TryParseRecord(record, out var value) ? value : null)
            .Where(value => value is not null)
            .Cast<ParsedPerformanceRecord>()
            .GroupBy(value => value.MeasurementId, StringComparer.OrdinalIgnoreCase);

        var result = new List<OrderPerformanceEntry>();
        foreach (var group in parsed)
        {
            var opening = group
                .Where(value => value.IsOpening)
                .OrderBy(value => value.Record.CreatedAt)
                .FirstOrDefault();
            var completion = group
                .Where(value => !value.IsOpening)
                .OrderByDescending(value => value.Record.CreatedAt)
                .FirstOrDefault();
            var source = completion ?? opening;
            if (source is null)
            {
                continue;
            }

            var startedAt = opening?.StartedAt ?? source.StartedAt;
            var finishedAt = completion?.FinishedAt;
            var duration = completion?.Duration ??
                (finishedAt.HasValue ? finishedAt.Value - startedAt : null);
            result.Add(new OrderPerformanceEntry(
                group.Key,
                source.Category,
                startedAt,
                finishedAt,
                duration,
                source.ItemCount,
                completion is not null,
                completion?.Record.Status == OperationStatus.Success,
                completion?.ResultSummary ?? "A conclusão desta execução ainda não foi registrada.",
                source.Record.GovUserName,
                source.Record.ComputerName));
        }

        return result.OrderByDescending(entry => entry.StartedAt).ToArray();
    }

    public static string FormatDuration(TimeSpan duration)
    {
        var totalHours = Math.Max(0, (int)duration.TotalHours);
        return $"{totalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}.{duration.Milliseconds:000}";
    }

    private static bool TryParseRecord(
        OperationRecord record,
        out ParsedPerformanceRecord? parsed)
    {
        parsed = null;
        var message = record.Message ?? string.Empty;
        var header = HeaderPattern.Match(message);
        if (!header.Success ||
            !DateTime.TryParseExact(
                header.Groups["start"].Value,
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var startedAt))
        {
            return false;
        }

        DateTime? finishedAt = null;
        var finish = FinishPattern.Match(message);
        if (finish.Success && DateTime.TryParseExact(
                finish.Groups["finish"].Value,
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsedFinish))
        {
            finishedAt = parsedFinish;
        }

        TimeSpan? duration = null;
        var durationMatch = DurationPattern.Match(message);
        if (durationMatch.Success && TimeSpan.TryParse(
                durationMatch.Groups["duration"].Value,
                CultureInfo.InvariantCulture,
                out var parsedDuration))
        {
            duration = parsedDuration;
        }

        var itemCount = 0;
        var items = ItemsPattern.Match(message);
        if (items.Success)
        {
            _ = int.TryParse(items.Groups["items"].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out itemCount);
        }

        var result = ResultPattern.Match(message);
        parsed = new ParsedPerformanceRecord(
            record,
            header.Groups["id"].Value.Trim(),
            header.Groups["category"].Value.Trim(),
            startedAt,
            finishedAt,
            duration,
            itemCount,
            IsOpeningOperationLabel(record.OperationLabel),
            result.Success ? result.Groups["result"].Value.Trim() : string.Empty);
        return true;
    }

    private sealed record ParsedPerformanceRecord(
        OperationRecord Record,
        string MeasurementId,
        string Category,
        DateTime StartedAt,
        DateTime? FinishedAt,
        TimeSpan? Duration,
        int ItemCount,
        bool IsOpening,
        string ResultSummary);
}
