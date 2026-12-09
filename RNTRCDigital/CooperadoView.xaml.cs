using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public enum CooperadoViewMode
{
    Operations,
    History,
    Catalog
}

public partial class CooperadoView : UserControl
{
    private HistoryStorageService? _history;
    private CooperadoCatalogStorageService? _catalog;
    private Func<bool> _authorized = () => false;
    private IReadOnlyList<CooperadoHistoryRow> _historyRows = [];
    private IReadOnlyList<CooperadoCatalogDisplayRow> _catalogRows = [];
    private CooperadoCatalogSnapshot? _snapshot;
    private CooperadoCatalogSnapshot? _quickCatalogSeed;
    private readonly Dictionary<string, string> _knownCooperadoNames =
        new(StringComparer.Ordinal);
    private readonly Dictionary<CooperadoRequestItem, (string Document, string Name)>
        _autoFilledCooperadoItems = new();
    private bool _busy;
    private int _activeLocalActions;
    private int _refreshVersion;
    private int _workflowStep;
    private string? _currentEmailId;
    private CooperadoViewMode _mode;
    private DateTime _selectedHistoryMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private readonly ObservableCollection<CooperadoRequestItem> _requestItems = [];
    private readonly ObservableCollection<CooperadoProcessingStatus> _currentRequestStatuses = [];

    public event Action<IReadOnlyList<CooperadoRequest>>? BatchRequested;
    public event Action? CancelOpenOrderRequested;
    public event Action? InterruptRequested;
    public event Action? RefreshAnttRequested;
    public event Action<CooperadoRequest>? PrepareRequested;

    public CooperadoView()
    {
        InitializeComponent();
        var historyCulture = CultureInfo.GetCultureInfo("pt-BR");
        HistoryMonthComboBox.ItemsSource = Enumerable.Range(1, 12)
            .Select(month => new HistoryMonthOption(month, historyCulture.TextInfo.ToTitleCase(
                new DateTime(2000, month, 1).ToString("MMMM", historyCulture))))
            .ToArray();
        HistoryYearComboBox.ItemsSource = Enumerable.Range(0, 10)
            .Select(offset => DateTime.Today.Year - offset)
            .ToArray();
        HistoryMonthComboBox.SelectedIndex = _selectedHistoryMonth.Month - 1;
        HistoryYearComboBox.SelectedItem = _selectedHistoryMonth.Year;
        CooperadoItemsControl.ItemsSource = _requestItems;
        CooperadoCurrentRequestStatusList.ItemsSource = _currentRequestStatuses;
        AddRequestItem(OperationType.Include);
        ResetWorkflow();
        SetAvailability(false, false);
    }

    internal void Configure(HistoryStorageService history, CooperadoCatalogStorageService catalog,
        Func<bool> authorized, CooperadoViewMode mode = CooperadoViewMode.Operations)
    {
        _history = history;
        _catalog = catalog;
        _authorized = authorized;
        _mode = mode;
        ApplyMode();
    }

    private void ApplyMode()
    {
        var operationsMode = _mode == CooperadoViewMode.Operations;
        var historyMode = _mode == CooperadoViewMode.History;
        var catalogMode = _mode == CooperadoViewMode.Catalog;
        ViewTitleText.Text = operationsMode
            ? "Inclusão/exclusão de cooperado"
            : historyMode ? "Histórico de cooperados" : "Cadastro rápido de cooperados";
        ViewDescriptionText.Text = operationsMode
            ? "Inclua ou exclua cooperados em um único pedido. A ANTT confirma cada CPF/CNPJ e o nome serve para conferência."
            : historyMode
                ? "Veja as operações realizadas e, em outra guia, a última base completa conferida diretamente na ANTT."
                : "A carga inicial importa uma vez os cooperados da base ANTT. Depois, inclusões e exclusões confirmadas mantêm esta lista para reutilização.";
        CatalogTab.Header = catalogMode ? "Cooperados salvos" : "Base vinculada à ANTT";
        ReadAnttButton.Content = catalogMode ? "Atualizar cadastro" : "Conferir na ANTT";
        ReadAnttButton.ToolTip = catalogMode
            ? "Recarregar operações confirmadas e salvas no histórico"
            : "Consultar todos os cooperados vinculados diretamente no portal da ANTT";
        ExportCatalogButton.Content = catalogMode ? "Exportar cadastro" : "Exportar base CSV";
        RequestArea.Visibility = operationsMode ? Visibility.Visible : Visibility.Collapsed;
        RequestArea.SetValue(Grid.ColumnSpanProperty, 1);
        ProgressArea.Visibility = operationsMode ? Visibility.Visible : Visibility.Collapsed;
        RequestColumn.Width = operationsMode ? new GridLength(1.22, GridUnitType.Star) : new GridLength(0);
        WorkspaceSpacerColumn.Width = operationsMode ? new GridLength(22) : new GridLength(0);
        RecordsColumn.Width = operationsMode
            ? new GridLength(0.88, GridUnitType.Star)
            : new GridLength(1, GridUnitType.Star);
        RecordsCard.Visibility = operationsMode ? Visibility.Collapsed : Visibility.Visible;
        RecordsCard.SetValue(Grid.ColumnProperty, 0);
        RecordsCard.SetValue(Grid.ColumnSpanProperty, 3);
        HistoryTab.Visibility = historyMode ? Visibility.Visible : Visibility.Collapsed;
        CatalogTab.Visibility = historyMode || catalogMode ? Visibility.Visible : Visibility.Collapsed;
        RecordsTabs.SelectedItem = historyMode ? HistoryTab : CatalogTab;
    }

