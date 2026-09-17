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
    History
}

public partial class CooperadoView : UserControl
{
    private HistoryStorageService? _history;
    private CooperadoCatalogStorageService? _catalog;
    private Func<bool> _authorized = () => false;
    private IReadOnlyList<CooperadoHistoryRow> _historyRows = [];
    private IReadOnlyList<CooperadoCatalogDisplayRow> _catalogRows = [];
    private CooperadoCatalogSnapshot? _snapshot;
    private bool _busy;
    private int _refreshVersion;
    private CooperadoViewMode _mode;
    private readonly ObservableCollection<CooperadoRequestItem> _requestItems = [];

    public event Action<IReadOnlyList<CooperadoRequest>>? BatchRequested;
    public event Action? CancelOpenOrderRequested;
    public event Action? RefreshAnttRequested;
    public event Action<CooperadoRequest>? PrepareRequested;

    public CooperadoView()
    {
        InitializeComponent();
        StartDatePicker.SelectedDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        EndDatePicker.SelectedDate = DateTime.Today;
        CooperadoItemsControl.ItemsSource = _requestItems;
        AddRequestItem(OperationType.Include);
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
        var historyMode = _mode == CooperadoViewMode.History;
        ViewTitleText.Text = historyMode ? "Histórico de cooperados" : "Inclusão/exclusão de cooperado";
        ViewDescriptionText.Text = historyMode
            ? "Consulte inclusões e exclusões de cooperados e prepare uma nova ação a partir de um registro."
            : "Prepare alterações de cooperados e confira a base vinculada à ANTT.";
        RequestArea.Visibility = historyMode ? Visibility.Collapsed : Visibility.Visible;
        RequestColumn.Width = historyMode ? new GridLength(0) : new GridLength(1.22, GridUnitType.Star);
        WorkspaceSpacerColumn.Width = historyMode ? new GridLength(0) : new GridLength(22);
        RecordsCard.SetValue(Grid.ColumnProperty, historyMode ? 0 : 2);
        RecordsCard.SetValue(Grid.ColumnSpanProperty, historyMode ? 3 : 1);
        HistoryTab.Visibility = historyMode ? Visibility.Visible : Visibility.Collapsed;
        CatalogTab.Visibility = historyMode ? Visibility.Collapsed : Visibility.Visible;
        RecordsTabs.SelectedItem = historyMode ? HistoryTab : CatalogTab;
    }

