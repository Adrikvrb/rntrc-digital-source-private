using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class OrderPerformanceView : UserControl
{
    private static readonly string[] Categories =
    [
        "Todos os tipos",
        "Inclusão de placa",
        "Exclusão de placa",
        "Pedido misto de placas",
        "Inclusão de cooperado",
        "Exclusão de cooperado",
        "Pedido misto de cooperados",
        "Extrato manual",
        "Extrato agendado — 01:00",
        "Extrato agendado — 11:00",
        "Extrato agendado — 16:00",
        "Recuperação do extrato das 01:00",
        "Extrato após pedido com erro"
    ];

    private HistoryStorageService? _historyStorageService;
    private IReadOnlyList<OrderPerformanceEntry> _entries = [];
    private IReadOnlyList<OrderPerformanceEntry> _filteredEntries = [];

    public OrderPerformanceView()
    {
        InitializeComponent();
        var now = DateTime.Now;
        StartDatePicker.SelectedDate = new DateTime(now.Year, now.Month, 1);
        EndDatePicker.SelectedDate = now.Date;
        CategoryFilter.ItemsSource = Categories;
        CategoryFilter.SelectedIndex = 0;
    }

    internal void Configure(HistoryStorageService historyStorageService)
    {
        _historyStorageService = historyStorageService;
    }

    public async Task RefreshAsync()
    {
        if (_historyStorageService is null)
        {
            return;
        }

        var start = StartDatePicker.SelectedDate?.Date ?? DateTime.Today;
        var end = EndDatePicker.SelectedDate?.Date ?? DateTime.Today;
        if (end < start)
        {
            ExportButton.IsEnabled = false;
            LastRefreshText.Text = "A data final precisa ser igual ou posterior à data inicial.";
            LastRefreshText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            return;
        }

        RefreshButton.IsEnabled = false;
        ExportButton.IsEnabled = false;
        LastRefreshText.Text = "Carregando medições compartilhadas...";
        LastRefreshText.Foreground = (System.Windows.Media.Brush)FindResource("MutedText");
        try
        {
            var records = await _historyStorageService.LoadRangeAsync(start, end);
            _entries = OrderPerformanceEntry.BuildFromRecords(records);
            ApplyFilter();
            LastRefreshText.Text = $"Atualizado em {DateTime.Now:dd/MM/yyyy 'às' HH:mm:ss}";
        }
        catch (Exception ex)
        {
            _entries = [];
            ApplyFilter();
            LastRefreshText.Text = "Não foi possível carregar as medições: " + SafeError.Message(ex);
            LastRefreshText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    private void CategoryFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized)
        {
            return;
        }

        ApplyFilter();
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var selectedStart = StartDatePicker.SelectedDate?.Date ?? DateTime.Today;
        var selectedEnd = EndDatePicker.SelectedDate?.Date ?? DateTime.Today;
        if (selectedEnd < selectedStart)
        {
            await RefreshAsync();
            return;
        }

        // Recarrega antes de exportar para respeitar inclusive datas recém-alteradas.
        await RefreshAsync();
        if (_filteredEntries.Count == 0)
        {
            return;
        }

        var start = StartDatePicker.SelectedDate?.Date ?? DateTime.Today;
        var end = EndDatePicker.SelectedDate?.Date ?? DateTime.Today;
        var dialog = new SaveFileDialog
        {
            Title = "Exportar desempenho das execuções",
            Filter = "Arquivo CSV (*.csv)|*.csv",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = $"Desempenho-Execucoes-{start:yyyyMMdd}-{end:yyyyMMdd}.csv"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        try
        {
            var csv = BuildCsv(_filteredEntries);
            File.WriteAllText(dialog.FileName, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            LastRefreshText.Text = $"Relatório exportado em {DateTime.Now:dd/MM/yyyy 'às' HH:mm:ss}.";
            LastRefreshText.Foreground = (System.Windows.Media.Brush)FindResource("SuccessBrush");
            MessageBox.Show(
                Window.GetWindow(this),
                $"Relatório exportado com {_filteredEntries.Count:N0} medição(ões).\n\n{dialog.FileName}",
                "Exportação concluída",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LastRefreshText.Text = "Não foi possível exportar o relatório: " + SafeError.Message(ex);
            LastRefreshText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            MessageBox.Show(
                Window.GetWindow(this),
                LastRefreshText.Text,
                "Falha na exportação",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void ApplyFilter()
    {
        var selectedCategory = CategoryFilter.SelectedItem as string;
        _filteredEntries = string.IsNullOrWhiteSpace(selectedCategory) ||
                           string.Equals(selectedCategory, Categories[0], StringComparison.Ordinal)
            ? _entries
            : _entries.Where(entry => string.Equals(
                entry.Category,
                selectedCategory,
                StringComparison.OrdinalIgnoreCase)).ToArray();

        PerformanceList.ItemsSource = _filteredEntries;
        ExportButton.IsEnabled = _filteredEntries.Count > 0;
        EmptyMessage.Visibility = _filteredEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultCountText.Text = _filteredEntries.Count == 1 ? "1 medição" : $"{_filteredEntries.Count:N0} medições";

        var completed = _filteredEntries
            .Where(entry => entry.IsCompleted && entry.Duration.HasValue)
            .ToArray();
        CompletedCountText.Text = completed.Length.ToString("N0");
        OpenCountText.Text = _filteredEntries.Count(entry => !entry.IsCompleted).ToString("N0");
        if (completed.Length == 0)
        {
            AverageDurationText.Text = "—";
            FastestDurationText.Text = "—";
            SlowestDurationText.Text = "—";
            return;
        }

        var durations = completed.Select(entry => entry.Duration!.Value).ToArray();
        var average = TimeSpan.FromTicks((long)durations.Average(duration => duration.Ticks));
        AverageDurationText.Text = OrderPerformanceEntry.FormatDuration(average);
        FastestDurationText.Text = OrderPerformanceEntry.FormatDuration(durations.Min());
        SlowestDurationText.Text = OrderPerformanceEntry.FormatDuration(durations.Max());
    }

    private static string BuildCsv(IEnumerable<OrderPerformanceEntry> entries)
    {
        var csv = new StringBuilder();
        csv.AppendLine(string.Join(';', new[]
        {
            "ID da medição",
            "Tipo de execução",
            "Status",
            "Início",
            "Fim",
            "Duração",
            "Quantidade de itens",
            "Resultado",
            "Usuário GOV.BR",
            "Computador"
        }.Select(EscapeCsv)));

        foreach (var entry in entries.OrderByDescending(item => item.StartedAt))
        {
            csv.AppendLine(string.Join(';', new[]
            {
                entry.MeasurementId,
                entry.Category,
                entry.StatusLabel,
                entry.StartedAt.ToString("dd/MM/yyyy HH:mm:ss.fff"),
                entry.FinishedAt?.ToString("dd/MM/yyyy HH:mm:ss.fff") ?? string.Empty,
                entry.DurationLabel == "—" ? string.Empty : entry.DurationLabel,
                entry.ItemCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                entry.ResultSummary,
                entry.UserLabel,
                entry.ComputerName
            }.Select(EscapeCsv)));
        }

        return csv.ToString();
    }

    private static string EscapeCsv(string? value)
    {
        var normalized = (value ?? string.Empty)
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
        return $"\"{normalized.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }
}