    public void SetAvailability(bool allowed, bool busy)
    {
        _busy = busy;
        UpdateActivityIndicator();
        RequestForm.IsEnabled = allowed && !busy;
        HistoryList.IsEnabled = allowed && !busy;
        CatalogGrid.IsEnabled = allowed && !busy;
        ReadAnttButton.IsEnabled = allowed && !busy;
        RefreshHistoryButton.IsEnabled = allowed && !busy;
        ExportHistoryButton.IsEnabled = allowed && !busy;
        ExportCatalogButton.IsEnabled = allowed && !busy &&
            (_mode == CooperadoViewMode.Catalog ? _catalogRows.Count > 0 : _snapshot is not null);
        if (!allowed)
        {
            _refreshVersion++;
            _snapshot = null;
            _quickCatalogSeed = null;
            _catalogRows = [];
            _historyRows = [];
            ResetRequest();
            ApplyFilters();
        }
        UpdateForm();
    }

    public void SetInterruptionAvailability(bool visible, bool enabled)
    {
        if (InterruptCooperadoExecutionButton is null)
        {
            return;
        }

        InterruptCooperadoExecutionButton.Visibility = visible
            ? Visibility.Visible
            : Visibility.Collapsed;
        InterruptCooperadoExecutionButton.IsEnabled = enabled;
    }

    private void UpdateActivityIndicator()
    {
        if (ViewActivityArea is null) return;
        var active = _busy || _activeLocalActions > 0;
        ViewActivityArea.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        ViewActivityText.Text = _busy
            ? "Operação em andamento. Aguardando a ANTT e a confirmação do envio..."
            : "Atualizando ou exportando os registros salvos...";
    }

    public void SetStatus(string message, OperationStatus status = OperationStatus.Information)
    {
        var color = (Brush)FindResource(status == OperationStatus.Error ? "DangerBrush"
            : status == OperationStatus.Success ? "SuccessBrush" : "MutedText");
        OperationStatusText.Text = message;
        OperationStatusText.Foreground = color;
        if (_mode != CooperadoViewMode.Operations)
        {
            CatalogSummaryText.Text = message;
            CatalogSummaryText.Foreground = color;
        }
    }

    public void BeginBatch(IReadOnlyList<CooperadoRequest> requests)
    {
        _currentEmailId = null;
        _currentRequestStatuses.Clear();
        foreach (var request in requests)
        {
            _currentRequestStatuses.Add(new CooperadoProcessingStatus(
                CooperadoRequest.Digits(request.Document),
                request.ExpectedName,
                request.OperationType == OperationType.Include ? "INCLUSÃO" : "EXCLUSÃO",
                OperationStatus.Example,
                "Aguardando processamento pela ANTT."));
        }

        ResetWorkflowSteps();
        SetWorkflowProgress(3, 40);
        SetStatus("Sessão gov.br reutilizada; iniciando o pedido de cooperados.");
        UpdateCurrentRequestSummary();
    }

    public void UpdateProgress(PortalActivity activity)
    {
        SetStatus(activity.Message, activity.Status);
        var document = CooperadoRequest.Digits(activity.Plate);
        var index = _currentRequestStatuses
            .Select((item, position) => (item, position))
            .Where(entry => string.Equals(entry.item.Document, document, StringComparison.Ordinal))
            .Select(entry => entry.position)
            .DefaultIfEmpty(-1)
            .First();
        if (index >= 0)
        {
            var current = _currentRequestStatuses[index];
            _currentRequestStatuses[index] = current with
            {
                Status = activity.Status,
                Message = activity.Message
            };
        }

        var normalized = activity.Message.ToUpperInvariant();
        if (normalized.Contains("E-MAIL") || normalized.Contains("EMAIL") ||
            normalized.Contains("ENVIANDO") || normalized.Contains("ENVIADO"))
        {
            SetWorkflowProgress(5, 90);
        }
        else if (normalized.Contains("COMPROVANTE") || normalized.Contains("PDF") ||
                 normalized.Contains("RELATÓRIO"))
        {
            SetWorkflowProgress(4, 75);
        }
        else
        {
            SetWorkflowProgress(3, Math.Max(40, OperationProgress.Value));
        }

        UpdateCurrentRequestSummary();
    }

