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
    IReadOnlyList<CooperadoCatalogEntry>? Cooperados = null);

public sealed class CooperadoWorkflowService(
    Func<string, Task<CooperadoPageState>> portal,
    Func<string, Task<bool>> confirm,
    Func<bool> authorized,
    Action<string> report,
    Func<Task>? pause = null)
{
    private readonly Func<Task> _pause = pause ?? (() => Task.Delay(500));
    private int _pagesChecked;
    private const int MaximumPages = 1000;
    private string _stage = "abertura";
    private bool _orderCreated;
    private IReadOnlyList<CooperadoCatalogEntry> _lastCompleteSnapshot = [];

    public async Task<CooperadoWorkflowResult> RunAsync(CooperadoRequest request)
    {
        try
        {
            RequireAccess();
            if (!CooperadoRequest.IsValidDocument(request.Document) || string.IsNullOrWhiteSpace(request.ExpectedName))
                throw new InvalidOperationException("Informe um CPF/CNPJ válido e o nome completo do cooperado.");
            await WaitAsync("prepare", "ready");
            if (!await confirm("Criar um pedido real de alteração de dados para " + request.OperationLabel.ToLowerInvariant() +
                "?\n\nCoopertral: 86.442.720/0001-22\nCooperado: " + request.ExpectedName + "\nCPF/CNPJ: " + request.Document))
                return new(false, 0, "Operação cancelada antes da criação do pedido.");
            _stage = "criação do pedido";
            await ActAsync("create");
            await WaitAsync("order", "order");
            _orderCreated = true;
            await ActAsync("tab");
            var match = await ScanAsync(request);
            if (request.OperationType == OperationType.Exclude)
            {
                if (!match.Found) throw new InvalidOperationException(
                    $"Cooperado não encontrado após verificar {_pagesChecked} página(s), até o final comprovado da lista.");
                _stage = "retorno à página do cooperado";
                await ActAsync("page:" + match.Page);
                match = await WaitAsync("table", "table", page => page.Page == match.Page && page.Found);
                if (!SameName(match.Name, request.ExpectedName))
                    throw new InvalidOperationException("O nome do cooperado mudou antes da confirmação de exclusão.");
                _stage = "confirmação de exclusão";
                if (!await confirm("Confirme os dados encontrados na ANTT antes de excluir:\n\n" + match.Details +
                    "\n\nCPF/CNPJ solicitado: " + request.Document + "\nExcluir este cooperado e finalizar o pedido?"))
                    throw new InvalidOperationException("Exclusão cancelada pelo usuário antes de alterar o cooperado.");
                await ActAsync("delete");
                await WaitAsync("delete-dialog", "delete-dialog");
                await ActAsync("delete-confirm");
                await WaitAsync("table", "table");
                if ((await ScanAsync(request)).Found)
                    throw new InvalidOperationException("A ANTT não confirmou a retirada do cooperado da lista do pedido.");
            }
            else
            {
                if (match.Found) throw new InvalidOperationException("O CPF/CNPJ já consta na lista de cooperados: " + match.Details);
                _stage = "inclusão do cooperado";
                await ActAsync("add");
                await WaitAsync("add-dialog", "add-dialog");
                await ActAsync("fill");
                var fields = await WaitAsync("fields", "fields");
                if (fields.Document != request.Document || !SameName(fields.Name, request.ExpectedName))
                    throw new InvalidOperationException("Os dados retornados pela ANTT divergem do cooperado solicitado.");

                if (!await confirm("Confirme os dados retornados pela ANTT/Receita Federal:\n\n" +
                    fields.Details + "\n\nSalvar a inclusão e finalizar o pedido?"))
                    throw new InvalidOperationException("Inclusão cancelada pelo usuário antes de salvar o cooperado.");
                await ActAsync("save");
                await WaitAsync("table", "table");
                if (!(await ScanAsync(request)).Found)
                    throw new InvalidOperationException("A inclusão não foi confirmada na lista de cooperados do pedido.");
            }

            _stage = "finalização";
            await ActAsync("finalize");
            await WaitAsync("final-dialog", "final-dialog");
            await ActAsync("final-confirm");
            await WaitAsync("summary", "summary");
            return new(true, _pagesChecked, request.OperationLabel + " confirmada pela ANTT para " +
                request.ExpectedName + " — " + request.Document + ". Pedido finalizado.",
                _lastCompleteSnapshot);
        }
        catch (Exception ex)
        {
            return new(false, _pagesChecked, SafeError.Message(ex) +
                $" Etapa: {_stage}. Páginas verificadas: {_pagesChecked}." +
                (_orderCreated ? " Um pedido foi criado; se não foi finalizado, confira-o antes de iniciar outro." : ""),
                _lastCompleteSnapshot);
        }
    }

    public async Task<CooperadoWorkflowResult> ReadCatalogAsync()
    {
        try
        {
            RequireAccess();
            await WaitAsync("prepare", "ready");
            if (!await confirm(
                "Para ler todos os cooperados, a ANTT exige a abertura temporária de um pedido vazio de Alteração de Dados.\n\n" +
                "O sistema percorrerá todas as páginas e cancelará esse pedido ao terminar. Deseja continuar?"))
            {
                return new(false, 0, "Atualização da base cancelada antes da criação do pedido.");
            }

            _stage = "criação do pedido temporário de conferência";
            await ActAsync("create");
            await WaitAsync("order", "order");
            _orderCreated = true;
            await ActAsync("tab");
            await ScanAsync(null);

            _stage = "cancelamento do pedido temporário";
            await ActAsync("cancel");
            await WaitAsync("cancel-dialog", "cancel-dialog");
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

    private async Task<CooperadoPageState> ScanAsync(CooperadoRequest? request)
    {
        _stage = request is null
            ? "leitura paginada de todos os cooperados"
            : "pesquisa paginada do cooperado";
        await ActAsync("first");
        var current = await WaitAsync("table", "table", value => value.Page == 1);
        var visited = new HashSet<int>();
        var signatures = new HashSet<string>(StringComparer.Ordinal);
        var catalog = new Dictionary<string, CooperadoCatalogEntry>(StringComparer.Ordinal);
        CooperadoPageState? match = null;
        for (var index = 0; index < MaximumPages; index++)
        {
            RequireAccess();
            if (!visited.Add(current.Page) || !signatures.Add(current.Signature))
                throw new InvalidOperationException("A paginação repetiu uma página ou seu conteúdo. Busca interrompida para evitar um ciclo.");
            _pagesChecked++;
            report($"Conferindo cooperados: página {current.Page} de {current.TotalPages}.");
            foreach (var item in current.Items)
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
            if (request is not null && current.Found)
            {
                match ??= current;
            }
            if (current.Page == current.TotalPages && !current.CanNext)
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
                if (request is not null && match is not null && !SameName(match.Name, request.ExpectedName))
                {
                    throw new InvalidOperationException(
                        "O CPF/CNPJ foi localizado, mas o nome diverge. Dados ANTT: " + match.Details);
                }

                return match ?? current with
                {
                    Found = false,
                    Name = "",
                    Document = "",
                    BirthDate = "",
                    Details = "",
                    Items = _lastCompleteSnapshot
                };
            }
            if (!current.CanNext || current.Page >= current.TotalPages)
                throw new InvalidOperationException("A ANTT apresentou uma paginação inconsistente; não foi possível comprovar o final.");
            var previous = current;
            await ActAsync("next");
            current = await WaitAsync("table", "table",
                value => value.Page == previous.Page + 1 && value.Signature != previous.Signature);
        }
        throw new InvalidOperationException($"Limite de {MaximumPages} páginas atingido sem comprovar o final da lista.");
    }
    private static bool SameName(string first, string second) => NormalizeName(first) == NormalizeName(second);
    private static string NormalizeName(string value) =>
        string.Concat(value.Normalize(System.Text.NormalizationForm.FormD)
            .Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private void RequireAccess()
    {
        if (!authorized()) throw new UnauthorizedAccessException(
            "Esta sessão não possui permissão para consultar ou alterar cooperados.");
    }
    private async Task<CooperadoPageState> ReadAsync(string action)
    {
        RequireAccess();
        var value = await portal(action);
        if (!string.IsNullOrWhiteSpace(value.Error)) throw new InvalidOperationException("ANTT: " + value.Error);
        return value;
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
        Func<CooperadoPageState, bool>? condition = null)
    {
        CooperadoPageState? stable = null;
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var value = await ReadAsync(action);
            if (value.State == expected && (condition?.Invoke(value) ?? true))
            {
                if (stable is not null && SameStableState(stable, value)) return value;
                stable = value;
            }
            else stable = null;
            await _pause();
        }
        throw new TimeoutException("A ANTT não confirmou a etapa " + action + " dentro de 60 segundos.");
    }

    private static bool SameStableState(CooperadoPageState first, CooperadoPageState second) =>
        first.State == second.State &&
        first.Page == second.Page &&
        first.TotalPages == second.TotalPages &&
        first.Signature == second.Signature &&
        first.Found == second.Found &&
        first.Details == second.Details &&
        first.Document == second.Document && first.Name == second.Name && first.BirthDate == second.BirthDate;
}
