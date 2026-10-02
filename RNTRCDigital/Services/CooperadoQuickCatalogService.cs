using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

internal static class CooperadoQuickCatalogService
{
    // A primeira fotografia confirmada da ANTT forma a carga inicial. Depois dela,
    // somente inclusões e exclusões confirmadas pelo aplicativo alteram o atalho.
    public static IReadOnlyList<CooperadoCatalogEntry> FromConfirmedOperations(
        IReadOnlyList<OperationRecord> history,
        CooperadoCatalogSnapshot? initialCatalog,
        IReadOnlyList<CooperadoCatalogEntry>? currentAnttBase = null)
    {
        var namesFromAntt = (currentAnttBase ?? [])
            .GroupBy(item => CooperadoRequest.Digits(item.Document), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal);
        var entries = (initialCatalog?.Items ?? [])
            .Where(item =>
                CooperadoRequest.IsValidDocument(item.Document) &&
                !string.IsNullOrWhiteSpace(item.Name))
            .GroupBy(item => CooperadoRequest.Digits(item.Document), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.First() with { Document = group.Key },
                StringComparer.Ordinal);

        var confirmedOperations = history
            .Where(record =>
                record.Status == OperationStatus.Success &&
                record.OperationLabel is "Inclusão de cooperado" or "Exclusão de cooperado" &&
                CooperadoRequest.IsValidDocument(record.Plate));
        if (initialCatalog is not null)
        {
            confirmedOperations = confirmedOperations.Where(record =>
                record.CreatedAt.ToUniversalTime() > initialCatalog.CapturedAtUtc);
        }

        var latestOperations = confirmedOperations
            .OrderByDescending(record => record.CreatedAt)
            .ThenByDescending(record => record.OperationLabel == "Exclusão de cooperado")
            .GroupBy(record => CooperadoRequest.Digits(record.Plate), StringComparer.Ordinal)
            .Select(group => group.First());

        foreach (var record in latestOperations)
        {
            var document = CooperadoRequest.Digits(record.Plate);
            if (record.OperationLabel == "Exclusão de cooperado")
            {
                entries.Remove(document);
                continue;
            }

            var name = new CooperadoHistoryRow(
                record,
                namesFromAntt.GetValueOrDefault(document) ??
                entries.GetValueOrDefault(document)?.Name).Name;
            entries[document] = new CooperadoCatalogEntry(
                document,
                string.IsNullOrWhiteSpace(name) ? "NOME A CONFERIR" : name,
                "",
                "",
                "Inclusão confirmada em " + record.CreatedAt.ToString("dd/MM/yyyy HH:mm"));
        }

        return entries.Values
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Document, StringComparer.Ordinal)
            .ToArray();
    }
}
