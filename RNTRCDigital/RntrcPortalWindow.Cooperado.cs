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
        if (_cooperadoWorkflowStarted || _cooperadoRequest is null)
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
            _automationPaused = true;
            return;
        }

        _cooperadoWorkflowStarted = true;
        var workflow = new CooperadoWorkflowService(
            action => ExecuteCooperadoPortalActionAsync(action, _cooperadoRequest),
            ConfirmCooperadoActionAsync,
            () => _allowCooperadoOperation && AuthenticatedSessionDetected && _cooperadoAuthorization?.CanManageCooperados == true && IsLoaded,
            message => ReportStatus(message, OperationStatus.Information));

        ReportStatus(
            $"{_cooperadoRequest.OperationLabel}: abrindo Alteração de Dados da Coopertral.",
            OperationStatus.Information);
        CooperadoResult = await workflow.RunAsync(_cooperadoRequest);
        if (CooperadoResult.Succeeded)
        {
            CooperadoResult = await PersistCooperadoCatalogAsync(CooperadoResult);
        }
        await SaveCooperadoHistoryAsync(_cooperadoRequest, CooperadoResult);
        if (!CooperadoResult.Succeeded)
        {
            ReportStatus(CooperadoResult.Message, OperationStatus.Error);
            _automationPaused = true;
            return;
        }

        _emailOperationSummary = CooperadoResult.Message;
        _finalizationTriggered = true;
        _finalizationOpened = true;
        ReportStatus(
            CooperadoResult.Message + " Emitindo o extrato atualizado.",
            OperationStatus.Success);

        _extractDownloadRequested = true;
        if (await DownloadExtractFromViewerAsync(CreateCurrentExtractUri()))
        {
            return;
        }

        _extractDownloadRequested = false;
        await SendEmailWithoutPdfAsync(
            "A alteração de cooperado foi confirmada, mas o extrato atualizado não pôde ser obtido.");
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
            ConfirmCooperadoActionAsync,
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

    private Task<bool> ConfirmCooperadoActionAsync(string message)
    {
        var owner = Owner;
        var result = owner is null
            ? MessageBox.Show(
                this,
                message,
                "Confirmar operação real na ANTT",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning)
            : MessageBox.Show(
                owner,
                message,
                "Confirmar operação real na ANTT",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
        return Task.FromResult(result == MessageBoxResult.Yes);
    }

    private async Task SaveCooperadoHistoryAsync(
        CooperadoRequest request,
        CooperadoWorkflowResult result)
    {
        try
        {
            await _historyStorageService.SaveAsync(new OperationRecord(
                request.Document,
                request.OperationLabel,
                DateTime.Now,
                result.Succeeded ? OperationStatus.Success : OperationStatus.Error,
                "Cooperado: " + request.ExpectedName + " | CPF/CNPJ: " + request.Document + ". " + result.Message,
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
        var documentJson = JsonSerializer.Serialize(request?.Document ?? "");
        var expectedNameJson = JsonSerializer.Serialize(request?.ExpectedName ?? "");
        var cnpjJson = JsonSerializer.Serialize(CoopertralCnpjDigits);
        var orderPathJson = JsonSerializer.Serialize(_cooperadoOrderPath.ToUpperInvariant());
        var response = await PortalWebView.ExecuteScriptAsync($$"""
            (() => {
              const action = {{actionJson}};
              const requestedDocument = {{documentJson}};
              const expectedName = {{expectedNameJson}};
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
                'a[href], button, input[type="button"], input[type="submit"]')].filter(visible);
              const control = expected => controls().find(element =>
                normalize(text(element) || element.title || element.getAttribute('aria-label')) === expected);
              const activeDialog = expected => [...document.querySelectorAll(
                '.bootbox.modal, .modal.show, .ui-dialog, [role="dialog"]')]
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

              if (location.hostname.toLowerCase() !== 'rntrcdigital.antt.gov.br')
                return fail('A sessão saiu do portal oficial. Autentique novamente.');
              if (errorElement) return fail(text(errorElement));
              if (orderPath && action !== 'cancelled' && path !== orderPath &&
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

                const carrier = document.querySelector('#CpfCnpjTransportadorCertificado') || [...document.querySelectorAll('select, input')].filter(visible)
                  .find(element => /CPFCNPJ|CNPJ/.test(normalize(
                    `${element.id || ''} ${element.name || ''} ${element.getAttribute('aria-label') || ''}`)));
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
                        carrier.value = option.value;
                        carrier.dispatchEvent(new Event('input', { bubbles: true }));
                        carrier.dispatchEvent(new Event('change', { bubbles: true }));
                        return state('waiting');
                      }
                    }
                  } else {
                    const fixedMatches = digits(carrier.value) === coopertralCnpj;
                    if ((carrier.disabled || carrier.readOnly) && !fixedMatches)
                      return fail('O CNPJ fixado nesta sessão não é o da Coopertral.');
                    if (!carrier.disabled && !carrier.readOnly && !fixedMatches)
                      return fail('O campo de CNPJ não apresentou a Coopertral como opção selecionada.');
                  }
                }

                if (!carrier) {
                  const displayed = String(document.body?.innerText || '').match(/\b\d{2}\.\d{3}\.\d{3}\/\d{4}-\d{2}\b/g) || [];
                  if (!displayed.some(value => digits(value) === coopertralCnpj)) return state('waiting');
                  if (displayed.some(value => digits(value) !== coopertralCnpj))
                    return fail('Não foi possível identificar com segurança o CNPJ do transportador.');
                }
                const create = control('CRIARPEDIDO');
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
                const pageSelect = [...document.querySelectorAll('#PageSelect')].find(visible);
                const page = Math.max(1, Number.parseInt(pageSelect?.value || '1', 10) || 1);
                const optionPages = pageSelect
                  ? [...pageSelect.options].map(option =>
                      Number.parseInt(option.value || option.textContent || '0', 10) || 0)
                  : [];
                const totalPages = Math.max(page, ...optionPages, 1);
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
                  page,
                  totalPages,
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

              if (action.startsWith('page:')) {
                const target = Number.parseInt(action.slice(5), 10);
                const select = [...document.querySelectorAll('#PageSelect')].find(visible);
                if (!select) return target === 1 ? state('acted') : state('waiting');
                const option = [...select.options].find(item => Number.parseInt(item.value, 10) === target);
                if (!option) return fail('A página do cooperado não está mais disponível.');
                if (select.value !== option.value) {
                  select.value = option.value;
                  select.dispatchEvent(new Event('input', { bubbles: true }));
                  select.dispatchEvent(new Event('change', { bubbles: true }));
                }
                return state('acted');
              }

              if (action === 'first') {
                const select = [...document.querySelectorAll('#PageSelect')].find(visible);
                if (select && Number.parseInt(select.value || '1', 10) !== 1) {
                  const first = [...select.options].find(option =>
                    Number.parseInt(option.value || option.textContent || '0', 10) === 1) ||
                    select.options[0];
                  if (!first) return state('waiting');
                  select.value = first.value;
                  select.dispatchEvent(new Event('input', { bubbles: true }));
                  select.dispatchEvent(new Event('change', { bubbles: true }));
                }
                return state('acted');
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

              if (action === 'delete') {
                const current = readTable();
                if (!current.found || normalize(current.name) !== normalize(expectedName))
                  return fail('O CPF/CNPJ ou o nome do cooperado diverge antes da exclusão.');
                const rows = [...document.querySelectorAll('table tbody tr')].filter(visible)
                  .filter(row => [...row.querySelectorAll('td')].some(cell => digits(text(cell)) === requestedDocument));
                if (rows.length !== 1) return fail('O registro do cooperado não é único na página.');
                const remove = [...rows[0].querySelectorAll('a.cmd-excluir')].find(visible);
                if (!remove || remove.disabled) return state('waiting');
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

              if (action === 'add') {
                const add = controls().find(element => normalize(text(element)) === 'ADICIONARCOOPERADO');
                if (!add || add.disabled) return state('waiting');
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
                if (actualDocument !== requestedDocument || normalize(name) !== normalize(expectedName))
                  return fail('CPF/CNPJ ou nome retornado pela ANTT diverge do solicitado. Nome ANTT: ' + name);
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
                if (digits(documentField?.value) !== requestedDocument || normalize(nameField?.value) !== normalize(expectedName))
                  return fail('Os dados do cooperado mudaram antes de salvar.');
                const save = dialog && [...dialog.querySelectorAll('button, input')].filter(visible)
                  .find(element => normalize(text(element)) === 'SALVAR');
                if (!save || save.disabled) return state('waiting');
                save.click();
                return state('acted');
              }

              if (action === 'finalize') {
                const finish = controls().find(element => normalize(text(element)) === 'FINALIZARPEDIDO');
                if (!finish || finish.disabled) return state('waiting');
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

              if (action === 'cancel') {
                const cancel = controls().find(element => normalize(text(element)) === 'CANCELARPEDIDO');
                if (!cancel || cancel.disabled) return state('waiting');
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
