namespace RNTRCDigital.Models;

public sealed record VehicleProcessingStatus(
    string Plate,
    string OperationLabel,
    OperationStatus Status,
    string Message)
{
    public string StatusLabel => Status switch
    {
        OperationStatus.Error => "ERRO",
        OperationStatus.Success => "OK",
        OperationStatus.Information => "PROCESSANDO",
        _ => "AGUARDANDO"
    };
}
