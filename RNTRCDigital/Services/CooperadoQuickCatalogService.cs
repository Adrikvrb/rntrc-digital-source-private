using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

internal static class CooperadoQuickCatalogService
{
    // O cadastro rápido é uma memória das operações confirmadas pelo aplicativo.
    // A fotografia da ANTT tem outra origem e não adiciona registros aqui.
    public static IReadOnlyList<CooperadoCatalogEntry> FromConfirmedOperations(
        IReadOnlyList<OperationRecord> history,
        IReadOnlyList<CooperadoCatalogEntry>? currentAnttBase = null)
    {
        var namesFromAntt = (currentAnttBase ?? [])
            .GroupBy(item => CooperadoRequest.Digits(item.Document), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal);

        return history
            .Where(record => record.Status == OperationStatus.Success &&
                             record.OperationLabel is "Inclusão de cooperado" or "Exclusão de cooperado" &&
                             CooperadoRequest.IsValidDocument(record.Plate))
            .OrderByDescending(record => record.CreatedAt)
            .ThenByDescending(record => record.OperationLabel == "Exclusão de cooperado")
            .GroupBy(record => CooperadoRequest.Digits(record.Plate), StringComparer.Ordinal)
            .Select(group => group.First())
            .Where(record => record.OperationLabel == "Inclusão de cooperado")
            .Select(record =>
            {
                var document = CooperadoRequest.Digits(record.Plate);
                var name = new CooperadoHistoryRow(
                    record, namesFromAntt.GetValueOrDefault(document)).Name;
                return new CooperadoCatalogEntry(
                    document,
                    string.IsNullOrWhiteSpace(name) ? "NOME A CONFERIR" : name,
                    "",
                    "",
                    "Inclusão confirmada em " + record.CreatedAt.ToString("dd/MM/yyyy HH:mm"));
            })
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Document, StringComparer.Ordinal)
            .ToArray();
    }
}
