using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class QuickVehicleCatalogView : UserControl
{
    private static readonly Regex DigitsOnlyPattern = new("^[0-9]+$");
    private readonly ObservableCollection<QuickVehicleCatalogEntry> _entries = [];
    private readonly ICollectionView _catalogView;
    private readonly QuickVehicleCatalogService _catalogService;
    private string _currentGovUserName = string.Empty;
    private bool _isRefreshing;
    private bool _isEditing;
    private bool _anttBasePresentation;

    public QuickVehicleCatalogView()
    {
        InitializeComponent();
        _catalogService = new QuickVehicleCatalogService(new HistoryStorageService());
        _catalogView = CollectionViewSource.GetDefaultView(_entries);
        _catalogView.Filter = FilterEntry;
        VehicleList.ItemsSource = _catalogView;
        UpdateEditorState();
    }

    internal event EventHandler<QuickVehicleUseRequestedEventArgs>? UseRequested;

    internal void UseAnttBasePresentation()
    {
        _anttBasePresentation = true;
        CatalogTitleText.Text = "Placas vinculadas à ANTT";
        CatalogDescriptionText.Text =
            "Última fotografia confirmada pelo extrato da ANTT. O cadastro rápido de placas é uma lista salva à parte; uma nova emissão atualiza esta base.";
        ListTitleText.Text = "Veículos no último extrato";
        ListDescriptionText.Text = "A data de cada item indica a emissão do extrato utilizado.";
        NewEntryButton.Visibility = Visibility.Collapsed;
        SaveButton.Visibility = Visibility.Collapsed;
        DeactivateButton.Visibility = Visibility.Collapsed;
        PlateTextBox.IsReadOnly = true;
        RenavamTextBox.IsReadOnly = true;
    }

    internal void SetCurrentGovUser(string? govUserName)
    {
        _currentGovUserName = string.IsNullOrWhiteSpace(govUserName)
            ? "Conta gov.br"
            : govUserName.Trim();
    }

    internal bool TryGetRenavam(string? plate, out string renavam)
    {
        var normalizedPlate = NormalizePlate(plate);
        var entry = _entries.FirstOrDefault(item =>
            string.Equals(item.Plate, normalizedPlate, StringComparison.OrdinalIgnoreCase));
        renavam = entry?.Renavam ?? string.Empty;
        return entry is not null;
    }

    internal async Task RefreshCatalogAsync()
    {
        if (_isRefreshing)
        {
            return;
        }

        _isRefreshing = true;
        UpdateActivityIndicator();
        RefreshButton.IsEnabled = false;
        var selectedPlate = (VehicleList.SelectedItem as QuickVehicleCatalogEntry)?.Plate;
        StatusText.Foreground = (Brush)FindResource("MutedText");
        StatusText.Text = _anttBasePresentation
            ? "Lendo a última fotografia confirmada pelo extrato da ANTT..."
            : "Lendo inclusões confirmadas, histórico e cadastro compartilhado...";
        try
        {
            var entries = _anttBasePresentation
                ? await _catalogService.LoadAnttBaseAsync()
                : await _catalogService.LoadAsync();
            _entries.Clear();
            foreach (var entry in entries)
            {
                _entries.Add(entry);
            }

            _catalogView.Refresh();
            SelectEntry(selectedPlate);
            UpdateSummary();
            StatusText.Text = _anttBasePresentation
                ? entries.Count == 0
                    ? "Nenhum extrato confirmado está salvo para formar esta base."
                    : $"Base do último extrato consultada às {DateTime.Now:HH:mm:ss}."
                : $"Cadastro rápido atualizado às {DateTime.Now:HH:mm:ss}.";
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");
        }
        catch (Exception ex)
        {
            ShowError("Não foi possível atualizar o cadastro: " + ex.Message);
        }
        finally
        {
            _isRefreshing = false;
            UpdateActivityIndicator();
            RefreshButton.IsEnabled = true;
            UpdateEditorState();
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshCatalogAsync();
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _catalogView.Refresh();
        UpdateSummary();
    }

    private bool FilterEntry(object item)
    {
        if (item is not QuickVehicleCatalogEntry entry)
        {
            return false;
        }

        var query = NormalizeSearch(SearchTextBox.Text);
        return string.IsNullOrEmpty(query) ||
               NormalizeSearch(entry.Plate).Contains(query, StringComparison.Ordinal) ||
               NormalizeSearch(entry.Renavam).Contains(query, StringComparison.Ordinal);
    }

    private void VehicleList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VehicleList.SelectedItem is not QuickVehicleCatalogEntry entry)
        {
            UpdateEditorState();
            return;
        }

        PlateTextBox.Text = entry.Plate;
        RenavamTextBox.Text = entry.Renavam;
        EditorTitleText.Text = entry.Plate;
        EditorDescriptionText.Text = $"{entry.Source} • {entry.UpdatedAtLabel}";
        UpdateEditorState();
    }

    private void NewEntryButton_Click(object sender, RoutedEventArgs e)
    {
        VehicleList.SelectedItem = null;
        PlateTextBox.Clear();
        RenavamTextBox.Clear();
        EditorTitleText.Text = "Novo registro manual";
        EditorDescriptionText.Text = "Informe a placa e o RENAVAM para compartilhar com todos os usuários.";
        StatusText.Text = string.Empty;
        UpdateEditorState();
        PlateTextBox.Focus();
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var plate = NormalizePlate(PlateTextBox.Text);
        var renavam = NormalizeRenavam(RenavamTextBox.Text);
        var selected = VehicleList.SelectedItem as QuickVehicleCatalogEntry;
        var conflicting = _entries.FirstOrDefault(entry =>
            !ReferenceEquals(entry, selected) &&
            (string.Equals(entry.Plate, plate, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(entry.Renavam, renavam, StringComparison.Ordinal)));
        if (conflicting is not null)
        {
            ShowError($"A placa ou o RENAVAM já pertence ao registro {conflicting.Plate}.");
            return;
        }

        SetEditorBusy(true);
        try
        {
            var result = await _catalogService.SaveManualAsync(
                plate,
                renavam,
                _currentGovUserName,
                selected?.Plate);
            await RefreshCatalogAsync();
            SelectEntry(plate);
            StatusText.Text = result;
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");
        }
        catch (Exception ex)
        {
            ShowError("Não foi possível salvar: " + ex.Message);
        }
        finally
        {
            SetEditorBusy(false);
        }
    }

    private async void DeactivateButton_Click(object sender, RoutedEventArgs e)
    {
        if (VehicleList.SelectedItem is not QuickVehicleCatalogEntry entry)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            Window.GetWindow(this),
            $"Desativar o cadastro rápido da placa {entry.Plate}?\n\nO histórico das operações não será alterado.",
            "Desativar registro",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        SetEditorBusy(true);
        try
        {
            var result = await _catalogService.DeactivateAsync(entry, _currentGovUserName);
            VehicleList.SelectedItem = null;
            await RefreshCatalogAsync();
            NewEntryButton_Click(this, new RoutedEventArgs());
            StatusText.Text = result;
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");
        }
        catch (Exception ex)
        {
            ShowError("Não foi possível desativar: " + ex.Message);
        }
        finally
        {
            SetEditorBusy(false);
        }
    }

    private void UseInclusionButton_Click(object sender, RoutedEventArgs e) =>
        RequestUse(OperationType.Include);

    private void UseExclusionButton_Click(object sender, RoutedEventArgs e) =>
        RequestUse(OperationType.Exclude);

    private void RequestUse(OperationType operationType)
    {
        var item = new VehicleRequestItem(operationType)
        {
            Plate = PlateTextBox.Text,
            Renavam = RenavamTextBox.Text
        };
        if (!item.IsValid)
        {
            ShowError("Selecione um veículo válido ou confira a placa e o RENAVAM.");
            return;
        }

        UseRequested?.Invoke(
            this,
            new QuickVehicleUseRequestedEventArgs(item.Plate, item.Renavam, operationType));
    }

    private void RenavamTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = !DigitsOnlyPattern.IsMatch(e.Text);
    }

    private void SelectEntry(string? plate)
    {
        if (string.IsNullOrWhiteSpace(plate))
        {
            VehicleList.SelectedIndex = _catalogView.IsEmpty ? -1 : 0;
            return;
        }

        var entry = _entries.FirstOrDefault(item =>
            string.Equals(item.Plate, plate, StringComparison.OrdinalIgnoreCase));
        VehicleList.SelectedItem = entry;
        if (entry is not null)
        {
            VehicleList.ScrollIntoView(entry);
        }
    }

    private void UpdateSummary()
    {
        var visible = _catalogView.Cast<object>().Count();
        SummaryText.Text = visible == 1 ? "1 veículo" : $"{visible} veículos";
        EmptyMessage.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateEditorState()
    {
        var hasSelection = VehicleList.SelectedItem is QuickVehicleCatalogEntry;
        DeactivateButton.IsEnabled = hasSelection && !_isRefreshing && !_anttBasePresentation;
        SaveButton.IsEnabled = !_isRefreshing && !_anttBasePresentation;
        UseInclusionButton.IsEnabled = !_isRefreshing;
        UseExclusionButton.IsEnabled = !_isRefreshing;
    }

    private void SetEditorBusy(bool busy)
    {
        _isEditing = busy;
        UpdateActivityIndicator();
        SaveButton.IsEnabled = !busy && !_anttBasePresentation;
        DeactivateButton.IsEnabled = !busy && !_anttBasePresentation &&
            VehicleList.SelectedItem is QuickVehicleCatalogEntry;
        UseInclusionButton.IsEnabled = !busy;
        UseExclusionButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy && !_isRefreshing;
    }

    private void UpdateActivityIndicator() =>
        CatalogActivityBar.Visibility = _isRefreshing || _isEditing
            ? Visibility.Visible : Visibility.Collapsed;

    private void ShowError(string message)
    {
        StatusText.Text = message;
        StatusText.Foreground = (Brush)FindResource("DangerBrush");
    }

    private static string NormalizePlate(string? value) =>
        new string((value ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());

    private static string NormalizeRenavam(string? value) =>
        new string((value ?? string.Empty).Where(char.IsDigit).ToArray());

    private static string NormalizeSearch(string? value) =>
        new string((value ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());
}

internal sealed class QuickVehicleUseRequestedEventArgs(
    string plate,
    string renavam,
    OperationType operationType) : EventArgs
{
    public string Plate { get; } = plate;
    public string Renavam { get; } = renavam;
    public OperationType OperationType { get; } = operationType;
}
