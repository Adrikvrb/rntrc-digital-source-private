using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class VehicleAnalysisView : UserControl
{
    private readonly ObservableCollection<VehicleMovementSummary> _summaries = [];
    private readonly ObservableCollection<VehicleMovementEvent> _timeline = [];
    private readonly HistoryStorageService _historyStorageService = new();
    private readonly VehicleMovementAnalysisService _analysisService = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private VehicleMovementReport? _currentReport;

    public VehicleAnalysisView()
    {
        InitializeComponent();
        VehicleList.ItemsSource = _summaries;
        TimelineList.ItemsSource = _timeline;
        StartDatePicker.DisplayDateStart = HistoryStorageService.HistoryStartDate;
        StartDatePicker.DisplayDateEnd = DateTime.Today;
        EndDatePicker.DisplayDateStart = HistoryStorageService.HistoryStartDate;
        EndDatePicker.DisplayDateEnd = DateTime.Today;
        StartDatePicker.SelectedDate = HistoryStorageService.HistoryStartDate;
        EndDatePicker.SelectedDate = DateTime.Today;
    }

    internal async Task RefreshAnalysisAsync()
    {
        if (!await _refreshGate.WaitAsync(0))
        {
            return;
        }

        AnalyzeButton.IsEnabled = false;
        ExportButton.IsEnabled = false;
        _currentReport = null;
        StatusText.Foreground = (Brush)FindResource("MutedText");
        StatusText.Text = "Lendo o histórico compartilhado...";
        try
        {
            if (StartDatePicker.SelectedDate is not DateTime selectedStart ||
                EndDatePicker.SelectedDate is not DateTime selectedEnd)
            {
                ShowError("Informe as datas inicial e final.");
                return;
            }

            var start = selectedStart.Date < HistoryStorageService.HistoryStartDate
                ? HistoryStorageService.HistoryStartDate
                : selectedStart.Date;
            var end = selectedEnd.Date;
            if (end < start)
            {
                ShowError("A data final não pode ser anterior à data inicial.");
                return;
            }

            StartDatePicker.SelectedDate = start;
            var records = await _historyStorageService.LoadRangeAsync(start, end);
            var report = _analysisService.Analyze(records, start, end);
            _currentReport = report;
            _summaries.Clear();
            foreach (var summary in report.Summaries)
            {
                _summaries.Add(summary);
            }

            var inclusions = report.Summaries.Sum(summary => summary.InclusionCount);
            var unexpectedEntries = report.Summaries.Sum(summary => summary.UnexpectedEntryCount);
            var exclusions = report.Summaries.Sum(summary => summary.ExclusionCount);
            var unexpected = report.Summaries.Sum(summary => summary.UnexpectedExitCount);
            SummaryText.Text =
                $"{report.Summaries.Count} placa(s)  •  {inclusions} inclusão(ões)/retorno(s)  •  " +
                $"{unexpectedEntries} entrada(s) externa(s)  •  {exclusions} exclusão(ões)  •  " +
                $"{unexpected} saída(s) não prevista(s)";
            SummaryText.Foreground = report.Events.Count == 0
                ? (Brush)FindResource("MutedText")
                : (Brush)FindResource("SuccessBrush");
            EmptyMessage.Visibility = report.Summaries.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            StatusText.Text =
                $"Período de {start:dd/MM/yyyy} a {end:dd/MM/yyyy} • atualizado às {DateTime.Now:HH:mm:ss}";
            ExportButton.IsEnabled = report.Events.Count > 0;
            VehicleList.SelectedIndex = report.Summaries.Count > 0 ? 0 : -1;
            if (report.Summaries.Count == 0)
            {
                ShowTimeline(null);
            }
        }
        catch (Exception ex)
        {
            ShowError("Não foi possível gerar a análise: " + ex.Message);
        }
        finally
        {
            AnalyzeButton.IsEnabled = true;
            _refreshGate.Release();
        }
    }

    internal void ClearAnalysis()
    {
        _currentReport = null;
        _summaries.Clear();
        _timeline.Clear();
        VehicleList.SelectedIndex = -1;
        ExportButton.IsEnabled = false;
        SummaryText.Text = "Selecione um período para analisar.";
        StatusText.Text = string.Empty;
        EmptyMessage.Visibility = Visibility.Visible;
        ShowTimeline(null);
    }

    private async void AnalyzeButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAnalysisAsync();
    }

    private void VehicleList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowTimeline(VehicleList.SelectedItem as VehicleMovementSummary);
    }

    private void ShowTimeline(VehicleMovementSummary? summary)
    {
        _timeline.Clear();
        if (summary is null)
        {
            TimelineTitleText.Text = "Linha do tempo da placa";
            TimelineSummaryText.Text = "Selecione uma placa à esquerda.";
            TimelineEmptyMessage.Visibility = Visibility.Visible;
            return;
        }

        TimelineTitleText.Text = $"{summary.Plate} • {summary.RenavamLabel}";
        TimelineSummaryText.Text =
            $"{summary.InclusionCount} inclusão(ões)/retorno(s) • {summary.UnexpectedEntryCount} entrada(s) externa(s) • " +
            $"{summary.ExclusionCount} exclusão(ões) • " +
            $"{summary.UnexpectedExitCount} saída(s) não prevista(s)";
        foreach (var movement in summary.Events)
        {
            _timeline.Add(movement);
        }

        TimelineEmptyMessage.Visibility = _timeline.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAnalysisAsync();
        var report = _currentReport;
        if (report is null || report.Events.Count == 0)
        {
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Exportar análise de veículos",
            Filter = "Arquivo CSV (*.csv)|*.csv",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = $"Analise-Movimentacao-RNTRC-{report.StartDate:yyyyMMdd}-a-{report.EndDate:yyyyMMdd}.csv",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        ExportButton.IsEnabled = false;
        StatusText.Text = "Gerando arquivo CSV...";
        try
        {
            await _analysisService.ExportCsvAsync(dialog.FileName, report);
            StatusText.Text = $"CSV exportado em {Path.GetFileName(dialog.FileName)}";
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");
        }
        catch (Exception ex)
        {
            ShowError("Não foi possível exportar o CSV: " + ex.Message);
        }
        finally
        {
            ExportButton.IsEnabled = true;
        }
    }

    private void ShowError(string message)
    {
        StatusText.Text = message;
        StatusText.Foreground = (Brush)FindResource("DangerBrush");
    }
}
