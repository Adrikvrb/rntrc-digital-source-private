namespace RNTRCDigital.Models;

public sealed record CooperadoCatalogEntry(
    string Document,
    string Name,
    string BirthDate,
    string LinkedAt,
    string Details);

public sealed record CooperadoCatalogSnapshot(
    DateTime CapturedAtUtc,
    string GovUserName,
    string ComputerName,
    IReadOnlyList<CooperadoCatalogEntry> Items);

public sealed record CooperadoCatalogSaveResult(
    int Total,
    int Added,
    int Removed,
    int Changed,
    string Message);
