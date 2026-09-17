using System.Globalization;
using System.IO;
using System.Text;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

internal static class CooperadoHistoryReportService
{
    public static string Create(
        IReadOnlyList<CooperadoCatalogEntry> currentCatalog,
        IReadOnlyList<OperationRecord> history,
        DateTime generatedAt,
        string? outputDirectory = null)
    {
        var successfulHistory = history
            .Where(CooperadoHistoryRow.IsCooperadoRecord)
            .Where(record => record.Status == OperationStatus.Success)
            .Where(record => CooperadoRequest.IsValidDocument(record.Plate))
            .ToArray();
        var currentByDocument = currentCatalog
            .GroupBy(item => CooperadoRequest.Digits(item.Document))
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var documents = successfulHistory.Select(record => CooperadoRequest.Digits(record.Plate))
            .Concat(currentByDocument.Keys)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        var downloads = outputDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(downloads);
        var baseName = $"Relatorio-Historico-Cooperados-{generatedAt:yyyyMMdd-HHmmss}";
        var path = Path.Combine(downloads, baseName + ".csv");
        for (var suffix = 2; File.Exists(path); suffix++)
            path = Path.Combine(downloads, $"{baseName}-{suffix}.csv");

        var csv = new StringBuilder();
        csv.AppendLine("CPF/CNPJ;Nome/Razão Social;Situação atual;Data de inclusão;Data de exclusão;Última operação;Data da última operação;Usuário gov.br");
        foreach (var document in documents)
        {
            currentByDocument.TryGetValue(document, out var current);
            var events = successfulHistory
                .Where(record => CooperadoRequest.Digits(record.Plate) == document)
                .OrderBy(record => record.CreatedAt)
                .ToArray();
            var inclusion = events.LastOrDefault(record => record.OperationLabel.Contains("Inclus", StringComparison.OrdinalIgnoreCase));
            var exclusion = events.LastOrDefault(record => record.OperationLabel.Contains("Exclus", StringComparison.OrdinalIgnoreCase));
            var latest = events.LastOrDefault();
            var historicalName = latest is null ? "" : new CooperadoHistoryRow(latest, current?.Name).Name;
            var inclusionDate = inclusion?.CreatedAt.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)
                ?? current?.LinkedAt ?? "";
            csv.AppendLine(string.Join(";", new[]
            {
                CooperadoHistoryRow.FormatDocument(document),
                current?.Name ?? historicalName,
                current is null ? "EXCLUÍDO" : "VINCULADO",
                inclusionDate,
                exclusion?.CreatedAt.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture) ?? "",
                latest?.OperationLabel ?? (current is null ? "" : "Vínculo confirmado na base ANTT"),
                latest?.CreatedAt.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture) ?? "",
                latest?.UserLabel ?? ""
            }.Select(Csv)));
        }

        File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
        return path;
    }

    private static string Csv(string value)
    {
        value ??= "";
        if (value.TrimStart().StartsWith('=') || value.TrimStart().StartsWith('+') ||
            value.TrimStart().StartsWith('-') || value.TrimStart().StartsWith('@')) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