    public void CompleteBatch(
        IReadOnlyList<CooperadoOperationResult> operations,
        bool emailSent,
        bool attachmentSent)
    {
        UpdateProcessingStatuses(operations);
        SetWorkflowStepState(1, CooperadoStepState.Complete);
        SetWorkflowStepState(2, CooperadoStepState.Complete);
        SetWorkflowStepState(3, CooperadoStepState.Complete);
        SetWorkflowStepState(4, attachmentSent ? CooperadoStepState.Complete : CooperadoStepState.Active);
        SetWorkflowStepState(5, emailSent ? CooperadoStepState.Complete : CooperadoStepState.Active);
        _workflowStep = 5;
        var percent = emailSent && attachmentSent ? 100 : emailSent ? 90 : 80;
        OperationProgress.Value = percent;
        CooperadoWorkflowPercentText.Text = $"{percent}%";
        UpdateCurrentRequestSummary();
    }

    public void BindEmailId(string? emailId) => _currentEmailId = emailId;

    public void ConfirmEmailDelivery(string emailId, bool attachmentSent)
    {
        if (!string.Equals(_currentEmailId, emailId, StringComparison.Ordinal)) return;
        SetWorkflowStepState(4, attachmentSent ? CooperadoStepState.Complete : CooperadoStepState.Active);
        SetWorkflowStepState(5, CooperadoStepState.Complete);
        var percent = attachmentSent ? 100 : 90;
        OperationProgress.Value = percent;
        CooperadoWorkflowPercentText.Text = $"{percent}%";
        SetStatus(attachmentSent
            ? "O Outlook confirmou o envio do comprovante e do relatório de cooperados em Itens Enviados."
            : "O Outlook confirmou o e-mail com o resumo e o relatório de cooperados. O comprovante PDF não foi anexado.",
            OperationStatus.Success);
    }

    public void FailBatch(IReadOnlyList<CooperadoOperationResult> operations, string message)
    {
        UpdateProcessingStatuses(operations);
        SetWorkflowStepState(3, CooperadoStepState.Active);
        SetStatus(message, OperationStatus.Error);
        UpdateCurrentRequestSummary();
    }

    public async Task RefreshAsync()
    {
        if (!_authorized() || _history is null || _catalog is null) return;
        _activeLocalActions++;
        UpdateActivityIndicator();
        var version = ++_refreshVersion;
        var selectedMonth = _selectedHistoryMonth;
        var start = selectedMonth;
        var end = selectedMonth.AddMonths(1).AddDays(-1);
        try
        {
            var recordsTask = _history.LoadRangeAsync(start, end);

            var knownRecordsTask = _history.LoadRangeAsync(
                HistoryStorageService.HistoryStartDate,
                DateTime.Today);

            var snapshotTask = _catalog.LoadLatestAsync();

            var records = await recordsTask;
            var knownRecords = await knownRecordsTask;
            var snapshot = await snapshotTask;
            var quickCatalogSeed = _mode == CooperadoViewMode.Catalog
                ? await _catalog.LoadOrCreateQuickCatalogSeedAsync(snapshot)
                : null;
            if (!_authorized() || version != _refreshVersion) return;
            _snapshot = snapshot;
            _quickCatalogSeed = quickCatalogSeed;
            var anttRows = snapshot?.Items.Select(item => new CooperadoCatalogDisplayRow(item)).ToArray() ?? [];
            _catalogRows = _mode == CooperadoViewMode.Catalog
                ? CooperadoQuickCatalogService.FromConfirmedOperations(
                    knownRecords, quickCatalogSeed, snapshot?.Items)
                    .Select(item => new CooperadoCatalogDisplayRow(item)).ToArray()
                : anttRows;
            var names = anttRows.GroupBy(item => CooperadoRequest.Digits(item.Document))
                .ToDictionary(group => group.Key, group => group.First().Name);
            _historyRows = records.Where(CooperadoHistoryRow.IsCooperadoRecord)
                .OrderByDescending(record => record.CreatedAt)
                .Select(record => new CooperadoHistoryRow(record, names.GetValueOrDefault(CooperadoRequest.Digits(record.Plate))))
                .ToArray();

            _knownCooperadoNames.Clear();

            // A base atual da ANTT tem prioridade.
            foreach (var item in anttRows)
            {
                var document = CooperadoRequest.Digits(item.Document);

                if (CooperadoRequest.IsValidDocument(document) &&
                    !string.IsNullOrWhiteSpace(item.Name))
                {
                    _knownCooperadoNames[document] = item.Name.Trim();
                }
            }

            // Depois aproveita todo o histórico confirmado como memória auxiliar.
            // A fotografia atual da ANTT continua tendo prioridade.
            foreach (var record in knownRecords
                         .Where(CooperadoHistoryRow.IsCooperadoRecord)
                         .Where(record => record.Status == OperationStatus.Success)
                         .OrderByDescending(record => record.CreatedAt))
            {
                var item = new CooperadoHistoryRow(record);
                var document = CooperadoRequest.Digits(item.Document);

                if (CooperadoRequest.IsValidDocument(document) &&
                    !string.IsNullOrWhiteSpace(item.Name) &&
                    !_knownCooperadoNames.ContainsKey(document))
                {
                    _knownCooperadoNames[document] = item.Name.Trim();
                }
            }

            CatalogSummaryText.Text = _mode == CooperadoViewMode.Catalog
                ? quickCatalogSeed is null
                    ? $"{_catalogRows.Count} cooperado(s) salvos de operações confirmadas. Faça a primeira conferência na ANTT para importar a carga inicial."
                    : $"{_catalogRows.Count} cooperado(s) no cadastro rápido. Carga inicial: {quickCatalogSeed.Items.Count} registro(s) da base ANTT de {quickCatalogSeed.CapturedAtUtc.ToLocalTime():dd/MM/yyyy 'às' HH:mm}; depois dela, inclusões entram e exclusões saem somente após confirmação."
                : snapshot is null
                    ? "Ainda não houve uma leitura completa da ANTT. Use Conferir na ANTT para obter a base vinculada."
                    : $"Última base completa conferida na ANTT: {snapshot.Items.Count} cooperado(s) em {snapshot.CapturedAtUtc.ToLocalTime():dd/MM/yyyy 'às' HH:mm}.\n" +
                      $"{snapshot.GovUserName} • {snapshot.ComputerName}. Para saber o estado neste momento, faça uma nova conferência.";
            CatalogSummaryText.Foreground = (Brush)FindResource("MutedText");
            if (_mode == CooperadoViewMode.Catalog)
            {
                ReadAnttButton.Content = quickCatalogSeed is null && snapshot is null
                    ? "Importar base da ANTT"
                    : "Atualizar cadastro";
                ReadAnttButton.ToolTip = quickCatalogSeed is null && snapshot is null
                    ? "Fazer a primeira leitura oficial e usá-la como carga inicial do cadastro rápido"
                    : "Recarregar a carga inicial e as operações confirmadas já salvas";
            }
            ExportCatalogButton.IsEnabled = _mode == CooperadoViewMode.Catalog
                ? _catalogRows.Count > 0 : snapshot is not null;
            ApplyFilters();
        }
        catch (Exception ex)
        {
            if (version == _refreshVersion)
            {
                HistorySummaryText.Text = "Falha ao atualizar: " + SafeError.Message(ex);
                SetStatus("Os registros anteriores foram preservados. " + SafeError.Message(ex), OperationStatus.Error);
            }
        }
        finally
        {
            _activeLocalActions--;
            UpdateActivityIndicator();
        }
    }

