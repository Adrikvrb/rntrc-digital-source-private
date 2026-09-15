namespace RNTRCDigital.Models;

public sealed record PortalActivity(
    string Plate,
    string OperationLabel,
    OperationStatus Status,
    string Message);
