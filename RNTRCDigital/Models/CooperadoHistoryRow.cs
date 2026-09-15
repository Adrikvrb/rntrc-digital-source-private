using System.Globalization;
using System.Text.RegularExpressions;

namespace RNTRCDigital.Models;

public sealed class CooperadoHistoryRow
{
    public OperationRecord Record { get; }
    public string Document => CooperadoRequest.Digits(Record.Plate);
    public string FormattedDocument => FormatDocument(Document);
    public string Name { get; }
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Record.Plate : Name;
    public string OperationLabel => Record.OperationLabel;
    public string Message => Record.Message ?? "";
    public string StatusLabel => Record.StatusLabel;
    public OperationStatus Status => Record.Status;
    public string Details => $"{Record.CreatedAt:dd/MM/yyyy 'às' HH:mm} • {Record.UserLabel} • {Record.ComputerName}";
    public bool CanPrepare => CooperadoRequest.IsValidDocument(Document) &&
        (Record.OperationLabel == "Inclusão de cooperado" || Record.OperationLabel == "Exclusão de cooperado");
    public OperationType SuggestedOperation => Record.Status == OperationStatus.Error
        ? (Record.OperationLabel.StartsWith("Exclusão", StringComparison.Ordinal) ? OperationType.Exclude : OperationType.Include)
        : (Record.OperationLabel.StartsWith("Inclusão", StringComparison.Ordinal) ? OperationType.Exclude : OperationType.Include);
    public string ActionLabel => Record.Status == OperationStatus.Error ? "Tentar novamente"
        : SuggestedOperation == OperationType.Exclude ? "Excluir" : "Incluir";

    public CooperadoHistoryRow(OperationRecord record, string? catalogName = null)
    {
        Record = record;
        var explicitName = Regex.Match(Message, @"Cooperado: (?<name>[^\r\n|]+) \| CPF/CNPJ:");
        var legacyName = Regex.Match(Message, @"confirmada pela ANTT para (?<name>.+?) — \d{11,14}\.");
        Name = explicitName.Success ? explicitName.Groups["name"].Value.Trim()
            : legacyName.Success ? legacyName.Groups["name"].Value.Trim()
            : catalogName ?? "";
    }
    public static bool IsCooperadoRecord(OperationRecord record) =>
        record.OperationLabel.Contains("cooperado", StringComparison.OrdinalIgnoreCase);

    public static string FormatDocument(string value)
    {
        var digits = CooperadoRequest.Digits(value);
        return digits.Length switch
        {
            11 => ulong.Parse(digits, CultureInfo.InvariantCulture).ToString(@"000\.000\.000\-00", CultureInfo.InvariantCulture),
            14 => ulong.Parse(digits, CultureInfo.InvariantCulture).ToString(@"00\.000\.000\/0000\-00", CultureInfo.InvariantCulture),
            _ => value
        };
    }
}