    public void ShowCatalog()
    {
        if (_mode != CooperadoViewMode.Operations) RecordsTabs.SelectedItem = CatalogTab;
    }

    public void ResetRequest()
    {
        foreach (var item in _requestItems) item.PropertyChanged -= RequestItem_PropertyChanged;
        _requestItems.Clear();
        _autoFilledCooperadoItems.Clear();
        AddRequestItem(OperationType.Include);
        ConfirmCheckBox.IsChecked = false;
        ResetWorkflow();
        UpdateForm();
    }

    public void ApplyBatchResult(IReadOnlyList<CooperadoOperationResult> operations)
    {
        UpdateProcessingStatuses(operations);
        var failed = operations.Where(operation => !operation.Succeeded).ToArray();
        foreach (var item in _requestItems) item.PropertyChanged -= RequestItem_PropertyChanged;
        _requestItems.Clear();
        _autoFilledCooperadoItems.Clear();
        foreach (var operation in failed)
        {
            var item = AddRequestItem(operation.Request.OperationType);
            item.Document = operation.Request.Document;
            item.ExpectedName = operation.Request.ExpectedName;
        }
        if (_requestItems.Count == 0) AddRequestItem(OperationType.Include);
        ConfirmCheckBox.IsChecked = false;
        UpdateForm();
    }

