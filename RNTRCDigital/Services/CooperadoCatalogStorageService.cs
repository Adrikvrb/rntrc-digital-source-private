using System.IO;
using System.Text;
using System.Text.Json;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

internal sealed class CooperadoCatalogStorageService
{
    private static readonly SemaphoreSlim StorageGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly HistoryStorageService _historyStorageService;
    private readonly string _localRoot;

    public CooperadoCatalogStorageService(HistoryStorageService historyStorageService)
    {
        _historyStorageService = historyStorageService;
        _localRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Coopertral",
            "RNTRCDigital",
            "BaseCooperados");
    }

    public async Task<CooperadoCatalogSnapshot?> LoadLatestAsync(
        CancellationToken cancellationToken = default)
    {
        await StorageGate.WaitAsync(cancellationToken);
        try
        {
            _historyStorageService.RefreshSharedConnection();
            var sharedPath = GetSharedSnapshotPath();
            return await Task.Run(
                () => Newest(
                    ReadSnapshot(sharedPath),
                    ReadSnapshot(GetLocalSnapshotPath())),
                cancellationToken);
        }
        finally
        {
            StorageGate.Release();
        }
    }

    public async Task<CooperadoCatalogSnapshot?> LoadOrCreateQuickCatalogSeedAsync(
        CooperadoCatalogSnapshot? initialAnttSnapshot,
        CancellationToken cancellationToken = default)
    {
        await StorageGate.WaitAsync(cancellationToken);
        try
        {
            _historyStorageService.RefreshSharedConnection();
            var sharedPath = GetSharedQuickCatalogSeedPath();
            var localPath = GetLocalQuickCatalogSeedPath();
            var sharedSeed = ReadSnapshot(sharedPath, "Carga inicial do cadastro rápido de cooperados");
            var localSeed = ReadSnapshot(localPath, "Carga inicial do cadastro rápido de cooperados");
            var seed = sharedSeed ?? localSeed;

            if (seed is null && initialAnttSnapshot is { Items.Count: > 0 })
            {
                seed = initialAnttSnapshot with
                {
                    Items = initialAnttSnapshot.Items
                        .Where(item =>
                            CooperadoRequest.IsValidDocument(item.Document) &&
                            !string.IsNullOrWhiteSpace(item.Name))
                        .GroupBy(item => CooperadoRequest.Digits(item.Document), StringComparer.Ordinal)
                        .Select(group => group.First() with
                        {
                            Document = CooperadoRequest.Digits(group.First().Document),
                            Name = group.First().Name.Trim()
                        })
                        .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(item => item.Document, StringComparer.Ordinal)
                        .ToArray()
                };
            }

            if (seed is null || seed.Items.Count == 0)
            {
                return null;
            }

            if (sharedPath is not null &&
                (sharedSeed is null || !SameSnapshot(sharedSeed, seed)))
            {
                await Task.Run(() => WriteJsonAtomically(sharedPath, seed), cancellationToken);
            }

            if (localSeed is null || !SameSnapshot(localSeed, seed))
            {
                await Task.Run(() => WriteJsonAtomically(localPath, seed), cancellationToken);
            }

            return seed;
        }
        finally
        {
            StorageGate.Release();
        }
    }

    public async Task<CooperadoCatalogSaveResult> SaveAsync(
        IReadOnlyList<CooperadoCatalogEntry> items,
        string govUserName,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            throw new InvalidDataException(
                "A leitura retornou zero cooperados. A fotografia anterior foi preservada para evitar perda por falha de interpretação.");
        }

        var normalized = items
            .Select(item => item with
            {
                Document = CooperadoRequest.Digits(item.Document),
                Name = item.Name.Trim(),
                BirthDate = item.BirthDate.Trim(),
                LinkedAt = item.LinkedAt.Trim(),
                Details = item.Details.Trim()
            })
            .Where(item => item.Document.Length is 11 or 14 && !string.IsNullOrWhiteSpace(item.Name))
            .GroupBy(item => item.Document, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Document, StringComparer.Ordinal)
            .ToArray();
        if (normalized.Length == 0)
        {
            throw new InvalidDataException(
                "Nenhum registro válido foi interpretado. A fotografia anterior foi preservada.");
        }

        await StorageGate.WaitAsync(cancellationToken);
        try
        {
            _historyStorageService.RefreshSharedConnection();
            var sharedPath = GetSharedSnapshotPath();
            var localPath = GetLocalSnapshotPath();
            var previous = Newest(ReadSnapshot(sharedPath), ReadSnapshot(localPath));
            var snapshot = new CooperadoCatalogSnapshot(
                DateTime.UtcNow,
                string.IsNullOrWhiteSpace(govUserName) ? "Conta gov.br" : govUserName.Trim(),
                Environment.MachineName,
                normalized);
            var comparison = Compare(previous, snapshot);

            if (sharedPath is not null)
            {
                await Task.Run(() =>
                {
                    WriteJsonAtomically(sharedPath, snapshot);
                    AppendChanges(GetSharedChangesPath()!, comparison.Changes);
                }, cancellationToken);
            }

            await Task.Run(() => WriteJsonAtomically(localPath, snapshot), cancellationToken);
            var location = sharedPath is null
                ? "A cópia foi salva somente neste computador porque a pasta compartilhada não foi localizada."
                : "A base compartilhada e a cópia local foram atualizadas.";
            return new CooperadoCatalogSaveResult(
                normalized.Length,
                comparison.Added,
                comparison.Removed,
                comparison.Changed,
                $"Conferência concluída: {normalized.Length} cooperado(s); " +
                $"{comparison.Added} inclusão(ões), {comparison.Removed} retirada(s) e " +
                $"{comparison.Changed} alteração(ões) desde a fotografia anterior. {location}");
        }
        finally
        {
            StorageGate.Release();
        }
    }

    private string GetLocalSnapshotPath() =>
        Path.Combine(_localRoot, "cooperados-atual.json");

    private string GetLocalQuickCatalogSeedPath() =>
        Path.Combine(_localRoot, "cadastro-rapido-inicial.json");

    private string? GetSharedSnapshotPath() =>
        _historyStorageService.SharedRoot is null
            ? null
            : Path.Combine(
                _historyStorageService.SharedRoot,
                "BaseCooperados",
                "cooperados-atual.json");

    private string? GetSharedQuickCatalogSeedPath() =>
        _historyStorageService.SharedRoot is null
            ? null
            : Path.Combine(
                _historyStorageService.SharedRoot,
                "BaseCooperados",
                "cadastro-rapido-inicial.json");

    private string? GetSharedChangesPath() =>
        _historyStorageService.SharedRoot is null
            ? null
            : Path.Combine(
                _historyStorageService.SharedRoot,
                "BaseCooperados",
                $"alteracoes-cooperados_{SanitizeFileName(Environment.MachineName)}_" +
                $"{_historyStorageService.DeviceId[..8]}.jsonl");

    private CooperadoCatalogSnapshot? ReadSnapshot(
        string? path,
        string storageLabel = "Base vinculada de cooperados")
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var activeFailure = File.Exists(path)
            ? "A fotografia principal dos cooperados não contém registros válidos."
            : "A fotografia principal dos cooperados não foi encontrada.";
        foreach (var candidate in DurableStorageFile.EnumerateRecoveryCandidates(path))
        {
            var candidateIsOriginal = string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase);
            try
            {
                var snapshot = JsonSerializer.Deserialize<CooperadoCatalogSnapshot>(
                    File.ReadAllText(candidate),
                    JsonOptions);
                if (snapshot is { Items.Count: > 0 })
                {
                    if (candidateIsOriginal)
                    {
                        DurableStorageFile.PreserveCurrentVersion(path);
                    }
                    else
                    {
                        _historyStorageService.ReportStorageRecovery(
                            storageLabel,
                            path,
                            candidate,
                            null,
                            snapshot.Items.Count,
                            null,
                            activeFailure);
                        DurableStorageFile.TryRestoreTextFromBackup(path, candidate);
                    }
                    return snapshot;
                }
                if (candidateIsOriginal)
                    activeFailure = "A fotografia principal dos cooperados está vazia ou incompleta.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                if (candidateIsOriginal)
                    activeFailure = "A fotografia principal dos cooperados não pôde ser interpretada: " + ex.Message;
            }
        }
        return null;
    }

    private static bool SameSnapshot(
        CooperadoCatalogSnapshot first,
        CooperadoCatalogSnapshot second) =>
        first.CapturedAtUtc == second.CapturedAtUtc &&
        first.Items.SequenceEqual(second.Items);

    private static CooperadoCatalogSnapshot? Newest(
        CooperadoCatalogSnapshot? first,
        CooperadoCatalogSnapshot? second)
    {
        if (first is null)
        {
            return second;
        }

        if (second is null)
        {
            return first;
        }

        return first.CapturedAtUtc >= second.CapturedAtUtc ? first : second;
    }

    private static CatalogComparison Compare(
        CooperadoCatalogSnapshot? previous,
        CooperadoCatalogSnapshot current)
    {
        if (previous is null)
        {
            return new CatalogComparison(
                current.Items.Count,
                0,
                0,
                current.Items.Select(item => CreateChange("INCLUSÃO INICIAL", item)).ToArray());
        }

        var oldItems = previous.Items.ToDictionary(item => item.Document, StringComparer.Ordinal);
        var newItems = current.Items.ToDictionary(item => item.Document, StringComparer.Ordinal);
        var changes = new List<CooperadoCatalogChange>();
        var added = 0;
        var removed = 0;
        var changed = 0;
        foreach (var item in current.Items)
        {
            if (!oldItems.TryGetValue(item.Document, out var oldItem))
            {
                added++;
                changes.Add(CreateChange("INCLUSÃO", item));
            }
            else if (oldItem != item)
            {
                changed++;
                changes.Add(CreateChange("ALTERAÇÃO", item));
            }
        }

        foreach (var item in previous.Items.Where(item => !newItems.ContainsKey(item.Document)))
        {
            removed++;
            changes.Add(CreateChange("RETIRADA", item));
        }

        return new CatalogComparison(added, removed, changed, changes);
    }

    private static CooperadoCatalogChange CreateChange(
        string type,
        CooperadoCatalogEntry item) =>
        new(
            DateTime.UtcNow,
            type,
            item.Document,
            item.Name,
            Environment.MachineName);

    private static void WriteJsonAtomically<T>(string path, T value)
    {
        DurableStorageFile.WriteTextAtomically(
            path,
            JsonSerializer.Serialize(value, JsonOptions),
            new UTF8Encoding(false));
    }

    private static void AppendChanges(
        string path,
        IReadOnlyList<CooperadoCatalogChange> changes)
    {
        if (changes.Count == 0)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        foreach (var changeBatch in changes.Chunk(DurableStorageFile.MaximumDataLinesPerFile))
        {
            var segmentPath = DurableStorageFile.GetWritableSegmentPath(
                path,
                hasHeader: false,
                requiredDataLines: changeBatch.Length);
            var content = string.Join(
                Environment.NewLine,
                changeBatch.Select(change => JsonSerializer.Serialize(change, JsonOptions))) +
                Environment.NewLine;
            for (var attempt = 1; attempt <= 4; attempt++)
            {
                try
                {
                    DurableStorageFile.PrepareForAppend(segmentPath);
                    using var stream = new FileStream(
                        segmentPath,
                        FileMode.Append,
                        FileAccess.Write,
                        FileShare.Read);
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                    writer.Write(content);
                    break;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(200 * attempt);
                }
            }
        }
    }

    private sealed record CooperadoCatalogChange(
        DateTime OccurredAtUtc,
        string Type,
        string Document,
        string Name,
        string ComputerName);

    private sealed record CatalogComparison(
        int Added,
        int Removed,
        int Changed,
        IReadOnlyList<CooperadoCatalogChange> Changes);

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(value
            .Select(character => invalid.Contains(character) ? '_' : character)
            .ToArray()).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "computador" : sanitized;
    }
}
