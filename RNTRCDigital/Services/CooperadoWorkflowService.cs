using System.Net.Http;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

public sealed record CooperadoPageState
{
    public string State { get; init; } = "";
    public string Error { get; init; } = "";
    public string OrderPath { get; init; } = "";
    public int Page { get; init; }
    public int TotalPages { get; init; }
    public string Signature { get; init; } = "";
    public bool CanNext { get; init; }
    public bool Found { get; init; }
    public string Name { get; init; } = "";
    public string Document { get; init; } = "";
    public string BirthDate { get; init; } = "";
    public string Details { get; init; } = "";
    public IReadOnlyList<CooperadoCatalogEntry> Items { get; init; } = [];
}
public sealed record CooperadoWorkflowResult(
    bool Succeeded,
    int PagesChecked,
    string Message,
    IReadOnlyList<CooperadoCatalogEntry>? Cooperados = null)
{
    public string ResolvedName { get; init; } = "";
    public IReadOnlyList<CooperadoOperationResult> Operations { get; init; } = [];
    public bool OrderMayRemainOpen { get; init; }
}
public sealed record CooperadoOperationResult(
    CooperadoRequest Request,
    string ResolvedName,
    bool Succeeded,
    string Message);

public sealed class CooperadoWorkflowService(
    Func<string, Task<CooperadoPageState>> portal,
    Func<bool> authorized,
    Action<string> report,
    Func<Task>? pause = null,
    Action<CooperadoRequest>? selectRequest = null)
{
    private readonly Func<Task> _pause = pause ?? (() => Task.Delay(500));
    private int _pagesChecked;
    private const int MaximumPages = 1000;
    private const int MaximumProcessingAttempts = 4;
    private const int MaximumConsecutiveReadFailures = 4;
    private string _stage = "abertura";
    private bool _orderCreated;
    private IReadOnlyList<CooperadoCatalogEntry> _lastCompleteSnapshot = [];

    public Task<CooperadoWorkflowResult> RunAsync(CooperadoRequest request) => RunBatchAsync([request]);

    public async Task<CooperadoWorkflowResult> RunBatchAsync(IReadOnlyList<CooperadoRequest> requests)
    {
        var results = new Dictionary<string, CooperadoOperationResult>(StringComparer.Ordinal);
        try
        {
            RequireAccess();
            if (requests.Count == 0)
                throw new InvalidOperationException("Adicione ao menos um cooperado ao pedido.");
            if (requests.Any(request => !CooperadoRequest.IsValidDocument(request.Document) ||
                                        string.IsNullOrWhiteSpace(request.ExpectedName)))
                throw new InvalidOperationException("Informe um CPF/CNPJ válido e um nome de referência. O CPF/CNPJ é o identificador principal.");
            if (requests.GroupBy(request => CooperadoRequest.Digits(request.Document)).Any(group => group.Count() > 1))
                throw new InvalidOperationException("O mesmo CPF/CNPJ não pode aparecer mais de uma vez no pedido.");
            await WaitAsync("prepare", "ready");
            _stage = "criação do pedido";
            await ActAsync("create");
            _orderCreated = true;
            await WaitAsync("order", "order");
            await ActAsync("tab");
            var pending = requests.ToList();
            for (var processingAttempt = 1;
                 processingAttempt <= MaximumProcessingAttempts && pending.Count > 0;
                 processingAttempt++)
            {
                var failedThisPass = new List<CooperadoRequest>();
                foreach (var request in pending)
                {
                    selectRequest?.Invoke(request);
                    report($"Tentativa {processingAttempt}/{MaximumProcessingAttempts} — " +
                        $"{request.OperationLabel.ToLowerInvariant()} de " +
                        $"{CooperadoHistoryRow.FormatDocument(request.Document)}.");
                    try
                    {
                        var resolvedName = await ApplyRequestAsync(
                            request,
                            allowAlreadyApplied: processingAttempt > 1);
                        results[CooperadoRequest.Digits(request.Document)] = new(
                            request,
                            resolvedName,
                            true,
                            BuildSuccessMessage(request, resolvedName));
                    }
                    catch (Exception ex)
                    {
                        var errorMessage = SafeError.Message(ex) + $" Etapa: {_stage}.";
                        report($"{request.OperationLabel} de {CooperadoHistoryRow.FormatDocument(request.Document)}: {errorMessage}");
                        var canRetry = ex is not CooperadoBusinessException &&
                            processingAttempt < MaximumProcessingAttempts;
                        if (!await RecoverOrderScreenAsync())
                            throw new InvalidOperationException(
                                "Não foi possível recuperar a tela do pedido depois do erro em " +
                                CooperadoHistoryRow.FormatDocument(request.Document) + ". " + errorMessage);
                        if (canRetry)
                        {
                            failedThisPass.Add(request);
                            report($"A tentativa {processingAttempt}/{MaximumProcessingAttempts} falhou. " +
                                "Este cooperado será repetido depois dos demais.");
                        }
                        else
                        {
                            results[CooperadoRequest.Digits(request.Document)] = new(
                                request,
                                request.ExpectedName.Trim(),
                                false,
                                errorMessage);
                        }
                    }
                }

                pending = failedThisPass;
                if (pending.Count > 0 && processingAttempt < MaximumProcessingAttempts)
                {
                    report($"Passagem {processingAttempt} concluída. Repetindo {pending.Count} cooperado(s) " +
                        $"com erro na tentativa {processingAttempt + 1}/{MaximumProcessingAttempts}.");
                    await _pause();
                }
            }

            var operations = requests.Select(request =>
            {
                var key = CooperadoRequest.Digits(request.Document);
                return results.TryGetValue(key, out var result)
                    ? result
                    : new CooperadoOperationResult(
                        request,
                        request.ExpectedName.Trim(),
                        false,
                        "O item não chegou a ser processado.");
            }).ToArray();
            var completed = operations.Where(item => item.Succeeded).ToArray();
            var failed = operations.Where(item => !item.Succeeded).ToArray();
            if (completed.Length == 0)
            {
                await CancelCurrentOrderAsync();
                var cancelledMessage =
                    $"Nenhuma das {operations.Length} alteração(ões) de cooperado pôde ser registrada. " +
                    "O pedido vazio foi cancelado na ANTT. " +
                    string.Join(" ", failed.Select(item =>
                        $"{item.Request.OperationLabel} {CooperadoHistoryRow.FormatDocument(item.Request.Document)}: {item.Message}"));
                return new(true, _pagesChecked, cancelledMessage, _lastCompleteSnapshot)
                {
                    ResolvedName = operations.Length == 1 ? operations[0].ResolvedName : "",
                    Operations = operations
                };
            }

            _stage = "finalização";
            await WaitAsync("open-finalize", "final-dialog", maxAttempts: 40);
            await ActAsync("final-confirm");
            await WaitAsync("summary", "summary");
            _orderCreated = false;
            var message = $"Pedido finalizado pela ANTT com {completed.Length} alteração(ões) de cooperado confirmada(s)" +
                (failed.Length == 0 ? "." : $" e {failed.Length} item(ns) com erro.") + " " +
                string.Join(" ", operations.Select(item =>
                    item.Succeeded
                        ? item.Message
                        : $"{item.Request.OperationLabel} não concluída para " +
                          $"{CooperadoHistoryRow.FormatDocument(item.Request.Document)}: {item.Message}"));
            return new(true, _pagesChecked, message,
                _lastCompleteSnapshot)
            {
                ResolvedName = operations.Length == 1 ? operations[0].ResolvedName : "",
                Operations = operations
            };
        }
        catch (Exception ex)
        {
            var operations = requests.Select(request =>
            {
                var key = CooperadoRequest.Digits(request.Document);
                return results.TryGetValue(key, out var result)
                    ? result
                    : new CooperadoOperationResult(
                        request,
                        request.ExpectedName.Trim(),
                        false,
                        "O lote foi interrompido antes da conclusão deste item.");
            }).ToArray();
            return new(false, _pagesChecked, SafeError.Message(ex) +
                $" Etapa: {_stage}. Páginas verificadas: {_pagesChecked}." +
                (_orderCreated ? " Um pedido foi criado; se não foi finalizado, confira-o antes de iniciar outro." : ""),
                _lastCompleteSnapshot)
            {
                ResolvedName = operations.Length == 1 ? operations[0].ResolvedName : "",
                Operations = operations,
                OrderMayRemainOpen = _orderCreated
            };
        }
    }

    private async Task<string> ApplyRequestAsync(
        CooperadoRequest request,
        bool allowAlreadyApplied)
    {
        selectRequest?.Invoke(request);
        var requestedDocument = CooperadoRequest.Digits(request.Document);
        var resolvedName = request.ExpectedName.Trim();
        CooperadoPageState? match = null;
        if (request.OperationType == OperationType.Exclude)
            match = await ScanAsync(request, stopWhenFound: true);
        else if (allowAlreadyApplied)
            match = await ScanAsync(request);
        if (request.OperationType == OperationType.Exclude)
        {
            if (match?.Found != true)
            {
                if (allowAlreadyApplied)
                {
                    report($"O CPF/CNPJ {CooperadoHistoryRow.FormatDocument(request.Document)} já não consta na lista. " +
                        "A exclusão da tentativa anterior foi considerada registrada.");
                    return resolvedName;
                }
                throw new CooperadoBusinessException(
                    $"Cooperado {requestedDocument} não encontrado após verificar {_pagesChecked} página(s), até o final comprovado da lista.");
            }
            if (CooperadoRequest.Digits(match.Document) != requestedDocument)
                throw new InvalidOperationException("O CPF/CNPJ do cooperado mudou antes da confirmação de exclusão.");
            resolvedName = string.IsNullOrWhiteSpace(match.Name) ? resolvedName : match.Name.Trim();
            ReportNameCheck(request, resolvedName);
            _stage = "confirmação de exclusão";
            await WaitAsync("open-delete", "delete-dialog", maxAttempts: 40);
            await ActAsync("delete-confirm");
            await WaitAsync("delete-success", "delete-success");
            await WaitAsync("table", "table");
            if ((await ScanAsync(request)).Found)
                throw new InvalidOperationException("A ANTT não confirmou a retirada do cooperado da lista do pedido.");
        }
        else
        {
            if (match?.Found == true)
            {
                if (allowAlreadyApplied)
                {
                    resolvedName = string.IsNullOrWhiteSpace(match.Name) ? resolvedName : match.Name.Trim();
                    ReportNameCheck(request, resolvedName);
                    report($"O CPF/CNPJ {CooperadoHistoryRow.FormatDocument(request.Document)} já consta na lista. " +
                        "A inclusão da tentativa anterior foi considerada registrada.");
                    return resolvedName;
                }
                throw new CooperadoBusinessException("O CPF/CNPJ já consta na lista de cooperados: " + match.Details);
            }
            _stage = "inclusão do cooperado";
            await WaitAsync("open-add", "add-dialog", maxAttempts: 40);
            await ActAsync("fill");
            var fields = await WaitAsync("fields", "fields");
            if (CooperadoRequest.Digits(fields.Document) != requestedDocument)
                throw new InvalidOperationException("O CPF/CNPJ retornado pela ANTT diverge do cooperado solicitado.");
            resolvedName = string.IsNullOrWhiteSpace(fields.Name) ? resolvedName : fields.Name.Trim();
            ReportNameCheck(request, resolvedName);
            await ActAsync("save");
            await WaitAsync("include-success", "include-success");
            await WaitAsync("table", "table");
            var savedMatch = await ScanAsync(request);
            if (!savedMatch.Found)
                throw new InvalidOperationException("A inclusão não foi confirmada na lista de cooperados do pedido.");
            if (CooperadoRequest.Digits(savedMatch.Document) != requestedDocument)
                throw new InvalidOperationException("A ANTT confirmou um CPF/CNPJ diferente do solicitado.");
            resolvedName = string.IsNullOrWhiteSpace(savedMatch.Name) ? resolvedName : savedMatch.Name.Trim();
        }
        return resolvedName;
    }

    private void ReportNameCheck(CooperadoRequest request, string resolvedName)
    {
        report(CooperadoRequest.NamesAreSimilar(request.ExpectedName, resolvedName)
            ? $"CPF/CNPJ confirmado pela ANTT. Nome compatível: {resolvedName}."
            : $"CPF/CNPJ confirmado pela ANTT. Nome de referência: {request.ExpectedName}; " +
              $"nome oficial retornado: {resolvedName}. O CPF/CNPJ permanece como identificador principal.");
    }

    private static string BuildSuccessMessage(CooperadoRequest request, string resolvedName)
    {
        var nameDetail = CooperadoRequest.NamesAreSimilar(request.ExpectedName, resolvedName)
            ? ""
            : $" Nome informado: {request.ExpectedName}; nome oficial confirmado pela ANTT: {resolvedName}.";
        return request.OperationLabel + " confirmada para " + resolvedName + " — " +
            CooperadoHistoryRow.FormatDocument(request.Document) + "." + nameDetail;
    }

    private async Task<bool> RecoverOrderScreenAsync()
    {
        _stage = "recuperação da tela do pedido";
        try
        {
            await WaitAsync("recover", "table");
            return true;
        }
        catch (Exception ex)
        {
            report("A tela do pedido não pôde ser recuperada: " + SafeError.Message(ex));
            return false;
        }
    }

    private async Task CancelCurrentOrderAsync()
    {
        _stage = "cancelamento do pedido vazio";
        await WaitAsync("open-cancel", "cancel-dialog", maxAttempts: 40);
        await ActAsync("cancel-confirm");
        await WaitAsync("cancelled", "cancelled");
        _orderCreated = false;
    }

    public async Task<CooperadoWorkflowResult> ReadCatalogAsync()
    {
        try
        {
            RequireAccess();
            await WaitAsync("prepare", "ready");
            _stage = "criação do pedido temporário de conferência";
            await ActAsync("create");
            _orderCreated = true;
            await WaitAsync("order", "order");
            await ActAsync("tab");

            await ScanAsync(null);

            _stage = "cancelamento do pedido temporário";
            await WaitAsync("open-cancel", "cancel-dialog", maxAttempts: 40);
            await ActAsync("cancel-confirm");
            await WaitAsync("cancelled", "cancelled");
            _orderCreated = false;

            return new(
                true,
                _pagesChecked,
                $"Leitura completa confirmada: {_lastCompleteSnapshot.Count} cooperado(s) localizado(s) e pedido temporário cancelado.",
                _lastCompleteSnapshot);
        }
        catch (Exception ex)
        {
            return new(
                false,
                _pagesChecked,
                SafeError.Message(ex) +
                $" Etapa: {_stage}. Páginas verificadas: {_pagesChecked}." +
                (_orderCreated
                    ? " O pedido temporário foi criado e pode ter permanecido aberto; confira-o antes de iniciar outro."
                    : ""),
                _lastCompleteSnapshot);
        }
    }

    private async Task TrySetPageSize100Async()
    {
        _stage = "ajuste para 100 cooperados por página";
        // Após abrir a aba, a ANTT ainda substitui a grade e o seletor por AJAX.
        // Dê ao primeiro carregamento a mesma oportunidade de estabilizar que as repetições.
        await _pause();
        await _pause();
        const int maximumAttempts = 3;
        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            report($"Tentativa {attempt}/{maximumAttempts} de configurar 100 cooperados por página.");
            var readiness = await WaitForStablePageSizeControlAsync(maxAttempts: 30);
            if (readiness is { State: "ready", Table: var readyTable })
            {
                report(
                    $"Lista de cooperados já está configurada com até 100 registros por página " +
                    $"({readyTable.Items.Count} registro(s) nesta página).");
                return;
            }

            if (readiness is null)
            {
                report($"Tentativa {attempt}/{maximumAttempts}: a grade ou a opção 100 ainda não ficou disponível.");
            }
            else if (readiness is { State: "selected-100" })
            {
                report($"Tentativa {attempt}/{maximumAttempts}: 100 está selecionado, " +
                    "mas aguardando a confirmação pela grade de cooperados.");
                var loadedTable = await WaitForConfirmedPageSize100Async(maxAttempts: 20);
                if (loadedTable is not null)
                {
                    report($"Lista de cooperados confirmada com até 100 registros por página " +
                        $"({loadedTable.Items.Count} registro(s) nesta página).");
                    return;
                }
                report($"Tentativa {attempt}/{maximumAttempts}: a grade ainda não confirmou a mudança.");
            }
            else
            {
                var change = await ReadAsync("page-size-100");
                if (change.State == "ready")
                {
                    report("A lista já foi confirmada com 100 cooperados por página.");
                    return;
                }

                if (change.State == "acted")
                {
                    report(
                        $"Tentativa {attempt}/{maximumAttempts}: alteração para 100 solicitada. " +
                        "Observando o carregamento da ANTT.");
                    await _pause();
                    await _pause();
                    var loadedTable = await WaitForConfirmedPageSize100Async(maxAttempts: 20);
                    if (loadedTable is not null)
                    {
                        report(
                            $"Lista de cooperados confirmada com até 100 registros por página " +
                            $"({loadedTable.Items.Count} registro(s) nesta página).");
                        return;
                    }
                    report($"Tentativa {attempt}/{maximumAttempts}: a ANTT não confirmou os 100 registros no intervalo observado.");
                }
                else
                {
                    report($"Tentativa {attempt}/{maximumAttempts}: o seletor foi recriado antes da alteração.");
                }
            }

            if (attempt < maximumAttempts)
            {
                report("Aguardando 2 segundos antes da próxima tentativa de configurar 100 registros.");
                for (var interval = 0; interval < 4; interval++)
                    await _pause();
            }
        }

        report(
            "A ANTT não confirmou 100 registros após 3 tentativas. " +
            "A conferência continuará normalmente com a paginação atual do portal.");
    }

    private async Task<(string State, CooperadoPageState Table)?> WaitForStablePageSizeControlAsync(
        int maxAttempts)
    {
        var stableState = "";
        var stableCount = 0;
        CooperadoPageState? stableTable = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                var pageSize = await ReadAsync("page-size-status");
                if (pageSize.State is "ready" or "selected-100" or "page-size-needed")
                {
                    var table = await ReadAsync("table");
                    if (table.State == "table")
                    {
                        stableCount = stableTable is not null &&
                                      SameStableState(stableTable, table) &&
                                      stableState == pageSize.State
                            ? stableCount + 1
                            : 1;
                        stableTable = table;
                        stableState = pageSize.State;
                        if (stableCount >= 4)
                            return (pageSize.State, table);
                    }
                    else
                    {
                        stableTable = null;
                        stableState = "";
                        stableCount = 0;
                    }
                }
                else
                {
                    stableTable = null;
                    stableState = "";
                    stableCount = 0;
                }
            }
            catch
            {
                stableTable = null;
                stableState = "";
                stableCount = 0;
            }

            await _pause();
        }
        return null;
    }

    private async Task<CooperadoPageState?> WaitForConfirmedPageSize100Async(int maxAttempts)
    {
        CooperadoPageState? stableTable = null;
        var stableCount = 0;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                var pageSize = await ReadAsync("page-size-status");
                if (pageSize.State == "ready")
                {
                    var table = await ReadAsync("table");
                    if (table.State == "table")
                    {
                        stableCount = stableTable is not null && SameStableState(stableTable, table)
                            ? stableCount + 1
                            : 1;
                        stableTable = table;
                        if (stableCount >= 3 &&
                            (await ReadAsync("page-size-status")).State == "ready")
                            return table;
                    }
                    else
                    {
                        stableTable = null;
                        stableCount = 0;
                    }
                }
                else
                {
                    stableTable = null;
                    stableCount = 0;
                }
            }
            catch
            {
                stableTable = null;
                stableCount = 0;
            }

            await _pause();
        }
        return null;
    }

    private async Task<CooperadoPageState> ScanAsync(
        CooperadoRequest? request,
        bool stopWhenFound = false)
    {
        var scanStage = request is null
            ? "leitura paginada de todos os cooperados"
            : "pesquisa paginada do cooperado";

        // A ANTT pode recriar a aba após incluir/excluir e voltar o PageCount para 20.
        // Por isso toda nova varredura tenta novamente 100 e só então inicia a paginação.
        _stage = scanStage;

        await WaitAsync("first", "first", maxAttempts: 80);
        await TrySetPageSize100Async();
        _stage = scanStage;
        var current = await WaitAsync("table", "table");
        var signatures = new HashSet<string>(StringComparer.Ordinal);
        var catalog = new Dictionary<string, CooperadoCatalogEntry>(StringComparer.Ordinal);
        CooperadoPageState? match = null;
        for (var index = 0; index < MaximumPages; index++)
        {
            RequireAccess();
            var pageNumber = index + 1;
            var pageState = current with
            {
                Page = pageNumber,
                TotalPages = current.CanNext ? 0 : pageNumber
            };
            if (!signatures.Add(pageState.Signature))
                throw new InvalidOperationException("A paginação repetiu seu conteúdo. Busca interrompida para evitar um ciclo.");
            _pagesChecked++;
            report($"Conferindo cooperados: página {pageNumber}.");
            foreach (var item in pageState.Items)
            {
                var key = CooperadoRequest.Digits(item.Document);
                if (key.Length is not (11 or 14))
                {
                    continue;
                }

                if (catalog.ContainsKey(key))
                {
                    throw new InvalidOperationException(
                        "O mesmo CPF/CNPJ apareceu em mais de uma posição durante a paginação: " + key + ".");
                }

                catalog[key] = item with { Document = key };
            }
            if (request is not null && pageState.Found)
            {
                if (stopWhenFound)
                    return pageState;

                match ??= pageState;
            }
            if (!pageState.CanNext)
            {
                if (catalog.Count == 0)
                {
                    throw new InvalidOperationException(
                        "A leitura chegou ao final, mas nenhum cooperado válido foi interpretado. A fotografia anterior será preservada.");
                }

                _lastCompleteSnapshot = catalog.Values
                    .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(item => item.Document, StringComparer.Ordinal)
                    .ToArray();
                return match ?? pageState with
                {
                    Found = false,
                    Name = "",
                    Document = "",
                    BirthDate = "",
                    Details = "",
                    Items = _lastCompleteSnapshot
                };
            }
            var previousSignature = pageState.Signature;
            await ActAsync("next");
            current = await WaitAsync("table", "table",
                value => value.Signature != previousSignature);
        }
        throw new InvalidOperationException($"Limite de {MaximumPages} páginas atingido sem comprovar o final da lista.");
    }

    private async Task<CooperadoPageState> GoToPageAsync(int targetPage)
    {
        if (targetPage < 1 || targetPage > MaximumPages)
            throw new InvalidOperationException("A página confirmada do cooperado é inválida.");

        await WaitAsync("first", "first", maxAttempts: 80);
        var current = await WaitAsync("table", "table");
        for (var pageNumber = 1; pageNumber < targetPage; pageNumber++)
        {
            if (!current.CanNext)
                throw new InvalidOperationException("A página confirmada do cooperado não está mais disponível.");
            var previousSignature = current.Signature;
            await ActAsync("next");
            current = await WaitAsync("table", "table",
                value => value.Signature != previousSignature);
        }

        return current with
        {
            Page = targetPage,
            TotalPages = current.CanNext ? 0 : targetPage
        };
    }
    private void RequireAccess()
    {
        if (!authorized()) throw new UnauthorizedAccessException(
            "Esta sessão não possui permissão para consultar ou alterar cooperados.");
    }
    private async Task<CooperadoPageState> ReadAsync(string action)
    {
        RequireAccess();
        var value = await portal(action);
        if (!string.IsNullOrWhiteSpace(value.Error))
        {
            if (IsAlreadyRegisteredError(value.Error))
                throw new CooperadoBusinessException(
                    "A ANTT informou que o cooperado já está cadastrado. Nenhuma nova inclusão foi realizada.");
            throw new InvalidOperationException("ANTT: " + value.Error);
        }
        return value;
    }

    private static bool IsAlreadyRegisteredError(string message)
    {
        var normalized = string.Concat(message
            .Normalize(System.Text.NormalizationForm.FormD)
            .Where(char.IsLetterOrDigit))
            .ToUpperInvariant();
        return normalized.Contains("COOPERADOJACADASTRADO", StringComparison.Ordinal);
    }
    private async Task ActAsync(string action)
    {
        var value = await ReadAsync(action);
        // Cliques de alteração nunca são repetidos por timeout; somente a resposta é consultada.
        if (value.State != "acted") throw new InvalidOperationException(
            "O controle esperado não está disponível para " + action + ". Estado: " + value.State);
        await _pause();
    }
    private async Task<CooperadoPageState> WaitAsync(string action, string expected,
        Func<CooperadoPageState, bool>? condition = null, int maxAttempts = 120)
    {
        CooperadoPageState? stable = null;
        var consecutiveReadFailures = 0;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            CooperadoPageState value;
            try
            {
                value = await ReadAsync(action);
                consecutiveReadFailures = 0;
            }
            catch (Exception ex) when (IsTransientPortalReadFailure(ex))
            {
                consecutiveReadFailures++;
                stable = null;
                if (consecutiveReadFailures >= MaximumConsecutiveReadFailures)
                {
                    throw new TimeoutException(
                        $"A comunicação com a ANTT falhou {MaximumConsecutiveReadFailures} vezes seguidas " +
                        $"durante a etapa {action}.",
                        ex);
                }

                report(
                    $"A ANTT não respondeu durante a etapa {action}. Nova tentativa " +
                    $"{consecutiveReadFailures + 1}/{MaximumConsecutiveReadFailures}.");
                await _pause();
                continue;
            }

            if (value.State == expected && (condition?.Invoke(value) ?? true))
            {
                if (stable is not null && SameStableState(stable, value)) return value;
                stable = value;
            }
            else stable = null;
            await _pause();
        }
        throw new TimeoutException("A ANTT não confirmou a etapa " + action + " no tempo esperado.");
    }

    private static bool IsTransientPortalReadFailure(Exception exception)
    {
        if (exception is TimeoutException or OperationCanceledException or HttpRequestException)
        {
            return true;
        }

        if (exception is UnauthorizedAccessException or CooperadoBusinessException)
        {
            return false;
        }

        var message = string.Concat((exception.Message ?? string.Empty)
                .Normalize(System.Text.NormalizationForm.FormD)
                .Where(character => char.IsLetterOrDigit(character) || char.IsWhiteSpace(character)))
            .ToUpperInvariant();
        return message.Contains("WEBVIEW", StringComparison.Ordinal) ||
            message.Contains("NAVEGAC", StringComparison.Ordinal) ||
            message.Contains("CONEX", StringComparison.Ordinal) ||
            message.Contains("NETWORK", StringComparison.Ordinal) ||
            message.Contains("CARREG", StringComparison.Ordinal) ||
            message.Contains("TEMPORAR", StringComparison.Ordinal) ||
            message.Contains("DOCUMENTO", StringComparison.Ordinal);
    }

    private static bool SameStableState(CooperadoPageState first, CooperadoPageState second) =>
        first.State == second.State &&
        first.Page == second.Page &&
        first.TotalPages == second.TotalPages &&
        first.Signature == second.Signature &&
        first.Found == second.Found &&
        first.Details == second.Details &&
        first.Document == second.Document && first.Name == second.Name && first.BirthDate == second.BirthDate;

    private sealed class CooperadoBusinessException(string message) : InvalidOperationException(message);
}