    private void CatalogGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (CatalogGrid.Columns.Count > 0)
            CatalogGrid.Columns[0].Width = new DataGridLength(Math.Max(130, e.NewSize.Width - 245));
    }

    public void PrepareRequest(string document, string name, OperationType operation)
    {
        if (!_authorized() || _busy) return;
        if (_mode != CooperadoViewMode.Operations)
        {
            PrepareRequested?.Invoke(new CooperadoRequest(
                CooperadoRequest.Digits(document), name, operation));
            return;
        }
        var digits = CooperadoRequest.Digits(document);
        var target = _requestItems.FirstOrDefault(item =>
            string.IsNullOrWhiteSpace(item.Document) && string.IsNullOrWhiteSpace(item.ExpectedName));
        if (target is not null && target.OperationType != operation)
        {
            target.PropertyChanged -= RequestItem_PropertyChanged;
            _requestItems.Remove(target);
            target = null;
        }
        if (target is null)
        {
            target = AddRequestItem(operation);
        }
        target.Document = digits;
        target.ExpectedName = name;
        ConfirmCheckBox.IsChecked = false;
        ResetWorkflow();
        SetStatus(operation == OperationType.Exclude
            ? "Exclusão preparada. Confira o cooperado e confirme os dados para continuar."
            : "Inclusão preparada. Confira o cooperado e confirme os dados para continuar.");
        UpdateForm();
    }

    private void UpdateForm()
    {
        if (ExecuteCooperadoButton is null) return;
        var duplicates = _requestItems.Where(item => CooperadoRequest.IsValidDocument(item.Document))
            .GroupBy(item => CooperadoRequest.Digits(item.Document))
            .Any(group => group.Count() > 1);
        var valid = _requestItems.Count > 0 && _requestItems.All(item => item.IsValid) && !duplicates;
        var inclusions = _requestItems.Count(item => item.OperationType == OperationType.Include);
        var exclusions = _requestItems.Count - inclusions;
        var summary = new List<string>
        {
            _requestItems.Count == 1 ? "1 cooperado" : $"{_requestItems.Count} cooperados"
        };
        if (inclusions > 0) summary.Add(inclusions == 1 ? "1 inclusão" : $"{inclusions} inclusões");
        if (exclusions > 0) summary.Add(exclusions == 1 ? "1 exclusão" : $"{exclusions} exclusões");
        if (duplicates) summary.Add("CPF/CNPJ duplicado");
        BatchSummaryText.Text = string.Join(" • ", summary);
        BatchSummaryText.Foreground = (Brush)FindResource(duplicates ? "DangerBrush" : "MutedText");
        ExecuteCooperadoButton.IsEnabled = _authorized() && !_busy && valid && ConfirmCheckBox.IsChecked == true;
        ExecuteCooperadoButtonText.Text = _requestItems.Count == 1
            ? "Abrir pedido real com 1 cooperado"
            : $"Abrir pedido real com {_requestItems.Count} cooperados";
        ValidationText.Text = duplicates
            ? "O mesmo CPF/CNPJ não pode aparecer mais de uma vez no pedido."
            : "";
        ValidationText.Visibility = string.IsNullOrEmpty(ValidationText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }
    private void FormChanged(object sender, RoutedEventArgs e) => UpdateForm();

    private void FilterChanged(object sender, RoutedEventArgs e) => ApplyFilters();
    private async void HistoryPeriodChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (HistoryMonthComboBox.SelectedItem is not HistoryMonthOption month ||
            HistoryYearComboBox.SelectedItem is not int year) return;
        var selectedMonth = new DateTime(year, month.Month, 1);
        if (selectedMonth == _selectedHistoryMonth) return;
        _selectedHistoryMonth = selectedMonth;
        if (IsLoaded) await RefreshAsync();
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private async void ExportHistory_Click(object sender, RoutedEventArgs e)
    {
        if (!_authorized() || _busy || _history is null || _catalog is null) return;
        ExportHistoryButton.IsEnabled = false;
        _activeLocalActions++;
        UpdateActivityIndicator();
        try
        {
            var recordsTask = _history.LoadRangeAsync(HistoryStorageService.HistoryStartDate, DateTime.Today);
            var catalogTask = _catalog.LoadLatestAsync();
            var records = await recordsTask;
            var catalog = await catalogTask;
            if (!_authorized()) return;
            var path = await Task.Run(() =>
                CooperadoHistoryReportService.Create(catalog?.Items ?? [], records, DateTime.Now));
            HistorySummaryText.Text = $"Relatório completo exportado para {path}";
        }
        catch (Exception ex)
        {
            HistorySummaryText.Text = "Falha ao exportar o relatório: " + SafeError.Message(ex);
        }
        finally
        {
            _activeLocalActions--;
            UpdateActivityIndicator();
            ExportHistoryButton.IsEnabled = _authorized() && !_busy;
        }
    }
    private void Execute_Click(object sender, RoutedEventArgs e)
    {
        UpdateForm();
        if (!ExecuteCooperadoButton.IsEnabled) return;
        BatchRequested?.Invoke(_requestItems.Select(item => item.ToRequest()).ToArray());
    }

    private CooperadoRequestItem AddRequestItem(OperationType operation)
    {
        var item = new CooperadoRequestItem(operation);
        item.PropertyChanged += RequestItem_PropertyChanged;
        _requestItems.Add(item);
        ConfirmCheckBox.IsChecked = false;
        UpdateForm();
        return item;
    }
    private void AddInclusion_Click(object sender, RoutedEventArgs e)
    {
        ResetWorkflow();
        AddRequestItem(OperationType.Include);
    }
    private void AddExclusion_Click(object sender, RoutedEventArgs e)
    {
        ResetWorkflow();
        AddRequestItem(OperationType.Exclude);
    }
    private void CancelOpenOrder_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy && _authorized()) CancelOpenOrderRequested?.Invoke();
    }
    private void InterruptExecution_Click(object sender, RoutedEventArgs e) =>
        InterruptRequested?.Invoke();
    private void RemoveCooperado_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not FrameworkElement { DataContext: CooperadoRequestItem item }) return;
        item.PropertyChanged -= RequestItem_PropertyChanged;
        _autoFilledCooperadoItems.Remove(item);
        _requestItems.Remove(item);
        if (_requestItems.Count == 0) AddRequestItem(OperationType.Include);
        ConfirmCheckBox.IsChecked = false;
        ResetWorkflow();
        UpdateForm();
    }

    private void RequestItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is CooperadoRequestItem item)
        {
            if (e.PropertyName == nameof(CooperadoRequestItem.Document))
            {
                TryAutoFillCooperadoName(item);
            }
            else if (e.PropertyName == nameof(CooperadoRequestItem.ExpectedName))
            {
                // Se o usuário alterou manualmente o nome que havia sido preenchido
                // pelo cadastro conhecido, deixamos de tratá-lo como automático.
                if (_autoFilledCooperadoItems.TryGetValue(item, out var autoFilled) &&
                    !string.Equals(
                        item.ExpectedName?.Trim(),
                        autoFilled.Name,
                        StringComparison.CurrentCultureIgnoreCase))
                {
                    _autoFilledCooperadoItems.Remove(item);
                }
            }
        }

        if (ConfirmCheckBox.IsChecked == true) ConfirmCheckBox.IsChecked = false;
        if (!_busy && _currentRequestStatuses.Count > 0) ResetWorkflow();
        UpdateForm();
    }

    // Atualiza o atalho imediatamente com o resultado confirmado do pedido. A
    // próxima abertura também o reconstrói a partir do histórico persistido.
    public void ApplyConfirmedQuickCatalogChanges(IReadOnlyList<CooperadoOperationResult> operations)
    {
        if (_mode != CooperadoViewMode.Catalog) return;
        var entries = _catalogRows.ToDictionary(row => CooperadoRequest.Digits(row.Document),
            row => row.Item, StringComparer.Ordinal);
        foreach (var operation in operations.Where(item => item.Succeeded))
        {
            var document = CooperadoRequest.Digits(operation.Request.Document);
            if (!CooperadoRequest.IsValidDocument(document)) continue;
            if (operation.Request.OperationType == OperationType.Exclude)
            {
                entries.Remove(document);
                continue;
            }
            var name = string.IsNullOrWhiteSpace(operation.ResolvedName)
                ? operation.Request.ExpectedName : operation.ResolvedName;
            entries[document] = new CooperadoCatalogEntry(document, name.Trim(), "", "",
                "Inclusão confirmada neste pedido");
        }
        _catalogRows = entries.Values.Select(item => new CooperadoCatalogDisplayRow(item))
            .OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        CatalogSummaryText.Text = $"{_catalogRows.Count} cooperado(s) no cadastro rápido. " +
            "Inclusões confirmadas entram e exclusões confirmadas saem desta lista.";
        ExportCatalogButton.IsEnabled = _catalogRows.Count > 0;
        ApplyFilters();
    }

    public void SetDestinationEmails(IReadOnlyList<string> addresses)
    {
        CooperadoDestinationEmailText.Text = addresses.Count == 0
            ? "NÃO CONFIGURADO — nenhum comprovante será enviado."
            : $"Destinatários configurados: {string.Join(" • ", addresses)}";
        CooperadoDestinationEmailText.Foreground = (Brush)FindResource(
            addresses.Count == 0 ? "DangerBrush" : "MutedText");
    }

    private void UpdateProcessingStatuses(IReadOnlyList<CooperadoOperationResult> operations)
    {
        foreach (var operation in operations)
        {
            var document = CooperadoRequest.Digits(operation.Request.Document);
            var index = _currentRequestStatuses
                .Select((item, position) => (item, position))
                .Where(entry => string.Equals(entry.item.Document, document, StringComparison.Ordinal))
                .Select(entry => entry.position)
                .DefaultIfEmpty(-1)
                .First();
            if (index < 0) continue;
            var current = _currentRequestStatuses[index];
            _currentRequestStatuses[index] = current with
            {
                Name = string.IsNullOrWhiteSpace(operation.ResolvedName)
                    ? operation.Request.ExpectedName
                    : operation.ResolvedName,
                Status = operation.Succeeded ? OperationStatus.Success : OperationStatus.Error,
                Message = operation.Message
            };
        }
        UpdateCurrentRequestSummary();
    }

    private void SetWorkflowProgress(int activeStep, double percent)
    {
        activeStep = Math.Max(activeStep, _workflowStep);
        _workflowStep = activeStep;
        percent = Math.Max(percent, OperationProgress.Value);
        OperationProgress.Value = percent;
        CooperadoWorkflowPercentText.Text = $"{percent:0}%";
        for (var step = 1; step <= 5; step++)
            SetWorkflowStepState(step, step < activeStep
                ? CooperadoStepState.Complete
                : step == activeStep ? CooperadoStepState.Active : CooperadoStepState.Pending);
    }

    private void ResetWorkflow()
    {
        _currentRequestStatuses.Clear();
        ResetWorkflowSteps();
        OperationStatusText.Text = "Preencha os dados para preparar uma inclusão ou exclusão.";
        OperationStatusText.Foreground = (Brush)FindResource("MutedText");
        UpdateCurrentRequestSummary();
    }

    private void ResetWorkflowSteps()
    {
        _workflowStep = 0;
        OperationProgress.Value = 0;
        CooperadoWorkflowPercentText.Text = "0%";
        for (var step = 1; step <= 5; step++)
            SetWorkflowStepState(step, CooperadoStepState.Pending);
    }

    private void SetWorkflowStepState(int step, CooperadoStepState state)
    {
        var dot = step switch
        {
            1 => CooperadoStep1Dot,
            2 => CooperadoStep2Dot,
            3 => CooperadoStep3Dot,
            4 => CooperadoStep4Dot,
            5 => CooperadoStep5Dot,
            _ => throw new ArgumentOutOfRangeException(nameof(step))
        };
        var text = step switch
        {
            1 => CooperadoStep1Text,
            2 => CooperadoStep2Text,
            3 => CooperadoStep3Text,
            4 => CooperadoStep4Text,
            5 => CooperadoStep5Text,
            _ => throw new ArgumentOutOfRangeException(nameof(step))
        };
        switch (state)
        {
            case CooperadoStepState.Complete:
                dot.Background = (Brush)FindResource("SuccessBrush");
                dot.BorderBrush = (Brush)FindResource("SuccessBrush");
                text.Foreground = Brushes.White;
                text.Text = "✓";
                break;
            case CooperadoStepState.Active:
                dot.Background = (Brush)FindResource("BrandYellow");
                dot.BorderBrush = (Brush)FindResource("BrandYellow");
                text.Foreground = (Brush)FindResource("CharcoalDeep");
                text.Text = step.ToString(CultureInfo.InvariantCulture);
                break;
            default:
                dot.Background = new SolidColorBrush(Color.FromRgb(236, 237, 232));
                dot.BorderBrush = new SolidColorBrush(Color.FromRgb(217, 218, 213));
                text.Foreground = (Brush)FindResource("Charcoal");
                text.Text = step.ToString(CultureInfo.InvariantCulture);
                break;
        }
    }

    private void UpdateCurrentRequestSummary()
    {
        EmptyCooperadoCurrentRequestMessage.Visibility = _currentRequestStatuses.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        CooperadoCurrentRequestSummaryText.Text = _currentRequestStatuses.Count switch
        {
            0 => "0 cooperados",
            _ when _currentRequestStatuses.Any(item => item.Status is OperationStatus.Success or OperationStatus.Error) =>
                $"{_currentRequestStatuses.Count(item => item.Status == OperationStatus.Success)} OK  •  " +
                $"{_currentRequestStatuses.Count(item => item.Status == OperationStatus.Error)} erro(s)  •  " +
                $"{_currentRequestStatuses.Count(item => item.Status is OperationStatus.Example or OperationStatus.Information)} pendente(s)",
            1 => "1 cooperado",
            var count => $"{count} cooperados"
        };
    }

    private void TryAutoFillCooperadoName(CooperadoRequestItem item)
    {
        var document = CooperadoRequest.Digits(item.Document);

        // Se esta linha havia sido preenchida automaticamente e o CPF/CNPJ mudou,
        // limpa o nome antigo somente se ele ainda for o valor automático.
        if (_autoFilledCooperadoItems.TryGetValue(item, out var previousAutoFill) &&
            !string.Equals(
                document,
                previousAutoFill.Document,
                StringComparison.Ordinal))
        {
            if (string.Equals(
                item.ExpectedName?.Trim(),
                previousAutoFill.Name,
                StringComparison.CurrentCultureIgnoreCase))
            {
                item.ExpectedName = "";
            }

            _autoFilledCooperadoItems.Remove(item);
        }

        if (!CooperadoRequest.IsValidDocument(document)) return;

        if (!_knownCooperadoNames.TryGetValue(document, out var name) ||
            string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        // Nunca sobrescreve um nome informado manualmente pelo usuário.
        if (!string.IsNullOrWhiteSpace(item.ExpectedName)) return;

        var normalizedName = name.Trim();
        _autoFilledCooperadoItems[item] = (document, normalizedName);
        item.ExpectedName = normalizedName;

        SetStatus(
            $"Nome de {CooperadoHistoryRow.FormatDocument(document)} preenchido automaticamente.");
    }
    private void HistoryAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CooperadoHistoryRow row } && row.CanPrepare)
            PrepareRequest(row.Document, row.Name, row.SuggestedOperation);
    }
    private void CatalogExclude_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CooperadoCatalogDisplayRow row })
            PrepareRequest(row.Document, row.Name, OperationType.Exclude);
    }
    private async void ReadAntt_Click(object sender, RoutedEventArgs e)
    {
        if (!_authorized() || _busy) return;
        if (_mode == CooperadoViewMode.Catalog &&
            (_quickCatalogSeed is not null || _snapshot is not null))
        {
            await RefreshAsync();
            return;
        }

        RefreshAnttRequested?.Invoke();
    }
    private void ApplyFilters()
    {
        if (HistoryList is null || CatalogGrid is null) return;
        var query = HistorySearchTextBox.Text.Trim();
        var status = StatusFilter.SelectedIndex;
        var history = _historyRows.Where(row =>
            (status != 1 || row.Status == OperationStatus.Success) &&
            (status != 2 || row.Status == OperationStatus.Error) &&
            Matches(query, row.Name, row.Document, row.FormattedDocument, row.Message, row.Record.UserLabel))
            .ToArray();
        HistoryList.ItemsSource = history;
        HistorySummaryText.Text = $"{_selectedHistoryMonth.ToString("MMMM 'de' yyyy", CultureInfo.GetCultureInfo("pt-BR"))}: " +
            $"{history.Length} registro(s) • {history.Count(row => row.Status == OperationStatus.Success)} confirmado(s) • " +
            $"{history.Count(row => row.Status == OperationStatus.Error)} com erro";
        EmptyHistoryText.Visibility = history.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var catalogQuery = CatalogSearchTextBox.Text.Trim();
        var catalog = _catalogRows.Where(row => Matches(catalogQuery, row.Name, row.Document, row.FormattedDocument)).ToArray();
        CatalogGrid.ItemsSource = catalog;
        EmptyCatalogText.Visibility = catalog.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyCatalogText.Text = _mode == CooperadoViewMode.Catalog
            ? "Nenhum cooperado do cadastro rápido corresponde a esta pesquisa."
            : _snapshot is null
                ? "Ainda não há uma leitura completa da ANTT. Use Conferir na ANTT."
                : "Nenhum cooperado encontrado nesta pesquisa.";
    }
    private static bool Matches(string query, params string[] values) => query.Length == 0 ||
        values.Any(value => CultureInfo.CurrentCulture.CompareInfo.IndexOf(value, query,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0);
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!_authorized() || _busy ||
            (_mode == CooperadoViewMode.Catalog ? _catalogRows.Count == 0 : _snapshot is null)) return;
        var isQuickCatalog = _mode == CooperadoViewMode.Catalog;
        var exportItems = isQuickCatalog
            ? _catalogRows.Select(row => row.Item).ToArray()
            : _snapshot!.Items.ToArray();
        var capturedAt = _snapshot?.CapturedAtUtc.ToLocalTime();
        var dialog = new SaveFileDialog
        {
            Title = isQuickCatalog ? "Exportar cadastro rápido de cooperados" : "Exportar base vinculada à ANTT",
            Filter = "Arquivo CSV (*.csv)|*.csv",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = isQuickCatalog
                ? $"Cadastro-Rapido-Cooperados-{DateTime.Now:yyyyMMdd-HHmm}.csv"
                : $"Cooperados-RNTRC-{capturedAt:yyyyMMdd-HHmm}.csv"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true || !_authorized()) return;
        _activeLocalActions++;
        UpdateActivityIndicator();
        try
        {
            await Task.Run(() =>
            {
                var csv = new StringBuilder("CPF/CNPJ;Nome/Razão Social;Data de nascimento;Data de vínculo;Detalhes;Conferência\r\n");
                foreach (var item in exportItems)
                    csv.AppendLine(string.Join(";", new[] { CooperadoHistoryRow.FormatDocument(item.Document), item.Name,
                        item.BirthDate, item.LinkedAt, item.Details,
                        isQuickCatalog ? "Cadastro rápido" :
                            capturedAt?.ToString("dd/MM/yyyy HH:mm") ?? "" }.Select(Csv)));
                File.WriteAllText(dialog.FileName, csv.ToString(), new UTF8Encoding(true));
            });
            SetStatus($"{(isQuickCatalog ? "Cadastro rápido" : "Base vinculada à ANTT")} exportado: {exportItems.Length} cooperado(s).",
                OperationStatus.Success);
        }
        catch (Exception ex) { SetStatus("Falha na exportação: " + SafeError.Message(ex), OperationStatus.Error); }
        finally
        {
            _activeLocalActions--;
            UpdateActivityIndicator();
        }
    }
    private static string Csv(string value)
    {
        if (value.TrimStart().StartsWith('=') || value.TrimStart().StartsWith('+') ||
            value.TrimStart().StartsWith('-') || value.TrimStart().StartsWith('@')) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private sealed record HistoryMonthOption(int Month, string Label);
    private enum CooperadoStepState { Pending, Active, Complete }
}

internal sealed record CooperadoProcessingStatus(
    string Document,
    string Name,
    string OperationLabel,
    OperationStatus Status,
    string Message)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "NOME A CONFIRMAR" : Name;
    public string FormattedDocument => CooperadoHistoryRow.FormatDocument(Document);
    public string StatusLabel => Status switch
    {
        OperationStatus.Error => "ERRO",
        OperationStatus.Success => "OK",
        OperationStatus.Information => "PROCESSANDO",
        _ => "AGUARDANDO"
    };
}
public sealed class CooperadoCatalogDisplayRow(CooperadoCatalogEntry item)
{
    public CooperadoCatalogEntry Item => item;
    public string Document => item.Document;
    public string FormattedDocument => CooperadoHistoryRow.FormatDocument(Document);
    public string Name => item.Name;
}
