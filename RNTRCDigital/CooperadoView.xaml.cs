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

    public event Action<CooperadoRequest>? OperationRequested;
    public event Action? RefreshAnttRequested;

    public CooperadoView()
    {
        InitializeComponent();
        StartDatePicker.SelectedDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        EndDatePicker.SelectedDate = DateTime.Today;
        SetAvailability(false, false);
    }

    internal void Configure(HistoryStorageService history, CooperadoCatalogStorageService catalog, Func<bool> authorized)
    {
        _history = history;
        _catalog = catalog;
        _authorized = authorized;
    }

    public void SetAvailability(bool allowed, bool busy)
    {
        _busy = busy;
        RequestForm.IsEnabled = allowed && !busy;
        HistoryList.IsEnabled = allowed && !busy;
        CatalogGrid.IsEnabled = allowed && !busy;
        ReadAnttButton.IsEnabled = allowed && !busy;
        RefreshHistoryButton.IsEnabled = allowed && !busy;
        ExportCatalogButton.IsEnabled = allowed && _snapshot is not null;
        OperationProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!allowed)
        {
            _refreshVersion++;
            _snapshot = null;
            _catalogRows = [];
            _historyRows = [];
            DocumentTextBox.Clear();
            NameTextBox.Clear();
            ConfirmCheckBox.IsChecked = false;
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
            var names = _catalogRows.GroupBy(item => item.Document).ToDictionary(group => group.Key, group => group.First().Name);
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

    public void ShowCatalog() => RecordsTabs.SelectedIndex = 1;

    private void CatalogGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (CatalogGrid.Columns.Count > 0)
            CatalogGrid.Columns[0].Width = new DataGridLength(Math.Max(130, e.NewSize.Width - 245));
    }

    public void PrepareRequest(string document, string name, OperationType operation)
    {
        if (!_authorized() || _busy) return;
        DocumentTextBox.Text = CooperadoHistoryRow.FormatDocument(document);
        NameTextBox.Text = name;
        IncludeOption.IsChecked = operation == OperationType.Include;
        ExcludeOption.IsChecked = operation == OperationType.Exclude;
        ConfirmCheckBox.IsChecked = false;
        SetStatus(operation == OperationType.Exclude
            ? "Exclusão preparada. Confira o cooperado e confirme os dados para continuar."
            : "Inclusão preparada. Confira o cooperado e confirme os dados para continuar.");
        if (string.IsNullOrWhiteSpace(name)) NameTextBox.Focus();
        else DocumentTextBox.Focus();
        UpdateForm();
    }

    private void UpdateForm()
    {
        if (ExecuteCooperadoButton is null) return;
        var valid = CooperadoRequest.IsValidDocument(DocumentTextBox.Text) && !string.IsNullOrWhiteSpace(NameTextBox.Text);
        ExecuteCooperadoButton.IsEnabled = _authorized() && !_busy && valid && ConfirmCheckBox.IsChecked == true;
        ExecuteCooperadoButton.Content = ExcludeOption.IsChecked == true ? "Preparar exclusão" : "Preparar inclusão";
        ValidationText.Text = DocumentTextBox.Text.Length > 0 && !CooperadoRequest.IsValidDocument(DocumentTextBox.Text)
            ? "Informe um CPF ou CNPJ válido." : "";
    }
    private void FormChanged(object sender, RoutedEventArgs e) => UpdateForm();
    private void FilterChanged(object sender, RoutedEventArgs e) => ApplyFilters();
    private async void DateFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) await RefreshAsync();
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void Execute_Click(object sender, RoutedEventArgs e)
    {
        UpdateForm();
        if (!ExecuteCooperadoButton.IsEnabled) return;
        var request = new CooperadoRequest(CooperadoRequest.Digits(DocumentTextBox.Text),
            NameTextBox.Text.Trim(), ExcludeOption.IsChecked == true ? OperationType.Exclude : OperationType.Include);
        OperationRequested?.Invoke(request);
    }
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        DocumentTextBox.Clear();
        NameTextBox.Clear();
        ConfirmCheckBox.IsChecked = false;
        IncludeOption.IsChecked = true;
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
