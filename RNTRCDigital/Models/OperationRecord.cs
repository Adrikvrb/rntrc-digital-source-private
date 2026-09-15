namespace RNTRCDigital.Models;

public enum OperationStatus
{
    Example,
    Information,
    Success,
    Error
}

public sealed record OperationRecord(
    string Plate,
    string OperationLabel,
    DateTime CreatedAt,
    OperationStatus Status = OperationStatus.Example,
    string? Message = null,
    string Renavam = "",
    string Id = "",
    string ComputerName = "",
    string WindowsUser = "",
    string GovUserName = "")
{
    public string TimeLabel => CreatedAt.ToString("dd/MM/yyyy 'às' HH:mm");
    public string StatusLabel => Status switch
    {
        OperationStatus.Error => "ERRO",
        OperationStatus.Success => "CONFIRMADO",
        OperationStatus.Information => "EM ANDAMENTO",
        _ => "EXEMPLO"
    };

    public string UserLabel => !string.IsNullOrWhiteSpace(GovUserName)
        ? GovUserName
        : "Usuário gov.br não registrado";

    public OperationType? RetryOperationType =>
        OperationLabel.Contains("Inclus", StringComparison.OrdinalIgnoreCase)
            ? OperationType.Include
            : OperationLabel.Contains("Exclus", StringComparison.OrdinalIgnoreCase)
                ? OperationType.Exclude
                : null;

    public bool CanRetry =>
        Status == OperationStatus.Error &&
        RetryOperationType.HasValue &&
        new string((Plate ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).Length == 7 &&
        new string((Renavam ?? string.Empty).Where(char.IsDigit).ToArray()).Length == 11;

    public string VehicleLabel
    {
        get
        {
            if (string.Equals(Plate, "PORTAL", StringComparison.OrdinalIgnoreCase))
            {
                var isExtractEmail = Message?.Contains("extrato", StringComparison.OrdinalIgnoreCase) == true &&
                    (Message.Contains("e-mail", StringComparison.OrdinalIgnoreCase) ||
                     Message.Contains("email", StringComparison.OrdinalIgnoreCase));
                return isExtractEmail
                    ? "Solicitação de envio do extrato via e-mail"
                    : "Pedido RNTRC";
            }

            return string.IsNullOrWhiteSpace(Renavam)
                ? Plate
                : $"{Plate}  •  RENAVAM {Renavam}";
        }
    }
}