    public void SetAvailability(bool allowed, bool busy)
    {
        _busy = busy;
        RequestForm.IsEnabled = allowed && !busy;
        HistoryList.IsEnabled = allowed && !busy;
        CatalogGrid.IsEnabled = allowed && !busy;
        ReadAnttButton.IsEnabled = allowed && !busy;
        RefreshHistoryButton.IsEnabled = allowed && !busy;
        ExportHistoryButton.IsEnabled = allowed && !busy;
        ExportCatalogButton.IsEnabled = allowed && _snapshot is not null;
        OperationProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!allowed)
        {
            _refreshVersion++;
            _snapshot = null;
            _catalogRows = [];
            _historyRows = [];
            ResetRequest();
            ApplyFilters();
        }
        UpdateForm();
    }

    public void SetStatus(string message, OperationStatus status = OperationStatus.Information)
    {
        OperationStatusText.Text = message;
        OperationStatusText.Foreground = (Brush)FindResource(status == OperationStatus.Error ? "DangerBrush"
            : status == OperationStatus.Success ? "SuccessBrush" : "MutedText");
    }

    public async Task RefreshAsync()
    {
        if (!_authorized() || _history is null || _catalog is null) return;
        var version = ++_refreshVersion;
        var start = StartDatePicker.SelectedDate ?? DateTime.Today;
        var end = EndDatePicker.SelectedDate ?? DateTime.Today;
        if (end < start)
        {
            HistorySummaryText.Text = "A data final deve ser igual ou posterior à data inicial.";
            return;
        }
        try
        {
            var recordsTask = _history.LoadRangeAsync(start, end);
            var snapshotTask = _catalog.LoadLatestAsync();
            var records = await recordsTask;
            var snapshot = await snapshotTask;
            if (!_authorized() || version != _refreshVersion) return;
            _snapshot = snapshot;
            _catalogRows = snapshot?.Items.Select(item => new CooperadoCatalogDisplayRow(item)).ToArray() ?? [];
            var names = _catalogRows.GroupBy(item => CooperadoRequest.Digits(item.Document))
                .ToDictionary(group => group.Key, group => group.First().Name);
            _historyRows = records.Where(CooperadoHistoryRow.IsCooperadoRecord)
                .OrderByDescending(record => record.CreatedAt)
                .Select(record => new CooperadoHistoryRow(record, names.GetValueOrDefault(CooperadoRequest.Digits(record.Plate))))
                .ToArray();
            CatalogSummaryText.Text = snapshot is null
                ? "A base será preenchida após uma conferência completa na ANTT."
                : $"{snapshot.Items.Count} cooperado(s) • Conferência de {snapshot.CapturedAtUtc.ToLocalTime():dd/MM/yyyy 'às' HH:mm}\n" +
                  $"{snapshot.GovUserName} • {snapshot.ComputerName}";
            ExportCatalogButton.IsEnabled = snapshot is not null;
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
    }

    public void ShowCatalog()
    {
        if (_mode == CooperadoViewMode.Operations) RecordsTabs.SelectedItem = CatalogTab;
    }

    public void ResetRequest()
    {
        foreach (var item in _requestItems) item.PropertyChanged -= RequestItem_PropertyChanged;
        _requestItems.Clear();
        AddRequestItem(OperationType.Include);
        ConfirmCheckBox.IsChecked = false;
        UpdateForm();
    }

    public void ApplyBatchResult(IReadOnlyList<CooperadoOperationResult> operations)
    {
        var failed = operations.Where(operation => !operation.Succeeded).ToArray();
        foreach (var item in _requestItems) item.PropertyChanged -= RequestItem_PropertyChanged;
        _requestItems.Clear();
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
        if (_mode == CooperadoViewMode.History)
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
    private async void DateFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) await RefreshAsync();
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private async void ExportHistory_Click(object sender, RoutedEventArgs e)
    {
        if (!_authorized() || _busy || _history is null || _catalog is null) return;
        ExportHistoryButton.IsEnabled = false;
        try
        {
            var recordsTask = _history.LoadRangeAsync(HistoryStorageService.HistoryStartDate, DateTime.Today);
            var catalogTask = _catalog.LoadLatestAsync();
            var records = await recordsTask;
            var catalog = await catalogTask;
            if (!_authorized()) return;
            var path = CooperadoHistoryReportService.Create(catalog?.Items ?? [], records, DateTime.Now);
            HistorySummaryText.Text = $"Relatório completo exportado para {path}";
        }
        catch (Exception ex)
        {
            HistorySummaryText.Text = "Falha ao exportar o relatório: " + SafeError.Message(ex);
        }
        finally
        {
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
    private void AddInclusion_Click(object sender, RoutedEventArgs e) => AddRequestItem(OperationType.Include);
    private void AddExclusion_Click(object sender, RoutedEventArgs e) => AddRequestItem(OperationType.Exclude);
    private void CancelOpenOrder_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy && _authorized()) CancelOpenOrderRequested?.Invoke();
    }
    private void RemoveCooperado_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not FrameworkElement { DataContext: CooperadoRequestItem item }) return;
        item.PropertyChanged -= RequestItem_PropertyChanged;
        _requestItems.Remove(item);
        if (_requestItems.Count == 0) AddRequestItem(OperationType.Include);
        ConfirmCheckBox.IsChecked = false;
        UpdateForm();
    }
    private void RequestItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ConfirmCheckBox.IsChecked == true) ConfirmCheckBox.IsChecked = false;
        UpdateForm();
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
    private void ReadAntt_Click(object sender, RoutedEventArgs e)
    {
        if (_authorized() && !_busy) RefreshAnttRequested?.Invoke();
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
        HistorySummaryText.Text = $"{history.Length} registro(s) • {history.Count(row => row.Status == OperationStatus.Success)} confirmado(s) • " +
            $"{history.Count(row => row.Status == OperationStatus.Error)} com erro";
        EmptyHistoryText.Visibility = history.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var catalogQuery = CatalogSearchTextBox.Text.Trim();
        var catalog = _catalogRows.Where(row => Matches(catalogQuery, row.Name, row.Document, row.FormattedDocument)).ToArray();
        CatalogGrid.ItemsSource = catalog;
        EmptyCatalogText.Visibility = catalog.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyCatalogText.Text = _snapshot is null ? "Ainda não há uma base salva. Use Atualizar pela ANTT." : "Nenhum cooperado encontrado nesta pesquisa.";
    }
    private static bool Matches(string query, params string[] values) => query.Length == 0 ||
        values.Any(value => CultureInfo.CurrentCulture.CompareInfo.IndexOf(value, query,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0);
    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!_authorized() || _snapshot is null) return;
        var dialog = new SaveFileDialog
        {
            Title = "Exportar base completa de cooperados", Filter = "Arquivo CSV (*.csv)|*.csv",
            DefaultExt = ".csv", AddExtension = true,
            FileName = $"Cooperados-RNTRC-{_snapshot.CapturedAtUtc.ToLocalTime():yyyyMMdd-HHmm}.csv"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true || !_authorized()) return;
        try
        {
            var csv = new StringBuilder("CPF/CNPJ;Nome/Razão Social;Data de nascimento;Data de vínculo;Detalhes;Conferência\r\n");
            foreach (var item in _snapshot.Items)
                csv.AppendLine(string.Join(";", new[] { CooperadoHistoryRow.FormatDocument(item.Document), item.Name,
                    item.BirthDate, item.LinkedAt, item.Details, _snapshot.CapturedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm") }.Select(Csv)));
            File.WriteAllText(dialog.FileName, csv.ToString(), new UTF8Encoding(true));
            SetStatus($"Relatório completo exportado: {_snapshot.Items.Count} cooperado(s).", OperationStatus.Success);
        }
        catch (Exception ex) { SetStatus("Falha na exportação: " + SafeError.Message(ex), OperationStatus.Error); }
    }
    private static string Csv(string value)
    {
        if (value.TrimStart().StartsWith('=') || value.TrimStart().StartsWith('+') ||
            value.TrimStart().StartsWith('-') || value.TrimStart().StartsWith('@')) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
public sealed class CooperadoCatalogDisplayRow(CooperadoCatalogEntry item)
{
    public string Document => item.Document;
    public string FormattedDocument => CooperadoHistoryRow.FormatDocument(Document);
    public string Name => item.Name;
}
