using System.IO;
using System.Text.Json;
using System.Windows;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class RntrcPortalWindow
{
    private static readonly JsonSerializerOptions CooperadoJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private string _cooperadoOrderPath = "";

    private async Task TryRunCooperadoWorkflowAsync()
    {
        if (_cooperadoWorkflowStarted || _cooperadoRequests.Count == 0)
        {
            return;
        }

        if (!_allowCooperadoOperation)
        {
            CooperadoResult = new CooperadoWorkflowResult(
                false,
                0,
                "Esta sessão não possui autorização para inclusão ou exclusão de cooperados.");
            ReportStatus(CooperadoResult.Message, OperationStatus.Error, addToHistory: true);
            await Task.Delay(200);
            Close();
            return;
        }

        _cooperadoWorkflowStarted = true;
        var workflow = new CooperadoWorkflowService(
            action => ExecuteCooperadoPortalActionAsync(action, _activeCooperadoRequest),
            () => _allowCooperadoOperation && AuthenticatedSessionDetected && _cooperadoAuthorization?.CanManageCooperados == true && IsLoaded,
            message => ReportStatus(message, OperationStatus.Information),
            selectRequest: request => _activeCooperadoRequest = request);

        ReportStatus(
            $"Abrindo Alteração de Dados da Coopertral para {_cooperadoRequests.Count} cooperado(s).",
            OperationStatus.Information);
        CooperadoResult = await workflow.RunBatchAsync(_cooperadoRequests);
        if (!CooperadoResult.Succeeded)
        {
            foreach (var request in _cooperadoRequests)
            {
                var operation = CooperadoResult.Operations.FirstOrDefault(item =>
                    CooperadoRequest.Digits(item.Request.Document) == CooperadoRequest.Digits(request.Document));
                await SaveCooperadoHistoryAsync(request, CooperadoResult with
                {
                    Succeeded = false,
                    ResolvedName = operation?.ResolvedName ?? request.ExpectedName,
                    Operations = operation is null ? [] : [operation]
                });
            }
            ReportStatus(CooperadoResult.Message, OperationStatus.Error);
            await Task.Delay(250);
            Close();
            return;
        }
        if (CooperadoResult.Succeeded)
        {
            CooperadoResult = await PersistCooperadoCatalogAsync(CooperadoResult);
        }
        if (CooperadoResult.Operations.Count > 0)
        {
            foreach (var operation in CooperadoResult.Operations)
            {
                await SaveCooperadoHistoryAsync(operation.Request, new CooperadoWorkflowResult(
                    operation.Succeeded, CooperadoResult.PagesChecked, operation.Message, CooperadoResult.Cooperados)
                {
                    ResolvedName = operation.ResolvedName,
                    Operations = [operation]
                });
            }
            var recorded = CooperadoResult.Operations
                .Select(item => CooperadoRequest.Digits(item.Request.Document))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var request in _cooperadoRequests.Where(request =>
                         !recorded.Contains(CooperadoRequest.Digits(request.Document))))
                await SaveCooperadoHistoryAsync(request, CooperadoResult with { Succeeded = false });
        }
        _emailOperationSummary = CooperadoResult.Message;
        await PrepareCooperadoHistoryReportAsync(CooperadoResult.Cooperados ?? []);
        _finalizationTriggered = true;
        _finalizationOpened = true;
        var confirmedChanges = CooperadoResult.Operations.Count(operation => operation.Succeeded);
        if (confirmedChanges == 0)
        {
            ReportStatus(
                CooperadoResult.Message + " Enviando o resumo textual e o relatório histórico.",
                OperationStatus.Error);
            await SendEmailWithoutPdfAsync(
                "Nenhuma alteração de cooperado foi confirmada. O pedido vazio foi cancelado na ANTT.");
            return;
        }
        ReportStatus(
            CooperadoResult.Message + " Emitindo o comprovante de alterações da ANTT.",
            OperationStatus.Success);

        _extractDownloadRequested = true;
        if (await DownloadCooperadoChangeReportAsync())
        {
            return;
        }

        _extractDownloadRequested = false;
        await SendEmailWithoutPdfAsync(
            "A alteração de cooperado foi confirmada, mas o comprovante de alterações da ANTT não pôde ser obtido.");
    }

    private async Task PrepareCooperadoHistoryReportAsync(IReadOnlyList<CooperadoCatalogEntry> currentCatalog)
    {
        try
        {
            var history = await _historyStorageService.LoadRangeAsync(
                HistoryStorageService.HistoryStartDate,
                DateTime.Today);
            var path = CooperadoHistoryReportService.Create(currentCatalog, history, DateTime.Now);
            _emailAdditionalAttachmentPaths = [path];
            _emailOperationSummary +=
                " Relatório histórico de cooperados gerado com as datas registradas de inclusão e exclusão.";
        }
        catch (Exception ex)
        {
            _emailAdditionalAttachmentPaths = [];
            _emailOperationSummary += " O relatório histórico complementar não pôde ser gerado: " +
                SafeError.Message(ex);
        }
    }

    private async Task<bool> DownloadCooperadoChangeReportAsync()
    {
        if (PortalWebView.CoreWebView2 is null) return false;

        if (_cooperadoReportViewerUri is null)
        {
            var response = await PortalWebView.ExecuteScriptAsync("""
                (() => {
                  const normalize = value => String(value || '').normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                  const visible = element => {
                    if (!element) return false;
                    const style = getComputedStyle(element);
                    const rect = element.getBoundingClientRect();
                    return style.display !== 'none' && style.visibility !== 'hidden' && rect.width > 0 && rect.height > 0;
                  };
                  const button = [...document.querySelectorAll('a[href], button, input[type="button"], input[type="submit"]')]
                    .filter(visible)
                    .find(element => normalize(element.innerText || element.textContent || element.value ||
                      element.title || element.getAttribute('aria-label')) === 'EMITIRCOMPROVANTEALTERACOES');
                  if (!button || button.disabled) return 'waiting';
                  button.click();
                  return 'clicked';
                })()
                """);
            var result = JsonSerializer.Deserialize<string>(response) ?? "waiting";
            if (result != "clicked") return false;
            for (var attempt = 0; attempt < 40 && _cooperadoReportViewerUri is null; attempt++)
                await Task.Delay(250);
        }

        if (_cooperadoReportViewerUri is not { } viewerUri) return false;
        PortalWebView.CoreWebView2.Navigate(viewerUri.AbsoluteUri);
        for (var attempt = 0; attempt < 80; attempt++)
        {
            await Task.Delay(250);
            if (PortalWebView.Source is { } current &&
                current.AbsolutePath.Equals("/PdfViewer", StringComparison.OrdinalIgnoreCase))
            {
                var readyResponse = await PortalWebView.ExecuteScriptAsync("document.readyState");
                if (string.Equals(JsonSerializer.Deserialize<string>(readyResponse), "complete", StringComparison.Ordinal))
                    break;
            }
        }

        await Task.Delay(700);
        var path = CreateCooperadoChangeReportPath();
        var printed = await PortalWebView.CoreWebView2.PrintToPdfAsync(path);
        if (!printed || !File.Exists(path)) return false;
        await using (var stream = File.OpenRead(path))
        {
            var signature = new byte[5];
            if (await stream.ReadAsync(signature) != signature.Length ||
                !signature.AsSpan().SequenceEqual("%PDF-"u8))
            {
                File.Delete(path);
                return false;
            }
        }

        ReportStatus("Comprovante de alterações da ANTT obtido. Preparando o envio automático.");
        await SendEmailAsync(path, attachmentWarning: null);
        return true;
    }

    private static string CreateCooperadoChangeReportPath()
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(downloads);
        var baseName = $"Comprovante-Alteracoes-Cooperado-{DateTime.Now:yyyyMMdd-HHmmss}";
        var path = Path.Combine(downloads, baseName + ".pdf");
        for (var suffix = 2; File.Exists(path); suffix++)
            path = Path.Combine(downloads, $"{baseName}-{suffix}.pdf");
        return path;
    }

    private async Task TryRunCooperadoCatalogAsync()
    {
        if (_cooperadoWorkflowStarted || !_cooperadoCatalogMode)
        {
            return;
        }

        if (!_allowCooperadoOperation)
        {
            CooperadoResult = new CooperadoWorkflowResult(
                false,
                0,
                "Esta sessão não possui autorização para consultar a base de cooperados.");
            ReportStatus(CooperadoResult.Message, OperationStatus.Error, addToHistory: true);
            _automationPaused = true;
            return;
        }

        _cooperadoWorkflowStarted = true;
        var workflow = new CooperadoWorkflowService(
            action => ExecuteCooperadoPortalActionAsync(action, null),
            () => _allowCooperadoOperation && AuthenticatedSessionDetected && _cooperadoAuthorization?.CanManageCooperados == true && IsLoaded,
            message => ReportStatus(message, OperationStatus.Information));

        ReportStatus(
            "Preparando a leitura completa dos cooperados vinculados à Coopertral.",
            OperationStatus.Information);
        CooperadoResult = await workflow.ReadCatalogAsync();
        if (CooperadoResult.Succeeded)
        {
            CooperadoResult = await PersistCooperadoCatalogAsync(CooperadoResult);
        }

        await SaveCooperadoCatalogHistoryAsync(CooperadoResult);
        if (!CooperadoResult.Succeeded)
        {
            ReportStatus(CooperadoResult.Message, OperationStatus.Error);
            _automationPaused = true;
            return;
        }

        ReportStatus(CooperadoResult.Message, OperationStatus.Success);
        await Task.Delay(350);
        Close();
    }

    private async Task<CooperadoWorkflowResult> PersistCooperadoCatalogAsync(
        CooperadoWorkflowResult result)
    {
        if (result.Cooperados is not { Count: > 0 } cooperados)
        {
            return result with
            {
                Message = result.Message +
                    " A fotografia compartilhada anterior foi preservada porque a leitura não retornou registros válidos."
            };
        }

        try
        {
            CooperadoCatalogSaveResult = await _cooperadoCatalogStorageService.SaveAsync(
                cooperados,
                _requestingGovUserName);
            return result with
            {
                Message = result.Message + " " + CooperadoCatalogSaveResult.Message
            };
        }
        catch (Exception ex)
        {
            return result with
            {
                Message = result.Message +
                    " A leitura foi concluída, mas a base compartilhada não pôde ser atualizada: " +
                    SafeError.Message(ex)
            };
        }
    }

    private async Task SaveCooperadoCatalogHistoryAsync(CooperadoWorkflowResult result)
    {
        try
        {
            await _historyStorageService.SaveAsync(new OperationRecord(
                "BASE DE COOPERADOS",
                "Conferência de cooperados",
                DateTime.Now,
                result.Succeeded ? OperationStatus.Success : OperationStatus.Error,
                result.Message,
                GovUserName: _requestingGovUserName));
        }
        catch (Exception ex)
        {
            ReportStatus(
                result.Message + " O resultado não pôde ser salvo no histórico compartilhado: " +
                SafeError.Message(ex),
                OperationStatus.Error);
        }
    }

    private async Task SaveCooperadoHistoryAsync(
        CooperadoRequest request,
        CooperadoWorkflowResult result)
    {
        try
        {
            var historyName = string.IsNullOrWhiteSpace(result.ResolvedName)
                ? request.ExpectedName
                : result.ResolvedName;
            await _historyStorageService.SaveAsync(new OperationRecord(
                CooperadoRequest.Digits(request.Document),
                request.OperationLabel,
                DateTime.Now,
                result.Succeeded ? OperationStatus.Success : OperationStatus.Error,
                "Cooperado: " + historyName + " | CPF/CNPJ: " + CooperadoRequest.Digits(request.Document) + ". " + result.Message,
                GovUserName: _requestingGovUserName));
        }
        catch (Exception ex)
        {
            ReportStatus(
                result.Message + " O resultado não pôde ser salvo no histórico compartilhado: " +
                SafeError.Message(ex),
                OperationStatus.Error);
        }
    }

    private async Task<CooperadoPageState> ExecuteCooperadoPortalActionAsync(
        string action,
        CooperadoRequest? request)
    {
        if (!_allowCooperadoOperation || _cooperadoAuthorization?.CanManageCooperados != true)
            return new CooperadoPageState { Error = "Sessão sem permissão para cooperados." };
        if (PortalWebView.CoreWebView2 is null)
        {
            return new CooperadoPageState { State = "waiting" };
        }

        var actionJson = JsonSerializer.Serialize(action);
        var documentJson = JsonSerializer.Serialize(CooperadoRequest.Digits(request?.Document ?? ""));
        var cnpjJson = JsonSerializer.Serialize(CoopertralCnpjDigits);
        var orderPathJson = JsonSerializer.Serialize(_cooperadoOrderPath.ToUpperInvariant());
        var response = await PortalWebView.ExecuteScriptAsync($$"""
            (() => {
              const action = {{actionJson}};
              const requestedDocument = {{documentJson}};
              const coopertralCnpj = {{cnpjJson}};
              const path = location.pathname.toUpperCase();
              const orderPath = {{orderPathJson}};
              const visible = element => {
                if (!element || !element.isConnected) return false;
                const style = getComputedStyle(element);
                const rect = element.getBoundingClientRect();
                return style.display !== 'none' && style.visibility !== 'hidden' &&
                  Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0;
              };
              const normalize = value => String(value || '').normalize('NFD')
                .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
              const digits = value => String(value || '').replace(/\D/g, '');
              const text = element => String(element?.innerText || element?.textContent || element?.value || '').trim();
              const controls = () => [...document.querySelectorAll(
                'a, button, input[type="button"], input[type="submit"]')].filter(visible);
              const control = expected => controls().find(element =>
                normalize(text(element) || element.title || element.getAttribute('aria-label')) === expected);
              const activeDialog = expected => [...document.querySelectorAll(
                '.bootbox.modal, .modal.show, .modal.in, .modal, .ui-dialog, [role="dialog"]')]
                .filter(visible)
                .find(element => normalize(text(element)).includes(expected));
              const errorElement = [...document.querySelectorAll(
                '.toast-error, .toast-danger, .alert-danger, .validation-summary-errors, .field-validation-error, [role="alert"]')]
                .filter(visible)
                .find(element => {
                  const value = normalize(text(element));
                  return value && (element.matches('.toast-error, .toast-danger, .alert-danger, .validation-summary-errors, .field-validation-error') || /(ERRO|FALHA|RECUSAD|IMPOSSIVEL|NAOPERMITID|INVALID|OBRIGATORIO)/.test(value));
                });
              const fail = message => ({ state: 'waiting', error: message });
              const state = (value, extra = {}) => ({ state: value, ...extra });
              const clickWithCooldown = (key, element) => {
                if (!element || element.disabled) return false;
                const clicks = window.__rntrcCooperadoClicks ||= {};
                const now = Date.now();
                if (now - Number(clicks[key] || 0) < 1500) return false;
                clicks[key] = now;
                try { element.scrollIntoView({ block: 'center', inline: 'nearest' }); } catch {}
                try { element.focus({ preventScroll: true }); } catch {}
                element.click();
                return true;
              };

              if (location.hostname.toLowerCase() !== 'rntrcdigital.antt.gov.br')
                return fail('A sessão saiu do portal oficial. Autentique novamente.');
              if (errorElement && action !== 'recover') return fail(text(errorElement));
              if (orderPath && action !== 'cancelled' && action !== 'recover' && path !== orderPath &&
                  path !== orderPath.replace('/PEDIDO/', '/RESUMOPEDIDO/'))
                return fail('O pedido em exibição mudou. A operação de cooperados foi interrompida.');
              if (document.readyState !== 'complete' || (window.jQuery && window.jQuery.active > 0) ||
                  [...document.querySelectorAll('#loading, #loader, #divLoading, .blockOverlay, .loading-overlay, .k-loading-mask, [aria-busy="true"]')].some(visible))
                return state('waiting');

              if (action === 'prepare' || action === 'create') {
                if (path.startsWith('/TRANSPORTADOR/PEDIDO/')) {
                  return fail('Já existe um pedido aberto nesta sessão. Cancele ou finalize esse pedido antes de alterar cooperados.');
                }
                if (path !== '/TRANSPORTADOR/ALTERACAODADOS') {
                  if (action === 'create') return fail('A página de criação do pedido mudou durante a confirmação.');
                  location.assign('/Transportador/AlteracaoDados');
                  return state('waiting');
                }

                const createIn = container => [...container.querySelectorAll(
                  'button, input[type="button"], input[type="submit"], a[href]')].filter(visible)
                  .find(element => normalize(text(element) || element.title || element.getAttribute('aria-label')) === 'CRIARPEDIDO');
                const carrierIdentity = element => normalize(
                  `${element.id || ''} ${element.name || ''} ${element.getAttribute('aria-label') || ''} ${element.getAttribute('data-placeholder') || ''}`);
                const carrierCandidates = [...document.querySelectorAll(
                  'select, input, [role="combobox"]')].filter(element => {
                    if (/CPFCNPJTRANSPORTADOR|CNPJTRANSPORTADOR|TRANSPORTADORCERTIFICADO/.test(carrierIdentity(element)))
                      return true;
                    if (element.tagName === 'SELECT')
                      return [...element.options].some(option =>
                        digits(`${option.value || ''} ${option.textContent || ''}`).includes(coopertralCnpj));
                    const labels = element.labels ? [...element.labels].map(text).join(' ') : '';
                    return digits(`${element.value || ''} ${text(element)} ${labels}`).includes(coopertralCnpj);
                  });
                const exactCarrier = document.querySelector('#CpfCnpjTransportadorCertificado');
                const offersCoopertral = element => {
                  if (!element) return false;
                  if (element.tagName === 'SELECT')
                    return [...element.options].some(option =>
                      digits(`${option.value || ''} ${option.textContent || ''}`).includes(coopertralCnpj));
                  const labels = element.labels ? [...element.labels].map(text).join(' ') : '';
                  return digits(`${element.value || ''} ${text(element)} ${labels}`).includes(coopertralCnpj);
                };
                const carrier = exactCarrier?.isConnected && offersCoopertral(exactCarrier)
                  ? exactCarrier
                  : carrierCandidates.find(offersCoopertral) || exactCarrier || carrierCandidates[0];
                let targetForm = carrier?.closest('form') || null;
                if (carrier) {
                  if (carrier.tagName === 'SELECT') {
                    const selected = carrier.options?.[carrier.selectedIndex];
                    const selectedMatches = digits(
                      `${carrier.value || ''} ${selected?.value || ''} ${selected?.textContent || ''}`
                    ).includes(coopertralCnpj);
                    if (carrier.disabled || carrier.readOnly) {
                      if (!selectedMatches) return fail('O CNPJ fixado nesta sessão não é o da Coopertral.');
                    } else {
                      const option = [...carrier.options].find(item =>
                        digits(`${item.value || ''} ${item.textContent || ''}`).includes(coopertralCnpj));
                      if (!option) return fail('O CNPJ da Coopertral não está disponível para esta conta gov.br.');
                      if (carrier.value !== option.value) {
                        const valueSetter = Object.getOwnPropertyDescriptor(
                          HTMLSelectElement.prototype, 'value')?.set;
                        if (valueSetter) valueSetter.call(carrier, option.value);
                        else carrier.value = option.value;
                        carrier.dispatchEvent(new Event('input', { bubbles: true }));
                        carrier.dispatchEvent(new Event('change', { bubbles: true }));
                        if (window.jQuery) window.jQuery(carrier).val(option.value).trigger('change');
                        return state('waiting');
                      }
                      const confirmed = carrier.options?.[carrier.selectedIndex];
                      if (!digits(`${carrier.value || ''} ${confirmed?.value || ''} ${confirmed?.textContent || ''}`)
                        .includes(coopertralCnpj)) return state('waiting');
                    }
                  } else if (carrier.matches('input[type="radio"], input[type="checkbox"]')) {
                    const carrierLabel = carrier.labels ? [...carrier.labels].map(text).join(' ') : '';
                    const matches = digits(`${carrier.value || ''} ${carrierLabel}`).includes(coopertralCnpj);
                    if (!matches) return fail('A opção de transportador localizada não corresponde à Coopertral.');
                    if (!carrier.checked) {
                      if (carrier.disabled) return fail('A Coopertral está disponível, mas não pode ser selecionada.');
                      carrier.click();
                      return state('waiting');
                    }
                  } else if (carrier.getAttribute('role') === 'combobox') {
                    if (!digits(text(carrier)).includes(coopertralCnpj)) {
                      carrier.click();
                      const option = [...document.querySelectorAll(
                        '[role="option"], .select2-results__option, .dropdown-item')].filter(visible)
                        .find(item => digits(text(item)).includes(coopertralCnpj));
                      if (option) option.click();
                      return state('waiting');
                    }
                  } else {
                    const fixedMatches = digits(carrier.value) === coopertralCnpj;
                    if ((carrier.disabled || carrier.readOnly) && !fixedMatches)
                      return fail('O CNPJ fixado nesta sessão não é o da Coopertral.');
                    if (!carrier.disabled && !carrier.readOnly && !fixedMatches) {
                      const valueSetter = Object.getOwnPropertyDescriptor(
                        HTMLInputElement.prototype, 'value')?.set;
                      if (valueSetter) valueSetter.call(carrier, coopertralCnpj);
                      else carrier.value = coopertralCnpj;
                      carrier.dispatchEvent(new Event('input', { bubbles: true }));
                      carrier.dispatchEvent(new Event('change', { bubbles: true }));
                      carrier.dispatchEvent(new Event('blur', { bubbles: true }));
                      return state('waiting');
                    }
                  }
                }

                if (!carrier) {
                  targetForm = [...document.querySelectorAll('form')].filter(visible)
                    .find(form => digits(text(form)).includes(coopertralCnpj) && createIn(form));
                  if (!targetForm)
                    return fail('O CNPJ 86.442.720/0001-22 não foi localizado na área de criação do pedido.');
                }
                if (!targetForm)
                  return fail('Não foi possível associar o CNPJ da Coopertral ao formulário de criação do pedido.');
                const create = createIn(targetForm);
                if (!create || create.disabled) return state('waiting');
                if (action === 'create') { create.click(); return state('acted'); }
                return state('ready');
              }

              if (action === 'order') {
                return path.startsWith('/TRANSPORTADOR/PEDIDO/')
                  ? state('order', { orderPath: location.pathname })
                  : state('waiting');
              }

              if (action === 'tab') {
                const tab = [...document.querySelectorAll('a, button')].filter(visible)
                  .find(element => element.classList.contains('cooperado') ||
                    normalize(text(element)) === 'COOPERADO');
                if (!tab) return state('waiting');
                tab.click();
                return state('acted');
              }

              const readTable = () => {
                if (activeDialog('CRIARCOOPERADO') || activeDialog('EXCLUIRCOOPERADO')) return state('waiting');
                const tables = [...document.querySelectorAll('table')].filter(visible);
                const table = tables.find(item => {
                  const heading = normalize(text(item.querySelector('thead')));
                  return heading.includes('CPFCNPJ') &&
                    (heading.includes('NOME') || heading.includes('COOPERADO'));
                });
                if (!table) return state('waiting');

                const rawHeaders = [...table.querySelectorAll('thead th')].map(item => text(item));
                const headers = rawHeaders.map(normalize);
                const rows = [...table.querySelectorAll('tbody tr')].filter(visible);
                const documentIndex = headers.findIndex(value => value.includes('CPFCNPJ'));
                const nameIndex = headers.findIndex(value => value === 'NOME' || value.includes('NOMERAZAO'));
                if (documentIndex < 0 || nameIndex < 0) return fail('Os cabeçalhos de CPF/CNPJ e nome da lista não puderam ser confirmados.');
                const birthIndex = headers.findIndex(value => value.includes('DATANASCIMENTO'));
                const linkedIndex = headers.findIndex(value =>
                  value.includes('DATAVINCULO') || value.includes('VINCULADOEM') ||
                  value.includes('DATAINCLUSAO') || value.includes('INCLUIDOEM') ||
                  (value.includes('DATA') && !value.includes('NASCIMENTO')));
                const actionIndex = headers.findIndex(value =>
                  value.includes('ACOES') || value === 'ACAO');
                const rowToItem = row => {
                  const cells = [...row.querySelectorAll('td')];
                  const values = cells.map(text);
                  const candidateDocument = documentIndex >= 0
                    ? digits(values[documentIndex])
                    : (values.map(digits).find(value => value.length === 11 || value.length === 14) || '');
                  if (candidateDocument.length !== 11 && candidateDocument.length !== 14) return null;
                  const fallbackName = values
                    .filter((value, index) => index !== actionIndex &&
                      digits(value) !== candidateDocument &&
                      !/^\s*\d{2}\/\d{2}\/\d{4}\s*$/.test(value) &&
                      /[A-Za-zÀ-ÿ]{3}/.test(value) &&
                      !/(EXCLUIR|EDITAR|ACOES?)/.test(normalize(value)))
                    .sort((left, right) => right.length - left.length)[0] || '';
                  const itemName = nameIndex >= 0 ? values[nameIndex] : fallbackName;
                  if (!itemName) return null;
                  const itemBirthDate = birthIndex >= 0 ? values[birthIndex] :
                    (values.find(value => /\b\d{2}\/\d{2}\/\d{4}\b/.test(value)) || '');
                  const itemLinkedAt = linkedIndex >= 0 ? values[linkedIndex] : '';
                  const itemDetails = values
                    .map((value, index) => {
                      if (!value || index === actionIndex) return '';
                      const heading = rawHeaders[index] || `Campo ${index + 1}`;
                      return `${heading}: ${value}`;
                    })
                    .filter(Boolean)
                    .join(' | ');
                  return {
                    document: candidateDocument,
                    name: itemName,
                    birthDate: itemBirthDate,
                    linkedAt: itemLinkedAt,
                    details: itemDetails
                  };
                };
                const dataRows = rows.filter(row => row.querySelectorAll('td').length === headers.length);
                const items = dataRows.map(rowToItem).filter(Boolean);
                if (items.length !== dataRows.length) return fail('Há registros de cooperados que não puderam ser interpretados nesta página. A base anterior será preservada.');
                const foundItem = requestedDocument
                  ? items.find(item => item.document === requestedDocument)
                  : null;
                const next = [...document.querySelectorAll('#Proximo')].find(visible);
                const canNext = !!next && visible(next) && !next.disabled &&
                  !next.classList.contains('disabled') &&
                  next.getAttribute('aria-disabled') !== 'true' && !next.closest('.disabled');
                const details = foundItem?.details || '';
                const firstRow = items[0]
                  ? normalize(items[0].document + items[0].name).slice(0, 100)
                  : normalize(text(rows[0])).slice(0, 100);
                const lastRow = items[items.length - 1]
                  ? normalize(items[items.length - 1].document + items[items.length - 1].name).slice(0, 100)
                  : normalize(text(rows[rows.length - 1])).slice(0, 100);
                return state('table', {
                  page: 0,
                  totalPages: 0,
                  canNext,
                  found: !!foundItem,
                  name: foundItem?.name || '',
                  document: foundItem?.document || '',
                  birthDate: foundItem?.birthDate || '',
                  details,
                  items,
                  signature: items.map(item => item.document + ':' + normalize(item.name)).join('|') || 'empty'
                });
              };

              if (action === 'recover') {
                if (orderPath && path !== orderPath) {
                  location.assign(orderPath);
                  return state('waiting');
                }
                const dialog = [...document.querySelectorAll(
                  '.bootbox.modal, .modal.show, .ui-dialog, [role="dialog"]')]
                  .filter(visible)[0];
                if (dialog) {
                  const buttons = [...dialog.querySelectorAll(
                    'button, input[type="button"], input[type="submit"], [data-dismiss="modal"], .close')]
                    .filter(visible);
                  const close = buttons.find(element =>
                    /^(FECHAR|NAO|CANCELAR)$/.test(normalize(text(element))) ||
                    element.matches('[data-dismiss="modal"], .close'));
                  if (!close || close.disabled)
                    return fail('O formulário com erro permaneceu aberto e não apresentou uma ação segura para fechar.');
                  close.click();
                  return state('waiting');
                }
                if (errorElement) {
                  const dismiss = [...errorElement.querySelectorAll(
                    'button, .toast-close-button, .btn-close, [data-bs-dismiss="alert"], [data-dismiss="alert"], .close')]
                    .filter(visible)[0];
                  if (dismiss && !dismiss.disabled) dismiss.click();
                  return state('waiting');
                }
                const current = readTable();
                if (current.state === 'table') return current;
                const tab = [...document.querySelectorAll('a, button')].filter(visible)
                  .find(element => element.classList.contains('cooperado') ||
                    normalize(text(element)) === 'COOPERADO');
                if (!tab) return state('waiting');
                tab.click();
                return state('waiting');
              }

              if (action === 'first') {
                const previous = [...document.querySelectorAll(
                  '#Anterior, a[href*="PageIndex="], button, input[type="button"]')]
                  .filter(visible)
                  .find(element => {
                    if (element.disabled || element.getAttribute('aria-disabled') === 'true' ||
                        element.classList.contains('disabled') || element.closest('.disabled')) return false;
                    const identity = normalize([
                      element.id,
                      text(element),
                      element.title,
                      element.getAttribute('aria-label'),
                      element.className
                    ].join(' '));
                    return identity.includes('ANTERIOR');
                  });
                if (!previous) return state('first');
                clickWithCooldown('first-previous', previous);
                return state('waiting');
              }

              if (action === 'table') return readTable();

              if (action === 'next') {
                const next = document.querySelector('#Proximo');
                if (!next || !visible(next) || next.disabled ||
                    next.classList.contains('disabled') ||
                    next.getAttribute('aria-disabled') === 'true' || next.closest('.disabled')) return state('waiting');
                next.click();
                return state('acted');
              }

              if (action === 'delete' || action === 'open-delete') {
                const dialog = activeDialog('EXCLUIRCOOPERADO');
                if (action === 'open-delete' && dialog) return state('delete-dialog');
                const current = readTable();
                if (!current.found || current.document !== requestedDocument)
                  return fail('O CPF/CNPJ do cooperado diverge antes da exclusão.');
                const rows = [...document.querySelectorAll('table tbody tr')].filter(visible)
                  .filter(row => [...row.querySelectorAll('td')].some(cell => digits(text(cell)) === requestedDocument));
                if (rows.length !== 1) return fail('O registro do cooperado não é único na página.');
                const remove = [...rows[0].querySelectorAll('a.cmd-excluir')].find(visible);
                if (!remove || remove.disabled) return state('waiting');
                if (action === 'open-delete') {
                  clickWithCooldown('open-delete', remove);
                  return state('waiting');
                }
                remove.click();
                return state('acted');
              }

              if (action === 'delete-dialog') {
                return activeDialog('EXCLUIRCOOPERADO')
                  ? state('delete-dialog')
                  : state('waiting');
              }

              if (action === 'delete-confirm') {
                const dialog = activeDialog('EXCLUIRCOOPERADO');
                const yes = dialog && [...dialog.querySelectorAll('button, input')].filter(visible)
                  .find(element => normalize(text(element)) === 'SIM');
                if (!yes || yes.disabled) return state('waiting');
                yes.click();
                return state('acted');
              }

              if (action === 'delete-success') {
                const success = [...document.querySelectorAll('.toast-success, .alert-success')]
                  .filter(visible)
                  .find(element => normalize(text(element)).includes('REGISTROEXCLUIDOCOMSUCESSO'));
                if (success) return state('delete-success', { details: text(success) });
                const current = readTable();
                return current.state === 'table' && !current.found
                  ? state('delete-success', { details: 'CPF/CNPJ removido da página confirmada.' })
                  : state('waiting');
              }

              if (action === 'add' || action === 'open-add') {
                const dialog = activeDialog('CRIARCOOPERADO');
                if (action === 'open-add' && dialog) return state('add-dialog');
                const add = controls().find(element => normalize(text(element)) === 'ADICIONARCOOPERADO');
                if (!add || add.disabled) return state('waiting');
                if (action === 'open-add') {
                  clickWithCooldown('open-add', add);
                  return state('waiting');
                }
                add.click();
                return state('acted');
              }

              if (action === 'add-dialog') {
                return activeDialog('CRIARCOOPERADO') ? state('add-dialog') : state('waiting');
              }

              if (action === 'fill') {
                const dialog = activeDialog('CRIARCOOPERADO');
                const field = dialog?.querySelector('#CpfCnpj, input[name="CpfCnpj"]');
                if (!field || field.disabled || field.readOnly) return state('waiting');
                const setter = Object.getOwnPropertyDescriptor(
                  HTMLInputElement.prototype, 'value')?.set;
                if (setter) setter.call(field, requestedDocument);
                else field.value = requestedDocument;
                field.dispatchEvent(new Event('input', { bubbles: true }));
                field.dispatchEvent(new Event('change', { bubbles: true }));
                field.dispatchEvent(new Event('blur', { bubbles: true }));
                return state('acted');
              }

              if (action === 'fields') {
                const dialog = activeDialog('CRIARCOOPERADO');
                if (!dialog) return state('waiting');
                const inputs = [...dialog.querySelectorAll('input')];
                const named = term => inputs.find(field =>
                  normalize(`${field.id || ''} ${field.name || ''} ${field.getAttribute('aria-label') || ''}`)
                    .includes(term));
                const name = String((named('NOME')?.value || '')).trim();
                const birthDate = String((named('DATANASCIMENTO')?.value || '')).trim();
                const actualDocument = digits(dialog.querySelector('#CpfCnpj, input[name="CpfCnpj"]')?.value);
                if (!name || (requestedDocument.length === 11 && !birthDate)) return state('waiting');
                if (actualDocument !== requestedDocument)
                  return fail('O CPF/CNPJ retornado pela ANTT diverge do solicitado. Nome ANTT: ' + name);
                return state('fields', {
                  name,
                  document: requestedDocument,
                  birthDate,
                  details: `Nome: ${name}\nCPF/CNPJ: ${requestedDocument}` +
                    (birthDate ? `\nData de nascimento: ${birthDate}` : '')
                });
              }

              if (action === 'save') {
                const dialog = activeDialog('CRIARCOOPERADO');
                const documentField = dialog?.querySelector('#CpfCnpj, input[name="CpfCnpj"]');
                const nameField = dialog && [...dialog.querySelectorAll('input')].find(field => normalize(field.id || field.name).includes('NOME'));
                if (digits(documentField?.value) !== requestedDocument)
                  return fail('O CPF/CNPJ do cooperado mudou antes de salvar.');
                if (!String(nameField?.value || '').trim()) return state('waiting');
                const save = dialog && [...dialog.querySelectorAll('button, input')].filter(visible)
                  .find(element => normalize(text(element)) === 'SALVAR');
                if (!save || save.disabled) return state('waiting');
                save.click();
                return state('acted');
              }

              if (action === 'include-success') {
                const success = [...document.querySelectorAll('.toast-success, .alert-success')]
                  .filter(visible)
                  .find(element => normalize(text(element)).includes('REGISTROINCLUIDOCOMSUCESSO'));
                if (success) return state('include-success', { details: text(success) });
                const current = readTable();
                return current.state === 'table' && current.found
                  ? state('include-success', { details: 'CPF/CNPJ presente na página confirmada.' })
                  : state('waiting');
              }

              if (action === 'finalize' || action === 'open-finalize') {
                const dialog = activeDialog('FINALIZARPEDIDO');
                if (action === 'open-finalize' && dialog) return state('final-dialog');
                const finish = controls().find(element => normalize(text(element)) === 'FINALIZARPEDIDO');
                if (!finish || finish.disabled) return state('waiting');
                if (action === 'open-finalize') {
                  clickWithCooldown('open-finalize', finish);
                  return state('waiting');
                }
                finish.click();
                return state('acted');
              }

              if (action === 'final-dialog') {
                return activeDialog('FINALIZARPEDIDO')
                  ? state('final-dialog')
                  : state('waiting');
              }

              if (action === 'final-confirm') {
                const dialog = activeDialog('FINALIZARPEDIDO');
                const yes = dialog && [...dialog.querySelectorAll('button, input')].filter(visible)
                  .find(element => normalize(text(element)) === 'SIM');
                if (!yes || yes.disabled) return state('waiting');
                yes.click();
                return state('acted');
              }

              if (action === 'cancel' || action === 'open-cancel') {
                const dialog = activeDialog('CANCELARPEDIDO') ||
                  activeDialog('CONFIRMAOCANCELAMENTODESSEPEDIDO') ||
                  activeDialog('CONFIRMAOCANCELAMENTODESTEPEDIDO');
                if (action === 'open-cancel' && dialog) return state('cancel-dialog');
                const cancel = controls().find(element => normalize(text(element)) === 'CANCELARPEDIDO');
                if (!cancel || cancel.disabled) return state('waiting');
                if (action === 'open-cancel') {
                  clickWithCooldown('open-cancel', cancel);
                  return state('waiting');
                }
                cancel.click();
                return state('acted');
              }

              if (action === 'cancel-dialog') {
                const dialog = activeDialog('CANCELARPEDIDO') ||
                  activeDialog('CONFIRMAOCANCELAMENTODESSEPEDIDO') ||
                  activeDialog('CONFIRMAOCANCELAMENTODESTEPEDIDO');
                return dialog ? state('cancel-dialog') : state('waiting');
              }

              if (action === 'cancel-confirm') {
                const dialog = activeDialog('CANCELARPEDIDO') ||
                  activeDialog('CONFIRMAOCANCELAMENTODESSEPEDIDO') ||
                  activeDialog('CONFIRMAOCANCELAMENTODESTEPEDIDO');
                const yes = dialog && [...dialog.querySelectorAll('button, input')].filter(visible)
                  .find(element => normalize(text(element)) === 'SIM');
                if (!yes || yes.disabled) return state('waiting');
                yes.click();
                return state('acted');
              }

              if (action === 'cancelled') {
                const body = normalize(document.body?.innerText || '');
                const success = body.includes('OPEDIDOFOICANCELADOCOMSUCESSO') ||
                  (body.includes('PEDIDO') && body.includes('CANCELAD') && body.includes('SUCESSO'));
                return success || path === '/TRANSPORTADOR/ALTERACAODADOS'
                  ? state('cancelled')
                  : state('waiting');
              }

              if (action === 'summary') {
                return orderPath && path === orderPath.replace('/PEDIDO/', '/RESUMOPEDIDO/')
                  ? state('summary')
                  : state('waiting');
              }

              return fail('Ação de cooperado desconhecida: ' + action);
            })()
            """);

        var parsed = JsonSerializer.Deserialize<CooperadoPageState>(
                   response,
                   CooperadoJsonOptions) ??
               new CooperadoPageState
               {
                   State = "waiting",
                   Error = "A página da ANTT não retornou um estado válido."
               };
        if (action == "order" && parsed.State == "order") _cooperadoOrderPath = parsed.OrderPath;
        return parsed;
    }
}
