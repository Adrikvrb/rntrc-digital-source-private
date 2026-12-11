using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class MainWindow : Window
{
    private static readonly Regex DigitsOnlyPattern = new("^[0-9]+$");
    private static readonly TimeSpan BackgroundUpdateCheckInterval = TimeSpan.FromMinutes(30);
    private const int UpdateRestartCountdownSeconds = 10;

    private readonly ObservableCollection<OperationRecord> _operations = [];
    private readonly ObservableCollection<VehicleProcessingStatus> _currentRequestStatuses = [];
    private readonly ObservableCollection<VehicleRequestItem> _vehicleItems = [];
    private readonly ObservableCollection<ConnectedUserDisplay> _connectedUsers = [];
    private readonly ICollectionView _historyView;
    private readonly EmailDestinationService _emailDestinationService = new();
    private readonly HistoryStorageService _historyStorageService = new();
    private readonly AccessValidationReportService _accessValidationReportService;
    private readonly GmailSettingsService _gmailSettingsService = new();
    private readonly OutlookEmailService _outlookEmailService = new();
    private readonly AppUpdateService _appUpdateService = new();
    private readonly ScheduledExtractCoordinatorService _scheduledExtractCoordinatorService;
    private readonly IReadOnlyList<string> _destinationEmails;
    private readonly DispatcherTimer _historyRefreshTimer;
    private readonly DispatcherTimer _historySearchTimer;
    private readonly DispatcherTimer _historyMenuCloseTimer;
    private readonly DispatcherTimer _scheduledExtractTimer;
    private readonly DispatcherTimer _updateCheckTimer;
    private readonly SemaphoreSlim _historyRefreshGate = new(1, 1);
    private readonly SemaphoreSlim _scheduledExtractGate = new(1, 1);
    private readonly SemaphoreSlim _connectedUsersRefreshGate = new(1, 1);
    private readonly SemaphoreSlim _databaseInfoRefreshGate = new(1, 1);
    private readonly SemaphoreSlim _accessValidationRefreshGate = new(1, 1);
    private readonly SemaphoreSlim _updateCheckGate = new(1, 1);
    private readonly HashSet<string> _notifiedStorageIncidentIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _notifiedAccessValidationIds = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<StorageRecoveryIncident> _storageRecoveryIncidents = [];
    private DateTime _selectedHistoryMonth = new(DateTime.Now.Year, DateTime.Now.Month, 1);
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private System.Windows.Forms.ContextMenuStrip? _trayMenu;
    private System.Drawing.Icon? _trayIconImage;
    private bool _isRunning;
    private bool _portalHadError;
    private bool _govSessionAuthenticated;
    private bool _govLoginInProgress;
    private bool _isAdministrator;
    private string _authenticatedGovUserName = string.Empty;
    private bool _allowApplicationExit;
    private WindowState _windowStateBeforeBackground = WindowState.Normal;
    private RntrcPortalWindow? _govSessionWindow;
    private RntrcPortalWindow? _activeOperationPortalWindow;
    private bool _operationInterruptionRequested;
    private bool _updateRestartPending;
    private bool _updateRestartRequested;
    private bool _updateRestartLoopActive;
    private bool _isApplyingUpdate;
    private bool _sharedDatabaseReady;
    private bool _historyConnectionRepairOpen;
    private string? _validatedSharedRoot;
    private DateTime _lastHistoryConnectionRepairPromptUtc = DateTime.MinValue;
    private string? _pendingUpdateVersion;

    private bool IsUpdateRestartCommitted => _updateRestartRequested || _isApplyingUpdate;
    private bool CanUsePortalMapping => _govSessionAuthenticated && _isAdministrator;

    public MainWindow()
    {
        InitializeComponent();
        _accessValidationReportService = new AccessValidationReportService(_historyStorageService);
        OrderPerformancePanel.Configure(_historyStorageService);
        _historyStorageService.StorageRecoveryIncidentReported += HistoryStorageService_StorageRecoveryIncidentReported;
        CooperadoPanel.Configure(_historyStorageService, CooperadoCatalogStorageService, () => CanManageCooperados,
            CooperadoViewMode.Operations);
        CooperadoHistoryPanel.Configure(_historyStorageService, CooperadoCatalogStorageService, () => CanManageCooperados,
            CooperadoViewMode.History);
        QuickCooperadoCatalogPanel.Configure(_historyStorageService, CooperadoCatalogStorageService, () => CanManageCooperados,
            CooperadoViewMode.Catalog);
        CooperadoPanel.BatchRequested += CooperadoPanel_BatchRequested;
        CooperadoPanel.CancelOpenOrderRequested += () => CancelOpenOrderButton_Click(CooperadoPanel, new RoutedEventArgs());
        CooperadoPanel.InterruptRequested += RequestActiveOperationInterruption;
        CooperadoPanel.RefreshAnttRequested += CooperadoPanel_RefreshAnttRequested;
        CooperadoHistoryPanel.PrepareRequested += CooperadoHistoryPanel_PrepareRequested;
        CooperadoHistoryPanel.RefreshAnttRequested += CooperadoHistoryPanel_RefreshAnttRequested;
        QuickCooperadoCatalogPanel.PrepareRequested += CooperadoHistoryPanel_PrepareRequested;
        QuickCooperadoCatalogPanel.RefreshAnttRequested += QuickCooperadoCatalogPanel_RefreshAnttRequested;
        ApplicationVersionText.Text = $"Versão instalada {_appUpdateService.CurrentVersion}";
        _scheduledExtractCoordinatorService =
            new ScheduledExtractCoordinatorService(_historyStorageService);
        _historyView = CollectionViewSource.GetDefaultView(_operations);
        _historyView.Filter = FilterHistoryRecord;
        HistoryList.ItemsSource = _historyView;
        HistorySearchTextBox.TextChanged += HistorySearchTextBox_TextChanged;
        var historyCulture = CultureInfo.GetCultureInfo("pt-BR");
        HistoryMonthValueComboBox.ItemsSource = Enumerable.Range(1, 12)
            .Select(month => new HistoryMonthOption(
                month,
                historyCulture.TextInfo.ToTitleCase(
                    new DateTime(2000, month, 1).ToString("MMMM", historyCulture))))
            .ToArray();
        HistoryYearComboBox.ItemsSource = Enumerable.Range(0, 10)
            .Select(offset => DateTime.Now.Year - offset)
            .ToArray();
        HistoryMonthValueComboBox.SelectedIndex = _selectedHistoryMonth.Month - 1;
        HistoryYearComboBox.SelectedItem = _selectedHistoryMonth.Year;
        HistoryMonthValueComboBox.SelectionChanged += HistoryPeriodComboBox_SelectionChanged;
        HistoryYearComboBox.SelectionChanged += HistoryPeriodComboBox_SelectionChanged;
        CurrentRequestStatusList.ItemsSource = _currentRequestStatuses;
        VehicleItemsControl.ItemsSource = _vehicleItems;
        ConnectedUsersList.ItemsSource = _connectedUsers;
        QuickVehicleCatalogPanel.UseRequested += QuickVehicleCatalogPanel_UseRequested;
        HistoryVehicleCatalogPanel.UseRequested += QuickVehicleCatalogPanel_UseRequested;
        HistoryVehicleCatalogPanel.UseAnttBasePresentation();

        AddVehicle(OperationType.Include, resetWorkflow: false);
        UpdateEmptyStates();
        UpdateFormState();
        _destinationEmails = _emailDestinationService.GetConfiguredAddresses();
        ConfigureDestinationEmailDisplay();
        CooperadoPanel.SetDestinationEmails(_destinationEmails);
        UpdateGmailSettingsDisplay();
        ConfigureHistoryStorageDisplay();

        _historyRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(20)
        };
        _historyRefreshTimer.Tick += HistoryRefreshTimer_Tick;
        _historySearchTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        _historySearchTimer.Tick += HistorySearchTimer_Tick;
        _historyMenuCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _historyMenuCloseTimer.Tick += (_, _) =>
        {
            _historyMenuCloseTimer.Stop();
            HistoryMenuPopup.IsOpen = false;
            QuickCatalogMenuPopup.IsOpen = false;
        };
        _scheduledExtractTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _scheduledExtractTimer.Tick += ScheduledExtractTimer_Tick;
        _updateCheckTimer = new DispatcherTimer
        {
            Interval = BackgroundUpdateCheckInterval
        };
        _updateCheckTimer.Tick += UpdateCheckTimer_Tick;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;
    }

    internal void AttachAuthenticatedGovSession(RntrcPortalWindow sessionWindow)
    {
        if (!sessionWindow.AuthenticatedSessionDetected)
        {
            throw new InvalidOperationException("A janela principal exige uma sessão gov.br autenticada.");
        }

        _govSessionWindow = sessionWindow;
        _govLoginInProgress = false;
        _govSessionAuthenticated = true;
        _isAdministrator = sessionWindow.IsAdministratorSession;
        _authenticatedGovUserName = GetGovUserNameOrFallback(sessionWindow);
        QuickVehicleCatalogPanel.SetCurrentGovUser(_authenticatedGovUserName);
        HistoryVehicleCatalogPanel.SetCurrentGovUser(_authenticatedGovUserName);
        sessionWindow.ActivityLogged += PortalWindow_ActivityLogged;
        sessionWindow.Closed += GovSessionWindow_Closed;
        ApplyAuthenticatedRoleUi();
        WorkflowStatusText.Text = "Login confirmado. Preencha o pedido e execute quando estiver pronto.";
        WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
        UpdateFormState();
    }

    private void ConfigureDestinationEmailDisplay()
    {
        if (_destinationEmails.Count == 0)
        {
            DestinationEmailText.Text = "NÃO CONFIGURADO — nenhum extrato será enviado.";
            DestinationEmailText.Foreground = (Brush)FindResource("DangerBrush");
            Step5Label.Text = "Envio desativado — configurar e-mail";
            return;
        }

        DestinationEmailText.Text = $"Destinatários configurados: {string.Join(" • ", _destinationEmails)}";
        DestinationEmailText.Foreground = (Brush)FindResource("MutedText");
        Step5Label.Text = $"Enviar extrato para {_destinationEmails.Count} destinatários";
    }

    private void AddInclusion_Click(object sender, RoutedEventArgs e)
    {
        if (IsUpdateRestartCommitted)
        {
            return;
        }

        AddVehicle(OperationType.Include);
    }

    private void AddExclusion_Click(object sender, RoutedEventArgs e)
    {
        if (IsUpdateRestartCommitted)
        {
            return;
        }

        AddVehicle(OperationType.Exclude);
    }

    private void AddVehicle(OperationType operationType, bool resetWorkflow = true)
    {
        var item = new VehicleRequestItem(operationType);
        item.PropertyChanged += VehicleItem_PropertyChanged;
        _vehicleItems.Add(item);

        if (resetWorkflow && IsInitialized)
        {
            ConfirmationCheckBox.IsChecked = false;
            WorkflowStatusText.Text = operationType == OperationType.Include
                ? "Inclusão adicionada ao pedido"
                : "Exclusão adicionada ao pedido";
            ResetSteps();
        }

        UpdateFormState();
    }

    private void RemoveVehicle_Click(object sender, RoutedEventArgs e)
    {
        if (IsUpdateRestartCommitted)
        {
            return;
        }

        if (sender is not Button { DataContext: VehicleRequestItem item })
        {
            return;
        }

        item.PropertyChanged -= VehicleItem_PropertyChanged;
        _vehicleItems.Remove(item);

        if (_vehicleItems.Count == 0)
        {
            AddVehicle(OperationType.Include, resetWorkflow: false);
        }

        ConfirmationCheckBox.IsChecked = false;
        WorkflowStatusText.Text = "Veículo removido do pedido";
        ResetSteps();
        UpdateFormState();
    }

    private void RetryHistoryOperation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button
            {
                DataContext: OperationRecord
                {
                    CanRetry: true,
                    RetryOperationType: { } retryOperationType
                } record
            })
        {
            return;
        }

        if (_isRunning || IsUpdateRestartCommitted)
        {
            MessageBox.Show(
                this,
                "Aguarde a operação atual terminar antes de adicionar novamente esta placa.",
                "Pedido em andamento",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var normalizedPlate = new string(record.Plate
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());
        var normalizedRenavam = new string(record.Renavam.Where(char.IsDigit).ToArray());
        var existing = _vehicleItems.FirstOrDefault(item =>
            string.Equals(item.Plate, normalizedPlate, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Renavam, normalizedRenavam, StringComparison.Ordinal));
        if (existing is not null)
        {
            ShowOperationView();
            OperationFormScrollViewer.ScrollToTop();
            var isSameVehicleAndOperation =
                existing.OperationType == retryOperationType &&
                string.Equals(existing.Plate, normalizedPlate, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Renavam, normalizedRenavam, StringComparison.Ordinal);
            WorkflowStatusText.Text = isSameVehicleAndOperation
                ? $"A placa {normalizedPlate} já está preenchida neste pedido."
                : $"A placa ou o RENAVAM de {normalizedPlate} já está sendo usado neste pedido.";
            WorkflowStatusText.Foreground = isSameVehicleAndOperation
                ? (Brush)FindResource("SuccessBrush")
                : (Brush)FindResource("DangerBrush");
            return;
        }

        var emptyItem = _vehicleItems.FirstOrDefault(item =>
            !item.HasPlateValue &&
            !item.HasRenavamValue &&
            item.OperationType == retryOperationType);
        if (emptyItem is null &&
            _vehicleItems.Count == 1 &&
            !_vehicleItems[0].HasPlateValue &&
            !_vehicleItems[0].HasRenavamValue)
        {
            _vehicleItems[0].PropertyChanged -= VehicleItem_PropertyChanged;
            _vehicleItems.Clear();
        }

        var target = emptyItem;
        if (target is null)
        {
            target = new VehicleRequestItem(retryOperationType);
            target.PropertyChanged += VehicleItem_PropertyChanged;
            _vehicleItems.Add(target);
        }

        target.Plate = normalizedPlate;
        target.Renavam = normalizedRenavam;
        ConfirmationCheckBox.IsChecked = false;
        ResetSteps();
        ShowOperationView();
        OperationFormScrollViewer.ScrollToTop();
        WorkflowStatusText.Text =
            $"Dados da placa {normalizedPlate} recuperados do histórico. Revise e confirme o pedido.";
        WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
        UpdateFormState();
    }

    private void VehicleItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ConfirmationCheckBox.IsChecked == true)
        {
            ConfirmationCheckBox.IsChecked = false;
        }

        UpdateFormState();
    }

    private void VehiclePlate_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox { DataContext: VehicleRequestItem item } plateTextBox)
        {
            return;
        }

        var plate = new string(plateTextBox.Text
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());
        if (!string.IsNullOrWhiteSpace(item.CatalogAutoFilledPlate) &&
            !string.Equals(item.CatalogAutoFilledPlate, plate, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(item.Renavam, item.CatalogAutoFilledRenavam, StringComparison.Ordinal))
            {
                item.Renavam = string.Empty;
            }

            item.CatalogAutoFilledPlate = string.Empty;
            item.CatalogAutoFilledRenavam = string.Empty;
        }

        if (plate.Length != 7 || item.HasRenavamValue ||
            !QuickVehicleCatalogPanel.TryGetRenavam(plate, out var renavam))
        {
            return;
        }

        item.CatalogAutoFilledPlate = plate;
        item.CatalogAutoFilledRenavam = renavam;
        item.Renavam = renavam;
        WorkflowStatusText.Text = $"RENAVAM da placa {plate} preenchido pelo cadastro rápido.";
        WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
    }

    private void VehicleRenavam_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = !DigitsOnlyPattern.IsMatch(e.Text);
    }

    private void FormStateChanged(object sender, RoutedEventArgs e) => UpdateFormState();

    private void UpdateFormState()
    {
        if (!IsInitialized)
        {
            return;
        }

        var total = _vehicleItems.Count;
        var inclusions = _vehicleItems.Count(item => item.OperationType == OperationType.Include);
        var exclusions = total - inclusions;
        var duplicatePlate = _vehicleItems
            .Where(item => item.HasPlateValue)
            .GroupBy(item => item.Plate, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Count() > 1);
        var duplicateRenavam = _vehicleItems
            .Where(item => item.HasRenavamValue)
            .GroupBy(item => item.Renavam)
            .Any(group => group.Count() > 1);

        var summaryParts = new List<string>
        {
            total == 1 ? "1 veículo" : $"{total} veículos"
        };
        if (inclusions > 0)
        {
            summaryParts.Add(inclusions == 1 ? "1 inclusão" : $"{inclusions} inclusões");
        }
        if (exclusions > 0)
        {
            summaryParts.Add(exclusions == 1 ? "1 exclusão" : $"{exclusions} exclusões");
        }
        if (duplicatePlate)
        {
            summaryParts.Add("placa duplicada");
        }
        if (duplicateRenavam)
        {
            summaryParts.Add("RENAVAM duplicado");
        }

        RequestSummaryText.Text = string.Join(" • ", summaryParts);
        RequestSummaryText.Foreground = duplicatePlate || duplicateRenavam
            ? (Brush)FindResource("DangerBrush")
            : (Brush)FindResource("MutedText");

        if (!_isRunning)
        {
            ExecuteButtonText.Text = total == 1
                ? "Abrir pedido real com 1 veículo"
                : $"Abrir pedido real com {total} veículos";
        }

        var requestIsValid = total > 0
            && _vehicleItems.All(item => item.IsValid)
            && !duplicatePlate
            && !duplicateRenavam;

        var canStartActivity = !_isRunning && !IsUpdateRestartCommitted;
        VehicleActivityBar.Visibility = _isRunning && OperationView.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        var interruptionVisible = _isRunning && _activeOperationPortalWindow is not null;
        var interruptionEnabled = interruptionVisible && !_operationInterruptionRequested;
        InterruptExecutionButton.Visibility = interruptionVisible
            ? Visibility.Visible
            : Visibility.Collapsed;
        InterruptExecutionButton.IsEnabled = interruptionEnabled;
        AddInclusionButton.IsEnabled = canStartActivity;
        AddExclusionButton.IsEnabled = canStartActivity;
        VehicleItemsControl.IsEnabled = canStartActivity;
        ConfirmationCheckBox.IsEnabled = canStartActivity;
        OpenMappingButton.IsEnabled = canStartActivity && CanUsePortalMapping;
        SidebarMappingButton.IsEnabled = canStartActivity && CanUsePortalMapping;
        GmailSettingsButton.IsEnabled = canStartActivity && _isAdministrator;
        CooperadoPanel.SetAvailability(
            CanManageCooperados,
            !canStartActivity || !_sharedDatabaseReady);
        CooperadoHistoryPanel.SetAvailability(
            CanManageCooperados,
            !canStartActivity || !_sharedDatabaseReady);
        QuickCooperadoCatalogPanel.SetAvailability(
            CanManageCooperados,
            !canStartActivity || !_sharedDatabaseReady);

        ExecuteButton.IsEnabled = canStartActivity
            && _sharedDatabaseReady
            && _govSessionAuthenticated
            && requestIsValid
            && ConfirmationCheckBox.IsChecked == true;
        CancelOpenOrderButton.IsEnabled = canStartActivity &&
            _sharedDatabaseReady &&
            _govSessionAuthenticated;
        DownloadCurrentExtractButton.IsEnabled = canStartActivity &&
            _sharedDatabaseReady &&
            _govSessionAuthenticated;
        GovLoginButton.IsEnabled =
            canStartActivity && !_govLoginInProgress && !_govSessionAuthenticated;
        CooperadoPanel.SetInterruptionAvailability(interruptionVisible, interruptionEnabled);
    }

    private void SetActiveOperationPortalWindow(RntrcPortalWindow? portalWindow)
    {
        _activeOperationPortalWindow = portalWindow;
        UpdateFormState();
    }

    private void InterruptExecutionButton_Click(object sender, RoutedEventArgs e) =>
        RequestActiveOperationInterruption();

    private void RequestActiveOperationInterruption()
    {
        if (!_isRunning || _activeOperationPortalWindow is null ||
            _operationInterruptionRequested)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            this,
            "Interromper a execução atual?\n\n" +
            "O aplicativo encerrará a automação e, em seguida, executará automaticamente “Cancelar pedido em cadastramento”. " +
            "As alterações ainda não finalizadas nesse pedido serão descartadas.",
            "Interromper execução",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        _operationInterruptionRequested = true;
        WorkflowStatusText.Text =
            "Interrupção solicitada. Encerrando a automação antes de cancelar o pedido em cadastramento.";
        WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
        CooperadoPanel.SetStatus(
            "Interrupção solicitada. Encerrando a automação antes de cancelar o pedido em cadastramento.",
            OperationStatus.Information);
        _activeOperationPortalWindow.RequestUserInterruption();
        UpdateFormState();
    }

    private bool OperationWasInterrupted(RntrcPortalWindow portalWindow) =>
        _operationInterruptionRequested || portalWindow.UserInterruptionRequested;

    private async Task CompleteRequestedInterruptionAsync()
    {
        if (!_operationInterruptionRequested)
        {
            return;
        }

        _activeOperationPortalWindow = null;
        UpdateFormState();
        WorkflowStatusText.Text =
            "Execução interrompida. Procurando o pedido em cadastramento para cancelamento automático.";
        WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");
        CooperadoPanel.SetStatus(
            "Execução interrompida. Procurando o pedido em cadastramento para cancelamento automático.");

        var cancellationWindow = new RntrcPortalWindow(
            cancelOpenOrderMode: true,
            hideAutomationWindow: !_isAdministrator,
            authenticatedGovUserName: _authenticatedGovUserName)
        {
            Owner = this
        };
        cancellationWindow.ActivityLogged += PortalWindow_ActivityLogged;
        cancellationWindow.ProcessingStatusChanged += PortalWindow_ProcessingStatusChanged;
        cancellationWindow.ProcessingStatusChanged += CooperadoPortal_ProcessingStatusChanged;
        try
        {
            await ShowPortalWindowUntilClosedAsync(cancellationWindow);
            string message;
            OperationStatus status;
            MessageBoxImage icon;
            if (cancellationWindow.AuthenticationRequired)
            {
                InvalidateGovSession("Sessão expirada — entre novamente");
                message = "A execução foi interrompida, mas a sessão gov.br expirou antes de confirmar o cancelamento do pedido.";
                status = OperationStatus.Error;
                icon = MessageBoxImage.Warning;
            }
            else if (cancellationWindow.OpenOrderCancelled)
            {
                message = "Execução interrompida e pedido em cadastramento cancelado com sucesso na ANTT.";
                status = OperationStatus.Success;
                icon = MessageBoxImage.Information;
            }
            else if (cancellationWindow.NoOpenOrderFound)
            {
                message = "Execução interrompida. Nenhum pedido em cadastramento permaneceu aberto para esta conta.";
                status = OperationStatus.Success;
                icon = MessageBoxImage.Information;
            }
            else
            {
                message = "A execução foi interrompida, mas não foi possível confirmar o cancelamento automático do pedido. " +
                    (cancellationWindow.OpenOrderCancellationFailureMessage ??
                     "Consulte Acompanhamento de Pedidos antes de iniciar uma nova operação.");
                status = OperationStatus.Error;
                icon = MessageBoxImage.Error;
            }

            WorkflowStatusText.Text = message;
            WorkflowStatusText.Foreground = (Brush)FindResource(
                status == OperationStatus.Success ? "SuccessBrush" : "DangerBrush");
            CooperadoPanel.SetStatus(message, status);
            MessageBox.Show(
                this,
                message,
                status == OperationStatus.Success ? "Execução interrompida" : "Cancelamento não confirmado",
                MessageBoxButton.OK,
                icon);
        }
        catch (Exception ex)
        {
            var message = "A execução foi interrompida, mas o cancelamento automático falhou: " +
                SafeError.Message(ex);
            WorkflowStatusText.Text = message;
            WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
            CooperadoPanel.SetStatus(message, OperationStatus.Error);
            MessageBox.Show(this, message, "Cancelamento não confirmado",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            cancellationWindow.ActivityLogged -= PortalWindow_ActivityLogged;
            cancellationWindow.ProcessingStatusChanged -= PortalWindow_ProcessingStatusChanged;
            cancellationWindow.ProcessingStatusChanged -= CooperadoPortal_ProcessingStatusChanged;
            if (cancellationWindow.IsLoaded)
            {
                cancellationWindow.Close();
            }
            _operationInterruptionRequested = false;
        }
    }

    private async void ExecuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || IsUpdateRestartCommitted || !ExecuteButton.IsEnabled)
        {
            return;
        }

        ConfigureStandardWorkflowLabels();
        var vehicles = _vehicleItems
            .Select(item => new RntrcVehicleOperation(item.Plate, item.Renavam, item.OperationType))
            .ToArray();
        var inclusions = vehicles.Count(item => item.OperationType == OperationType.Include);
        var exclusions = vehicles.Length - inclusions;
        var emailDestination = _destinationEmails.Count > 0
            ? string.Join("\n", _destinationEmails.Select(address => $"• {address}"))
            : "NÃO CONFIGURADO (o extrato não será enviado)";

        var confirmation = MessageBox.Show(
            $"Abrir o portal oficial com este pedido real?\n\nInclusões: {inclusions}\nExclusões: {exclusions}\nDestinatários do extrato:\n{emailDestination}\n\nApós o processamento, a finalização do pedido, o download do extrato e o envio pelo Outlook ou Gmail configurado ocorrerão automaticamente.",
            "Confirmar abertura do pedido RNTRC",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        InitializeCurrentRequestStatuses(vehicles);
        _isRunning = true;
        UpdateFormState();
        ExecuteButtonText.Text = "Sessão segura aberta";
        ExecuteButtonIcon.Text = "\uE72E";
        ResetSteps();
        SetStepState(1, StepState.Complete);
        SetStepState(2, StepState.Complete);
        SetStepState(3, StepState.Active);
        WorkflowPercentText.Text = "40%";
        WorkflowProgressBar.Value = 40;
        WorkflowStatusText.Text = "Sessão gov.br reutilizada; iniciando o pedido";
        var performanceMeasurement = BeginVehicleOrderPerformanceMeasurement(vehicles);
        RntrcPortalWindow? measuredPortalWindow = null;
        DateTime? portalExecutionFinishedAt = null;

        try
        {
            _portalHadError = false;
            RntrcPortalWindow portalWindow;
            for (var openingAttempt = 0; ; openingAttempt++)
            {
                portalWindow = new RntrcPortalWindow(
                    vehicles,
                    hideAutomationWindow: !_isAdministrator,
                    allowGmailBrowserFallback: _isAdministrator,
                    authenticatedGovUserName: _authenticatedGovUserName)
                {
                    Owner = this
                };
                measuredPortalWindow = portalWindow;
                portalWindow.ActivityLogged += PortalWindow_ActivityLogged;
                portalWindow.ProcessingStatusChanged += PortalWindow_ProcessingStatusChanged;
                SetActiveOperationPortalWindow(portalWindow);
                try
                {
                    await ShowPortalWindowUntilClosedAsync(portalWindow);
                    portalExecutionFinishedAt = DateTime.Now;
                }
                finally
                {
                    if (ReferenceEquals(_activeOperationPortalWindow, portalWindow))
                    {
                        SetActiveOperationPortalWindow(null);
                    }
                    portalWindow.ActivityLogged -= PortalWindow_ActivityLogged;
                    portalWindow.ProcessingStatusChanged -= PortalWindow_ProcessingStatusChanged;
                }

                if (OperationWasInterrupted(portalWindow))
                {
                    return;
                }

                if (!portalWindow.ExistingAlterationOrderDetected)
                    break;
                if (openingAttempt > 0)
                {
                    var message = "A ANTT ainda informa um pedido de Alteração de Dados em andamento " +
                        "após o cancelamento confirmado. Nenhuma nova tentativa automática será feita. " +
                        "Confira Acompanhamento de Pedidos antes de repetir a operação.";
                    WorkflowStatusText.Text = message;
                    WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
                    MessageBox.Show(this, message, "Pedido ainda em andamento",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                if (!await TryRecoverBlockingAlterationOrderAsync())
                    return;

                InitializeCurrentRequestStatuses(vehicles);
                _portalHadError = false;
                ResetSteps();
                SetStepState(1, StepState.Complete);
                SetStepState(2, StepState.Complete);
                SetStepState(3, StepState.Active);
                WorkflowProgressBar.Value = 40;
                WorkflowPercentText.Text = "40%";
                WorkflowStatusText.Text =
                    "Pedido anterior cancelado pela conta responsável; retomando a inclusão/exclusão de placas.";
                WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");
            }
            await CaptureEmailOutcomeAsync(portalWindow);
            await SaveFinalBatchVehicleHistoryAsync(
                portalWindow.FinalVehicleResults,
                portalWindow.EmailSent,
                portalWindow.EmailProviderName,
                portalWindow.ExtractAttachedToEmail,
                portalWindow.EmailFailureMessage, portalWindow.PendingEmail?.Id);
            if (portalWindow.AuthenticationRequired)
            {
                InvalidateGovSession("Sessão expirada — entre novamente");
                WorkflowStatusText.Text = "A sessão gov.br expirou. Entre novamente pelo botão superior.";
                WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
            }
            else if (portalWindow.ExistingFleetOrderDetected)
            {
                var existingOrderMessage = portalWindow.ExistingFleetOrderMessage ??
                    "A ANTT informou que já existe um pedido de Gerenciamento de Frota em andamento.";
                WorkflowStatusText.Text =
                    "Já existe um pedido de Gerenciamento de Frota em andamento. O lote não foi iniciado.";
                WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
                MessageBox.Show(
                    this,
                    existingOrderMessage,
                    "Pedido de frota já em andamento",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else if (portalWindow.EmailSent)
            {
                SetStepState(3, StepState.Complete);
                SetStepState(5, StepState.Complete);
                if (portalWindow.ExtractAttachedToEmail)
                {
                    SetStepState(4, StepState.Complete);
                    WorkflowProgressBar.Value = 100;
                    WorkflowPercentText.Text = "100%";
                    WorkflowStatusText.Text =
                        $"Extrato enviado automaticamente pelo {portalWindow.EmailProviderName} para {_destinationEmails.Count} destinatários.";
                    WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
                }
                else
                {
                    SetStepState(4, StepState.Active);
                    WorkflowProgressBar.Value = 90;
                    WorkflowPercentText.Text = "90%";
                    WorkflowStatusText.Text =
                        "O e-mail com os resultados foi enviado, mas sem o PDF. Use “Baixar e Enviar Extrato Atual”.";
                    WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
                    MessageBox.Show(
                        this,
                        "O e-mail com os resultados das placas foi enviado, porém o PDF do extrato não foi anexado.\n\n" +
                        "Tente enviá-lo através do botão “Baixar e Enviar Extrato Atual”.",
                        "PDF do extrato não enviado",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            else if (portalWindow.GmailFallbackOpened)
            {
                SetStepState(3, StepState.Complete);
                SetStepState(4, StepState.Complete);
                SetStepState(5, StepState.Active);
                WorkflowProgressBar.Value = 80;
                WorkflowPercentText.Text = "80%";
                WorkflowStatusText.Text =
                    "O Outlook não enviou. O Gmail foi aberto no navegador com o e-mail preenchido; cole/anexe o PDF e confirme o envio.";
                WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");
            }
            else
            {
                WorkflowStatusText.Text = _portalHadError
                    ? "Sessão encerrada com erros; consulte o histórico"
                    : "Sessão encerrada; confira o estado do pedido na ANTT";
                WorkflowStatusText.Foreground = _portalHadError
                    ? (Brush)FindResource("DangerBrush")
                    : (Brush)FindResource("MutedText");
            }
            var rejectedVehicles = portalWindow.FinalVehicleResults
                .Where(result => !result.Succeeded).ToArray();
            if (rejectedVehicles.Length > 0 && !portalWindow.ExistingFleetOrderDetected)
            {
                WorkflowStatusText.Text = $"{rejectedVehicles.Length} placa(s) não concluída(s). " +
                    "Confira os motivos no alerta e no histórico.";
                WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
                MessageBox.Show(this,
                    "A ANTT não concluiu as seguintes alterações de placas:\n\n" +
                    string.Join("\n", rejectedVehicles.Select(result =>
                        $"• {result.Vehicle.Plate} — RENAVAM {result.Vehicle.Renavam}: " +
                        (string.IsNullOrWhiteSpace(result.ErrorMessage)
                            ? "O processamento terminou sem uma confirmação individual registrada."
                            : result.ErrorMessage))) +
                    "\n\nOs motivos também constam no histórico e no e-mail de resultado.",
                    "Placa não incluída/excluída", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            var wasInterrupted = _operationInterruptionRequested ||
                measuredPortalWindow?.UserInterruptionRequested == true;
            await CompleteRequestedInterruptionAsync();
            var performanceResult = DescribeVehicleOrderPerformanceResult(
                measuredPortalWindow,
                wasInterrupted);
            var performanceSucceeded = !wasInterrupted &&
                measuredPortalWindow?.OrderFinalizationConfirmed == true &&
                measuredPortalWindow.FinalVehicleResults.All(result => result.Succeeded);
            _ = CompleteOrderPerformanceMeasurementAsync(
                performanceMeasurement,
                performanceSucceeded,
                performanceResult,
                wasInterrupted ? null : portalExecutionFinishedAt);
            _isRunning = false;
            ExecuteButtonIcon.Text = "\uE8FB";
            UpdateFormState();
            QueuePendingUpdateRestart();
        }
    }

    private async Task<bool> TryRecoverBlockingAlterationOrderAsync()
    {
        WorkflowStatusText.Text =
            "Pedido de Alteração de Dados em andamento. Procurando-o na conta gov.br conectada antes de cancelar.";
        WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");
        var cancellation = new RntrcPortalWindow(
            cancelOpenOrderMode: true,
            cancelOnlyAlterationOrder: true,
            hideAutomationWindow: !_isAdministrator,
            authenticatedGovUserName: _authenticatedGovUserName)
        {
            Owner = this
        };
        cancellation.ActivityLogged += PortalWindow_ActivityLogged;
        cancellation.ProcessingStatusChanged += PortalWindow_ProcessingStatusChanged;
        try
        {
            await ShowPortalWindowUntilClosedAsync(cancellation);
        }
        catch (Exception ex)
        {
            var recoveryError = "Não foi possível verificar ou cancelar o pedido de Alteração de Dados: " +
                SafeError.Message(ex) + " Nenhum novo pedido de placas foi iniciado.";
            WorkflowStatusText.Text = recoveryError;
            WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
            MessageBox.Show(this, recoveryError, "Pedido não cancelado",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            cancellation.ActivityLogged -= PortalWindow_ActivityLogged;
            cancellation.ProcessingStatusChanged -= PortalWindow_ProcessingStatusChanged;
            if (cancellation.IsLoaded) cancellation.Close();
        }

        if (cancellation.OpenOrderCancelled)
            return true;

        if (cancellation.AuthenticationRequired)
            InvalidateGovSession("Sessão expirada — entre novamente");
        var failure = cancellation.OpenOrderCancellationFailureMessage ??
            (cancellation.AuthenticationRequired
                ? "A sessão gov.br expirou. O pedido não foi cancelado; entre novamente."
                : cancellation.NoOpenOrderFound
                    ? "O pedido de Alteração de Dados não apareceu na conta gov.br conectada. " +
                      "Nenhum pedido foi cancelado; confira Acompanhamento de Pedidos."
                    : "Não foi possível confirmar o cancelamento do pedido de Alteração de Dados. " +
                      "Nenhuma nova operação de placas foi iniciada.");
        WorkflowStatusText.Text = failure;
        WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
        MessageBox.Show(this, failure,
            cancellation.OpenOrderOwnedByAnotherUser
                ? "Pedido aberto por outra conta" : "Pedido não cancelado",
            MessageBoxButton.OK, MessageBoxImage.Error);
        return false;
    }

    private async void DownloadCurrentExtractButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || IsUpdateRestartCommitted || !_govSessionAuthenticated)
        {
            return;
        }

        ConfigureExtractWorkflowLabels();
        _currentRequestStatuses.Clear();
        _currentRequestStatuses.Add(new VehicleProcessingStatus(
            "EXTRATO",
            "DOCUMENTO",
            OperationStatus.Example,
            "Aguardando consulta do cadastro da Coopertral."));
        UpdateCurrentRequestEmptyState();

        _isRunning = true;
        _portalHadError = false;
        UpdateFormState();
        ResetSteps();
        SetStepState(1, StepState.Complete);
        SetStepState(2, StepState.Active);
        WorkflowProgressBar.Value = 20;
        WorkflowPercentText.Text = "20%";
        WorkflowStatusText.Text = "Sessão gov.br reutilizada; abrindo Emitir Documentos";
        WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");

        var performanceMeasurement = BeginExtractPerformanceMeasurement(
            "Extrato manual",
            "EXTRATO — SOLICITAÇÃO MANUAL");
        DateTime? extractExecutionFinishedAt = null;

        var portalWindow = new RntrcPortalWindow(
            extractOnlyMode: true,
            hideAutomationWindow: !_isAdministrator,
            allowGmailBrowserFallback: _isAdministrator,
            authenticatedGovUserName: _authenticatedGovUserName)
        {
            Owner = this
        };
        portalWindow.ActivityLogged += PortalWindow_ActivityLogged;
        portalWindow.ProcessingStatusChanged += PortalWindow_ProcessingStatusChanged;
        SetActiveOperationPortalWindow(portalWindow);
        try
        {
            await ShowPortalWindowUntilClosedAsync(portalWindow);
            extractExecutionFinishedAt = DateTime.Now;
            if (OperationWasInterrupted(portalWindow))
            {
                return;
            }
            await CaptureEmailOutcomeAsync(portalWindow);
            if (portalWindow.AuthenticationRequired)
            {
                InvalidateGovSession("Sessão expirada — entre novamente");
                WorkflowStatusText.Text = "A sessão gov.br expirou. Entre novamente pelo botão superior.";
                WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
            }
            else if (portalWindow.EmailSent)
            {
                for (var step = 1; step <= 3; step++)
                {
                    SetStepState(step, StepState.Complete);
                }
                SetStepState(5, StepState.Complete);
                if (portalWindow.ExtractAttachedToEmail)
                {
                    SetStepState(4, StepState.Complete);
                    WorkflowProgressBar.Value = 100;
                    WorkflowPercentText.Text = "100%";
                    WorkflowStatusText.Text =
                        $"Extrato atual enviado automaticamente pelo {portalWindow.EmailProviderName} para {_destinationEmails.Count} destinatários.";
                    WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
                }
                else
                {
                    SetStepState(4, StepState.Active);
                    WorkflowProgressBar.Value = 90;
                    WorkflowPercentText.Text = "90%";
                    WorkflowStatusText.Text =
                        "O aviso foi enviado por e-mail, mas o PDF não foi anexado. Use “Baixar e Enviar Extrato Atual”.";
                    WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
                    MessageBox.Show(
                        this,
                        "O e-mail de aviso foi enviado, porém o PDF do extrato não foi anexado.\n\n" +
                        "Tente enviá-lo através do botão “Baixar e Enviar Extrato Atual”.",
                        "PDF do extrato não enviado",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            else if (portalWindow.GmailFallbackOpened)
            {
                for (var step = 1; step <= 4; step++)
                {
                    SetStepState(step, StepState.Complete);
                }

                SetStepState(5, StepState.Active);
                WorkflowProgressBar.Value = 80;
                WorkflowPercentText.Text = "80%";
                WorkflowStatusText.Text =
                    "O Outlook não enviou. O Gmail foi aberto no navegador com o e-mail preenchido; cole/anexe o PDF e confirme o envio.";
                WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");
            }
            else
            {
                WorkflowStatusText.Text = _portalHadError
                    ? "Não foi possível baixar e enviar o extrato; consulte o erro registrado."
                    : "Emissão do extrato encerrada antes do envio.";
                WorkflowStatusText.Foreground = _portalHadError
                    ? (Brush)FindResource("DangerBrush")
                    : (Brush)FindResource("MutedText");
            }
        }
        finally
        {
            var wasInterrupted = _operationInterruptionRequested ||
                portalWindow.UserInterruptionRequested;
            if (ReferenceEquals(_activeOperationPortalWindow, portalWindow))
            {
                SetActiveOperationPortalWindow(null);
            }
            portalWindow.ActivityLogged -= PortalWindow_ActivityLogged;
            portalWindow.ProcessingStatusChanged -= PortalWindow_ProcessingStatusChanged;
            await CompleteRequestedInterruptionAsync();
            await CompleteOrderPerformanceMeasurementAsync(
                performanceMeasurement,
                !wasInterrupted && portalWindow.EmailSent && portalWindow.ExtractAttachedToEmail,
                DescribeExtractPerformanceResult(portalWindow, wasInterrupted),
                wasInterrupted ? null : extractExecutionFinishedAt);
            _isRunning = false;
            UpdateFormState();
            QueuePendingUpdateRestart();
        }
    }

    private void ConfigureStandardWorkflowLabels()
    {
        Step1Label.Text = "Validar placa e RENAVAM";
        Step2Label.Text = "Reutilizar sessão gov.br conectada";
        Step3Label.Text = "Atualizar veículos da frota";
        Step4Label.Text = "Baixar extrato atualizado";
        Step5Label.Text = _destinationEmails.Count == 0
            ? "Envio desativado — configurar e-mail"
            : $"Enviar extrato para {_destinationEmails.Count} destinatários";
        CurrentRequestTitleText.Text = "Status das placas deste pedido";
        CurrentRequestDescriptionText.Text =
            "Acompanhamento temporário do pedido que está sendo processado agora.";
    }

    private void ConfigureExtractWorkflowLabels()
    {
        Step1Label.Text = "Reutilizar sessão gov.br conectada";
        Step2Label.Text = "Abrir Emitir Documentos";
        Step3Label.Text = "Consultar cadastro da Coopertral";
        Step4Label.Text = "Baixar extrato atualizado";
        Step5Label.Text = $"Enviar extrato para {_destinationEmails.Count} destinatários";
        CurrentRequestTitleText.Text = "Status da emissão do extrato";
        CurrentRequestDescriptionText.Text =
            "Acompanhamento temporário do download e do envio que estão sendo processados agora.";
    }

    private async void CancelOpenOrderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || IsUpdateRestartCommitted)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            "O aplicativo procurará um pedido com situação “Em Cadastramento” pertencente à conta gov.br conectada e cancelará o pedido inteiro.\n\nAlterações ainda não finalizadas nesse pedido serão descartadas. Deseja continuar?",
            "Cancelar pedido em cadastramento",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        _isRunning = true;
        _portalHadError = false;
        UpdateFormState();
        WorkflowStatusText.Text = "Procurando pedido em cadastramento da conta gov.br atual";
        WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");

        var portalWindow = new RntrcPortalWindow(
            cancelOpenOrderMode: true,
            hideAutomationWindow: !_isAdministrator,
            authenticatedGovUserName: _authenticatedGovUserName)
        {
            Owner = this
        };
        portalWindow.ActivityLogged += PortalWindow_ActivityLogged;
        portalWindow.ProcessingStatusChanged += PortalWindow_ProcessingStatusChanged;
        try
        {
            await ShowPortalWindowUntilClosedAsync(portalWindow);
            await CaptureEmailOutcomeAsync(portalWindow);
            if (portalWindow.AuthenticationRequired)
            {
                InvalidateGovSession("Sessão expirada — entre novamente");
                WorkflowStatusText.Text = "A sessão gov.br expirou. Entre novamente pelo botão superior.";
                WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
                MessageBox.Show(
                    this,
                    "A sessão gov.br expirou antes da conclusão. O pedido não foi cancelado; entre novamente e repita a operação.",
                    "Pedido não cancelado",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else if (portalWindow.OpenOrderCancelled)
            {
                WorkflowStatusText.Text = "Pedido em cadastramento cancelado com sucesso.";
                WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
                MessageBox.Show(
                    this,
                    "O pedido em cadastramento foi cancelado com sucesso na ANTT.",
                    "Pedido cancelado",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else if (portalWindow.NoOpenOrderFound)
            {
                WorkflowStatusText.Text = "Nenhum pedido em cadastramento foi encontrado para esta conta.";
                WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");
                MessageBox.Show(
                    this,
                    "Nenhum pedido em cadastramento foi encontrado para a conta gov.br conectada.",
                    "Nenhum pedido encontrado",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else if (!string.IsNullOrWhiteSpace(portalWindow.OpenOrderCancellationFailureMessage))
            {
                WorkflowStatusText.Text = portalWindow.OpenOrderCancellationFailureMessage;
                WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
                MessageBox.Show(
                    this,
                    portalWindow.OpenOrderCancellationFailureMessage,
                    portalWindow.OpenOrderOwnedByAnotherUser
                        ? "Pedido aberto por outra conta"
                        : "Pedido não cancelado",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            else if (_portalHadError)
            {
                WorkflowStatusText.Text = "Não foi possível cancelar o pedido; consulte a mensagem exibida.";
                WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
                MessageBox.Show(
                    this,
                    "Não foi possível confirmar o cancelamento do pedido. Consulte a mensagem de andamento e tente novamente.",
                    "Pedido não cancelado",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        finally
        {
            portalWindow.ActivityLogged -= PortalWindow_ActivityLogged;
            portalWindow.ProcessingStatusChanged -= PortalWindow_ProcessingStatusChanged;
            _isRunning = false;
            UpdateFormState();
            QueuePendingUpdateRestart();
        }
    }

    private static Task ShowPortalWindowUntilClosedAsync(Window portalWindow)
    {
        var windowClosed = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void PortalWindow_Closed(object? sender, EventArgs e)
        {
            portalWindow.Closed -= PortalWindow_Closed;
            windowClosed.TrySetResult(true);
        }

        portalWindow.Closed += PortalWindow_Closed;
        try
        {
            portalWindow.Show();
        }
        catch
        {
            portalWindow.Closed -= PortalWindow_Closed;
            throw;
        }

        return windowClosed.Task;
    }

    private void ResetRequest()
    {
        foreach (var item in _vehicleItems)
        {
            item.PropertyChanged -= VehicleItem_PropertyChanged;
        }

        _vehicleItems.Clear();
        _currentRequestStatuses.Clear();
        AddVehicle(OperationType.Include, resetWorkflow: false);
        ConfirmationCheckBox.IsChecked = false;
        WorkflowStatusText.Text = "Novo pedido pronto para preenchimento";
        ResetSteps();
        UpdateCurrentRequestEmptyState();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        InitializeTrayIcon();
        await HistoryStorageService.EnsureOneDriveRunningAsync();
        if (!await TryDetectSharedHistoryAsync())
        {
            Activate();
            var linkWindow = new HistoryLinkWindow(_historyStorageService)
            {
                Owner = this
            };
            linkWindow.ShowDialog();
            ConfigureHistoryStorageDisplay();
        }

        var sharedRootDetected = _historyStorageService.RefreshSharedConnection();
        if (sharedRootDetected)
        {
            HistoryStorageStatusText.Text =
                "Pasta encontrada. Aguardando o OneDrive disponibilizar os arquivos e confirmar a gravação...";
            HistoryStorageStatusText.Foreground = (Brush)FindResource("MutedText");
        }

        var databaseReady = await EnsureSharedDatabaseReadyAsync(
            TimeSpan.FromSeconds(90));
        if (sharedRootDetected && !databaseReady)
        {
            MessageBox.Show(
                this,
                "A pasta compartilhada foi localizada, mas o OneDrive ainda não terminou de disponibilizar os arquivos.\n\n" +
                "O programa continuará verificando automaticamente. As ações que dependem do banco compartilhado serão liberadas assim que a leitura e a gravação forem confirmadas; não é necessário reiniciar.",
                "Sincronização do OneDrive em andamento",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        if (databaseReady)
        {
            await _historyStorageService.SynchronizePendingLocalRecordsAsync();
        }
        await RefreshHistoryAsync();
        await ReconcilePendingEmailAlertAsync(
            requestSynchronization: _sharedDatabaseReady);
        QuickVehicleCatalogPanel.SetCurrentGovUser(_authenticatedGovUserName);
        await QuickVehicleCatalogPanel.RefreshCatalogAsync();
        HistoryVehicleCatalogPanel.SetCurrentGovUser(_authenticatedGovUserName);
        UpdateFormState();
        _historyRefreshTimer.Start();
        _scheduledExtractTimer.Start();
        _updateCheckTimer.Start();
        if (_sharedDatabaseReady)
        {
            ScheduledExtractTimer_Tick(null, EventArgs.Empty);
        }
        if (_govSessionAuthenticated && _isAdministrator)
        {
            await RefreshStorageRecoveryIncidentsAsync(showAlert: true);
            await RefreshAccessValidationReportAsync(showAlert: true);
        }
    }

    private async Task<bool> TryDetectSharedHistoryAsync()
    {
        if (HistoryStorageService.IsOneDriveInstalled())
        {
            await HistoryStorageService.EnsureOneDriveRunningAsync();
        }

        if (_historyStorageService.RefreshSharedConnection())
        {
            return true;
        }

        for (var attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(400);
            if (_historyStorageService.RefreshSharedConnection())
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> EnsureSharedDatabaseReadyAsync(TimeSpan timeout)
    {
        if (!_historyStorageService.RefreshSharedConnection())
        {
            // Se a pasta já esteve conectada, seu desaparecimento é tratado
            // como falha recuperável, não como uma nova instalação local.
            _sharedDatabaseReady =
                !_historyStorageService.SharedConnectionExpected;
            _validatedSharedRoot = null;
            ConfigureHistoryStorageDisplay();
            if (!_sharedDatabaseReady)
            {
                HistoryStorageStatusText.Text =
                    "Conexão compartilhada interrompida. O histórico novo será preservado localmente e a recuperação será solicitada automaticamente.";
                HistoryStorageStatusText.Foreground =
                    (Brush)FindResource("DangerBrush");
            }
            UpdateFormState();
            return _sharedDatabaseReady;
        }

        var currentSharedRoot = _historyStorageService.SharedRoot;
        if (_sharedDatabaseReady &&
            !string.IsNullOrWhiteSpace(currentSharedRoot) &&
            string.Equals(
                currentSharedRoot,
                _validatedSharedRoot,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        _sharedDatabaseReady = false;
        UpdateFormState();
        var ready = await _historyStorageService.WaitForSharedDatabaseReadyAsync(timeout);
        _sharedDatabaseReady = ready;
        _validatedSharedRoot = ready
            ? _historyStorageService.SharedRoot
            : null;
        ConfigureHistoryStorageDisplay();
        if (!ready && _historyStorageService.IsShared)
        {
            HistoryStorageStatusText.Text =
                "OneDrive vinculado, mas a sincronização inicial ainda não confirmou leitura e gravação.";
            HistoryStorageStatusText.Foreground = (Brush)FindResource("DangerBrush");
        }

        UpdateFormState();
        return ready;
    }

    private async Task TryRepairSharedHistoryConnectionAsync()
    {
        if (_sharedDatabaseReady ||
            !_historyStorageService.SharedConnectionExpected ||
            _historyConnectionRepairOpen ||
            _isRunning ||
            IsUpdateRestartCommitted ||
            DateTime.UtcNow - _lastHistoryConnectionRepairPromptUtc < TimeSpan.FromMinutes(5))
        {
            return;
        }

        _historyConnectionRepairOpen = true;
        try
        {
            await HistoryStorageService.EnsureOneDriveRunningAsync();
            if (await EnsureSharedDatabaseReadyAsync(TimeSpan.FromSeconds(8)))
            {
                return;
            }

            // Se a pasta existe, o OneDrive provavelmente ainda está hidratando
            // os arquivos. O monitor tentará novamente sem pedir outra ação.
            if (_historyStorageService.RefreshSharedConnection())
            {
                return;
            }

            _lastHistoryConnectionRepairPromptUtc = DateTime.UtcNow;
            Activate();
            var linkWindow = new HistoryLinkWindow(_historyStorageService)
            {
                Owner = this
            };
            linkWindow.ShowDialog();
            if (!linkWindow.Linked ||
                !await EnsureSharedDatabaseReadyAsync(TimeSpan.FromSeconds(90)))
            {
                return;
            }

            await _historyStorageService.SynchronizePendingLocalRecordsAsync();
            await RefreshHistoryAsync();
            await ReconcilePendingEmailAlertAsync(requestSynchronization: true);
            await QuickVehicleCatalogPanel.RefreshCatalogAsync();
            HistoryStorageStatusText.Text =
                "Conexão compartilhada restaurada. Registros locais sincronizados com o OneDrive.";
            HistoryStorageStatusText.Foreground =
                (Brush)FindResource("SuccessBrush");
            ScheduledExtractTimer_Tick(null, EventArgs.Empty);
        }
        finally
        {
            _historyConnectionRepairOpen = false;
        }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowApplicationExit || App.IsShuttingDown)
        {
            return;
        }

        e.Cancel = true;
        HideToBackground();
    }

    private void HideToBackground()
    {
        if (WindowState != WindowState.Minimized)
        {
            _windowStateBeforeBackground = WindowState;
        }

        _historyRefreshTimer.Stop();
        ShowInTaskbar = false;
        Hide();
    }

    internal void RestoreFromBackground()
    {
        if (App.IsShuttingDown)
        {
            return;
        }

        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }

        WindowState = _windowStateBeforeBackground == WindowState.Minimized
            ? WindowState.Normal
            : _windowStateBeforeBackground;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        _historyRefreshTimer.Start();
        _ = RefreshHistoryAsync();
    }

    private void InitializeTrayIcon()
    {
        if (_trayIcon is not null)
        {
            return;
        }

        try
        {
            var executablePath = Environment.ProcessPath;
            var extractedIcon = string.IsNullOrWhiteSpace(executablePath)
                ? null
                : System.Drawing.Icon.ExtractAssociatedIcon(executablePath);
            _trayIconImage = extractedIcon is null
                ? (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone()
                : (System.Drawing.Icon)extractedIcon.Clone();
            extractedIcon?.Dispose();
        }
        catch
        {
            _trayIconImage = (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
        }

        var openItem = new System.Windows.Forms.ToolStripMenuItem("Abrir Coopertral RNTRC");
        openItem.Click += (_, _) => Dispatcher.BeginInvoke(RestoreFromBackground);
        var exitItem = new System.Windows.Forms.ToolStripMenuItem("Sair de verdade");
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(ExitFromTray);
        _trayMenu = new System.Windows.Forms.ContextMenuStrip
        {
            ShowImageMargin = false
        };
        _trayMenu.Items.Add(openItem);
        _trayMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _trayMenu.Items.Add(exitItem);

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = _trayIconImage,
            Text = "Coopertral RNTRC Digital",
            ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(RestoreFromBackground);
    }

    private void ExitFromTray()
    {
        var answer = MessageBox.Show(
            "Deseja sair completamente do aplicativo?\n\nA sessão gov.br mantida em segundo plano será encerrada.",
            "Sair do Coopertral RNTRC",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _allowApplicationExit = true;
        DisposeTrayIcon();
        if (Application.Current is App app)
        {
            app.ShutdownApplication();
        }
        else
        {
            Application.Current.Shutdown();
        }
    }

    private void DisposeTrayIcon()
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _trayMenu?.Dispose();
        _trayMenu = null;
        _trayIconImage?.Dispose();
        _trayIconImage = null;
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _scheduledExtractCoordinatorService.RemoveOwnPresence();
        _historyRefreshTimer.Stop();
        _historySearchTimer.Stop();
        _historyMenuCloseTimer.Stop();
        _scheduledExtractTimer.Stop();
        _updateCheckTimer.Stop();
        _historyRefreshTimer.Tick -= HistoryRefreshTimer_Tick;
        _historySearchTimer.Tick -= HistorySearchTimer_Tick;
        _scheduledExtractTimer.Tick -= ScheduledExtractTimer_Tick;
        _updateCheckTimer.Tick -= UpdateCheckTimer_Tick;
        HistorySearchTextBox.TextChanged -= HistorySearchTextBox_TextChanged;
        HistoryMonthValueComboBox.SelectionChanged -= HistoryPeriodComboBox_SelectionChanged;
        HistoryYearComboBox.SelectionChanged -= HistoryPeriodComboBox_SelectionChanged;
        Closing -= MainWindow_Closing;
        DisposeTrayIcon();
    }

    private async void HistoryRefreshTimer_Tick(object? sender, EventArgs e)
    {
        await HistoryStorageService.EnsureOneDriveRunningAsync();
        var wasReady = _sharedDatabaseReady;
        var databaseReady = await EnsureSharedDatabaseReadyAsync(
            TimeSpan.FromSeconds(5));
        if (!wasReady && databaseReady)
        {
            await _historyStorageService.SynchronizePendingLocalRecordsAsync();
        }
        await RefreshHistoryAsync();
        await ReconcilePendingEmailAlertAsync(
            requestSynchronization: databaseReady);
        if (!databaseReady)
        {
            await TryRepairSharedHistoryConnectionAsync();
            return;
        }

        if (CanManageCooperados && CooperadoPanel.Visibility == Visibility.Visible && !_isRunning)
            await CooperadoPanel.RefreshAsync();
        if (CanManageCooperados && CooperadoHistoryPanel.Visibility == Visibility.Visible && !_isRunning)
            await CooperadoHistoryPanel.RefreshAsync();
        if (CanManageCooperados && QuickCooperadoCatalogPanel.Visibility == Visibility.Visible && !_isRunning)
            await QuickCooperadoCatalogPanel.RefreshAsync();
        if (HistoryView.Visibility == Visibility.Visible &&
            ReferenceEquals(VehicleHistoryTabs.SelectedItem, VehicleHistoryCatalogTab) &&
            !_isRunning)
            await HistoryVehicleCatalogPanel.RefreshCatalogAsync();
        if (_isAdministrator && ConnectedUsersView.Visibility == Visibility.Visible)
        {
            await RefreshConnectedUsersAsync();
        }
        if (_isAdministrator)
        {
            await RefreshAccessValidationReportAsync(showAlert: true);
        }

        if (!wasReady)
        {
            ScheduledExtractTimer_Tick(null, EventArgs.Empty);
        }
    }

    private async void ScheduledExtractTimer_Tick(object? sender, EventArgs e)
    {
        if (!_sharedDatabaseReady || !_govSessionAuthenticated ||
            _isRunning || IsUpdateRestartCommitted ||
            !await _scheduledExtractGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            var lease = await _scheduledExtractCoordinatorService.TryAcquireDueSlotAsync(
                DateTime.Now,
                _authenticatedGovUserName);
            if (lease is null)
            {
                return;
            }

            if (_isRunning || IsUpdateRestartCommitted || !_govSessionAuthenticated)
            {
                await _scheduledExtractCoordinatorService.CompleteAsync(
                    lease,
                    succeeded: false,
                    "A reserva foi liberada porque outra operação começou neste computador.");
                return;
            }

            var recentMailboxExtract = await Task.Run(() =>
                _outlookEmailService.FindMostRecentRntrcExtractEmail(
                    lease.ScheduledAt - TimeSpan.FromMinutes(30),
                    DateTime.Now));
            if (recentMailboxExtract.HasValue)
            {
                var coverageMessage =
                    $"O horário das {lease.ScheduledAt:HH:mm} já foi atendido pelo extrato localizado no Outlook às {recentMailboxExtract.Value:HH:mm}. Nenhum novo e-mail foi enviado.";
                await _scheduledExtractCoordinatorService.CompleteAsync(
                    lease,
                    succeeded: true,
                    coverageMessage);
                await SaveScheduledExtractHistoryAsync(lease, succeeded: true, coverageMessage);
                WorkflowStatusText.Text = coverageMessage;
                WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
                return;
            }

            await RunScheduledExtractAsync(lease);
        }
        catch (Exception ex)
        {
            WorkflowStatusText.Text =
                "A verificação do envio programado será repetida automaticamente: " + ex.Message;
            WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");
        }
        finally
        {
            _scheduledExtractGate.Release();
        }
    }

    private async void UpdateCheckTimer_Tick(object? sender, EventArgs e)
    {
        if (_updateRestartPending || _isApplyingUpdate ||
            !await _updateCheckGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            var result = await _appUpdateService.CheckAndDownloadAsync();
            if (result.Status == AppUpdateStatus.ReadyToRestart)
            {
                _updateRestartPending = true;
                _updateRestartRequested = false;
                _pendingUpdateVersion = result.Version;
                _updateCheckTimer.Stop();
                ShowPendingUpdateNotice();
                UpdateFormState();
            }
            else if (result.Status is AppUpdateStatus.Portable or AppUpdateStatus.NotConfigured)
            {
                // Execuções de desenvolvimento/portáteis não conseguem aplicar pacotes Velopack.
                _updateCheckTimer.Stop();
            }
        }
        catch
        {
            // A verificação inicial já oferece recuperação visível. Em segundo plano,
            // uma falha de rede deve apenas aguardar a próxima rodada automática.
        }
        finally
        {
            _updateCheckGate.Release();
        }
    }

    private void ShowPendingUpdateNotice()
    {
        var versionLabel = string.IsNullOrWhiteSpace(_pendingUpdateVersion)
            ? ""
            : $" {_pendingUpdateVersion}";
        UpdateNoticeTitleText.Text = $"ATUALIZAÇÃO{versionLabel} DISPONÍVEL";
        UpdateNoticeDetailText.Text =
            "Este software possui uma atualização pendente. Deseja atualizar agora? " +
            "Você pode continuar trabalhando e escolher o momento da reinicialização.";
        RestartUpdateNowButton.Content = "ATUALIZAR O PROGRAMA AGORA";
        RestartUpdateNowButton.IsEnabled = true;
        UpdateNoticeBorder.Visibility = Visibility.Visible;

        try
        {
            if (_trayIcon is not null)
            {
                _trayIcon.BalloonTipTitle = "Atualização disponível";
                _trayIcon.BalloonTipText =
                    "A nova versão está pronta. Abra o aplicativo e escolha quando deseja atualizar.";
                _trayIcon.BalloonTipIcon = System.Windows.Forms.ToolTipIcon.Info;
                _trayIcon.ShowBalloonTip(8000);
            }
        }
        catch
        {
            // O aviso dentro do aplicativo permanece disponível mesmo sem notificação do Windows.
        }
    }

    private bool HasVisibleBlockingWindow() =>
        Application.Current.Windows
            .OfType<Window>()
            .Any(window =>
                !ReferenceEquals(window, this) &&
                !ReferenceEquals(window, _govSessionWindow) &&
                window.IsVisible);

    private void QueuePendingUpdateRestart()
    {
        if (!_updateRestartPending || !_updateRestartRequested ||
            _updateRestartLoopActive || App.IsShuttingDown)
        {
            return;
        }

        _ = WaitForSafeUpdateRestartAsync();
    }

    private async Task WaitForSafeUpdateRestartAsync()
    {
        _updateRestartLoopActive = true;
        try
        {
            while (_updateRestartPending && _updateRestartRequested && !App.IsShuttingDown)
            {
                var activityInProgress = _isRunning || HasVisibleBlockingWindow();
                if (!activityInProgress)
                {
                    await CountdownAndApplyUpdateAsync();
                    return;
                }

                await Task.Delay(500);
            }
        }
        finally
        {
            _updateRestartLoopActive = false;
        }
    }

    private async Task CountdownAndApplyUpdateAsync()
    {
        if (!_updateRestartPending || !_updateRestartRequested ||
            _isApplyingUpdate || App.IsShuttingDown)
        {
            return;
        }

        _isApplyingUpdate = true;
        RestoreFromBackground();
        _historyRefreshTimer.Stop();
        _scheduledExtractTimer.Stop();
        _updateCheckTimer.Stop();
        UpdateFormState();
        RestartUpdateNowButton.IsEnabled = false;
        RestartUpdateNowButton.Content = "REINICIANDO...";

        for (var seconds = UpdateRestartCountdownSeconds; seconds > 0; seconds--)
        {
            UpdateNoticeDetailText.Text =
                $"A atualização será instalada em {seconds} segundo{(seconds == 1 ? "" : "s")}. " +
                "O aplicativo fechará e abrirá novamente; a sessão gov.br será recuperada quando possível.";

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        ApplyDownloadedUpdate();
    }

    private void RestartUpdateNowButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_updateRestartPending || _updateRestartRequested ||
            _isApplyingUpdate || App.IsShuttingDown)
        {
            return;
        }

        _updateRestartRequested = true;
        RestartUpdateNowButton.IsEnabled = false;
        RestartUpdateNowButton.Content = "ATUALIZAÇÃO AGENDADA";
        UpdateNoticeTitleText.Text = "ATUALIZAÇÃO CONFIRMADA";
        UpdateNoticeDetailText.Text = _isRunning || HasVisibleBlockingWindow()
            ? "A atividade atual continuará normalmente. O programa será atualizado assim que ela terminar."
            : "Preparando a reinicialização segura do programa.";
        UpdateFormState();
        QueuePendingUpdateRestart();
    }

    private void ApplyDownloadedUpdate()
    {
        UpdateNoticeTitleText.Text = "INSTALANDO ATUALIZAÇÃO";
        UpdateNoticeDetailText.Text = "Aguarde. O Coopertral RNTRC será reaberto automaticamente.";
        RestartUpdateNowButton.IsEnabled = false;

        try
        {
            _allowApplicationExit = true;
            _scheduledExtractCoordinatorService.RemoveOwnPresence();
            _appUpdateService.ApplyAndRestart();
            if (Application.Current is App app)
            {
                app.ShutdownApplication();
            }
            else
            {
                Application.Current.Shutdown();
            }
        }
        catch (Exception ex)
        {
            _allowApplicationExit = false;
            _isApplyingUpdate = false;
            _updateRestartRequested = false;
            _historyRefreshTimer.Start();
            _scheduledExtractTimer.Start();
            ShowPendingUpdateNotice();
            UpdateFormState();
            MessageBox.Show(
                this,
                "A atualização foi baixada, mas não pôde ser instalada agora. " +
                "O aplicativo continuará funcionando. Quando quiser tentar novamente, " +
                "clique em ATUALIZAR O PROGRAMA AGORA.\n\n" + ex.Message,
                "Não foi possível reiniciar para atualizar",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async Task RunScheduledExtractAsync(ScheduledExtractLease lease)
    {
        var scheduleDescription = lease.IsCatchUp
            ? "recuperação do envio das 01:00 no primeiro login disponível"
            : $"atualização programada das {lease.ScheduledAt:HH:mm}";
        var performanceMeasurement = BeginScheduledExtractPerformanceMeasurement(lease);
        DateTime? extractExecutionFinishedAt = null;
        _isRunning = true;
        _portalHadError = false;
        UpdateFormState();
        ConfigureExtractWorkflowLabels();
        ResetSteps();
        SetStepState(1, StepState.Complete);
        SetStepState(2, StepState.Active);
        WorkflowProgressBar.Value = 20;
        WorkflowPercentText.Text = "20%";
        WorkflowStatusText.Text =
            $"{char.ToUpperInvariant(scheduleDescription[0])}{scheduleDescription[1..]}: emitindo o extrato atual.";
        WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");

        var portalWindow = new RntrcPortalWindow(
            extractOnlyMode: true,
            hideAutomationWindow: true,
            allowGmailBrowserFallback: _isAdministrator,
            allowGmailBrowserCompose: false,
            authenticatedGovUserName: _authenticatedGovUserName,
            scheduledExtractAt: lease.ScheduledAt)
        {
            Owner = this
        };
        portalWindow.ActivityLogged += PortalWindow_ActivityLogged;
        portalWindow.ProcessingStatusChanged += PortalWindow_ProcessingStatusChanged;
        SetActiveOperationPortalWindow(portalWindow);
        var success = false;
        var resultMessage = string.Empty;
        try
        {
            await ShowPortalWindowUntilClosedAsync(portalWindow);
            extractExecutionFinishedAt = DateTime.Now;
            if (OperationWasInterrupted(portalWindow))
            {
                resultMessage = $"A {scheduleDescription} foi interrompida pelo usuário.";
                return;
            }
            await CaptureEmailOutcomeAsync(portalWindow);
            success = portalWindow.EmailSent || portalWindow.ScheduledExtractAlreadyCovered;
            if (portalWindow.AuthenticationRequired)
            {
                resultMessage = "A sessão gov.br expirou durante a atualização programada.";
                InvalidateGovSession("Sessão expirada — entre novamente");
            }
            else if (portalWindow.ScheduledExtractAlreadyCovered)
            {
                resultMessage =
                    $"O horário das {lease.ScheduledAt:HH:mm} já havia sido atendido por outro extrato às {portalWindow.ScheduledExtractCoverageTime:HH:mm}. Nenhum novo e-mail foi enviado.";
                WorkflowStatusText.Text = resultMessage;
                WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
            }
            else if (success)
            {
                for (var step = 1; step <= 3; step++)
                {
                    SetStepState(step, StepState.Complete);
                }
                SetStepState(5, StepState.Complete);
                if (portalWindow.ExtractAttachedToEmail)
                {
                    SetStepState(4, StepState.Complete);
                    WorkflowProgressBar.Value = 100;
                    WorkflowPercentText.Text = "100%";
                    resultMessage =
                        $"Extrato da {scheduleDescription} enviado pelo {portalWindow.EmailProviderName}.";
                    WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
                }
                else
                {
                    SetStepState(4, StepState.Active);
                    WorkflowProgressBar.Value = 90;
                    WorkflowPercentText.Text = "90%";
                    resultMessage =
                        $"O aviso da {scheduleDescription} foi enviado pelo {portalWindow.EmailProviderName}, mas sem o PDF. " +
                        "Use “Baixar e Enviar Extrato Atual”.";
                    WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
                }
                WorkflowStatusText.Text = resultMessage;
            }
            else
            {
                resultMessage = _portalHadError
                    ? $"A {scheduleDescription} falhou; outra conta ativa poderá assumir."
                    : $"A {scheduleDescription} terminou sem confirmação.";
                WorkflowStatusText.Text = resultMessage;
                WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
            }
        }
        catch (Exception ex)
        {
            resultMessage = $"A {scheduleDescription} falhou: {ex.Message}";
            WorkflowStatusText.Text = resultMessage;
            WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
        }
        finally
        {
            var wasInterrupted = _operationInterruptionRequested ||
                portalWindow.UserInterruptionRequested;
            if (ReferenceEquals(_activeOperationPortalWindow, portalWindow))
            {
                SetActiveOperationPortalWindow(null);
            }
            portalWindow.ActivityLogged -= PortalWindow_ActivityLogged;
            portalWindow.ProcessingStatusChanged -= PortalWindow_ProcessingStatusChanged;
            await CompleteRequestedInterruptionAsync();
            await CompleteOrderPerformanceMeasurementAsync(
                performanceMeasurement,
                !wasInterrupted &&
                (portalWindow.ScheduledExtractAlreadyCovered ||
                 portalWindow.EmailSent && portalWindow.ExtractAttachedToEmail),
                DescribeExtractPerformanceResult(portalWindow, wasInterrupted, resultMessage),
                wasInterrupted ? null : extractExecutionFinishedAt);
            try
            {
                await _scheduledExtractCoordinatorService.CompleteAsync(
                    lease,
                    success,
                    resultMessage);
            }
            catch
            {
                // O registro visível abaixo ainda será salvo localmente para sincronização posterior.
            }

            try
            {
                await SaveScheduledExtractHistoryAsync(lease, success, resultMessage);
            }
            finally
            {
                _isRunning = false;
                UpdateFormState();
                QueuePendingUpdateRestart();
            }
        }
    }

    private async Task SaveScheduledExtractHistoryAsync(
        ScheduledExtractLease lease,
        bool succeeded,
        string message)
    {
        var record = new OperationRecord(
            $"ROTINA {lease.ScheduledAt:HH:mm}",
            "Atualização programada",
            DateTime.Now,
            succeeded ? OperationStatus.Success : OperationStatus.Error,
            message,
            GovUserName: _authenticatedGovUserName);
        try
        {
            var storedRecord = await _historyStorageService.SaveAsync(record);
            _operations.Insert(0, storedRecord);
        }
        catch
        {
            _operations.Insert(0, record);
        }

        UpdateEmptyStates();
    }

    private void ConfigureHistoryStorageDisplay()
    {
        HistoryStorageStatusText.Text = _historyStorageService.StorageStatus;
        HistoryStorageStatusText.Foreground = _historyStorageService.IsShared
            ? (Brush)FindResource("SuccessBrush")
            : (Brush)FindResource("MutedText");
    }

    private async Task RefreshHistoryAsync()
    {
        await _historyRefreshGate.WaitAsync();
        try
        {
            var query = HistorySearchTextBox.Text.Trim();
            var normalizedQuery = NormalizeHistorySearch(query);
            var selectedMonth = _selectedHistoryMonth;
            var wasShared = _historyStorageService.IsShared;
            var records = (await _historyStorageService.LoadAsync(selectedMonth, query))
                .Where(record => !AccessValidationReportService.IsValidationRecord(record))
                .ToArray();
            if (wasShared != _historyStorageService.IsShared)
            {
                ConfigureHistoryStorageDisplay();
            }

            if (!string.Equals(normalizedQuery, NormalizeHistorySearch(HistorySearchTextBox.Text), StringComparison.Ordinal) ||
                (string.IsNullOrEmpty(normalizedQuery) && selectedMonth != _selectedHistoryMonth))
            {
                return;
            }

            var currentIds = _operations.Select(record => record.Id).ToArray();
            var loadedIds = records.Select(record => record.Id).ToArray();
            if (currentIds.SequenceEqual(loadedIds, StringComparer.OrdinalIgnoreCase))
            {
                HistoryLastRefreshText.Text = $"Atualizado às {DateTime.Now:HH:mm:ss}";
                UpdateEmptyStates();
                return;
            }

            _operations.Clear();
            foreach (var record in records)
            {
                _operations.Add(record);
            }
            HistoryLastRefreshText.Text = $"Atualizado às {DateTime.Now:HH:mm:ss}";
            UpdateEmptyStates();
        }
        catch (Exception ex)
        {
            HistoryStorageStatusText.Text = "Não foi possível atualizar o histórico agora: " + ex.Message;
            HistoryStorageStatusText.Foreground = (Brush)FindResource("DangerBrush");
        }
        finally
        {
            _historyRefreshGate.Release();
        }
    }

    private void UpdateProgress(WorkflowProgress progress)
    {
        WorkflowProgressBar.Value = progress.Percent;
        WorkflowPercentText.Text = $"{progress.Percent}%";
        WorkflowStatusText.Text = progress.Message;

        for (var index = 1; index <= 5; index++)
        {
            SetStepState(index, index < progress.Step ? StepState.Complete : index == progress.Step ? StepState.Active : StepState.Pending);
        }
    }

    private void ResetSteps()
    {
        WorkflowProgressBar.Value = 0;
        WorkflowPercentText.Text = "0%";
        WorkflowStatusText.Foreground = (Brush)FindResource("MutedText");
        for (var index = 1; index <= 5; index++)
        {
            SetStepState(index, StepState.Pending);
        }
    }

    private void SetStepState(int step, StepState state)
    {
        var dot = step switch
        {
            1 => Step1Dot,
            2 => Step2Dot,
            3 => Step3Dot,
            4 => Step4Dot,
            5 => Step5Dot,
            _ => throw new ArgumentOutOfRangeException(nameof(step))
        };
        var text = step switch
        {
            1 => Step1Text,
            2 => Step2Text,
            3 => Step3Text,
            4 => Step4Text,
            5 => Step5Text,
            _ => throw new ArgumentOutOfRangeException(nameof(step))
        };

        switch (state)
        {
            case StepState.Complete:
                dot.Background = (Brush)FindResource("SuccessBrush");
                dot.BorderBrush = (Brush)FindResource("SuccessBrush");
                text.Foreground = Brushes.White;
                text.Text = "✓";
                break;
            case StepState.Active:
                dot.Background = (Brush)FindResource("BrandYellow");
                dot.BorderBrush = (Brush)FindResource("BrandYellow");
                text.Foreground = (Brush)FindResource("CharcoalDeep");
                text.Text = step.ToString();
                break;
            default:
                dot.Background = new SolidColorBrush(Color.FromRgb(236, 237, 232));
                dot.BorderBrush = new SolidColorBrush(Color.FromRgb(217, 218, 213));
                text.Foreground = (Brush)FindResource("Charcoal");
                text.Text = step.ToString();
                break;
        }
    }

    private void OperationNavButton_Click(object sender, RoutedEventArgs e)
    {
        ShowOperationView();
    }

    private void ShowOperationView()
    {
        SetMainSectionHeading("Operações com placas",
            "Prepare e acompanhe pedidos de inclusão ou exclusão de veículos na ANTT.");
        HistoryMenuPopup.IsOpen = false;
        QuickCatalogMenuPopup.IsOpen = false;
        CooperadoPanel.Visibility = Visibility.Collapsed;
        CooperadoHistoryPanel.Visibility = Visibility.Collapsed;
        QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
        CooperadoNavButton.Style = (Style)FindResource("NavButtonStyle");
        OperationView.Visibility = Visibility.Visible;
        HistoryView.Visibility = Visibility.Collapsed;
        QuickVehicleCatalogPanel.Visibility = Visibility.Collapsed;
        ConnectedUsersView.Visibility = Visibility.Collapsed;
        VehicleAnalysisPanel.Visibility = Visibility.Collapsed;
        DatabaseInfoView.Visibility = Visibility.Collapsed;
        AccessValidationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        HistoryNavButton.Style = (Style)FindResource("NavButtonStyle");
        QuickVehicleCatalogNavButton.Style = (Style)FindResource("NavButtonStyle");
        ConnectedUsersNavButton.Style = (Style)FindResource("NavButtonStyle");
        VehicleAnalysisNavButton.Style = (Style)FindResource("NavButtonStyle");
        DatabaseInfoNavButton.Style = (Style)FindResource("NavButtonStyle");
        AccessValidationNavButton.Style = (Style)FindResource("NavButtonStyle");
        VehicleActivityBar.Visibility = _isRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetMainSectionHeading(string title, string description)
    {
        OrderPerformancePanel.Visibility = Visibility.Collapsed;
        OrderPerformanceNavButton.Style = (Style)FindResource("NavButtonStyle");
        MainSectionTitleText.Text = title;
        MainSectionDescriptionText.Text = description;
    }

    private void HistoryVehiclesMenuButton_Click(object sender, RoutedEventArgs e)
        => ShowVehicleHistoryView();

    private void ShowVehicleHistoryView()
    {
        SetMainSectionHeading("Histórico de placas",
            "Consulte operações realizadas e a última base de veículos confirmada pelo extrato da ANTT.");
        HistoryMenuPopup.IsOpen = false;
        QuickCatalogMenuPopup.IsOpen = false;
        CooperadoPanel.Visibility = Visibility.Collapsed;
        CooperadoHistoryPanel.Visibility = Visibility.Collapsed;
        QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
        CooperadoNavButton.Style = (Style)FindResource("NavButtonStyle");
        OperationView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Visible;
        QuickVehicleCatalogPanel.Visibility = Visibility.Collapsed;
        ConnectedUsersView.Visibility = Visibility.Collapsed;
        VehicleAnalysisPanel.Visibility = Visibility.Collapsed;
        DatabaseInfoView.Visibility = Visibility.Collapsed;
        AccessValidationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        HistoryNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        QuickVehicleCatalogNavButton.Style = (Style)FindResource("NavButtonStyle");
        ConnectedUsersNavButton.Style = (Style)FindResource("NavButtonStyle");
        VehicleAnalysisNavButton.Style = (Style)FindResource("NavButtonStyle");
        DatabaseInfoNavButton.Style = (Style)FindResource("NavButtonStyle");
        AccessValidationNavButton.Style = (Style)FindResource("NavButtonStyle");
        VehicleHistoryTabs.SelectedItem = VehicleHistoryOperationsTab;
    }

    private async void VehicleHistoryTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, VehicleHistoryTabs) ||
            !ReferenceEquals(VehicleHistoryTabs.SelectedItem, VehicleHistoryCatalogTab) ||
            HistoryView.Visibility != Visibility.Visible)
            return;
        HistoryVehicleCatalogPanel.SetCurrentGovUser(_authenticatedGovUserName);
        await HistoryVehicleCatalogPanel.RefreshCatalogAsync();
    }

    private void HistoryMenu_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _historyMenuCloseTimer.Stop();
        QuickCatalogMenuPopup.IsOpen = false;
        HistoryMenuPopup.IsOpen = true;
    }

    private void HistoryMenu_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _historyMenuCloseTimer.Stop();
        _historyMenuCloseTimer.Start();
    }

    private void QuickCatalogMenu_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _historyMenuCloseTimer.Stop();
        HistoryMenuPopup.IsOpen = false;
        QuickCatalogMenuPopup.IsOpen = true;
    }

    private void QuickCatalogMenu_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _historyMenuCloseTimer.Stop();
        _historyMenuCloseTimer.Start();
    }

    private async void QuickVehicleCatalogNavButton_Click(object sender, RoutedEventArgs e)
    {
        SetMainSectionHeading("Cadastro rápido de placas",
            "Use placas e RENAVAM salvos de operações confirmadas ou de registros manuais.");
        QuickCatalogMenuPopup.IsOpen = false;
        CooperadoPanel.Visibility = Visibility.Collapsed;
        CooperadoHistoryPanel.Visibility = Visibility.Collapsed;
        QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
        CooperadoNavButton.Style = (Style)FindResource("NavButtonStyle");
        OperationView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        QuickVehicleCatalogPanel.Visibility = Visibility.Visible;
        ConnectedUsersView.Visibility = Visibility.Collapsed;
        VehicleAnalysisPanel.Visibility = Visibility.Collapsed;
        DatabaseInfoView.Visibility = Visibility.Collapsed;
        AccessValidationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        HistoryNavButton.Style = (Style)FindResource("NavButtonStyle");
        QuickVehicleCatalogNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        ConnectedUsersNavButton.Style = (Style)FindResource("NavButtonStyle");
        VehicleAnalysisNavButton.Style = (Style)FindResource("NavButtonStyle");
        DatabaseInfoNavButton.Style = (Style)FindResource("NavButtonStyle");
        AccessValidationNavButton.Style = (Style)FindResource("NavButtonStyle");
        QuickVehicleCatalogPanel.SetCurrentGovUser(_authenticatedGovUserName);
        await QuickVehicleCatalogPanel.RefreshCatalogAsync();
    }

    private void QuickVehicleCatalogPanel_UseRequested(
        object? sender,
        QuickVehicleUseRequestedEventArgs e)
    {
        if (_isRunning || IsUpdateRestartCommitted)
        {
            MessageBox.Show(
                this,
                "Aguarde a operação atual terminar antes de adicionar outro veículo.",
                "Pedido em andamento",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        AddPrefilledVehicleToRequest(
            e.Plate,
            e.Renavam,
            e.OperationType,
            $"Dados da placa {e.Plate} adicionados pelo cadastro rápido. Revise e confirme o pedido.");
    }

    private void AddPrefilledVehicleToRequest(
        string plate,
        string renavam,
        OperationType operationType,
        string successMessage)
    {
        var normalizedPlate = new string(plate
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());
        var normalizedRenavam = new string(renavam.Where(char.IsDigit).ToArray());
        var existing = _vehicleItems.FirstOrDefault(item =>
            string.Equals(item.Plate, normalizedPlate, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Renavam, normalizedRenavam, StringComparison.Ordinal));
        if (existing is not null)
        {
            ShowOperationView();
            OperationFormScrollViewer.ScrollToTop();
            var isSameVehicleAndOperation =
                existing.OperationType == operationType &&
                string.Equals(existing.Plate, normalizedPlate, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Renavam, normalizedRenavam, StringComparison.Ordinal);
            WorkflowStatusText.Text = isSameVehicleAndOperation
                ? $"A placa {normalizedPlate} já está preenchida neste pedido."
                : $"A placa ou o RENAVAM de {normalizedPlate} já está sendo usado neste pedido.";
            WorkflowStatusText.Foreground = isSameVehicleAndOperation
                ? (Brush)FindResource("SuccessBrush")
                : (Brush)FindResource("DangerBrush");
            return;
        }

        var target = _vehicleItems.FirstOrDefault(item =>
            !item.HasPlateValue &&
            !item.HasRenavamValue &&
            item.OperationType == operationType);
        if (target is null &&
            _vehicleItems.Count == 1 &&
            !_vehicleItems[0].HasPlateValue &&
            !_vehicleItems[0].HasRenavamValue)
        {
            _vehicleItems[0].PropertyChanged -= VehicleItem_PropertyChanged;
            _vehicleItems.Clear();
        }

        if (target is null)
        {
            target = new VehicleRequestItem(operationType);
            target.PropertyChanged += VehicleItem_PropertyChanged;
            _vehicleItems.Add(target);
        }

        target.Plate = normalizedPlate;
        target.Renavam = normalizedRenavam;
        ConfirmationCheckBox.IsChecked = false;
        ResetSteps();
        ShowOperationView();
        OperationFormScrollViewer.ScrollToTop();
        WorkflowStatusText.Text = successMessage;
        WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
        UpdateFormState();
    }

    private async void ConnectedUsersNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_govSessionAuthenticated || !_isAdministrator)
        {
            return;
        }
        SetMainSectionHeading("Usuários conectados",
            "Consulte as sessões recentes autorizadas no sistema.");

        CooperadoPanel.Visibility = Visibility.Collapsed;
        CooperadoHistoryPanel.Visibility = Visibility.Collapsed;
        QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
        CooperadoNavButton.Style = (Style)FindResource("NavButtonStyle");
        OperationView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        QuickVehicleCatalogPanel.Visibility = Visibility.Collapsed;
        ConnectedUsersView.Visibility = Visibility.Visible;
        VehicleAnalysisPanel.Visibility = Visibility.Collapsed;
        DatabaseInfoView.Visibility = Visibility.Collapsed;
        AccessValidationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        HistoryNavButton.Style = (Style)FindResource("NavButtonStyle");
        QuickVehicleCatalogNavButton.Style = (Style)FindResource("NavButtonStyle");
        ConnectedUsersNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        VehicleAnalysisNavButton.Style = (Style)FindResource("NavButtonStyle");
        DatabaseInfoNavButton.Style = (Style)FindResource("NavButtonStyle");
        AccessValidationNavButton.Style = (Style)FindResource("NavButtonStyle");
        await RefreshConnectedUsersAsync();
    }

    private async void VehicleAnalysisNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_govSessionAuthenticated || !_isAdministrator)
        {
            return;
        }
        SetMainSectionHeading("Análise de veículos",
            "Analise os dados de veículos e o histórico disponível.");

        CooperadoPanel.Visibility = Visibility.Collapsed;
        CooperadoHistoryPanel.Visibility = Visibility.Collapsed;
        QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
        CooperadoNavButton.Style = (Style)FindResource("NavButtonStyle");
        OperationView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        QuickVehicleCatalogPanel.Visibility = Visibility.Collapsed;
        ConnectedUsersView.Visibility = Visibility.Collapsed;
        VehicleAnalysisPanel.Visibility = Visibility.Visible;
        DatabaseInfoView.Visibility = Visibility.Collapsed;
        AccessValidationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        HistoryNavButton.Style = (Style)FindResource("NavButtonStyle");
        QuickVehicleCatalogNavButton.Style = (Style)FindResource("NavButtonStyle");
        ConnectedUsersNavButton.Style = (Style)FindResource("NavButtonStyle");
        VehicleAnalysisNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        DatabaseInfoNavButton.Style = (Style)FindResource("NavButtonStyle");
        AccessValidationNavButton.Style = (Style)FindResource("NavButtonStyle");
        await VehicleAnalysisPanel.RefreshAnalysisAsync();
    }

    private async void OrderPerformanceNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_govSessionAuthenticated || !_isAdministrator)
        {
            return;
        }

        SetMainSectionHeading("Desempenho dos pedidos",
            "Compare os tempos das automações e identifique execuções lentas ou incompletas.");
        HistoryMenuPopup.IsOpen = false;
        QuickCatalogMenuPopup.IsOpen = false;
        CooperadoPanel.Visibility = Visibility.Collapsed;
        CooperadoHistoryPanel.Visibility = Visibility.Collapsed;
        QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
        OperationView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        QuickVehicleCatalogPanel.Visibility = Visibility.Collapsed;
        ConnectedUsersView.Visibility = Visibility.Collapsed;
        VehicleAnalysisPanel.Visibility = Visibility.Collapsed;
        DatabaseInfoView.Visibility = Visibility.Collapsed;
        AccessValidationView.Visibility = Visibility.Collapsed;
        OrderPerformancePanel.Visibility = Visibility.Visible;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        CooperadoNavButton.Style = (Style)FindResource("NavButtonStyle");
        HistoryNavButton.Style = (Style)FindResource("NavButtonStyle");
        QuickVehicleCatalogNavButton.Style = (Style)FindResource("NavButtonStyle");
        ConnectedUsersNavButton.Style = (Style)FindResource("NavButtonStyle");
        VehicleAnalysisNavButton.Style = (Style)FindResource("NavButtonStyle");
        DatabaseInfoNavButton.Style = (Style)FindResource("NavButtonStyle");
        AccessValidationNavButton.Style = (Style)FindResource("NavButtonStyle");
        OrderPerformanceNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        await OrderPerformancePanel.RefreshAsync();
    }

    private async void AccessValidationNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_govSessionAuthenticated || !_isAdministrator)
        {
            return;
        }

        SetMainSectionHeading(
            "Validações de acesso",
            "Consulte falhas de autorização do GOV.BR e do CNPJ da Coopertral.");

        HistoryMenuPopup.IsOpen = false;
        QuickCatalogMenuPopup.IsOpen = false;
        CooperadoPanel.Visibility = Visibility.Collapsed;
        CooperadoHistoryPanel.Visibility = Visibility.Collapsed;
        QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
        OperationView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        QuickVehicleCatalogPanel.Visibility = Visibility.Collapsed;
        ConnectedUsersView.Visibility = Visibility.Collapsed;
        VehicleAnalysisPanel.Visibility = Visibility.Collapsed;
        DatabaseInfoView.Visibility = Visibility.Collapsed;
        AccessValidationView.Visibility = Visibility.Visible;

        CooperadoNavButton.Style = (Style)FindResource("NavButtonStyle");
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        HistoryNavButton.Style = (Style)FindResource("NavButtonStyle");
        QuickVehicleCatalogNavButton.Style = (Style)FindResource("NavButtonStyle");
        ConnectedUsersNavButton.Style = (Style)FindResource("NavButtonStyle");
        VehicleAnalysisNavButton.Style = (Style)FindResource("NavButtonStyle");
        DatabaseInfoNavButton.Style = (Style)FindResource("NavButtonStyle");
        AccessValidationNavButton.Style = (Style)FindResource("NavButtonActiveStyle");

        await RefreshAccessValidationReportAsync(showAlert: false, markAsSeen: true);
    }

    private async void RefreshAccessValidationButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAccessValidationReportAsync(showAlert: false, markAsSeen: true);
    }

    private async Task RefreshAccessValidationReportAsync(
        bool showAlert,
        bool markAsSeen = false)
    {
        if (!_govSessionAuthenticated || !_isAdministrator)
        {
            return;
        }

        await _accessValidationRefreshGate.WaitAsync();
        RefreshAccessValidationButton.IsEnabled = false;
        try
        {
            var incidents = await _accessValidationReportService.LoadAsync();
            ApplyAccessValidationIncidents(incidents);

            var newIncidents = incidents
                .Where(incident => incident.IsNew)
                .ToArray();
            if (showAlert)
            {
                var notNotified = newIncidents
                    .Where(incident => _notifiedAccessValidationIds.Add(incident.Identity))
                    .ToArray();
                if (notNotified.Length > 0)
                {
                    var latest = notNotified[0];
                    MessageBox.Show(
                        this,
                        $"Foram identificadas {notNotified.Length:N0} nova(s) falha(s) de validação de acesso.\n\n" +
                        $"Mais recente: {latest.Title}\n" +
                        $"Conta: {latest.UserLabel}\n" +
                        $"Data: {latest.TimeLabel}\n\n" +
                        "Abra Validações de acesso para consultar os detalhes.",
                        "Atenção — nova falha de validação",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }

            if (markAsSeen && newIncidents.Length > 0)
            {
                await _accessValidationReportService.MarkSeenAsync(incidents);
                incidents = incidents
                    .Select(incident => incident with { IsNew = false })
                    .ToArray();
                ApplyAccessValidationIncidents(incidents);
            }

            AccessValidationLastRefreshText.Text = $"Atualizado às {DateTime.Now:HH:mm:ss}";
            AccessValidationLastRefreshText.Foreground = (Brush)FindResource("MutedText");
        }
        catch (Exception ex)
        {
            AccessValidationSummaryText.Text =
                "Não foi possível atualizar as validações agora: " + ex.Message;
            AccessValidationSummaryText.Foreground = (Brush)FindResource("DangerBrush");
        }
        finally
        {
            RefreshAccessValidationButton.IsEnabled = true;
            _accessValidationRefreshGate.Release();
        }
    }

    private void ApplyAccessValidationIncidents(
        IReadOnlyList<AccessValidationIncident> incidents)
    {
        AccessValidationList.ItemsSource = incidents.Take(250).ToArray();
        AccessValidationEmptyText.Visibility = incidents.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        var newCount = incidents.Count(incident => incident.IsNew);
        AccessValidationBadge.Visibility = newCount > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        AccessValidationCountText.Text = newCount > 99 ? "99+" : newCount.ToString("N0");
        AccessValidationSummaryText.Text = incidents.Count == 0
            ? "Nenhuma falha de validação de acesso foi registrada."
            : newCount == 0
                ? $"{incidents.Count:N0} ocorrência(s) registrada(s); todas já foram visualizadas neste computador."
                : $"{newCount:N0} ocorrência(s) nova(s) de {incidents.Count:N0} registro(s). Abra esta área para marcá-las como vistas.";
        AccessValidationSummaryText.Foreground = newCount > 0
            ? (Brush)FindResource("DangerBrush")
            : (Brush)FindResource("MutedText");
    }

    private async void DatabaseInfoNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_govSessionAuthenticated || !_isAdministrator)
        {
            return;
        }
        SetMainSectionHeading("Banco de dados",
            "Consulte o armazenamento e a conexão dos dados compartilhados.");

        CooperadoPanel.Visibility = Visibility.Collapsed;
        CooperadoHistoryPanel.Visibility = Visibility.Collapsed;
        QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
        CooperadoNavButton.Style = (Style)FindResource("NavButtonStyle");
        OperationView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        QuickVehicleCatalogPanel.Visibility = Visibility.Collapsed;
        ConnectedUsersView.Visibility = Visibility.Collapsed;
        VehicleAnalysisPanel.Visibility = Visibility.Collapsed;
        DatabaseInfoView.Visibility = Visibility.Visible;
        AccessValidationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        HistoryNavButton.Style = (Style)FindResource("NavButtonStyle");
        QuickVehicleCatalogNavButton.Style = (Style)FindResource("NavButtonStyle");
        ConnectedUsersNavButton.Style = (Style)FindResource("NavButtonStyle");
        VehicleAnalysisNavButton.Style = (Style)FindResource("NavButtonStyle");
        DatabaseInfoNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        AccessValidationNavButton.Style = (Style)FindResource("NavButtonStyle");
        await RefreshDatabaseInfoAsync();
    }

    private async void RefreshDatabaseInfoButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshDatabaseInfoAsync();
    }

    private async Task RefreshDatabaseInfoAsync()
    {
        if (!_govSessionAuthenticated || !_isAdministrator ||
            !await _databaseInfoRefreshGate.WaitAsync(0))
        {
            return;
        }

        RefreshDatabaseInfoButton.IsEnabled = false;
        DatabaseLastRefreshText.Text = "Calculando o espaço utilizado...";
        DatabaseLastRefreshText.Foreground = (Brush)FindResource("MutedText");
        try
        {
            var databaseInfoTask = _historyStorageService.GetSharedDatabaseStorageInfoAsync();
            var installationSizeTask = Task.Run(CalculateInstallationSize);
            var recoveryIncidentsTask = _historyStorageService.LoadRecoveryIncidentsAsync();
            await Task.WhenAll(databaseInfoTask, installationSizeTask, recoveryIncidentsTask);
            var info = await databaseInfoTask;
            var installationBytes = await installationSizeTask;
            ApplyStorageRecoveryIncidents(await recoveryIncidentsTask, showAlert: false);
            DatabaseShareLinkTextBox.Text = info.ShareLink;
            DatabaseInstallationSizeText.Text = FormatStorageSize(installationBytes);
            DatabaseTotalSizeText.Text = FormatStorageSize(info.TotalBytes + installationBytes);
            if (!info.IsConnected)
            {
                DatabaseConnectionBadge.Background = new SolidColorBrush(Color.FromRgb(251, 232, 231));
                DatabaseConnectionText.Foreground = (Brush)FindResource("DangerBrush");
                DatabaseConnectionText.Text = "DESCONECTADO";
                DatabaseLocalPathTextBox.Text = "Pasta compartilhada não localizada neste computador";
                DatabaseFileCountText.Text = "—";
                DatabaseLastModifiedText.Text = "—";
                DatabaseHistorySizeText.Text = "—";
                DatabaseControlSizeText.Text = "—";
                DatabaseBackupSizeText.Text = "—";
                DatabaseOtherSizeText.Text = "—";
                DatabaseLastRefreshText.Text = info.ErrorMessage ?? _historyStorageService.StorageStatus;
                DatabaseLastRefreshText.Foreground = (Brush)FindResource("DangerBrush");
                return;
            }

            DatabaseConnectionBadge.Background = new SolidColorBrush(Color.FromRgb(232, 244, 237));
            DatabaseConnectionText.Foreground = (Brush)FindResource("SuccessBrush");
            DatabaseConnectionText.Text = "CONECTADO";
            DatabaseLocalPathTextBox.Text = info.SharedPath;
            DatabaseFileCountText.Text = info.FileCount.ToString("N0");
            DatabaseLastModifiedText.Text = info.LatestWriteUtc.HasValue
                ? info.LatestWriteUtc.Value.ToLocalTime().ToString("dd/MM/yyyy 'às' HH:mm")
                : "Nenhum arquivo";
            DatabaseHistorySizeText.Text =
                $"{FormatStorageSize(info.HistoryBytes)} • {FormatFileCount(info.HistoryFileCount)}";
            DatabaseControlSizeText.Text =
                $"{FormatStorageSize(info.ControlBytes)} • {FormatFileCount(info.ControlFileCount)}";
            DatabaseBackupSizeText.Text =
                $"{FormatStorageSize(info.BackupBytes)} • {FormatFileCount(info.BackupFileCount)}";
            DatabaseOtherSizeText.Text =
                $"{FormatStorageSize(info.OtherBytes)} • {FormatFileCount(info.OtherFileCount)}";
            DatabaseLastRefreshText.Text = string.IsNullOrWhiteSpace(info.ErrorMessage)
                ? $"Atualizado às {DateTime.Now:HH:mm:ss}"
                : info.ErrorMessage;
            DatabaseLastRefreshText.Foreground = string.IsNullOrWhiteSpace(info.ErrorMessage)
                ? (Brush)FindResource("MutedText")
                : (Brush)FindResource("DangerBrush");
        }
        catch (Exception ex)
        {
            DatabaseLastRefreshText.Text = "Não foi possível calcular o armazenamento: " + ex.Message;
            DatabaseLastRefreshText.Foreground = (Brush)FindResource("DangerBrush");
        }
        finally
        {
            RefreshDatabaseInfoButton.IsEnabled = true;
            _databaseInfoRefreshGate.Release();
        }
    }

    private async Task RefreshStorageRecoveryIncidentsAsync(bool showAlert)
    {
        if (!_govSessionAuthenticated || !_isAdministrator) return;
        try
        {
            var incidents = await _historyStorageService.LoadRecoveryIncidentsAsync();
            ApplyStorageRecoveryIncidents(incidents, showAlert);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            StorageRecoveryIncidentSummaryText.Text =
                "Não foi possível consultar os incidentes de armazenamento: " + ex.Message;
            StorageRecoveryIncidentSummaryText.Foreground = (Brush)FindResource("DangerBrush");
        }
    }

    private void HistoryStorageService_StorageRecoveryIncidentReported(StorageRecoveryIncident incident)
    {
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (_govSessionAuthenticated && _isAdministrator)
                await RefreshStorageRecoveryIncidentsAsync(showAlert: true);
        });
    }

    private void ApplyStorageRecoveryIncidents(
        IReadOnlyList<StorageRecoveryIncident> incidents,
        bool showAlert)
    {
        _storageRecoveryIncidents = incidents;
        StorageRecoveryIncidentList.ItemsSource = incidents.Take(50).ToArray();
        StorageRecoveryEmptyText.Visibility = incidents.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        var pending = incidents.Where(item => !item.IsAcknowledged).ToArray();
        AcknowledgeStorageIncidentsButton.Visibility = pending.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        DatabaseIncidentBadge.Visibility = pending.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        DatabaseIncidentCountText.Text = pending.Length > 99 ? "99+" : pending.Length.ToString("N0");
        StorageRecoveryIncidentSummaryText.Text = incidents.Count == 0
            ? "Nenhum arquivo precisou ser recuperado por backup."
            : pending.Length == 0
                ? $"{incidents.Count:N0} recuperação(ões) registrada(s); todas já foram marcadas como analisadas."
                : $"{pending.Length:N0} recuperação(ões) ainda requer(em) conferência do administrador.";
        StorageRecoveryIncidentSummaryText.Foreground = pending.Length > 0
            ? (Brush)FindResource("DangerBrush")
            : (Brush)FindResource("MutedText");

        if (!showAlert) return;
        var newPending = pending
            .Where(item => _notifiedStorageIncidentIds.Add(item.Id))
            .ToArray();
        if (newPending.Length == 0) return;
        var latest = newPending[0];
        MessageBox.Show(
            this,
            $"O sistema precisou usar uma cópia de segurança para recuperar {newPending.Length:N0} arquivo(s).\n\n" +
            $"Ocorrência mais recente: {latest.Title}.\n" +
            $"{latest.ImpactLabel}\n\n" +
            "Abra Banco de dados para conferir o período afetado, os caminhos dos arquivos e marcar a análise.",
            "Atenção — arquivo recuperado por backup",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private async void AcknowledgeStorageIncidentsButton_Click(object sender, RoutedEventArgs e)
    {
        var pending = _storageRecoveryIncidents.Where(item => !item.IsAcknowledged).ToArray();
        if (pending.Length == 0) return;
        var confirmation = MessageBox.Show(
            this,
            "Marque como analisado somente depois de conferir o período afetado e comparar os registros necessários.\n\n" +
            $"Confirmar a análise de {pending.Length:N0} ocorrência(s)?",
            "Confirmar análise dos arquivos recuperados",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes) return;

        AcknowledgeStorageIncidentsButton.IsEnabled = false;
        try
        {
            await _historyStorageService.AcknowledgeRecoveryIncidentsAsync(
                pending.Select(item => item.Id),
                _authenticatedGovUserName);
            await RefreshStorageRecoveryIncidentsAsync(showAlert: false);
        }
        finally
        {
            AcknowledgeStorageIncidentsButton.IsEnabled = true;
        }
    }

    private static string FormatFileCount(int count) =>
        count == 1 ? "1 arquivo" : $"{count:N0} arquivos";

    private static string FormatStorageSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = Math.Max(0, bytes);
        var unitIndex = 0;
        var displayValue = (double)value;
        while (displayValue >= 1024 && unitIndex < units.Length - 1)
        {
            displayValue /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{value:N0} {units[unitIndex]}"
            : $"{displayValue:N2} {units[unitIndex]}";
    }

    private static long CalculateInstallationSize()
    {
        var totalBytes = 0L;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", options))
            {
                try
                {
                    totalBytes += new FileInfo(path).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Um arquivo pode ser substituído enquanto uma atualização é aplicada.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Mantém a soma parcial caso algum arquivo da instalação esteja temporariamente bloqueado.
        }

        return totalBytes;
    }

    private async void RefreshConnectedUsersButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshConnectedUsersAsync();
    }

    private async Task RefreshConnectedUsersAsync()
    {
        if (!_govSessionAuthenticated || !_isAdministrator ||
            !await _connectedUsersRefreshGate.WaitAsync(0))
        {
            return;
        }

        RefreshConnectedUsersButton.IsEnabled = false;
        ConnectedUsersLastRefreshText.Text = "Sincronizando com o OneDrive...";
        try
        {
            if (!_historyStorageService.RefreshSharedConnection())
            {
                _connectedUsers.Clear();
                ConnectedUsersCountText.Text = "OneDrive compartilhado indisponível";
                ConnectedUsersCountText.Foreground = (Brush)FindResource("DangerBrush");
                ConnectedUsersEmptyMessage.Text =
                    "Não foi possível consultar as sessões enquanto o histórico compartilhado estiver desconectado.";
                ConnectedUsersEmptyMessage.Visibility = Visibility.Visible;
                ConnectedUsersLastRefreshText.Text = _historyStorageService.StorageStatus;
                return;
            }

            var sessions = await _scheduledExtractCoordinatorService.GetActiveSessionsAsync(
                _authenticatedGovUserName);
            _connectedUsers.Clear();
            foreach (var session in sessions)
            {
                _connectedUsers.Add(new ConnectedUserDisplay(
                    string.IsNullOrWhiteSpace(session.GovUserName)
                        ? "Conta gov.br identificada"
                        : session.GovUserName,
                    session.ComputerName,
                    session.WindowsUser,
                    FormatLastSeen(session.LastSeenUtc),
                    string.Equals(
                        session.DeviceId,
                        _historyStorageService.DeviceId,
                        StringComparison.OrdinalIgnoreCase)));
            }

            ConnectedUsersCountText.Text = _connectedUsers.Count switch
            {
                0 => "Nenhum usuário conectado",
                1 => "1 usuário conectado",
                var count => $"{count} usuários conectados"
            };
            ConnectedUsersCountText.Foreground = _connectedUsers.Count == 0
                ? (Brush)FindResource("MutedText")
                : (Brush)FindResource("SuccessBrush");
            ConnectedUsersEmptyMessage.Visibility = _connectedUsers.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            ConnectedUsersEmptyMessage.Text = "Nenhuma sessão conectada foi encontrada.";
            ConnectedUsersLastRefreshText.Text = $"Atualizado às {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            ConnectedUsersLastRefreshText.Text =
                "Não foi possível consultar os usuários agora: " + ex.Message;
            ConnectedUsersLastRefreshText.Foreground = (Brush)FindResource("DangerBrush");
        }
        finally
        {
            RefreshConnectedUsersButton.IsEnabled = true;
            if (!ConnectedUsersLastRefreshText.Text.StartsWith(
                    "Não foi possível",
                    StringComparison.Ordinal))
            {
                ConnectedUsersLastRefreshText.Foreground = (Brush)FindResource("MutedText");
            }
            _connectedUsersRefreshGate.Release();
        }
    }

    private static string FormatLastSeen(DateTime lastSeenUtc)
    {
        var elapsed = DateTime.UtcNow - lastSeenUtc;
        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return "Sinal recebido agora";
        }

        var minutes = Math.Max(1, (int)Math.Floor(elapsed.TotalMinutes));
        return minutes == 1
            ? "Último sinal há 1 minuto"
            : $"Último sinal há {minutes} minutos";
    }

    private void OpenPortalButton_Click(object sender, RoutedEventArgs e)
    {
        OpenMappingWindow();
    }

    private void OpenMappingButton_Click(object sender, RoutedEventArgs e)
    {
        OpenMappingWindow();
    }

    private void OpenMappingWindow()
    {
        if (IsUpdateRestartCommitted || !CanUsePortalMapping)
        {
            WorkflowStatusText.Text = "Mapeamento restrito à conta administradora.";
            WorkflowStatusText.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }

        var portalWindow = new RntrcPortalWindow(
            mappingMode: true,
            authenticatedGovUserName: _authenticatedGovUserName)
        {
            Owner = this
        };
        portalWindow.ShowDialog();
    }

    private void GovLoginButton_Click(object sender, RoutedEventArgs e)
    {
        OpenGovLoginWindow();
    }

    private void OpenGovLoginWindow()
    {
        if (_isRunning || IsUpdateRestartCommitted || _govLoginInProgress || _govSessionAuthenticated)
        {
            return;
        }

        _govLoginInProgress = true;
        GovSessionTitleText.Text = "AGUARDANDO LOGIN...";
        GovSessionDetailText.Text = "Conclua a autenticação no gov.br";
        UpdateFormState();

        var portalWindow = new RntrcPortalWindow(keepAliveAfterLogin: true)
        {
            Owner = this
        };
        _govSessionWindow = portalWindow;
        portalWindow.ActivityLogged += PortalWindow_ActivityLogged;
        portalWindow.AuthenticationCompleted += GovSessionWindow_AuthenticationCompleted;
        portalWindow.Closed += GovSessionWindow_Closed;
        portalWindow.Show();
    }

    private void GovSessionWindow_AuthenticationCompleted(object? sender, EventArgs e)
    {
        if (sender is not RntrcPortalWindow portalWindow ||
            !ReferenceEquals(portalWindow, _govSessionWindow))
        {
            return;
        }

        _govLoginInProgress = false;
        _govSessionAuthenticated = true;
        _isAdministrator = portalWindow.IsAdministratorSession;
        _authenticatedGovUserName = GetGovUserNameOrFallback(portalWindow);
        ApplyAuthenticatedRoleUi();
        WorkflowStatusText.Text = "Login confirmado. Preencha o pedido e execute quando estiver pronto.";
        WorkflowStatusText.Foreground = (Brush)FindResource("SuccessBrush");
        UpdateFormState();
    }

    private void GovSessionWindow_Closed(object? sender, EventArgs e)
    {
        if (sender is not RntrcPortalWindow portalWindow ||
            !ReferenceEquals(portalWindow, _govSessionWindow))
        {
            return;
        }

        _scheduledExtractCoordinatorService.RemoveOwnPresence();
        portalWindow.ActivityLogged -= PortalWindow_ActivityLogged;
        portalWindow.AuthenticationCompleted -= GovSessionWindow_AuthenticationCompleted;
        portalWindow.Closed -= GovSessionWindow_Closed;
        _govSessionWindow = null;
        _govLoginInProgress = false;
        _govSessionAuthenticated = false;
        _isAdministrator = false;
        _authenticatedGovUserName = string.Empty;
        SetGovSessionDisconnected("Login ainda não confirmado");
        UpdateFormState();
    }

    private void InvalidateGovSession(string detail)
    {
        _scheduledExtractCoordinatorService.RemoveOwnPresence();
        if (_govSessionWindow is { } sessionWindow)
        {
            sessionWindow.ActivityLogged -= PortalWindow_ActivityLogged;
            sessionWindow.AuthenticationCompleted -= GovSessionWindow_AuthenticationCompleted;
            sessionWindow.Closed -= GovSessionWindow_Closed;
            _govSessionWindow = null;
            sessionWindow.Close();
        }

        _govLoginInProgress = false;
        _govSessionAuthenticated = false;
        _isAdministrator = false;
        _authenticatedGovUserName = string.Empty;
        SetGovSessionDisconnected(detail);
        UpdateFormState();
    }

    private void SetGovSessionDisconnected(string detail)
    {
        SidebarMappingButton.Visibility = Visibility.Collapsed;
        OpenMappingButton.Visibility = Visibility.Collapsed;
        GmailSettingsButton.Visibility = Visibility.Collapsed;
        GmailSettingsStatusText.Visibility = Visibility.Collapsed;
        ConnectedUsersNavButton.Visibility = Visibility.Collapsed;
        VehicleAnalysisNavButton.Visibility = Visibility.Collapsed;
        OrderPerformanceNavButton.Visibility = Visibility.Collapsed;
        DatabaseInfoNavButton.Visibility = Visibility.Collapsed;
        DatabaseIncidentBadge.Visibility = Visibility.Collapsed;
        AccessValidationNavButton.Visibility = Visibility.Collapsed;
        AccessValidationBadge.Visibility = Visibility.Collapsed;
        CooperadoNavButton.Visibility = Visibility.Collapsed;
        HistoryCooperadosMenuButton.Visibility = Visibility.Collapsed;
        QuickCooperadoCatalogMenuButton.Visibility = Visibility.Collapsed;
        if (CooperadoPanel.Visibility == Visibility.Visible || CooperadoHistoryPanel.Visibility == Visibility.Visible ||
            QuickCooperadoCatalogPanel.Visibility == Visibility.Visible)
            ShowOperationView();
        CooperadoPanel.SetAvailability(false, false);
        CooperadoHistoryPanel.SetAvailability(false, false);
        QuickCooperadoCatalogPanel.SetAvailability(false, false);
        _connectedUsers.Clear();
        VehicleAnalysisPanel.ClearAnalysis();
        if (ConnectedUsersView.Visibility == Visibility.Visible ||
            VehicleAnalysisPanel.Visibility == Visibility.Visible ||
            OrderPerformancePanel.Visibility == Visibility.Visible ||
            DatabaseInfoView.Visibility == Visibility.Visible ||
            AccessValidationView.Visibility == Visibility.Visible)
        {
            ConnectedUsersView.Visibility = Visibility.Collapsed;
            VehicleAnalysisPanel.Visibility = Visibility.Collapsed;
            OrderPerformancePanel.Visibility = Visibility.Collapsed;
            DatabaseInfoView.Visibility = Visibility.Collapsed;
            AccessValidationView.Visibility = Visibility.Collapsed;
            CooperadoPanel.Visibility = Visibility.Collapsed;
            CooperadoHistoryPanel.Visibility = Visibility.Collapsed;
            QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
            CooperadoNavButton.Style = (Style)FindResource("NavButtonStyle");
            OperationView.Visibility = Visibility.Visible;
            OperationNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
            HistoryNavButton.Style = (Style)FindResource("NavButtonStyle");
            ConnectedUsersNavButton.Style = (Style)FindResource("NavButtonStyle");
            VehicleAnalysisNavButton.Style = (Style)FindResource("NavButtonStyle");
            OrderPerformanceNavButton.Style = (Style)FindResource("NavButtonStyle");
            DatabaseInfoNavButton.Style = (Style)FindResource("NavButtonStyle");
            AccessValidationNavButton.Style = (Style)FindResource("NavButtonStyle");
        }
        GovSessionTitleText.Text = "ENTRAR NO GOV.BR";
        GovSessionDetailText.Text = detail;
        GovLoginButton.Background = (Brush)FindResource("BrandYellowSoft");
        GovLoginButton.BorderBrush = new SolidColorBrush(Color.FromRgb(233, 221, 22));
    }

    private void ApplyAuthenticatedRoleUi()
    {
        var mappingVisibility = CanUsePortalMapping ? Visibility.Visible : Visibility.Collapsed;
        SidebarMappingButton.Visibility = mappingVisibility;
        OpenMappingButton.Visibility = mappingVisibility;
        var administratorVisibility = _isAdministrator ? Visibility.Visible : Visibility.Collapsed;
        GmailSettingsButton.Visibility = administratorVisibility;
        GmailSettingsStatusText.Visibility = administratorVisibility;
        ConnectedUsersNavButton.Visibility = administratorVisibility;
        VehicleAnalysisNavButton.Visibility = administratorVisibility;
        OrderPerformanceNavButton.Visibility = administratorVisibility;
        DatabaseInfoNavButton.Visibility = administratorVisibility;
        AccessValidationNavButton.Visibility = administratorVisibility;
        var cooperadoVisibility = CanManageCooperados ? Visibility.Visible : Visibility.Collapsed;
        CooperadoNavButton.Visibility = cooperadoVisibility;
        HistoryCooperadosMenuButton.Visibility = cooperadoVisibility;
        QuickCooperadoCatalogMenuButton.Visibility = cooperadoVisibility;
        UpdateGmailSettingsDisplay();
        GovSessionTitleText.Text = _isAdministrator
            ? "ADMINISTRADOR GOV.BR ATIVO"
            : _govSessionWindow?.IsCertificateSession == true
                ? "CERTIFICADO DIGITAL ATIVO"
            : "SESSÃO GOV.BR ATIVA";
        GovSessionDetailText.Text = _isAdministrator
            ? "Mapeamento e automação visível liberados"
            : _govSessionWindow?.IsCertificateSession == true
                ? "Operações de cooperados liberadas"
            : "Operação automática protegida";
        GovLoginButton.Background = new SolidColorBrush(Color.FromRgb(232, 244, 237));
        GovLoginButton.BorderBrush = new SolidColorBrush(Color.FromRgb(168, 213, 188));
        if (_isAdministrator && IsLoaded)
        {
            _ = RefreshStorageRecoveryIncidentsAsync(showAlert: true);
            _ = RefreshAccessValidationReportAsync(showAlert: true);
        }
    }

    private void GmailSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsUpdateRestartCommitted || !_govSessionAuthenticated || !_isAdministrator)
        {
            return;
        }

        var settingsWindow = new GmailSettingsWindow(_gmailSettingsService)
        {
            Owner = this
        };
        settingsWindow.ShowDialog();
        UpdateGmailSettingsDisplay();
    }

    private void UpdateGmailSettingsDisplay()
    {
        var credentials = _gmailSettingsService.TryLoad();
        GmailSettingsStatusText.Text = credentials is null
            ? "Fallback Gmail automático ainda não configurado neste computador."
            : $"Fallback Gmail automático configurado para {credentials.Email}.";
        GmailSettingsStatusText.Foreground = credentials is null
            ? (Brush)FindResource("MutedText")
            : (Brush)FindResource("SuccessBrush");
    }

    private async void PortalWindow_ActivityLogged(object? sender, PortalActivity activity)
    {
        if (DateTime.Now.Date < HistoryStorageService.HistoryStartDate)
        {
            return;
        }

        if (IsVehicleOperationActivity(activity))
        {
            // Inclusões e exclusões são consolidadas de forma aguardada ao final do lote.
            // A tela de andamento continua recebendo todas as mensagens intermediárias.
            return;
        }

        var renavam = _vehicleItems
            .FirstOrDefault(item => string.Equals(item.Plate, activity.Plate, StringComparison.OrdinalIgnoreCase))
            ?.Renavam ?? string.Empty;
        var record = new OperationRecord(
            activity.Plate,
            activity.OperationLabel,
            DateTime.Now,
            activity.Status,
            activity.Message,
            Renavam: renavam,
            GovUserName: _authenticatedGovUserName);
        try
        {
            var storedRecord = await _historyStorageService.SaveAsync(record);
            _operations.Insert(0, storedRecord);
        }
        catch (Exception ex)
        {
            _operations.Insert(0, record);
            HistoryStorageStatusText.Text = "A operação apareceu na tela, mas não pôde ser salva: " + ex.Message;
            HistoryStorageStatusText.Foreground = (Brush)FindResource("DangerBrush");
        }
        UpdateEmptyStates();
    }

    private async Task SaveFinalBatchVehicleHistoryAsync(
        IReadOnlyList<RntrcVehicleEmailResult> results,
        bool emailSent,
        string emailProviderName,
        bool extractAttachedToEmail,
        string emailFailureMessage = "", string? emailBatchId = null)
    {
        if (results.Count == 0)
        {
            return;
        }

        var createdAt = DateTime.Now;
        foreach (var result in results)
        {
            var vehicle = result.Vehicle;
            var operationLabel = vehicle.OperationType == OperationType.Include
                ? "Inclusão"
                : "Exclusão";
            var operationResult = result.Succeeded
                ? $"{operationLabel} confirmada no pedido finalizado da ANTT."
                : string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? $"{operationLabel} não concluída; o processamento terminou sem uma confirmação individual registrada."
                    : result.ErrorMessage.Trim();
            var emailResult = emailSent && extractAttachedToEmail
                ? $" O resultado desta placa foi enviado no extrato pelo {emailProviderName}."
                : emailSent
                    ? $" O resultado desta placa foi enviado por e-mail pelo {emailProviderName}, mas o PDF do extrato não foi anexado. " +
                      "Tente enviá-lo através do botão “Baixar e Enviar Extrato Atual”."
                : " O envio do extrato por e-mail não foi confirmado. " + SafeError.Sanitize(emailFailureMessage) +
                  (emailBatchId is null ? "" : " Lote de e-mail: " + emailBatchId + ".");
            var record = new OperationRecord(
                vehicle.Plate,
                operationLabel,
                createdAt,
                result.Succeeded ? OperationStatus.Success : OperationStatus.Error,
                operationResult + emailResult,
                Renavam: vehicle.Renavam,
                GovUserName: _authenticatedGovUserName);

            try
            {
                var storedRecord = await _historyStorageService.SaveAsync(record);
                _operations.Insert(0, storedRecord);
            }
            catch (Exception ex)
            {
                _operations.Insert(0, record);
                HistoryStorageStatusText.Text =
                    $"O resultado da placa {vehicle.Plate} apareceu na tela, mas não pôde ser salvo: {ex.Message}";
                HistoryStorageStatusText.Foreground = (Brush)FindResource("DangerBrush");
            }
        }

        UpdateEmptyStates();
        if (results.Any(result => result.Succeeded))
        {
            await QuickVehicleCatalogPanel.RefreshCatalogAsync();
            await HistoryVehicleCatalogPanel.RefreshCatalogAsync();
        }
    }

    private static bool IsVehicleOperationActivity(PortalActivity activity) =>
        string.Equals(activity.OperationLabel, "Inclusão", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(activity.OperationLabel, "Exclusão", StringComparison.OrdinalIgnoreCase);

    private static string GetGovUserNameOrFallback(RntrcPortalWindow portalWindow) =>
        string.IsNullOrWhiteSpace(portalWindow.AuthenticatedGovUserName)
            ? "Conta gov.br"
            : portalWindow.AuthenticatedGovUserName;

    private void PortalWindow_ProcessingStatusChanged(object? sender, PortalActivity activity)
    {
        UpdateCurrentRequestStatus(activity);

        WorkflowStatusText.Text = activity.Message;
        WorkflowStatusText.Foreground = activity.Status == OperationStatus.Error
            ? (Brush)FindResource("DangerBrush")
            : activity.Status == OperationStatus.Success
                ? (Brush)FindResource("SuccessBrush")
                : (Brush)FindResource("MutedText");
        _portalHadError |= activity.Status == OperationStatus.Error;
    }

    private void UpdateEmptyStates()
    {
        EmptyHistoryMessage.Visibility = _historyView.IsEmpty
            ? Visibility.Visible
            : Visibility.Collapsed;
        EmptyHistoryMessage.Text = _operations.Count == 0
            ? string.IsNullOrWhiteSpace(HistorySearchTextBox.Text)
                ? $"Nenhum registro encontrado em {GetSelectedHistoryMonthLabel()}."
                : "Nenhum registro encontrado para esta placa ou RENAVAM."
            : string.IsNullOrWhiteSpace(HistorySearchTextBox.Text)
                ? "Nenhum registro corresponde ao resultado selecionado."
                : "Nenhum registro encontrado para esta placa ou RENAVAM com o resultado selecionado.";
        UpdateHistoryFilterSummary();
    }

    private bool FilterHistoryRecord(object item)
    {
        if (item is not OperationRecord record)
        {
            return false;
        }

        if (AccessValidationReportService.IsValidationRecord(record))
        {
            return false;
        }

        if (HistoryStatusFilter.SelectedIndex == 1 && record.Status != OperationStatus.Success ||
            HistoryStatusFilter.SelectedIndex == 2 && record.Status != OperationStatus.Error)
        {
            return false;
        }

        var query = NormalizeHistorySearch(HistorySearchTextBox.Text);
        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        return NormalizeHistorySearch(record.Plate).Contains(query, StringComparison.Ordinal) ||
               NormalizeHistorySearch(record.Renavam).Contains(query, StringComparison.Ordinal);
    }

    private static string NormalizeHistorySearch(string? value) =>
        string.Concat((value ?? string.Empty).Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private void HistoryStatusFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _historyView.Refresh();
        UpdateEmptyStates();
    }

    private void HistorySearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _historyView.Refresh();
        UpdateEmptyStates();
        var periodEnabled = string.IsNullOrWhiteSpace(HistorySearchTextBox.Text);
        HistoryMonthValueComboBox.IsEnabled = periodEnabled;
        HistoryYearComboBox.IsEnabled = periodEnabled;
        _historySearchTimer.Stop();
        _historySearchTimer.Start();
    }

    private async void ClearHistorySearchButton_Click(object sender, RoutedEventArgs e)
    {
        HistorySearchTextBox.Clear();
        _historySearchTimer.Stop();
        await RefreshHistoryAsync();
        HistorySearchTextBox.Focus();
    }

    private async void HistorySearchTimer_Tick(object? sender, EventArgs e)
    {
        _historySearchTimer.Stop();
        await RefreshHistoryAsync();
    }

    private async void HistoryPeriodComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryMonthValueComboBox.SelectedItem is not HistoryMonthOption monthOption ||
            HistoryYearComboBox.SelectedItem is not int year)
        {
            return;
        }

        var selectedMonth = new DateTime(year, monthOption.Month, 1);
        if (selectedMonth == _selectedHistoryMonth)
        {
            return;
        }

        _selectedHistoryMonth = selectedMonth;
        await RefreshHistoryAsync();
    }

    private async void RefreshHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshHistoryButton.IsEnabled = false;
        HistoryLastRefreshText.Text = "Sincronizando com o OneDrive...";
        try
        {
            await RefreshHistoryAsync();
        }
        finally
        {
            RefreshHistoryButton.IsEnabled = true;
        }
    }

    private void UpdateHistoryFilterSummary()
    {
        var visibleRecords = _historyView.Cast<OperationRecord>().ToArray();
        var confirmed = visibleRecords.Count(record => record.Status == OperationStatus.Success);
        var errors = visibleRecords.Count(record => record.Status == OperationStatus.Error);
        if (string.IsNullOrWhiteSpace(HistorySearchTextBox.Text))
        {
            HistoryFilterResultText.Text =
                $"{visibleRecords.Length} de {_operations.Count} registro(s) em {GetSelectedHistoryMonthLabel()}" +
                $"  •  {confirmed} confirmado(s)  •  {errors} com erro";
            return;
        }

        var inclusions = visibleRecords.Count(record =>
            record.OperationLabel.Contains("Inclusão", StringComparison.OrdinalIgnoreCase));
        var exclusions = visibleRecords.Count(record =>
            record.OperationLabel.Contains("Exclusão", StringComparison.OrdinalIgnoreCase));
        HistoryFilterResultText.Text =
            $"{visibleRecords.Length} resultado(s) em todo o histórico  •  " +
            $"{inclusions} inclusão(ões)  •  {exclusions} exclusão(ões)  •  " +
            $"{confirmed} confirmado(s)  •  {errors} com erro";
    }

    private string GetSelectedHistoryMonthLabel()
    {
        var culture = CultureInfo.GetCultureInfo("pt-BR");
        return _selectedHistoryMonth.ToString("MMMM 'de' yyyy", culture);
    }

    private void InitializeCurrentRequestStatuses(IReadOnlyList<RntrcVehicleOperation> vehicles)
    {
        CurrentRequestTitleText.Text = "Status das placas deste pedido";
        CurrentRequestDescriptionText.Text =
            "Acompanhamento temporário do pedido que está sendo processado agora.";
        _currentRequestStatuses.Clear();
        foreach (var vehicle in vehicles)
        {
            _currentRequestStatuses.Add(new VehicleProcessingStatus(
                vehicle.Plate,
                vehicle.OperationType == OperationType.Include ? "INCLUSÃO" : "EXCLUSÃO",
                OperationStatus.Example,
                "Aguardando processamento pela ANTT."));
        }

        UpdateCurrentRequestEmptyState();
    }

    private void UpdateCurrentRequestStatus(PortalActivity activity)
    {
        var index = _currentRequestStatuses
            .Select((item, position) => (item, position))
            .Where(entry => string.Equals(entry.item.Plate, activity.Plate, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.position)
            .DefaultIfEmpty(-1)
            .First();

        if (index < 0)
        {
            return;
        }

        var current = _currentRequestStatuses[index];
        _currentRequestStatuses[index] = current with
        {
            Status = activity.Status,
            Message = activity.Message
        };
        UpdateCurrentRequestEmptyState();
    }

    private void UpdateCurrentRequestEmptyState()
    {
        EmptyCurrentRequestMessage.Visibility = _currentRequestStatuses.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        var isExtractStatus = _currentRequestStatuses.Count == 1 &&
            string.Equals(_currentRequestStatuses[0].Plate, "EXTRATO", StringComparison.OrdinalIgnoreCase);
        CurrentRequestSummaryText.Text = isExtractStatus
            ? _currentRequestStatuses[0].Status switch
            {
                OperationStatus.Success => "ENVIADO",
                OperationStatus.Error => "ERRO",
                _ => "EM ANDAMENTO"
            }
            : _currentRequestStatuses.Count switch
            {
                0 => "0 placas",
                _ when _currentRequestStatuses.Any(item => item.Status is OperationStatus.Success or OperationStatus.Error) =>
                    $"{_currentRequestStatuses.Count(item => item.Status == OperationStatus.Success)} OK  •  " +
                    $"{_currentRequestStatuses.Count(item => item.Status == OperationStatus.Error)} erro(s)  •  " +
                    $"{_currentRequestStatuses.Count(item => item.Status is OperationStatus.Example or OperationStatus.Information)} pendente(s)",
                1 => "1 placa",
                var count => $"{count} placas"
            };
    }

    private sealed record HistoryMonthOption(int Month, string Label);

    private sealed record ConnectedUserDisplay(
        string GovUserName,
        string ComputerName,
        string WindowsUser,
        string LastSeenLabel,
        bool IsThisDevice);

    private enum StepState { Pending, Active, Complete }
}
