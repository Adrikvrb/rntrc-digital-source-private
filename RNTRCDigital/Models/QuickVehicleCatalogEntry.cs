namespace RNTRCDigital.Models;

public sealed record QuickVehicleCatalogEntry(
    string Plate,
    string Renavam,
    DateTime UpdatedAt,
    string UpdatedBy,
    string Source)
{
    public string UpdatedAtLabel => UpdatedAt == DateTime.MinValue
        ? "Data não informada"
        : UpdatedAt.ToString("dd/MM/yyyy 'às' HH:mm");

    public string UpdatedByLabel => string.IsNullOrWhiteSpace(UpdatedBy)
        ? "Usuário não identificado"
        : UpdatedBy;
}
