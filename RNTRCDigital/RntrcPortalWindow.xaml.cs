using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class RntrcPortalWindow : Window
{
    private enum FleetContextOutcome
    {
        Ready,
        RetryableFailure,
        DefinitiveFailure
    }

    private sealed record PortalPerformanceSession(
        string MeasurementId,
        DateTime StartedAt,
        Task OpeningRecordWriteTask);

    private const string PortalUrl = "https://rntrcdigital.antt.gov.br/";
    private const string CoopertralCnpjDigits = "86442720000122";
    private const string CoopertralRntrcNumber = "000426884";
    private const int StandardPortalPollAttempts = 120;
    private const int StandardPortalPollDelayMs = 500;
    private const int StandardActionAttempts = 6;
    private const int AlterationOrderLookupChecks = 12;
    private const int MaximumVehicleProcessingAttempts = 4;
    private const int MaximumWorkflowPathAttempts = 3;
    private const int VehicleFormClosePollAttempts = 30;
    private const int TransferVerificationPollAttempts = 240;
    private const int VehicleCommitPollAttempts = 240;
    private const int VehicleCommitStablePolls = 4;
    private const int MaximumPortalAvailabilityRetries = 5;
    private const int OrphanBackdropPollsBeforeRecovery = 6;
    private const string MissingFleetExtractEmailWarning =
        "O aplicativo não conseguiu obter um extrato válido da ANTT nesta tentativa. Este e-mail contém o resumo textual das alterações realizadas. " +
        "Quando um novo extrato válido for obtido, o sistema fará o comparativo com o último extrato confirmado e indicará que as diferenças podem abranger as alterações ocorridas desde essa base.";
    private static readonly TimeSpan StandardActionRetryInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FleetMenuRetryInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan FleetOrderSubmitRetryInterval = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ExtractRequestRetryInterval = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ExtractConsultRetryInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan EmptyOrderCancellationDelay = TimeSpan.FromSeconds(15);
    private readonly IReadOnlyList<RntrcVehicleOperation> _vehicles;
    private readonly CooperadoRequest? _cooperadoRequest;
    private readonly IReadOnlyList<CooperadoRequest> _cooperadoRequests;
    private CooperadoRequest? _activeCooperadoRequest;
    private readonly bool _allowCooperadoOperation;
    private readonly RntrcPortalWindow? _cooperadoAuthorization;
    private readonly bool _cooperadoCatalogMode;
    private readonly bool _mappingMode;
    private readonly bool _cancelOpenOrderMode;
    private readonly bool _cancelOnlyAlterationOrder;
    private readonly bool _extractOnlyMode;
    private readonly bool _keepAliveAfterLogin;
    private readonly bool _hideAutomationWindow;
    private readonly bool _allowGmailBrowserFallback;
    private readonly bool _allowGmailBrowserCompose;
    private readonly DateTime? _scheduledExtractAt;
    private readonly string _requestingGovUserName;
    private readonly List<RntrcVehicleOperation> _completedVehicles = [];
    private readonly HashSet<string> _reportedPortalMessages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _handledBusinessRejections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _latestVehicleErrorMessages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _persistedVehicleErrorMessages = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _startedVehicleKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _completedTransfers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _capturedFailureDiagnostics = new(StringComparer.Ordinal);
    private readonly Dictionary<CoreWebView2DownloadOperation, string> _trackedDownloads = [];
    private readonly EmailDestinationService _emailDestinationService = new();
    private readonly OutlookEmailService _outlookEmailService = new();
    private readonly GmailBrowserEmailService _gmailBrowserEmailService = new();
    private readonly GmailSettingsService _gmailSettingsService = new();
    private readonly GmailSmtpEmailService _gmailSmtpEmailService = new();
    private readonly HistoryStorageService _historyStorageService = new();
    private readonly CooperadoCatalogStorageService _cooperadoCatalogStorageService;
    private readonly FleetExtractAuditService _fleetExtractAuditService;
    private readonly ActiveOrderOwnershipService _activeOrderOwnershipService;
    private readonly SemaphoreSlim _automationGate = new(1, 1);
    private readonly SemaphoreSlim _failureCaptureGate = new(1, 1);
    private readonly SemaphoreSlim _browserInitializationGate = new(1, 1);
    private readonly CancellationTokenSource _userInterruptionCancellation = new();
    private int _currentIndex;
    private bool _browserReady;
    private bool _browserEventsAttached;
    private bool _clearingPortalCookies;
    private bool _termsAcceptanceInterventionActive;
    private bool _termsAcceptanceMonitorRunning;
    private TaskCompletionSource<bool>? _termsAcceptanceCompletion;
    private string? _titleBeforeTermsAcceptance;
    private string? _headerTitleBeforeTermsAcceptance;
    private string? _sidebarTitleBeforeTermsAcceptance;
    private string? _privacyTextBeforeTermsAcceptance;
    private bool _portalAvailabilityRecoveryRunning;
    private int _portalAvailabilityRetryCount;
    private bool _automaticBatchStarted;
    private bool _automationPausedState;
    private bool _automationPaused
    {
        get => _automationPausedState;
        set
        {
            _automationPausedState = value;
            if (value && _hideAutomationWindow)
            {
                _ = CloseHiddenWindowAfterPauseAsync();
            }
        }
    }
    private bool _batchItemsCompleted;
    private bool _finalizationTriggered;
    private bool _extractDownloadRequested;
    private bool _finalizationOpened;
    private bool _emailSentForBatch;
    private bool _emailDispatchInProgress;
    private bool _directExtractDownloadInProgress;
    private bool _sendErrorReportAfterEmptyCancellation;
    private PortalPerformanceSession? _errorReportExtractPerformance;
    private bool _errorReportExtractPerformanceCompleted;
    private int _browserDownloadRetryCount;
    private int _existingOrderErrorCount;
    private bool _existingOrderRetryRequested;
    private bool _existingOrderFinalErrorHandled;
    private bool _fleetOrderSubmissionStarted;
    private bool _orderOwnershipMarked;
    private string? _lastExistingOrderMessage;
    private string? _activeVehicleOrderUrl;
    private string? _batchFailureMessage;
    private string? _lastPortalErrorMessage;
    private DateTime _lastPortalErrorAtUtc;
    private string? _mappingLogPath;
    private bool _mappingSessionContextLogged;
    private bool _cancelOpenOrderStarted;
    private bool _cancelSearchSubmitted;
    private int _cancelResultWithoutEditChecks;
    private int _cancelTargetMissingChecks;
    private string? _cancelUnavailableOrderOwner;
    private int _cancelButtonAttempts;
    private DateTime _lastCancelButtonClickUtc = DateTime.MinValue;
    private int _cancelConfirmationAttempts;
    private bool _cancelNavigationStatusReported;
    private DateTime _lastCancelConfirmationClickUtc = DateTime.MinValue;
    private bool _authenticationCompletedRaised;
    private bool _authenticationFailureClosing;
    private bool _cooperadoWorkflowStarted;
    private string? _emailOperationSummary;
    private Uri? _cooperadoReportViewerUri;
    private string[] _emailAdditionalAttachmentPaths = [];

    public bool ExtractDownloaded { get; private set; }
    public bool EmailSent { get; private set; }
    public EmailDeliveryRequest? PendingEmail { get; private set; }
    public string EmailFailureMessage { get; private set; } = "";
    public bool ExtractAttachedToEmail { get; private set; }
    public bool GmailFallbackOpened { get; private set; }
    public bool ScheduledExtractAlreadyCovered { get; private set; }
    public DateTime? ScheduledExtractCoverageTime { get; private set; }
    public string EmailProviderName { get; private set; } = "Outlook";
    public bool AuthenticatedSessionDetected { get; private set; }
    public bool IsAdministratorSession { get; private set; }
    public bool IsCertificateSession { get; private set; }
    public bool CanManageCooperados => AuthenticatedSessionDetected && (IsAdministratorSession || IsCertificateSession);
    public string AuthenticatedGovUserName { get; private set; } = string.Empty;
    public bool AuthenticationRequired { get; private set; }
    public bool UserInterruptionRequested { get; private set; }
    public bool OpenOrderCancelled { get; private set; }
    public bool NoOpenOrderFound { get; private set; }
    public bool OpenOrderOwnedByAnotherUser { get; private set; }
    public string? OpenOrderCancellationFailureMessage { get; private set; }
    public bool ExistingAlterationOrderDetected { get; private set; }
    public string? ExistingAlterationOrderMessage { get; private set; }
    public bool ExistingFleetOrderDetected { get; private set; }
    public string? ExistingFleetOrderMessage { get; private set; }
    public CooperadoWorkflowResult? CooperadoResult { get; private set; }
    public CooperadoCatalogSaveResult? CooperadoCatalogSaveResult { get; private set; }
    public IReadOnlyList<RntrcVehicleEmailResult> FinalVehicleResults => BuildFinalVehicleResults();
    public bool OrderFinalizationConfirmed => _finalizationTriggered;

    public event EventHandler<PortalActivity>? ActivityLogged;
    public event EventHandler<PortalActivity>? ProcessingStatusChanged;
    public event EventHandler? AuthenticationCompleted;

    public RntrcPortalWindow(
        IReadOnlyList<RntrcVehicleOperation>? vehicles = null,
        CooperadoRequest? cooperadoRequest = null,
        IReadOnlyList<CooperadoRequest>? cooperadoRequests = null,
        bool allowCooperadoOperation = false,
        bool cooperadoCatalogMode = false,
        bool mappingMode = false,
        bool cancelOpenOrderMode = false,
        bool extractOnlyMode = false,
        bool keepAliveAfterLogin = false,
        bool hideAutomationWindow = false,
        bool allowGmailBrowserFallback = false,
        bool allowGmailBrowserCompose = true,
        string? authenticatedGovUserName = null,
        DateTime? scheduledExtractAt = null,
        RntrcPortalWindow? authorizedCooperadoSession = null,
        bool cancelOnlyAlterationOrder = false,
        bool mappingUsesCertificate = false)
    {
        InitializeComponent();
        _fleetExtractAuditService = new FleetExtractAuditService(_historyStorageService);
        _activeOrderOwnershipService = new ActiveOrderOwnershipService(_historyStorageService);
        _cooperadoCatalogStorageService = new CooperadoCatalogStorageService(_historyStorageService);
        _vehicles = vehicles ?? [];
        _cooperadoRequest = cooperadoRequest;
        _cooperadoRequests = cooperadoRequests ?? (cooperadoRequest is null ? [] : [cooperadoRequest]);
        _activeCooperadoRequest = _cooperadoRequests.FirstOrDefault();
        _cooperadoAuthorization = authorizedCooperadoSession;
        _allowCooperadoOperation = allowCooperadoOperation && authorizedCooperadoSession?.CanManageCooperados == true;
        _cooperadoCatalogMode = cooperadoCatalogMode;
        _mappingMode = mappingMode;
        _cancelOpenOrderMode = cancelOpenOrderMode;
        _cancelOnlyAlterationOrder = cancelOpenOrderMode && cancelOnlyAlterationOrder;
        _extractOnlyMode = extractOnlyMode;
        _keepAliveAfterLogin = keepAliveAfterLogin;
        _hideAutomationWindow = hideAutomationWindow && !mappingMode && !keepAliveAfterLogin;
        _allowGmailBrowserFallback = allowGmailBrowserFallback && !mappingMode && !keepAliveAfterLogin;
        _allowGmailBrowserCompose = allowGmailBrowserCompose && _allowGmailBrowserFallback;
        _scheduledExtractAt = scheduledExtractAt;
        _requestingGovUserName = string.IsNullOrWhiteSpace(authenticatedGovUserName)
            ? "Conta gov.br"
            : authenticatedGovUserName.Trim();
        if (mappingMode)
        {
            IsCertificateSession = mappingUsesCertificate;
            IsAdministratorSession = !mappingUsesCertificate;
            AuthenticatedGovUserName = mappingUsesCertificate
                ? "CERTIFICADO"
                : _requestingGovUserName;
        }
        if (_hideAutomationWindow)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;
            ShowInTaskbar = false;
            ShowActivated = false;
        }
        MappingButton.Visibility = mappingMode ? Visibility.Visible : Visibility.Collapsed;
        HeaderSessionText.Text = mappingMode && IsCertificateSession
            ? "SESSÃO POR CERTIFICADO REUTILIZADA"
            : mappingMode || cancelOpenOrderMode || extractOnlyMode || cooperadoCatalogMode ||
            _cooperadoRequests.Count > 0 || _vehicles.Count > 0
            ? "SESSÃO GOV.BR REUTILIZADA"
            : "LOGIN PESSOAL PELO GOV.BR";
        if (mappingMode)
        {
            _mappingLogPath = CreateMappingLogPath();
            Title = "Coopertral | MAPEAMENTO MANUAL RNTRC";
            HeaderTitleText.Text = "MAPEAMENTO MANUAL RNTRC — AUTOMAÇÃO BLOQUEADA";
            SidebarTitleText.Text = "Captura do processo";
            VehicleCard.Visibility = Visibility.Collapsed;
            PrepareButton.Visibility = Visibility.Collapsed;
            NextButton.Visibility = Visibility.Collapsed;
            FinalizeButton.Visibility = Visibility.Collapsed;
            PrivacyText.Text = "NENHUMA AUTOMAÇÃO SERÁ EXECUTADA. Faça os passos manualmente no portal. O aplicativo registra somente os elementos e mensagens da ANTT; credenciais e valores digitados não são capturados.";
        }
        else if (cancelOpenOrderMode)
        {
            Title = "Coopertral | Cancelar pedido em cadastramento";
            HeaderTitleText.Text = "Cancelar pedido em cadastramento";
            SidebarTitleText.Text = "Liberação de novo pedido";
            BatchSummaryText.Text = "Conta gov.br atual • pedido Em Cadastramento";
            VehicleCard.Visibility = Visibility.Collapsed;
            PrepareButton.Visibility = Visibility.Collapsed;
            NextButton.Visibility = Visibility.Collapsed;
            FinalizeButton.Visibility = Visibility.Collapsed;
            PrivacyText.Text = "A sessão gov.br já deve estar conectada pelo botão da tela inicial. O aplicativo somente consultará os pedidos visíveis para essa conta e cancelará o pedido Em Cadastramento após a confirmação dada na tela inicial.";
        }
        else if (extractOnlyMode)
        {
            Title = "Coopertral | Baixar e enviar extrato RNTRC";
            HeaderTitleText.Text = "Emissão do extrato RNTRC";
            SidebarTitleText.Text = "Extrato atual da Coopertral";
            BatchSummaryText.Text = "Consulta, download e envio automático";
            VehicleCard.Visibility = Visibility.Collapsed;
            PrepareButton.Visibility = Visibility.Collapsed;
            NextButton.Visibility = Visibility.Collapsed;
            FinalizeButton.Visibility = Visibility.Collapsed;
            PrivacyText.Text = "A sessão gov.br validada na tela inicial será reutilizada. O aplicativo consultará o cadastro da Coopertral, baixará o extrato atual e o enviará aos destinatários configurados.";
        }
        else if (_cooperadoCatalogMode)
        {
            Title = "Coopertral | Atualizar base de cooperados";
            HeaderTitleText.Text = "Conferência dos cooperados vinculados";
            SidebarTitleText.Text = "Base compartilhada";
            BatchSummaryText.Text = "Leitura completa da lista oficial da ANTT";
            VehicleCard.Visibility = Visibility.Collapsed;
            PrepareButton.Visibility = Visibility.Collapsed;
            NextButton.Visibility = Visibility.Collapsed;
            FinalizeButton.Visibility = Visibility.Collapsed;
            PrivacyText.Text =
                "A ANTT exige um pedido temporário para exibir esta lista. Após sua confirmação, o aplicativo percorrerá todas as páginas, cancelará o pedido vazio e atualizará a base compartilhada.";
        }
        else if (_cooperadoRequests.Count > 0)
        {
            Title = "Coopertral | Alteração de cooperados";
            HeaderTitleText.Text = _cooperadoRequests.Count == 1
                ? _cooperadoRequests[0].OperationLabel
                : $"Alteração de {_cooperadoRequests.Count} cooperados";
            SidebarTitleText.Text = "Lote de cooperados";
            BatchSummaryText.Text = $"{_cooperadoRequests.Count} item(ns) no mesmo pedido";
            VehicleCard.Visibility = Visibility.Collapsed;
            PrepareButton.Visibility = Visibility.Collapsed;
            NextButton.Visibility = Visibility.Collapsed;
            FinalizeButton.Visibility = Visibility.Collapsed;
            PrivacyText.Text =
                "A confirmação dada na tela principal vale para todo o lote. O aplicativo processará cada cooperado no mesmo pedido e finalizará somente depois de tratar todos os itens.";
        }
        else if (keepAliveAfterLogin)
        {
            var availableLoginWidth = Math.Max(800, SystemParameters.WorkArea.Width - 32);
            var availableLoginHeight = Math.Max(600, SystemParameters.WorkArea.Height - 32);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            MinWidth = Math.Min(MinWidth, availableLoginWidth);
            MinHeight = Math.Min(MinHeight, availableLoginHeight);
            Width = Math.Min(1120, availableLoginWidth);
            Height = Math.Min(720, availableLoginHeight);
            Title = "Coopertral | Autenticação inicial gov.br";
            HeaderTitleText.Text = "Acesso ao RNTRC Digital";
            SidebarTitleText.Text = "Autenticação obrigatória";
            VehicleCard.Visibility = Visibility.Collapsed;
            PrepareButton.Visibility = Visibility.Collapsed;
            NextButton.Visibility = Visibility.Collapsed;
            FinalizeButton.Visibility = Visibility.Collapsed;
            ClearPortalCookiesButton.Visibility = Visibility.Visible;
            PrivacyText.Text =
                "Entre somente pela página oficial do gov.br exibida nesta janela. Se o portal não abrir corretamente, " +
                "o botão abaixo remove somente os cookies da sessão e reinicia o aplicativo. As permissões da conta, " +
                "o certificado digital e os arquivos do sistema são preservados.";
        }
        else if (_vehicles.Count > 0)
        {
            PrivacyText.Text = "A sessão gov.br validada na tela inicial será reutilizada neste pedido. Se ela expirar, esta janela será fechada e o aplicativo solicitará uma nova autenticação pelo botão superior.";
        }
        Loaded += Window_Loaded;
        Closed += Window_Closed;
        UpdateVehicleCard();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        Closed -= Window_Closed;
        Loaded -= Window_Loaded;
        _termsAcceptanceCompletion?.TrySetResult(false);
        if (_errorReportExtractPerformance is not null &&
            !_errorReportExtractPerformanceCompleted)
        {
            _ = CompleteErrorReportExtractPerformanceAsync(
                succeeded: false,
                UserInterruptionRequested
                    ? "solicitação de extrato interrompida pelo usuário."
                    : "janela encerrada antes da confirmação do envio do extrato.");
        }
        ReleaseBrowserResources();
    }

    public void RequestUserInterruption()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RequestUserInterruption);
            return;
        }

        if (UserInterruptionRequested)
        {
            return;
        }

        UserInterruptionRequested = true;
        _automationPausedState = true;
        _userInterruptionCancellation.Cancel();
        _termsAcceptanceCompletion?.TrySetResult(false);
        ReportStatus(_emailDispatchInProgress
                ? "Interrupção solicitada. O provedor de e-mail já recebeu a etapa de envio; aguardando sua confirmação antes de encerrar."
                : "Interrupção solicitada pelo usuário. Encerrando esta automação em segurança.",
            OperationStatus.Information);
        try
        {
            PortalWebView.CoreWebView2?.Stop();
        }
        catch
        {
            // O navegador pode já estar encerrando por causa da própria solicitação.
        }

        _ = CloseAfterUserInterruptionAsync();
    }

    private async Task CloseAfterUserInterruptionAsync()
    {
        // Não encerra o objeto COM no meio de uma entrega já iniciada. Nessa
        // situação, aguarda a confirmação para não criar um envio duplicado ou
        // incerto e só então prossegue para o cancelamento do pedido.
        for (var attempt = 0; attempt < 240 && _emailDispatchInProgress; attempt++)
        {
            await Task.Delay(500);
        }

        if (IsLoaded)
        {
            Close();
        }
    }

    private void ReleaseBrowserResources()
    {
        _browserReady = false;
        _userInterruptionCancellation.Cancel();

        foreach (var operation in _trackedDownloads.Keys.ToArray())
        {
            try
            {
                operation.StateChanged -= DownloadOperation_StateChanged;
                if (operation.State == CoreWebView2DownloadState.InProgress)
                {
                    operation.Cancel();
                }
            }
            catch
            {
                // O controlador pode já ter encerrado o download durante o fechamento.
            }
        }
        _trackedDownloads.Clear();
        try
        {
            var browser = PortalWebView.CoreWebView2;
            if (browser is not null && _browserEventsAttached)
            {
                browser.WebMessageReceived -= CoreWebView2_WebMessageReceived;
                browser.DownloadStarting -= CoreWebView2_DownloadStarting;
                browser.NewWindowRequested -= CoreWebView2_NewWindowRequested;
                browser.DOMContentLoaded -= CoreWebView2_DOMContentLoaded;
            }
        }
        catch
        {
            // O WebView2 pode ter sido finalizado pelo Windows antes do evento Closed.
        }

        if (_browserEventsAttached)
        {
            PortalWebView.NavigationCompleted -= PortalWebView_NavigationCompleted;
            _browserEventsAttached = false;
        }

        try
        {
            PortalWebView.Dispose();
        }
        catch
        {
            // O descarte é idempotente para o fluxo do aplicativo; não bloqueia o fechamento.
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await EnsureBrowserInitializedAsync();
            PortalWebView.CoreWebView2!.Navigate(PortalUrl);
        }
        catch (Exception ex)
        {
            ReportStatus("Não foi possível abrir o navegador seguro. " + ex.Message, OperationStatus.Error, addToHistory: true);
            if (_hideAutomationWindow)
            {
                _automationPaused = true;
            }
            else
            {
                MessageBox.Show(StatusText.Text, "Falha ao abrir o RNTRC", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private async Task EnsureBrowserInitializedAsync()
    {
        await _browserInitializationGate.WaitAsync();
        try
        {
            if (PortalWebView.CoreWebView2 is null)
            {
                var environment = await RntrcBrowserSession.GetEnvironmentAsync();
                await PortalWebView.EnsureCoreWebView2Async(environment);
            }

            var browser = PortalWebView.CoreWebView2 ??
                throw new InvalidOperationException("O componente de navegação não foi inicializado.");
            browser.Settings.IsPasswordAutosaveEnabled = false;
            browser.Settings.IsGeneralAutofillEnabled = false;
            if (!_browserEventsAttached)
            {
                browser.WebMessageReceived += CoreWebView2_WebMessageReceived;
                browser.DownloadStarting += CoreWebView2_DownloadStarting;
                browser.NewWindowRequested += CoreWebView2_NewWindowRequested;
                browser.DOMContentLoaded += CoreWebView2_DOMContentLoaded;
                PortalWebView.NavigationCompleted += PortalWebView_NavigationCompleted;
                _browserEventsAttached = true;
            }

            _browserReady = true;
        }
        finally
        {
            _browserInitializationGate.Release();
        }
    }

    private async void PortalWebView_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        AddressText.Text = PortalWebView.Source?.ToString() ?? string.Empty;
        if (_keepAliveAfterLogin && _authenticationCompletedRaised)
        {
            return;
        }

        if (e.IsSuccess && await UpdateTermsAcceptanceInterventionAsync())
        {
            return;
        }

        var host = PortalWebView.Source?.Host ?? string.Empty;
        var isRntrcPortal = host.Contains("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase);
        var requiresPreAuthenticatedSession =
            _mappingMode || _cancelOpenOrderMode || _extractOnlyMode || _cooperadoCatalogMode ||
            _cooperadoRequests.Count > 0 || _vehicles.Count > 0;
        var recoverablePortalInterruption = !e.IsSuccess && isRntrcPortal &&
            e.WebErrorStatus is CoreWebView2WebErrorStatus.OperationCanceled or
                CoreWebView2WebErrorStatus.ConnectionAborted &&
            await HasUsablePortalDocumentAsync();
        var http503Detected = e.HttpStatusCode == 503 ||
            (e.IsSuccess && await IsPortalUnavailablePageAsync());
        if (!_mappingMode &&
            (_keepAliveAfterLogin && !_authenticationCompletedRaised || requiresPreAuthenticatedSession) &&
            ((!e.IsSuccess && !recoverablePortalInterruption) || http503Detected))
        {
            await RecoverPortalAvailabilityAsync(http503Detected);
            return;
        }

        if (!e.IsSuccess && !recoverablePortalInterruption)
        {
            ReportStatus("O portal não respondeu. Verifique a internet e use o botão Atualizar.", OperationStatus.Error, addToHistory: true);
            if (_hideAutomationWindow)
            {
                _automationPaused = true;
            }
            return;
        }

        _portalAvailabilityRetryCount = 0;

        if (requiresPreAuthenticatedSession && !isRntrcPortal && IsGovAuthenticationHost(host))
        {
            await Task.Delay(2500);
            var currentHost = PortalWebView.Source?.Host ?? string.Empty;
            if (!currentHost.Contains("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase) &&
                IsGovAuthenticationHost(currentHost))
            {
                MarkAuthenticationRequiredAndClose();
            }
            return;
        }

        if (isRntrcPortal)
        {
            await InstallPortalErrorMonitorAsync();
            if (_mappingMode)
            {
                AppendMappingEvent(new
                {
                    Type = "navigation",
                    Url = SanitizeMappingUrl(PortalWebView.Source),
                    Title = "RNTRC Digital"
                });
                await InstallMappingRecorderAsync();
            }
            if (requiresPreAuthenticatedSession)
            {
                if (!await DetectAuthenticatedSessionAsync())
                {
                    MarkAuthenticationRequiredAndClose();
                    return;
                }
                AuthenticatedSessionDetected = true;
                AppendMappingSessionContext();
            }
            else if (await DetectAuthenticatedSessionAsync())
            {
                AuthenticatedSessionDetected = true;
                if (_keepAliveAfterLogin)
                {
                    await CompleteKeptAliveAuthenticationAsync();
                    return;
                }
                ReportStatus("Login confirmado. A sessão gov.br está pronta.");
                Close();
                return;
            }
        }
        var standardWorkflowAlreadyRunning =
            !_mappingMode && !_cancelOpenOrderMode && !_extractOnlyMode &&
            isRntrcPortal && _vehicles.Count > 0 &&
            (_automaticBatchStarted || _batchItemsCompleted || _finalizationTriggered);
        if (!standardWorkflowAlreadyRunning)
        {
            ReportStatus(_mappingMode && isRntrcPortal
                ? "Mapeamento ativo. Faça o processo normalmente e finalize a captura ao terminar."
                : _cancelOpenOrderMode && isRntrcPortal && AuthenticatedSessionDetected
                ? "Login reconhecido. Procurando um pedido Em Cadastramento da conta atual."
                : _cancelOpenOrderMode && isRntrcPortal
                ? "A sessão gov.br não está disponível. Retorne à tela inicial para autenticar."
                 : _extractOnlyMode && isRntrcPortal
                 ? "Sessão gov.br reutilizada. Abrindo automaticamente a emissão de documentos da Coopertral."
                 : _cooperadoCatalogMode && isRntrcPortal
                 ? "Sessão gov.br reutilizada. Preparando a leitura completa dos cooperados."
                 : _cooperadoRequests.Count > 0 && isRntrcPortal
                 ? $"Sessão gov.br reutilizada. Preparando lote com {_cooperadoRequests.Count} cooperado(s)."
                 : isRntrcPortal
                ? _vehicles.Count == 0
                    ? "Portal aberto. Entre com sua conta pessoal do gov.br."
                    : "Sessão gov.br reutilizada. Iniciando automaticamente o acesso à frota da Coopertral."
                : "Conclua o login com a sua conta pessoal diretamente na página oficial do gov.br.");
        }

        if (!_mappingMode && _cancelOpenOrderMode && isRntrcPortal && AuthenticatedSessionDetected)
        {
            await TryCancelOpenOrderAsync();
        }
        else if (!_mappingMode && _extractOnlyMode && isRntrcPortal && AuthenticatedSessionDetected)
        {
            await TryRunExtractOnlyFlowAsync();
        }
        else if (!_mappingMode && _cooperadoCatalogMode && isRntrcPortal && AuthenticatedSessionDetected)
        {
            await TryRunCooperadoCatalogAsync();
        }
        else if (!_mappingMode && _cooperadoRequests.Count > 0 && isRntrcPortal && AuthenticatedSessionDetected)
        {
            await TryRunCooperadoWorkflowAsync();
        }
        else if (!_mappingMode && isRntrcPortal && _vehicles.Count > 0)
        {
            await TryRunAutomaticFlowAsync();
        }
    }

    private async Task<bool> HasUsablePortalDocumentAsync()
    {
        if (PortalWebView.CoreWebView2 is null || !IsOnRntrcPortal())
        {
            return false;
        }

        try
        {
            await Task.Delay(200);
            var result = await PortalWebView.ExecuteScriptAsync("""
                (() => {
                  const text = (document.body?.innerText || '').replace(/\s+/g, ' ').trim();
                  const hasPortalStructure = !!document.querySelector(
                    'nav, .navbar, .container-fluid, form, .card, main');
                  return text.length >= 40 && hasPortalStructure ? 'usable' : 'empty';
                })()
                """);
            return JsonSerializer.Deserialize<string>(result) == "usable";
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> IsPortalUnavailablePageAsync()
    {
        try
        {
            var result = await ExecuteStringScriptAsync("""
                (() => {
                  const text = `${document.title || ''} ${document.body?.innerText || ''}`
                    .normalize('NFD').replace(/[\u0300-\u036f]/g, '').toUpperCase()
                    .replace(/\s+/g, ' ');
                  return text.includes('HTTP ERROR 503') ||
                    text.includes('SERVICE UNAVAILABLE') ||
                    text.includes('THE SERVICE IS UNAVAILABLE')
                    ? 'unavailable'
                    : 'available';
                })()
                """);
            return result == "unavailable";
        }
        catch
        {
            return false;
        }
    }

    private async Task RecoverPortalAvailabilityAsync(bool http503Detected)
    {
        if (_portalAvailabilityRecoveryRunning)
        {
            return;
        }

        if (_portalAvailabilityRetryCount >= MaximumPortalAvailabilityRetries)
        {
            var vehicleBatchCanStillRecover = _vehicles.Count > 0 &&
                _automaticBatchStarted && !_batchItemsCompleted;
            var failureMessage = http503Detected
                ? $"O RNTRC permaneceu indisponível após {MaximumPortalAvailabilityRetries} tentativas. " +
                  "O erro HTTP 503 vem do serviço ou da rota desta rede até ele."
                : $"O portal permaneceu sem responder após {MaximumPortalAvailabilityRetries} tentativas.";
            failureMessage += vehicleBatchCanStillRecover
                ? " O lote continuará pela recuperação interna da página antes de decidir se precisa ser interrompido."
                : " Verifique a conexão deste computador e use Atualizar para iniciar uma nova tentativa.";

            ReportStatus(
                failureMessage,
                OperationStatus.Error,
                vehicleBatchCanStillRecover ? CurrentVehicle : null,
                addToHistory: true);
            if (!vehicleBatchCanStillRecover &&
                (!_keepAliveAfterLogin || _authenticationCompletedRaised))
            {
                _automationPaused = true;
            }
            return;
        }

        _portalAvailabilityRecoveryRunning = true;
        try
        {
            var attempt = ++_portalAvailabilityRetryCount;
            var delaySeconds = attempt * 3;
            ReportStatus(
                http503Detected
                    ? $"O RNTRC respondeu com indisponibilidade temporária (HTTP 503). Nova tentativa {attempt}/{MaximumPortalAvailabilityRetries} em {delaySeconds} segundos."
                    : $"O portal não respondeu. Nova tentativa {attempt}/{MaximumPortalAvailabilityRetries} em {delaySeconds} segundos.",
                OperationStatus.Information);

            await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
            if (!IsLoaded || _authenticationCompletedRaised || PortalWebView.CoreWebView2 is null)
            {
                return;
            }

            PortalWebView.CoreWebView2.Stop();
            var environment = await RntrcBrowserSession.GetEnvironmentAsync();
            var recoveryUrl = GetPortalRecoveryUrl();
            var request = environment.CreateWebResourceRequest(
                recoveryUrl,
                "GET",
                null,
                "Cache-Control: no-cache\r\nPragma: no-cache");
            PortalWebView.CoreWebView2.NavigateWithWebResourceRequest(request);
        }
        catch (Exception ex)
        {
            ReportStatus(
                "A tentativa automática de reabrir o RNTRC falhou: " + ex.Message,
                OperationStatus.Error,
                addToHistory: true);
        }
        finally
        {
            _portalAvailabilityRecoveryRunning = false;
        }
    }

    private string GetPortalRecoveryUrl()
    {
        var source = PortalWebView.Source;
        if (source is not null &&
            source.Host.Equals("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase) &&
            !source.AbsolutePath.Equals("/PdfViewer", StringComparison.OrdinalIgnoreCase))
        {
            return source.GetLeftPart(UriPartial.Path) + source.Query;
        }

        if (!string.IsNullOrWhiteSpace(_activeVehicleOrderUrl) &&
            (_automaticBatchStarted || _batchItemsCompleted || _finalizationTriggered))
        {
            return _activeVehicleOrderUrl;
        }

        return PortalUrl;
    }

    private async void CoreWebView2_DOMContentLoaded(object? sender, CoreWebView2DOMContentLoadedEventArgs e)
    {
        try
        {
            if (await UpdateTermsAcceptanceInterventionAsync())
            {
                return;
            }
        }
        catch
        {
            // NavigationCompleted repete a verificação quando o DOM ainda está mudando.
        }

        if (!_keepAliveAfterLogin || _authenticationCompletedRaised)
        {
            return;
        }

        try
        {
            var host = PortalWebView.Source?.Host ?? string.Empty;
            if (IsGovAuthenticationHost(host))
            {
                await FocusGovIdentifierFieldAsync();
                return;
            }

            if (!IsOnRntrcPortal())
            {
                return;
            }

            if (await DetectAuthenticatedSessionAsync(maximumAttempts: 8, delayMilliseconds: 60))
            {
                await CompleteKeptAliveAuthenticationAsync();
            }
        }
        catch
        {
            // NavigationCompleted mantém a verificação completa como contingência.
        }
    }

    private async Task FocusGovIdentifierFieldAsync()
    {
        for (var attempt = 0; attempt < 8 && IsLoaded; attempt++)
        {
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync("""
                    (() => {
                      const visible = element => {
                        if (!element || !element.isConnected || element.disabled) return false;
                        const style = getComputedStyle(element);
                        const rect = element.getBoundingClientRect();
                        return style.display !== 'none' && style.visibility !== 'hidden' &&
                          Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0;
                      };
                      const selectors = [
                        'input[type="email"]',
                        'input[autocomplete="username"]',
                        'input[name*="email" i]',
                        'input[id*="email" i]',
                        'input[name*="cpf" i]',
                        'input[id*="cpf" i]',
                        'input[type="tel"]',
                        'input[type="text"]'
                      ];
                      const field = selectors
                        .flatMap(selector => [...document.querySelectorAll(selector)])
                        .find(element => visible(element) && element.type !== 'password');
                      if (!field) return 'waiting';
                      field.scrollIntoView({ block: 'center', inline: 'center', behavior: 'auto' });
                      field.focus({ preventScroll: true });
                      return document.activeElement === field ? 'focused' : 'waiting';
                    })()
                    """);
            }
            catch
            {
                result = null;
            }

            if (result == "focused")
            {
                return;
            }

            await Task.Delay(125);
        }
    }

    private async Task CompleteKeptAliveAuthenticationAsync()
    {
        if (!_keepAliveAfterLogin || _authenticationCompletedRaised)
        {
            return;
        }

        _authenticationCompletedRaised = true;
        AuthenticatedSessionDetected = true;
        ReportStatus("Login confirmado. Verificando a autorização para o CNPJ da Coopertral.");
        ShowInTaskbar = false;
        Hide();

        var validationWindow = new AccessValidationWindow();
        validationWindow.Show();
        CoopertralPermissionCheck permission;
        try
        {
            permission = await ValidateAuthenticatedAccountWithRetryAsync();
        }
        finally
        {
            validationWindow.CompleteAndClose();
        }

        if (permission != CoopertralPermissionCheck.Authorized)
        {
            AuthenticatedSessionDetected = false;
            var unauthorized = permission == CoopertralPermissionCheck.Unauthorized;
            var historyMessage = unauthorized
                ? "Conta GOV.BR autenticada sem permissão para acessar o CNPJ 86.442.720/0001-22. O uso do aplicativo foi bloqueado."
                : "O acesso foi bloqueado porque não foi possível validar a permissão para o CNPJ 86.442.720/0001-22 no portal da ANTT.";

            try
            {
                await _historyStorageService.SaveAsync(new OperationRecord(
                    unauthorized ? "ACESSO NEGADO" : "VALIDAÇÃO",
                    unauthorized ? "Tentativa de acesso GOV.BR" : "Validação de acesso GOV.BR",
                    DateTime.Now,
                    OperationStatus.Error,
                    historyMessage,
                    GovUserName: string.IsNullOrWhiteSpace(AuthenticatedGovUserName)
                        ? "Conta gov.br não identificada"
                        : AuthenticatedGovUserName));
            }
            catch
            {
                // O bloqueio de segurança independe da disponibilidade momentânea do armazenamento.
            }

            ReportStatus(historyMessage, OperationStatus.Error);
            MessageBox.Show(
                unauthorized
                    ? "Esta conta GOV.BR não possui permissão para utilizar o aplicativo da Coopertral.\n\n" +
                      "O CNPJ 86.442.720/0001-22 não está disponível para esta conta. A tentativa foi registrada no relatório administrativo de validações."
                    : "Não foi possível confirmar a autorização desta conta no RNTRC Digital.\n\n" +
                      "O aplicativo permanecerá bloqueado. Verifique a internet e tente novamente.",
                unauthorized ? "Conta sem permissão" : "Não foi possível validar o acesso",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            if (unauthorized)
            {
                await ClearUnauthorizedSessionAsync();
            }

            Close();
            return;
        }

        ReportStatus("Login confirmado. A sessão gov.br permanecerá ativa enquanto o aplicativo estiver aberto.");
        AuthenticationCompleted?.Invoke(this, EventArgs.Empty);
    }

    private async Task<CoopertralPermissionCheck> ValidateAuthenticatedAccountWithRetryAsync()
    {
        var strongestPermission = CoopertralPermissionCheck.Unavailable;
        const int maximumValidationAttempts = 2;

        for (var validationAttempt = 1;
             validationAttempt <= maximumValidationAttempts && IsLoaded;
             validationAttempt++)
        {
            if (await DetectCertificateSessionAsync())
            {
                MarkCertificateSession();
                return CoopertralPermissionCheck.Authorized;
            }

            // O certificado costuma abrir diretamente o cadastro da Coopertral. Este
            // sinal só vale antes de qualquer navegação feita pela nossa validação,
            // evitando confundir uma conta pessoal que chegou à mesma página depois.
            if (validationAttempt == 1 &&
                await ConfirmCertificateRegistrationContextAsync())
            {
                MarkCertificateSession();
                return CoopertralPermissionCheck.Authorized;
            }

            var detectedName = await DetectAuthenticatedGovUserNameAsync();
            if (!string.IsNullOrWhiteSpace(detectedName))
            {
                AuthenticatedGovUserName = detectedName.Trim();
            }

            IsAdministratorSession =
                IsAdministratorSession ||
                IsAdministratorGovUserName(AuthenticatedGovUserName) ||
                await DetectAdministratorSessionAsync();

            var permission = await ValidateCoopertralPermissionAsync();
            if (permission == CoopertralPermissionCheck.Unauthorized)
            {
                return permission;
            }

            if (permission == CoopertralPermissionCheck.Authorized)
            {
                strongestPermission = permission;
            }

            // A validacao do CNPJ pode navegar ate o seletor da transportadora.
            // No login com certificado e nessa tela que o campo fixo fica disponivel.
            if (await DetectCertificateSessionAsync(maximumAttempts: 10, delayMilliseconds: 150))
            {
                MarkCertificateSession();
                return CoopertralPermissionCheck.Authorized;
            }

            var nameWasDetected = !string.IsNullOrWhiteSpace(AuthenticatedGovUserName);
            if (permission == CoopertralPermissionCheck.Authorized &&
                !nameWasDetected &&
                await ConfirmCertificateRegistrationContextAsync())
            {
                MarkCertificateSession();
                return CoopertralPermissionCheck.Authorized;
            }

            if (permission == CoopertralPermissionCheck.Authorized && nameWasDetected)
            {
                return permission;
            }

            if (validationAttempt < maximumValidationAttempts)
            {
                ReportStatus(
                    "O portal ainda está concluindo o carregamento da conta. " +
                    "Aguarde: a página será atualizada para uma segunda verificação.");
                await ReloadPortalForAuthorizationRetryAsync();
            }
        }

        return strongestPermission;
    }

    private async Task<bool> DetectCertificateSessionAsync(
        int maximumAttempts = 12,
        int delayMilliseconds = 150)
    {
        var expectedCnpj = JsonSerializer.Serialize(CoopertralCnpjDigits);
        for (var attempt = 0; attempt < maximumAttempts && IsLoaded; attempt++)
        {
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                    (() => {
                      const digits = value => String(value || '').replace(/\D/g, '');
                      if (location.hostname.toLowerCase() !== 'rntrcdigital.antt.gov.br') {
                        return 'different_host';
                      }

                      const carrierControl = document.querySelector('#CpfCnpjTransportadorCertificado');
                      if (!carrierControl) return 'waiting';

                      const fixedControl = carrierControl.disabled || carrierControl.readOnly ||
                        carrierControl.getAttribute('aria-disabled') === 'true';
                      const selectedValues = [
                        carrierControl.value,
                        carrierControl.getAttribute('value'),
                        carrierControl.textContent,
                        ...[...(carrierControl.selectedOptions || [])]
                          .flatMap(option => [option.value, option.textContent])
                      ];
                      return fixedControl &&
                        selectedValues.some(value => digits(value).includes({{expectedCnpj}}))
                          ? 'certificate'
                          : 'not_certificate';
                    })()
                    """);
            }
            catch
            {
                result = null;
            }

            if (result == "certificate")
            {
                return true;
            }

            if (result == "not_certificate" || result == "different_host")
            {
                return false;
            }

            await Task.Delay(delayMilliseconds);
        }

        return false;
    }

    private async Task<bool> ConfirmCertificateRegistrationContextAsync()
    {
        // O acesso por certificado pode abrir diretamente o cadastro da Coopertral sem
        // renderizar o seletor #CpfCnpjTransportadorCertificado. Exigimos duas leituras
        // consecutivas do CNPJ e do RNTRC e só usamos este sinal quando nenhum nome de
        // conta pessoal foi encontrado.
        const int requiredConfirmations = 2;
        var confirmations = 0;
        for (var attempt = 0; attempt < 6 && IsLoaded; attempt++)
        {
            if (await IsCurrentCoopertralRegistrationPageAsync())
            {
                confirmations++;
                if (confirmations >= requiredConfirmations)
                {
                    return true;
                }
            }
            else
            {
                confirmations = 0;
            }

            await Task.Delay(250);
        }

        return false;
    }

    private void MarkCertificateSession()
    {
        IsCertificateSession = true;
        AuthenticatedGovUserName = "CERTIFICADO";
        IsAdministratorSession = false;
    }

    private async Task ReloadPortalForAuthorizationRetryAsync()
    {
        if (PortalWebView.CoreWebView2 is null || !IsLoaded)
        {
            return;
        }

        await Task.Delay(TimeSpan.FromSeconds(2));
        if (!IsLoaded)
        {
            return;
        }

        try
        {
            PortalWebView.CoreWebView2.Reload();
        }
        catch
        {
            return;
        }

        for (var attempt = 0; attempt < 40 && IsLoaded; attempt++)
        {
            await Task.Delay(250);
            try
            {
                var state = await ExecuteStringScriptAsync("""
                    (() => {
                      const host = location.hostname.toLowerCase();
                      const portal = host === 'rntrcdigital.antt.gov.br';
                      return portal && document.readyState === 'complete'
                        ? 'ready'
                        : 'waiting';
                    })()
                    """);
                if (state == "ready")
                {
                    // A página pode estar completa enquanto os controles ainda são montados.
                    await Task.Delay(750);
                    return;
                }
            }
            catch
            {
                // A navegação ainda está trocando o documento; a próxima leitura repetirá.
            }
        }
    }

    private async Task<string> DetectAuthenticatedGovUserNameAsync()
    {
        for (var attempt = 0; attempt < 20 && IsLoaded; attempt++)
        {
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync("""
                    (() => {
                      const compact = value => String(value || '').replace(/\s+/g, ' ').trim();
                      const cleanName = value => {
                        const name = compact(value).replace(/^[:;\-–—]+\s*/, '').trim();
                        if (name.length < 3 || name.length > 120 || /^\d[\d.\-/\s]*$/.test(name)) return '';
                        if (/^(CPF|CNPJ|CPF\/CNPJ|TRANSPORTADOR|RAZ[AÃ]O SOCIAL\/NOME)$/i.test(name)) return '';
                        return name;
                      };
                      const lines = String(document.body?.innerText || '')
                        .split(/\r?\n/).map(compact).filter(Boolean);

                      const extractName = value => {
                        const text = compact(value);
                        const match = text.match(/bem[- ]?vindo(?:\(a\))?\s*[,!:;\-]*\s*(.+)$/i);
                        if (!match || !match[1]) return '';
                        return cleanName(compact(match[1])
                          .replace(/\s+(segunda|terça|terca|quarta|quinta|sexta|sábado|sabado|domingo)-feira\b.*$/i, '')
                          .replace(/\s*[|•].*$/, '')
                          .trim()
                          .slice(0, 120));
                      };

                      const candidates = [...document.querySelectorAll('body *')]
                        .map(element => compact(element.innerText || element.textContent))
                        .filter(text => text.length >= 10 && text.length <= 180 && /bem[- ]?vindo/i.test(text))
                        .sort((left, right) => left.length - right.length);
                      for (const candidate of candidates) {
                        const name = extractName(candidate);
                        if (name) return name;
                      }

                      for (const line of lines) {
                        const name = extractName(line);
                        if (name) return name;
                      }

                      for (let index = 0; index < lines.length; index++) {
                        const line = lines[index];
                        const inline = line.match(/^raz[aã]o\s*social\s*\/\s*nome\s*:?[\s\-–—]*(.+)$/i);
                        const inlineName = cleanName(inline?.[1]);
                        if (inlineName) return inlineName;

                        if (/^raz[aã]o\s*social\s*\/\s*nome\s*:?$/i.test(line)) {
                          for (let offset = 1; offset <= 4 && index + offset < lines.length; offset++) {
                            const followingName = cleanName(lines[index + offset]);
                            if (followingName) return followingName;
                          }
                        }
                      }
                      return 'waiting';
                    })()
                    """);
            }
            catch
            {
                result = null;
            }

            if (!string.IsNullOrWhiteSpace(result) && result != "waiting")
            {
                return result.Trim();
            }

            await Task.Delay(100);
        }

        return string.Empty;
    }

    private async Task<CoopertralPermissionCheck> ValidateCoopertralPermissionAsync()
    {
        if (PortalWebView.CoreWebView2 is null)
        {
            return CoopertralPermissionCheck.Unavailable;
        }

        if (await IsCurrentCoopertralRegistrationPageAsync())
        {
            return CoopertralPermissionCheck.Authorized;
        }

        var expectedCnpj = JsonSerializer.Serialize(CoopertralCnpjDigits);
        var expectedRntrc = JsonSerializer.Serialize(CoopertralRntrcNumber);
        var validationUri = new Uri(new Uri(PortalUrl), "Transportador/GerenciarFrota");
        PortalWebView.CoreWebView2.Navigate(validationUri.AbsoluteUri);

        var confirmedMissingChecks = 0;
        for (var attempt = 0; attempt < StandardPortalPollAttempts && IsLoaded; attempt++)
        {
            await Task.Delay(StandardPortalPollDelayMs);

            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                    (() => {
                      const normalize = value => String(value || '').normalize('NFD')
                        .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                      const digits = value => String(value || '').replace(/\D/g, '');
                      const expectedCnpj = {{expectedCnpj}};
                      const expectedRntrc = {{expectedRntrc}};
                      const host = location.hostname.toLowerCase();
                      if (host === 'acesso.gov.br' || host.endsWith('.acesso.gov.br')) return 'login_required';

                      const pageText = String(document.body?.innerText || '');
                      const page = normalize(pageText);
                      if (page.includes('ACESSONEGADO') || page.includes('NAOAUTORIZADO') ||
                          page.includes('SEMPERMISSAO') || page.includes('NAOPOSSUIPERMISSAO')) {
                        return 'unauthorized';
                      }

                      const pageDigits = digits(pageText);
                      const directCoopertralContext =
                        page.includes('DADOSDOTRANSPORTADOR') &&
                        page.includes('CPFCNPJDOTRANSPORTADOR') &&
                        pageDigits.includes(expectedCnpj) &&
                        pageDigits.includes(expectedRntrc);
                      if (directCoopertralContext) return 'authorized';

                      const visible = element => {
                        if (!element || !element.isConnected) return false;
                        const style = getComputedStyle(element);
                        const rect = element.getBoundingClientRect();
                        return style.display !== 'none' && style.visibility !== 'hidden' &&
                          Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0;
                      };
                      const busySelectors = [
                        '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                        '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                        '.spinner-border', '.spinner-grow', '[aria-busy="true"]', '.modal-backdrop'
                      ];
                      const busy = document.readyState === 'loading' ||
                        (window.jQuery && window.jQuery.active > 0) ||
                        busySelectors.some(selector =>
                          [...document.querySelectorAll(selector)].some(visible));
                      if (busy) return 'loading';

                      if (location.pathname.toUpperCase() !== '/TRANSPORTADOR/GERENCIARFROTA') return 'navigating';

                      const carrierSelect = document.querySelector('#CpfCnpjTransportadorCertificado');
                      if (!carrierSelect) return 'waiting_control';

                      const fixedControl = carrierSelect.disabled || carrierSelect.readOnly ||
                        carrierSelect.getAttribute('aria-disabled') === 'true';
                      if (fixedControl) {
                        const fixedValues = [
                          carrierSelect.value,
                          carrierSelect.getAttribute('value'),
                          carrierSelect.textContent,
                          ...[...(carrierSelect.selectedOptions || [])]
                            .flatMap(option => [option.value, option.textContent])
                        ];
                        return fixedValues.some(value => digits(value).includes(expectedCnpj))
                          ? 'authorized'
                          : 'cnpj_missing';
                      }

                      const authorized = [...(carrierSelect.options || [])].some(option =>
                        digits(option.value || option.textContent).includes(expectedCnpj));
                      return authorized ? 'authorized' : 'cnpj_missing';
                    })()
                    """);
            }
            catch
            {
                result = null;
            }

            if (result == "authorized")
            {
                return CoopertralPermissionCheck.Authorized;
            }

            if (result == "unauthorized")
            {
                return CoopertralPermissionCheck.Unauthorized;
            }

            if (result == "cnpj_missing")
            {
                confirmedMissingChecks++;
                if (confirmedMissingChecks >= 16)
                {
                    return CoopertralPermissionCheck.Unauthorized;
                }
            }
            else
            {
                confirmedMissingChecks = 0;
            }

            if (result == "login_required")
            {
                return CoopertralPermissionCheck.Unavailable;
            }
        }

        return CoopertralPermissionCheck.Unavailable;
    }

    private async Task<bool> IsCurrentCoopertralRegistrationPageAsync()
    {
        var expectedCnpj = JsonSerializer.Serialize(CoopertralCnpjDigits);
        var expectedRntrc = JsonSerializer.Serialize(CoopertralRntrcNumber);
        try
        {
            var result = await ExecuteStringScriptAsync($$"""
                (() => {
                  const normalize = value => String(value || '').normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                  const digits = value => String(value || '').replace(/\D/g, '');
                  const host = location.hostname.toLowerCase();
                  if (host !== 'rntrcdigital.antt.gov.br') return 'different_host';

                  const pageText = String(document.body?.innerText || '');
                  const page = normalize(pageText);
                  const pageDigits = digits(pageText);
                  return page.includes('DADOSDOTRANSPORTADOR') &&
                    page.includes('CPFCNPJDOTRANSPORTADOR') &&
                    pageDigits.includes({{expectedCnpj}}) &&
                    pageDigits.includes({{expectedRntrc}})
                      ? 'authorized'
                      : 'not_found';
                })()
                """);
            return result == "authorized";
        }
        catch
        {
            return false;
        }
    }

    private async Task ClearUnauthorizedSessionAsync()
    {
        try
        {
            if (PortalWebView.CoreWebView2 is not null)
            {
                await PortalWebView.CoreWebView2.Profile.ClearBrowsingDataAsync(
                    CoreWebView2BrowsingDataKinds.Cookies);
            }
        }
        catch
        {
            // A próxima abertura continuará bloqueada caso a sessão não possa ser removida.
        }
    }

    private enum CoopertralPermissionCheck
    {
        Authorized,
        Unauthorized,
        Unavailable
    }

    private async Task<bool> DetectAdministratorSessionAsync()
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync("""
                    (() => {
                      const normalize = value => (value || '').normalize('NFD')
                        .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                      const page = normalize(document.body?.innerText || '');
                      if (page.includes('BEMVINDOUSUARIOADRIKBOLANDINI') ||
                          page.includes('BEMVINDOADRIKBOLANDINI') ||
                          page.includes('BEMVINDOAADRIKBOLANDINI') ||
                          page.includes('RAZAOSOCIALNOMEADRIKBOLANDINI')) return 'administrator';
                      if (page.includes('BEMVINDOUSUARIO') ||
                          (page.includes('BEMVINDO') && page.includes('SAIR'))) return 'standard';
                      return 'waiting';
                    })()
                    """);
            }
            catch
            {
                result = null;
            }

            if (result == "administrator")
            {
                return true;
            }
            if (result == "standard")
            {
                return false;
            }
            await Task.Delay(50);
        }

        return false;
    }

    private static bool IsAdministratorGovUserName(string? userName)
    {
        var normalizedName = string.Concat(
            (userName ?? string.Empty).Where(char.IsLetterOrDigit));
        return string.Equals(
            normalizedName,
            "ADRIKBOLANDINI",
            StringComparison.OrdinalIgnoreCase);
    }

    private async Task CloseHiddenWindowAfterPauseAsync()
    {
        await Task.Delay(750);
        if (_hideAutomationWindow && _automationPaused && IsLoaded)
        {
            Close();
        }
    }

    private async Task<bool> UpdateTermsAcceptanceInterventionAsync()
    {
        if (PortalWebView.CoreWebView2 is null || !IsOnRntrcPortal())
        {
            return _termsAcceptanceInterventionActive;
        }

        if (await IsTermsAcceptancePageAsync())
        {
            EnterTermsAcceptanceIntervention();
            return true;
        }

        if (_termsAcceptanceInterventionActive)
        {
            ExitTermsAcceptanceIntervention();
        }

        return false;
    }

    private async Task<bool> IsTermsAcceptancePageAsync()
    {
        var source = PortalWebView.Source;
        if (source?.Host.Contains("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase) != true ||
            PortalWebView.CoreWebView2 is null)
        {
            return false;
        }

        var normalizedPath = NormalizePortalText(Uri.UnescapeDataString(source.AbsolutePath));
        if (normalizedPath.Contains("ASSINATURATERMO", StringComparison.Ordinal) ||
            normalizedPath.Contains("/TERMO/", StringComparison.Ordinal) ||
            normalizedPath.EndsWith("/TERMO", StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            var result = await PortalWebView.CoreWebView2.ExecuteScriptAsync("""
                (() => {
                  const normalize = value => String(value || '').normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/\s+/g, ' ').trim();
                  const body = normalize(document.body?.innerText || '');
                  const path = normalize(location.pathname).replace(/\s+/g, '');
                  const signaturePage = path.includes('ASSINATURATERMO') ||
                    path.includes('/TERMO/') || body.includes('ASSINATURA TERMO');
                  const acceptanceContent = body.includes('DECLARO QUE LI') ||
                    body.includes('TERMO DE USO E POLITICA DE PRIVACIDADE') ||
                    [...document.querySelectorAll('input[type="checkbox"]')].some(item => !item.disabled);
                  return signaturePage && acceptanceContent ? 'terms_required' : 'normal';
                })()
                """);
            return JsonSerializer.Deserialize<string>(result) == "terms_required";
        }
        catch
        {
            return false;
        }
    }

    private void EnterTermsAcceptanceIntervention()
    {
        if (!_termsAcceptanceInterventionActive)
        {
            _termsAcceptanceInterventionActive = true;
            _termsAcceptanceCompletion = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _titleBeforeTermsAcceptance = Title;
            _headerTitleBeforeTermsAcceptance = HeaderTitleText.Text;
            _sidebarTitleBeforeTermsAcceptance = SidebarTitleText.Text;
            _privacyTextBeforeTermsAcceptance = PrivacyText.Text;
        }

        Title = "Coopertral | Aceite obrigatório da ANTT";
        HeaderTitleText.Text = "Aceite obrigatório no portal da ANTT";
        SidebarTitleText.Text = "Ação necessária";
        PrivacyText.Text =
            "Leia o termo exibido no portal, marque as declarações obrigatórias e confirme o aceite. " +
            "O processamento continuará automaticamente depois que a ANTT abrir a tela normal.";
        ReportStatus(
            "A ANTT exige a leitura e o aceite do termo. A automação está pausada; marque as declarações no portal e confirme para continuar.",
            OperationStatus.Information);

        BringTermsAcceptanceWindowToFront();
        if (!_termsAcceptanceMonitorRunning)
        {
            _ = MonitorTermsAcceptanceAsync();
        }
    }

    private void BringTermsAcceptanceWindowToFront()
    {
        var workArea = SystemParameters.WorkArea;
        var availableWidth = Math.Max(760, workArea.Width - 32);
        var availableHeight = Math.Max(560, workArea.Height - 32);
        MinWidth = Math.Min(MinWidth, availableWidth);
        MinHeight = Math.Min(MinHeight, availableHeight);
        Width = Math.Min(Math.Max(ActualWidth, 1120), availableWidth);
        Height = Math.Min(Math.Max(ActualHeight, 720), availableHeight);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2);
        Top = workArea.Top + Math.Max(0, (workArea.Height - Height) / 2);
        WindowState = WindowState.Normal;
        ShowInTaskbar = true;
        ShowActivated = true;
        if (!IsVisible)
        {
            Show();
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private async Task MonitorTermsAcceptanceAsync()
    {
        if (_termsAcceptanceMonitorRunning)
        {
            return;
        }

        _termsAcceptanceMonitorRunning = true;
        try
        {
            while (_termsAcceptanceInterventionActive && IsLoaded)
            {
                await Task.Delay(650);
                if (!_termsAcceptanceInterventionActive || await IsTermsAcceptancePageAsync())
                {
                    continue;
                }

                ExitTermsAcceptanceIntervention();
                await ResumeWorkflowAfterTermsAcceptanceAsync();
                return;
            }
        }
        catch
        {
            // Uma navegação simultânea pode invalidar o DOM; a próxima iteração ou
            // NavigationCompleted concluirá a retomada.
        }
        finally
        {
            _termsAcceptanceMonitorRunning = false;
        }
    }

    private void ExitTermsAcceptanceIntervention()
    {
        if (!_termsAcceptanceInterventionActive)
        {
            return;
        }

        _termsAcceptanceInterventionActive = false;
        if (_titleBeforeTermsAcceptance is not null) Title = _titleBeforeTermsAcceptance;
        if (_headerTitleBeforeTermsAcceptance is not null) HeaderTitleText.Text = _headerTitleBeforeTermsAcceptance;
        if (_sidebarTitleBeforeTermsAcceptance is not null) SidebarTitleText.Text = _sidebarTitleBeforeTermsAcceptance;
        if (_privacyTextBeforeTermsAcceptance is not null) PrivacyText.Text = _privacyTextBeforeTermsAcceptance;

        if (_hideAutomationWindow)
        {
            ShowInTaskbar = false;
            ShowActivated = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;
        }

        var completion = _termsAcceptanceCompletion;
        _termsAcceptanceCompletion = null;
        completion?.TrySetResult(true);
        ReportStatus("Aceite confirmado pela ANTT. Retomando o processamento automaticamente.");
    }

    private async Task WaitForTermsAcceptanceAsync()
    {
        while (_termsAcceptanceInterventionActive && IsLoaded)
        {
            var completion = _termsAcceptanceCompletion;
            if (completion is null)
            {
                return;
            }

            await completion.Task;
        }
    }

    private async Task ResumeWorkflowAfterTermsAcceptanceAsync()
    {
        if (!IsLoaded || _automationPaused || !IsOnRntrcPortal())
        {
            return;
        }

        await Task.Delay(250);
        if (_cancelOpenOrderMode)
        {
            await TryCancelOpenOrderAsync();
        }
        else if (_extractOnlyMode)
        {
            await TryRunExtractOnlyFlowAsync();
        }
        else if (_cooperadoCatalogMode)
        {
            await TryRunCooperadoCatalogAsync();
        }
        else if (_cooperadoRequests.Count > 0)
        {
            await TryRunCooperadoWorkflowAsync();
        }
        else if (_vehicles.Count > 0)
        {
            await TryRunAutomaticFlowAsync();
        }
    }

    private static bool IsGovAuthenticationHost(string host) =>
        host.Equals("acesso.gov.br", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".acesso.gov.br", StringComparison.OrdinalIgnoreCase);

    private void MarkAuthenticationRequiredAndClose()
    {
        if (_authenticationFailureClosing)
        {
            return;
        }

        _authenticationFailureClosing = true;
        AuthenticationRequired = true;
        AuthenticatedSessionDetected = false;
        ReportStatus(
            "A sessão gov.br expirou ou não foi validada. Este pedido não prosseguiu; faça o login novamente somente pelo botão superior da tela inicial.",
            OperationStatus.Error,
            addToHistory: true);
        Close();
    }

    private async Task<bool> DetectAuthenticatedSessionAsync(
        int maximumAttempts = 40,
        int delayMilliseconds = 250)
    {
        for (var attempt = 0; attempt < maximumAttempts; attempt++)
        {
            if (_authenticationFailureClosing || !IsLoaded)
            {
                return false;
            }

            string? result;
            try
            {
                result = await ExecuteStringScriptAsync("""
                    (() => {
                      const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                      const normalize = value => (value || '').normalize('NFD')
                        .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                      const path = location.pathname.toUpperCase();
                      if (path.startsWith('/TRANSPORTADOR/') || path === '/PDFVIEWER') {
                        return 'authenticated';
                      }

                      const controls = [...document.querySelectorAll('a[href], button')].filter(visible);
                      const hasAuthenticatedMenu = controls.some(element => {
                        const text = normalize(element.innerText || element.textContent);
                        const href = (element.getAttribute('href') || '').toUpperCase();
                        return text === 'GERENCIAMENTODEFROTA' ||
                          (text === 'TRANSPORTADOR' && href.includes('/TRANSPORTADOR')) ||
                          text === 'SAIR';
                      });
                      return hasAuthenticatedMenu ? 'authenticated' : 'waiting';
                    })()
                    """);
            }
            catch
            {
                if (_authenticationFailureClosing || !IsLoaded)
                {
                    return false;
                }
                result = null;
            }
            if (result == "authenticated")
            {
                return true;
            }

            await Task.Delay(delayMilliseconds);
        }

        return false;
    }

    private async Task TryCancelOpenOrderAsync()
    {
        if (!_cancelOpenOrderMode || _cancelOpenOrderStarted || OpenOrderCancelled || NoOpenOrderFound ||
            !await _automationGate.WaitAsync(0))
        {
            return;
        }

        _cancelOpenOrderStarted = true;
        SetBusy(true);
        try
        {
            for (var attempt = 0; attempt < StandardPortalPollAttempts; attempt++)
            {
                var searchSubmitted = _cancelSearchSubmitted ? "true" : "false";
                var confirmationSent = _cancelConfirmationAttempts > 0 ? "true" : "false";
                var allowCancelButtonClick = _cancelButtonAttempts < StandardActionAttempts &&
                    DateTime.UtcNow - _lastCancelButtonClickUtc >= StandardActionRetryInterval
                    ? "true"
                    : "false";
                var allowConfirmationClick = _cancelConfirmationAttempts < StandardActionAttempts &&
                    DateTime.UtcNow - _lastCancelConfirmationClickUtc >= StandardActionRetryInterval
                    ? "true"
                    : "false";
                var onlyAlterationOrder = _cancelOnlyAlterationOrder ? "true" : "false";
                var cancellationCnpj = JsonSerializer.Serialize(CoopertralCnpjDigits);

                string? result;
                try
                {
                    result = await ExecuteStringScriptAsync($$"""
                        (() => {
                          const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                          const normalize = value => (value || '').normalize('NFD')
                            .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                          const textOf = element => normalize(
                            element?.innerText || element?.value || element?.title ||
                            element?.getAttribute('aria-label'));
                          const onlyAlterationOrder = {{onlyAlterationOrder}};
                          const expectedCnpj = {{cancellationCnpj}};
                          const path = location.pathname.toUpperCase();
                          const bodyText = normalize(document.body?.innerText || '');
                          const busySelectors = [
                            '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                            '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                            '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                          ];
                          const pageBusy = document.readyState === 'loading' ||
                            (window.jQuery && window.jQuery.active > 0) ||
                            busySelectors.some(selector =>
                              [...document.querySelectorAll(selector)].some(visible));

                          const notices = [...document.querySelectorAll(
                            '.toast, .alert, [role="alert"], .notification, .notify')].filter(visible);
                          const success = notices.find(element => {
                            const text = textOf(element);
                            return text.includes('OPEDIDOFOICANCELADOCOMSUCESSO') ||
                              (text.includes('PEDIDO') && text.includes('CANCELAD') && text.includes('SUCESSO'));
                          });
                          if ({{confirmationSent}} && success) return 'success';

                          const dialogs = [...document.querySelectorAll(
                            '.bootbox.modal, .modal, .swal2-container, [role="dialog"]')].filter(visible);
                          const confirmationDialog = dialogs.find(element => {
                            const text = textOf(element);
                            return text.includes('CANCELARPEDIDO') &&
                              (text.includes('CONFIRMAOCANCELAMENTODESSEPEDIDO') ||
                               text.includes('CONFIRMAOCANCELAMENTODESTEPEDIDO'));
                          });
                          if (confirmationDialog) {
                            if (pageBusy) return 'waiting';
                            if (!{{allowConfirmationClick}}) return 'confirmation_visible';
                            const confirm = [...confirmationDialog.querySelectorAll(
                              'button, input[type="submit"], input[type="button"]')]
                              .find(element => visible(element) && !element.disabled && textOf(element) === 'SIM');
                            if (!confirm) return 'confirmation_button_missing';
                            confirm.click();
                            return 'confirmation_clicked';
                          }

                          const error = notices.find(element => {
                            const text = textOf(element);
                            const errorStyle = element.matches(
                              '.toast-error, .toast-danger, .alert-danger, .notification-error, .notify-error');
                            return text && (errorStyle ||
                              /(ERRO|FALHA|NAOPOSSIVEL|RECUSAD|INVALID|BLOQUEAD)/.test(text));
                          });
                          if (error) return 'error:' + String(error.innerText || error.textContent).trim().slice(0, 500);

                          const accessDenied =
                            bodyText.includes('VOCENAOTEMPERMISSAOPARAACESSARAPAGINASOLICITADA') ||
                            (bodyText.includes('NAOTEMPERMISSAO') &&
                             bodyText.includes('PAGINASOLICITADA'));
                          if (accessDenied) return 'order_access_denied';

                          if ({{confirmationSent}} && !path.startsWith('/TRANSPORTADOR/PEDIDO/')) {
                            return onlyAlterationOrder
                              ? 'waiting_cancellation_confirmation'
                              : 'cancelled_after_navigation';
                          }
                          if (pageBusy) return 'loading';

                          if (path === '/ACOMPANHARPEDIDOS') {
                            const situation = document.querySelector('#SituacaoPedido');
                            if (!situation || situation.disabled) return 'waiting_situation';
                            const option = [...situation.options]
                              .find(item => textOf(item) === 'EMCADASTRAMENTO' ||
                                textOf(item).includes('EMCADASTRAMENTO'));
                            if (!option) return 'situation_missing';
                            if (situation.value !== option.value) {
                              situation.value = option.value;
                              situation.dispatchEvent(new Event('input', { bubbles: true }));
                              situation.dispatchEvent(new Event('change', { bubbles: true }));
                              return 'situation_selected';
                            }

                            if (!{{searchSubmitted}}) {
                              const consult = [...document.querySelectorAll(
                                'button, input[type="submit"], input[type="button"]')]
                                .find(element => visible(element) && !element.disabled && textOf(element) === 'CONSULTAR');
                              if (!consult) return 'consult_missing';
                              consult.click();
                              return 'query_clicked';
                            }

                            const rows = [...document.querySelectorAll('tbody tr')]
                              .filter(row => row.querySelector('td'));
                            const matchingRows = onlyAlterationOrder
                              ? rows.filter(row => textOf(row).includes('ALTERACAODEDADOS'))
                              : rows;
                            const edit = matchingRows.flatMap(row => [...row.querySelectorAll('a, button')])
                              .find(element => visible(element) && !element.disabled &&
                                (textOf(element) === 'EDITAR' ||
                                 normalize(element.className).includes('ICONACTION') && textOf(element).includes('EDITAR')));
                            if (edit) {
                              edit.click();
                              return 'edit_clicked';
                            }

                            if (onlyAlterationOrder && matchingRows.length === 0)
                              return 'target_order_missing';
                            const table = document.querySelector('table');
                            if (bodyText.includes('NENHUMREGISTROENCONTRADO') ||
                                bodyText.includes('NENHUMPEDIDOENCONTRADO') ||
                                (table && rows.length === 0)) return 'no_order';
                            if (matchingRows.length > 0) {
                              const headings = [...matchingRows[0].closest('table').querySelectorAll('thead th')]
                                .map(textOf);
                              const ownerIndex = headings.findIndex(heading =>
                                heading.includes('SOLICITANTE') ||
                                heading.includes('RESPONSAVEL') ||
                                heading.includes('USUARIO'));
                              const ownerCell = ownerIndex < 0 ? null :
                                matchingRows[0].querySelectorAll('td')[ownerIndex];
                              const ownerName = String(ownerCell?.innerText || ownerCell?.textContent || '')
                                .trim().slice(0, 120);
                              return 'result_without_edit:' + encodeURIComponent(ownerName);
                            }
                            return 'waiting_results';
                          }

                          if (path.startsWith('/TRANSPORTADOR/PEDIDO/')) {
                            if (onlyAlterationOrder &&
                                (!bodyText.includes('ALTERACAODEDADOS') ||
                                 !bodyText.includes(expectedCnpj)))
                              return 'unexpected_order_type';
                            const cancel = [...document.querySelectorAll(
                              'button, input[type="submit"], input[type="button"]')]
                              .find(element => visible(element) && !element.disabled && textOf(element) === 'CANCELARPEDIDO');
                            if (!cancel) return 'cancel_button_missing';
                            if (!{{allowCancelButtonClick}}) return 'cancel_button_visible';
                            cancel.click();
                            return 'cancel_button_clicked';
                          }

                          if (path === '/' || path === '') {
                            const followOrders = [...document.querySelectorAll('a[href], button')]
                              .find(element => visible(element) && textOf(element) === 'ACOMPANHAMENTODEPEDIDOS');
                            if (followOrders) {
                              followOrders.click();
                              return 'follow_orders_clicked';
                            }

                            const transporter = [...document.querySelectorAll('a, button')]
                              .find(element => visible(element) && textOf(element) === 'TRANSPORTADOR');
                            if (transporter) {
                              transporter.click();
                              return 'transporter_clicked';
                            }

                            const menuToggle = [...document.querySelectorAll(
                              'i.fa-bars, button.navbar-toggler, [aria-label="Menu"], [aria-label="Abrir menu"]')]
                              .find(visible);
                            if (menuToggle) {
                              menuToggle.click();
                              return 'navigation_menu_clicked';
                            }

                            return 'waiting_menu';
                          }

                          location.assign('/AcompanharPedidos');
                          return 'orders_page_requested';
                        })()
                        """);
                }
                catch
                {
                    result = null;
                }

                if (result is "success" or "cancelled_after_navigation")
                {
                    OpenOrderCancelled = true;
                    if (!_cancelOnlyAlterationOrder)
                    {
                        await _activeOrderOwnershipService.ClearAsync();
                        _orderOwnershipMarked = false;
                    }
                    ReportStatus(
                        "O pedido Em Cadastramento da conta gov.br atual foi cancelado com sucesso.",
                        OperationStatus.Success,
                        addToHistory: true);
                    await Task.Delay(300);
                    Close();
                    return;
                }

                if (result == "orders_page_requested")
                {
                    ReportStatus("Abrindo Transportador › Acompanhamento de Pedidos.");
                }
                else if (result == "transporter_clicked")
                {
                    ReportStatus("Abrindo o menu Transportador.");
                }
                else if (result == "navigation_menu_clicked")
                {
                    ReportStatus("Abrindo o menu principal da ANTT.");
                }
                else if (result == "follow_orders_clicked")
                {
                    ReportStatus("Abrindo Acompanhamento de Pedidos.");
                }
                else if (result == "situation_selected")
                {
                    _cancelSearchSubmitted = false;
                    ReportStatus("Filtro Em Cadastramento selecionado. Preparando a consulta.");
                }
                else if (result == "query_clicked")
                {
                    _cancelSearchSubmitted = true;
                    ReportStatus("Consultando os pedidos Em Cadastramento da conta gov.br atual.");
                }
                else if (result == "edit_clicked")
                {
                    ReportStatus("Pedido em cadastramento localizado. Abrindo os detalhes para cancelamento.");
                }
                else if (result == "cancel_button_clicked")
                {
                    _cancelButtonAttempts++;
                    _lastCancelButtonClickUtc = DateTime.UtcNow;
                    ReportStatus(
                        _cancelButtonAttempts == 1
                            ? "Botão Cancelar Pedido acionado. Aguardando a confirmação da ANTT."
                            : $"A confirmação não abriu; repetindo Cancelar Pedido ({_cancelButtonAttempts}/{StandardActionAttempts}).",
                        OperationStatus.Information);
                }
                else if (result == "confirmation_clicked")
                {
                    _cancelConfirmationAttempts++;
                    _lastCancelConfirmationClickUtc = DateTime.UtcNow;
                    ReportStatus(
                        _cancelConfirmationAttempts == 1
                            ? "Cancelamento confirmado. Aguardando a resposta final da ANTT."
                            : $"A confirmação continuou aberta; repetindo o botão Sim ({_cancelConfirmationAttempts}/{StandardActionAttempts}).",
                        OperationStatus.Information);
                }
                else if (result == "no_order")
                {
                    NoOpenOrderFound = true;
                    ReportStatus(
                        "Nenhum pedido Em Cadastramento foi encontrado para a conta gov.br atual.",
                        OperationStatus.Success);
                    await Task.Delay(250);
                    Close();
                    return;
                }
                else if (result == "order_access_denied")
                {
                    var ownership = await _activeOrderOwnershipService.TryGetLatestAsync();
                    OpenOrderOwnedByAnotherUser = true;
                    await FinishOpenOrderCancellationFailureAsync(
                        "A ANTT localizou o pedido em cadastramento, mas informou que a conta conectada não tem permissão para acessá-lo. " +
                        "O pedido foi aberto por outra conta e somente a conta autora pode cancelá-lo. " +
                        BuildActiveOrderOwnershipMessage(ownership));
                    return;
                }
                else if (result?.StartsWith("result_without_edit:", StringComparison.Ordinal) == true)
                {
                    var ownerName = Uri.UnescapeDataString(result["result_without_edit:".Length..]).Trim();
                    if (!string.IsNullOrWhiteSpace(ownerName))
                        _cancelUnavailableOrderOwner = SafeError.Sanitize(ownerName);
                    _cancelResultWithoutEditChecks++;
                    if (_cancelResultWithoutEditChecks >= 5)
                    {
                        var ownership = await _activeOrderOwnershipService.TryGetLatestAsync();
                        OpenOrderOwnedByAnotherUser = true;
                        var ownershipMessage = string.IsNullOrWhiteSpace(_cancelUnavailableOrderOwner)
                            ? BuildActiveOrderOwnershipMessage(ownership)
                            : "Solicitante informado pela ANTT: " + _cancelUnavailableOrderOwner + ".";
                        await FinishOpenOrderCancellationFailureAsync(
                            "O pedido em cadastramento foi encontrado, mas a ANTT não liberou a ação Editar para a conta conectada. " +
                            "Isso indica que o pedido foi aberto por outra conta e somente a conta autora pode cancelá-lo. " +
                            ownershipMessage);
                        return;
                    }

                    _cancelSearchSubmitted = false;
                    ReportStatus(
                        $"O resultado ainda não liberou a ação Editar. Repetindo a consulta ({_cancelResultWithoutEditChecks}/5).",
                        OperationStatus.Information);
                }
                else if (result == "target_order_missing")
                {
                    _cancelTargetMissingChecks++;
                    if (_cancelTargetMissingChecks >= AlterationOrderLookupChecks)
                    {
                        var ownership = await _activeOrderOwnershipService.TryGetLatestAsync();
                        await FinishOpenOrderCancellationFailureAsync(
                            "A ANTT informou que existe um pedido de Alteração de Dados em andamento, " +
                            "mas ele não apareceu na consulta de pedidos Em Cadastramento da conta gov.br conectada. " +
                            "Nenhum pedido foi cancelado. Ele pode pertencer a outra conta. " +
                            BuildActiveOrderOwnershipMessage(ownership));
                        return;
                    }
                    ReportStatus("Procurando o pedido de Alteração de Dados da conta atual " +
                        $"({_cancelTargetMissingChecks}/{AlterationOrderLookupChecks}).", OperationStatus.Information);
                }
                else if (result == "unexpected_order_type")
                {
                    await FinishOpenOrderCancellationFailureAsync(
                        "O pedido aberto pela consulta não foi confirmado como Alteração de Dados da Coopertral. " +
                        "O cancelamento foi interrompido para não afetar outro pedido.");
                    return;
                }
                else if (result == "waiting_cancellation_confirmation" &&
                         !_cancelNavigationStatusReported)
                {
                    _cancelNavigationStatusReported = true;
                    ReportStatus(
                        "A ANTT saiu da tela do pedido. Aguardando confirmação explícita do cancelamento " +
                        "antes de abrir um novo pedido de placas.",
                        OperationStatus.Information);
                }
                else if (result == "cancel_button_visible" &&
                         _cancelButtonAttempts >= StandardActionAttempts &&
                         DateTime.UtcNow - _lastCancelButtonClickUtc >= StandardActionRetryInterval)
                {
                    await FinishOpenOrderCancellationFailureAsync(
                        $"O botão Cancelar Pedido permaneceu sem abrir a confirmação após {StandardActionAttempts} tentativas. O pedido não foi cancelado.");
                    return;
                }
                else if (result == "confirmation_visible" &&
                         _cancelConfirmationAttempts >= StandardActionAttempts &&
                         DateTime.UtcNow - _lastCancelConfirmationClickUtc >= StandardActionRetryInterval)
                {
                    await FinishOpenOrderCancellationFailureAsync(
                        $"A confirmação permaneceu aberta após {StandardActionAttempts} tentativas automáticas no botão Sim. O pedido não foi cancelado.");
                    return;
                }
                else if (result == "situation_missing")
                {
                    await FinishOpenOrderCancellationFailureAsync(
                        "A opção Em Cadastramento não foi encontrada no filtro Situação do Pedido. A tela da ANTT pode ter mudado e o pedido não foi cancelado.");
                    return;
                }
                else if (result == "confirmation_button_missing")
                {
                    await FinishOpenOrderCancellationFailureAsync(
                        "A confirmação de cancelamento apareceu, mas o botão Sim não foi reconhecido. O pedido não foi cancelado.");
                    return;
                }
                else if (result?.StartsWith("error:", StringComparison.Ordinal) == true)
                {
                    await FinishOpenOrderCancellationFailureAsync(
                        "A ANTT recusou o cancelamento: " + result[6..]);
                    return;
                }

                if (result is null && attempt is 8 or 20 or 40)
                {
                    ReportStatus("O portal não respondeu. Mantendo a etapa e tentando novamente.");
                }

                await Task.Delay(StandardPortalPollDelayMs);
            }

            await FinishOpenOrderCancellationFailureAsync(
                _cancelOnlyAlterationOrder && _cancelConfirmationAttempts > 0
                    ? "A ANTT não confirmou o resultado do cancelamento do pedido de Alteração de Dados. " +
                      "O aplicativo não abriu outro pedido de placas; confira Acompanhamento de Pedidos."
                    : "A ANTT não concluiu a consulta ou o cancelamento no tempo esperado. O pedido não foi cancelado.");
        }
        finally
        {
            _cancelOpenOrderStarted = false;
            SetBusy(false);
            _automationGate.Release();
        }
    }

    private async Task FinishOpenOrderCancellationFailureAsync(string message)
    {
        OpenOrderCancellationFailureMessage = message;
        ReportStatus(
            message,
            OperationStatus.Error,
            addToHistory: true);
        await Task.Delay(250);
        Close();
    }

    private async void PrepareButton_Click(object sender, RoutedEventArgs e)
    {
        if (_mappingMode || !_browserReady || _currentIndex >= _vehicles.Count)
        {
            return;
        }

        _automationPaused = false;
        SetBusy(true);
        try
        {
            var vehicle = _vehicles[_currentIndex];
            if (!IsOnRntrcPortal())
            {
                ReportStatus("Conclua o login e volte ao gerenciamento de frota antes de preparar o veículo.");
                return;
            }

            var completed = await ProcessVehicleAutomaticallyAsync(vehicle);
            if (completed)
            {
                AddCompletedVehicle(vehicle);
                _currentIndex++;
                UpdateVehicleCard();
                if (_currentIndex >= _vehicles.Count)
                {
                    _batchItemsCompleted = true;
                    await ConfirmAndFinalizeAutomaticallyAsync();
                }
            }
        }
        catch (Exception ex)
        {
            ReportStatus("Não foi possível preparar o veículo: " + ex.Message, OperationStatus.Error, CurrentVehicle, addToHistory: true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task<bool> WaitForPortalIdleAsync(int maximumAttempts = 80)
    {
        for (var attempt = 0; attempt < maximumAttempts; attempt++)
        {
            var state = await ExecuteStringScriptAsync("""
                (() => {
                      const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                  if (document.readyState === 'loading') return 'busy';
                  if (window.jQuery && window.jQuery.active > 0) return 'busy';
                  const busySelectors = [
                    '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                    '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                    '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                  ];
                  const busy = busySelectors.some(selector =>
                    [...document.querySelectorAll(selector)].some(visible));
                  return busy ? 'busy' : 'idle';
                })()
                """);
            if (state == "idle")
            {
                return true;
            }

            await Task.Delay(250);
        }

        return false;
    }

    private async Task<bool> WaitForPortalIdleWithRetriesAsync(
        RntrcVehicleOperation vehicle,
        string stepDescription,
        int retryCount = 4,
        int maximumAttemptsPerTry = 32)
    {
        for (var retry = 1; retry <= retryCount; retry++)
        {
            try
            {
                if (await WaitForPortalIdleAsync(maximumAttemptsPerTry))
                {
                    return true;
                }
            }
            catch
            {
                // A navegação do portal pode invalidar momentaneamente o documento do WebView.
            }

            if (retry < retryCount)
            {
                ReportStatus(
                    $"{stepDescription} ainda não terminou. Nova tentativa {retry + 1} de {retryCount}.",
                    OperationStatus.Information,
                    vehicle);
                await Task.Delay(750);
            }
        }

        return false;
    }

    private async Task<bool> TrySetVehiclePageSize100Async(
        RntrcVehicleOperation vehicle)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            string? result;

            try
            {
                result = await ExecuteStringScriptAsync("""
                (() => {
                  if (!location.pathname.toUpperCase().startsWith('/TRANSPORTADOR/PEDIDO/'))
                    return 'wrong_page';
                  if (document.readyState === 'loading' ||
                      (window.jQuery && window.jQuery.active > 0))
                    return 'waiting';
                  const normalize = value => String(value || '').normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                  const table = document.querySelector('#veiculoPedidoLista') ||
                    [...document.querySelectorAll('table')].find(candidate => {
                      const headers = [...candidate.querySelectorAll('thead th, tr:first-child th')]
                        .map(cell => normalize(cell.textContent));
                      return headers.some(header => header.includes('PLACA')) &&
                        headers.some(header => header.includes('RENAVAM'));
                    });
                  const select = document.querySelector('select#PageSelect[name="PageCount"]') ||
                    [...document.querySelectorAll('select')].find(candidate => {
                      const hasHundred = [...candidate.options].some(option =>
                        String(option.value || '').trim() === '100' ||
                        String(option.textContent || '').trim() === '100');
                      const context = normalize(candidate.closest('.row, .form-group, div')?.innerText);
                      return hasHundred && (context.includes('REGISTRO') || table);
                    });

                  if (!select || !table)
                    return 'missing_grid';

                  const option100 = [...select.options].find(option =>
                    String(option.value || '').trim() === '100' ||
                    String(option.textContent || '').trim() === '100');

                  if (!option100)
                    return 'missing_100';

                  if (String(select.value || '').trim() ===
                      String(option100.value || '').trim())
                  {
                    return 'ready';
                  }

                  // A URL dos links da grade é um endpoint parcial (GetLista).
                  // Deixe o próprio portal tratar o change do seletor.
                  select.value = option100.value;
                  option100.selected = true;
                  select.dispatchEvent(new Event('change', { bubbles: true }));
                  return 'changed';
                })()
                """);
            }
            catch
            {
                result = null;
            }

            if (result == "ready")
            {
                ReportStatus(
                    "Grade confirmada com 100 veículos por página.",
                    OperationStatus.Information,
                    vehicle);

                return true;
            }

            if (result == "wrong_page")
            {
                ReportStatus(
                    "A ANTT saiu da tela do pedido durante a paginação. Restaurando a página autenticada do pedido.",
                    OperationStatus.Information,
                    vehicle);
                await RecoverVehicleScreenAsync(vehicle);
                return false;
            }

            if (result == "changed")
            {
                ReportStatus(
                    "Solicitando 100 veículos por página pelo seletor da ANTT.",
                    OperationStatus.Information,
                    vehicle);
                await Task.Delay(600);
                await WaitForPortalIdleWithRetriesAsync(
                    vehicle,
                    "A atualização da grade de veículos",
                    retryCount: 3,
                    maximumAttemptsPerTry: 32);
                if (!IsOnVehicleOrderPage())
                {
                    ReportStatus(
                        "A ANTT abriu uma página inesperada durante a paginação. Recarregando o pedido e mantendo a paginação atual.",
                        OperationStatus.Information,
                        vehicle);
                    await RecoverVehicleScreenAsync(vehicle);
                    return false;
                }
            }
            else
            {
                if (result == "missing_grid" && attempt == 0)
                    ReportStatus("Aguardando a grade de veículos aparecer antes de alterar a paginação.",
                        OperationStatus.Information, vehicle);
                await Task.Delay(400);
            }
        }

        ReportStatus(
            "Não foi possível alterar a grade para 100 veículos por página. " +
            "A operação continuará usando a paginação atual da ANTT.",
            OperationStatus.Information,
            vehicle);

        return false;
    }

    private async Task<bool> PrepareInclusionAsync(RntrcVehicleOperation vehicle)
    {
        _lastPortalErrorMessage = null;
        _lastPortalErrorAtUtc = DateTime.MinValue;
        if (!IsOnVehicleOrderPage() && !await RecoverVehicleScreenAsync(vehicle))
            return false;

        var plate = JsonSerializer.Serialize(
            FormatPlateForAntt(vehicle.Plate));

        var renavam = JsonSerializer.Serialize(vehicle.Renavam);
        var openAttempts = 0;
        var verificationAttempts = 0;
        var lastOpenClickUtc = DateTime.MinValue;
        var lastVerificationClickUtc = DateTime.MinValue;

        for (var poll = 0; poll < StandardPortalPollAttempts; poll++)
        {
            var allowOpenClick = openAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastOpenClickUtc >= StandardActionRetryInterval;
            var allowVerificationClick = verificationAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastVerificationClickUtc >= StandardActionRetryInterval;
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                    (() => {
                      const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                      const normalizeText = value => (value || '').replace(/\s+/g, ' ').trim();
                      const normalize = value => normalizeText(value).normalize('NFD')
                        .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                      const controlText = element => normalize([
                        element?.innerText,
                        element?.textContent,
                        element?.value,
                        element?.title,
                        element?.getAttribute('aria-label')
                      ].filter(Boolean).join(' '));
                      const expectedPlate = normalize({{plate}});
                      const expectedRenavam = normalize({{renavam}});
                      const notices = [...document.querySelectorAll(
                        '.alert, .toast, [role="alert"], .validation-summary-errors, .field-validation-error, .text-danger')]
                        .filter(visible);
                      const error = notices.find(element => {
                        const text = normalize(element.innerText || element.textContent);
                        const errorStyle = element.matches(
                          '.alert-danger, .toast-error, .toast-danger, .validation-summary-errors, .field-validation-error, .text-danger');
                        return text && (errorStyle ||
                          /(ERRO|FALHA|INVALID|JACADASTRAD|DUPLICAD|NAOLOCALIZAD|RECUSAD|BLOQUEAD|INCONSIST|IMPOSSIVEL|NAOPERMITID)/.test(text));
                      });
                      if (error) return 'error:' + normalizeText(error.innerText || error.textContent).slice(0, 500);

                      const dialogs = [...document.querySelectorAll(
                        '.modal, .swal2-container, [role="dialog"], .bootbox, .jconfirm')].filter(visible);
                      const transferDialog = dialogs.find(element => {
                        const text = normalize(element.innerText || element.textContent);
                        return text.includes('MOVIMENTACAODEFROTA') ||
                          text.includes('PERTENCEAOTRANSPORTADORCOMCPFCNPJ') ||
                          text.includes('OUTROTRANSPORTADOR');
                      });
                      if (transferDialog) return 'verification_complete';

                      const busySelectors = [
                        '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                        '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                        '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                      ];
                      const pageBusy = document.readyState === 'loading' ||
                        (window.jQuery && window.jQuery.active > 0) ||
                        busySelectors.some(selector =>
                          [...document.querySelectorAll(selector)].some(visible));
                      if (pageBusy) return 'loading';

                      const identifiedModal = document.querySelector('#manterVeiculoModal');
                      const vehicleDialog = dialogs.find(element =>
                        normalize(element.innerText || element.textContent).includes('DADOSDOVEICULO'));
                      const modal = visible(identifiedModal) ? identifiedModal : vehicleDialog;
                      const fieldIdentity = input => normalize([
                        input.id,
                        input.name,
                        input.getAttribute('aria-label'),
                        input.closest('.form-group')?.querySelector('label')?.innerText
                      ].join(' '));
                      const visibleInputs = modal
                        ? [...modal.querySelectorAll('input')].filter(visible)
                        : [];
                      const placa = visibleInputs.find(input => fieldIdentity(input).includes('PLACA'));
                      if (!modal || !placa) {
                        if (vehicleDialog) return 'form_loading';
                        const add = [...document.querySelectorAll(
                          'button, a, input[type="button"], input[type="submit"], [role="button"]')]
                          .find(element => visible(element) &&
                            controlText(element).includes('ADICIONARVEICULO'));
                        if (!add || add.disabled || add.getAttribute('aria-disabled') === 'true') {
                          return 'waiting_page';
                        }
                        if (!{{(allowOpenClick ? "true" : "false")}}) return 'open_button_visible';
                        add.scrollIntoView({ block: 'center', inline: 'center', behavior: 'auto' });
                        add.click();
                        return 'open_clicked';
                      }

                      const renavam = visibleInputs.find(input => fieldIdentity(input).includes('RENAVAM'));
                      const verificar = [...modal.querySelectorAll('button, input[type="button"], input[type="submit"]')]
                        .find(element => visible(element) &&
                          (element.id === 'verificar' || normalize(element.innerText || element.value) === 'VERIFICAR'));
                      const owner = modal.querySelector('#PossuidorVeiculo1');
                      const save = [...modal.querySelectorAll('button')]
                        .find(element => visible(element) && normalize(element.innerText) === 'SALVAR');
                      if (!renavam || !verificar || verificar.disabled) return 'form_loading';
                      const identityMatches =
                        normalize(placa.value) === expectedPlate &&
                        normalize(renavam.value) === expectedRenavam;
                      const chassi = modal.querySelector('#Chassi');
                      const year = modal.querySelector('#AnoFabricacao');
                      const returnedDataPresent =
                        normalize(chassi?.value).length >= 5 ||
                        /^\d{4}$/.test(normalize(year?.value));
                      const verifiedControlsEnabled =
                        (visible(owner) && !owner.disabled) ||
                        (save && !save.disabled);
                      if (identityMatches && returnedDataPresent && verifiedControlsEnabled) {
                        return 'verification_complete';
                      }
                      if (!{{(allowVerificationClick ? "true" : "false")}}) return 'verify_button_visible';

                      const setValue = (input, value) => {
                        const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
                        setter.call(input, value);
                        input.dispatchEvent(new Event('input', { bubbles: true }));
                        input.dispatchEvent(new Event('change', { bubbles: true }));
                      };
                      setValue(placa, {{plate}});
                      setValue(renavam, {{renavam}});
                      if (normalize(placa.value) !== expectedPlate ||
                          normalize(renavam.value) !== expectedRenavam) {
                        return 'fill_pending';
                      }
                      verificar.click();
                      return 'verify_clicked';
                    })()
                    """);
            }
            catch
            {
                result = null;
            }

            if (result == "verification_complete")
            {
                return await WaitForInclusionVerificationAsync(vehicle);
            }

            if (result == "open_clicked")
            {
                openAttempts++;
                lastOpenClickUtc = DateTime.UtcNow;
                ReportStatus(
                    openAttempts == 1
                        ? "Abrindo o formulário Dados do Veículo."
                        : $"O formulário não abriu; repetindo Adicionar Veículo ({openAttempts}/{StandardActionAttempts}).",
                    OperationStatus.Information,
                    vehicle);
            }
            else if (result == "verify_clicked")
            {
                verificationAttempts++;
                lastVerificationClickUtc = DateTime.UtcNow;
                ReportStatus(
                    verificationAttempts == 1
                        ? "Placa e RENAVAM enviados ao verificador oficial. Aguardando a resposta da ANTT."
                        : $"A verificação não avançou; repetindo Verificar ({verificationAttempts}/{StandardActionAttempts}).",
                    OperationStatus.Information,
                    vehicle,
                    addToHistory: verificationAttempts == 1);
            }
            else if (result?.StartsWith("error:", StringComparison.Ordinal) == true)
            {
                HandleInclusionPortalError(vehicle, result[6..].TrimStart('×', ' '));
                return false;
            }

            if (result == "open_button_visible" && openAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastOpenClickUtc >= StandardActionRetryInterval)
            {
                ReportStatus(
                    $"O formulário Dados do Veículo não abriu após {StandardActionAttempts} tentativas.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result == "verify_button_visible" && verificationAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastVerificationClickUtc >= StandardActionRetryInterval)
            {
                ReportStatus(
                    $"A ANTT não iniciou a verificação após {StandardActionAttempts} tentativas no botão Verificar.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result is null && poll is 10 or 30 or 60)
            {
                ReportStatus("O portal não respondeu nesta etapa. Mantendo os dados e tentando novamente.", OperationStatus.Information, vehicle);
            }

            await Task.Delay(StandardPortalPollDelayMs);
        }

        ReportStatus(
            "A ANTT não concluiu a abertura ou a verificação do veículo em 60 segundos.",
            OperationStatus.Error,
            vehicle,
            addToHistory: true);
        return false;
    }

    private async Task<bool> WaitForInclusionVerificationAsync(RntrcVehicleOperation vehicle)
    {
        var closedOrRejectedChecks = 0;
        var transferConfirmed = false;
        var transferDialogAttempts = 0;
        var transferExclusionAttempts = 0;
        var transferInclusionAttempts = 0;
        var transferMissingButtonChecks = 0;
        var lastTransferDialogClickUtc = DateTime.MinValue;
        var lastTransferExclusionClickUtc = DateTime.MinValue;
        var lastTransferInclusionClickUtc = DateTime.MinValue;
        var loadingStatusShown = false;
        var expectedPlate = JsonSerializer.Serialize(FormatPlateForAntt(vehicle.Plate));
        var expectedRenavam = JsonSerializer.Serialize(vehicle.Renavam);
        for (var attempt = 0; attempt < TransferVerificationPollAttempts; attempt++)
        {
            var transferAlreadyConfirmed = transferConfirmed ? "true" : "false";
            var allowTransferDialogClick = transferDialogAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastTransferDialogClickUtc >= StandardActionRetryInterval;
            var allowTransferExclusionClick = transferExclusionAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastTransferExclusionClickUtc >= StandardActionRetryInterval;
            var allowTransferInclusionClick = transferInclusionAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastTransferInclusionClickUtc >= TimeSpan.FromSeconds(5);
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                (() => {
                      const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                  const normalizeText = value => (value || '').replace(/\s+/g, ' ').trim();
                  const normalizeSearch = value => normalizeText(value).normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase();

                  if (document.readyState === 'loading' ||
                      (window.jQuery && window.jQuery.active > 0)) return 'loading';
                  const busySelectors = [
                    '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                    '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                    '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                  ];
                  if (busySelectors.some(selector =>
                      [...document.querySelectorAll(selector)].some(visible))) return 'loading';

                  const normalizeCode = value => normalizeSearch(value).replace(/[^A-Z0-9]/g, '');
                  const expectedPlate = normalizeCode({{expectedPlate}});
                  const expectedRenavam = normalizeCode({{expectedRenavam}});
                  const candidates = [...document.querySelectorAll([
                    '.alert', '.toast', '[role="alert"]', '.validation-summary-errors',
                    '.field-validation-error', '.text-danger', '.alert-error',
                    '.notification-error', '.notify-error', '.error-message'
                  ].join(','))];
                  const error = candidates.find(element => {
                    if (!visible(element)) return false;
                    const message = normalizeText(element.innerText || element.textContent);
                    const normalized = normalizeSearch(message);
                    const errorStyle = element.matches([
                      '.alert-danger', '.validation-summary-errors', '.field-validation-error',
                      '.text-danger', '.toast-error', '.toast-danger', '.alert-error',
                      '.notification-error', '.notify-error', '.error-message'
                    ].join(','));
                    return message && (errorStyle ||
                      /(ERRO|FALHA|INVALID|JA CADASTRAD|DUPLICAD|OBRIGATOR|NAO LOCALIZAD|RECUSAD|BLOQUEAD|INCONSIST|IMPOSSIVEL|INDISPONIVEL|NAO PERMITID|DIVERG)/.test(normalized));
                  });
                  const success = candidates.find(element => {
                    if (!visible(element)) return false;
                    const message = normalizeCode(element.innerText || element.textContent);
                    return message.includes('REGISTROINCLUIDOCOMSUCESSO') ||
                      (message.includes('INCLUID') && message.includes('SUCESSO'));
                  });
                  const dialogs = [...document.querySelectorAll(
                    '.modal, .swal2-container, [role="dialog"], .bootbox, .jconfirm, .alert-warning')]
                    .filter(visible);
                  const transferDialog = dialogs.find(element => {
                    const text = normalizeCode(element.innerText || element.textContent);
                    const mentionsOtherCarrier =
                      text.includes('OUTROTRANSPORTADOR') ||
                      text.includes('OUTRORNTRC') ||
                      text.includes('VINCULADOAOUTR') ||
                      text.includes('PERTENCEAOUTR') ||
                      text.includes('PERTENCEAOTRANSPORTADORCOMCPFCNPJ');
                    const isMappedFleetMovement =
                      text.includes('MOVIMENTACAODEFROTA') &&
                      text.includes('DESEJAEXCLUIROVEICULO') &&
                      text.includes('INCLUILONASUAFROTADEVEICULOS');
                    const hasYesButton = [...element.querySelectorAll(
                      'button, input[type="submit"], input[type="button"]')]
                      .some(button => visible(button) &&
                        normalizeCode(button.innerText || button.value) === 'SIM');
                    return (mentionsOtherCarrier || isMappedFleetMovement) && hasYesButton;
                  });
                  if (transferDialog) {
                    if (!{{(allowTransferDialogClick ? "true" : "false")}}) return 'transfer_dialog_visible';
                    const confirm = [...transferDialog.querySelectorAll(
                      'button, input[type="submit"], input[type="button"]')]
                      .find(element => visible(element) && !element.disabled &&
                        normalizeCode(element.innerText || element.value) === 'SIM');
                    if (!confirm) {
                      return 'transfer_confirmation_missing:' +
                        normalizeText(transferDialog.innerText || transferDialog.textContent).slice(0, 500);
                    }
                    confirm.click();
                    return 'transfer_clicked';
                  }

                  const mappedMovementDialog = dialogs.find(element => {
                    const text = normalizeCode(element.innerText || element.textContent);
                    return text.includes('PEDIDODEMOVIMENTACAODEFROTA') ||
                      text.includes('CONFIRMAREXCLUSAO') ||
                      text.includes('CONFIRMARINCLUSAO');
                  });
                  // A ANTT pode manter o modal e o botão abertos mesmo depois de gravar
                  // a movimentação. O sucesso precisa prevalecer sobre avisos residuais
                  // e impedir um segundo clique que duplicaria a mesma placa no pedido.
                  if ({{transferAlreadyConfirmed}} && success) return 'transfer_success';
                  if (error) return 'error:' + normalizeText(error.innerText || error.textContent).slice(0, 500);
                  if (!{{transferAlreadyConfirmed}} && mappedMovementDialog) {
                    return 'transfer_stage_detected';
                  }

                  if ({{transferAlreadyConfirmed}}) {
                    const movementDialog = mappedMovementDialog;
                    // O portal deixa classes "active" antigas em painéis internos ocultos.
                    // Usamos o modal inteiro e filtramos cada controle pela visibilidade real.
                    const movementScope = movementDialog;
                    const movementText = normalizeCode(
                      movementScope?.innerText || movementScope?.textContent);
                    const movementIdentityMatches =
                      movementText.includes(expectedPlate) &&
                      movementText.includes(expectedRenavam);
                    const controlCode = element => normalizeCode([
                      element?.innerText,
                      element?.textContent,
                      element?.value,
                      element?.title,
                      element?.getAttribute('aria-label')
                    ].filter(Boolean).join(' '));
                    const actionButtons = [...(movementScope?.querySelectorAll(
                      'button, input[type="submit"], input[type="button"], [role="button"]') || [])]
                      .filter(element => visible(element) && !element.disabled)
                      .map(element => ({
                        element,
                        text: controlCode(element)
                      }));

                    const table = document.querySelector('#veiculoPedidoLista');
                    if (table) {
                      let headerCells = [...table.querySelectorAll('thead th')];
                      if (!headerCells.length) {
                        const firstRow = table.querySelector('tr');
                        headerCells = firstRow ? [...firstRow.querySelectorAll('th, td')] : [];
                      }
                      const headers = headerCells.map(cell => normalizeCode(cell.textContent));
                      const operationIndex = headers.findIndex(header => header === 'OPERACAO');
                      const plateIndex = headers.findIndex(header => header === 'PLACA');
                      const renavamIndex = headers.findIndex(header => header === 'RENAVAM');
                      if (plateIndex >= 0 && renavamIndex >= 0) {
                        const recorded = [...table.querySelectorAll('tbody tr, tr')]
                          .filter((row, index, all) => row.querySelector('td') && all.indexOf(row) === index)
                          .some(row => {
                            const cells = [...row.querySelectorAll('td')];
                            const operation = operationIndex >= 0
                              ? normalizeCode(cells[operationIndex]?.textContent)
                              : '';
                            return (!operation || operation === 'INCLUSAO') &&
                              normalizeCode(cells[plateIndex]?.textContent) === expectedPlate &&
                              normalizeCode(cells[renavamIndex]?.textContent) === expectedRenavam;
                          });
                        if (recorded) return 'transfer_success';
                      }
                    }

                    const confirmExclusion = actionButtons.find(item =>
                      item.text.includes('CONFIRMAREXCLUSAO'));
                    if (confirmExclusion) {
                      if (!movementIdentityMatches) {
                        return 'transfer_vehicle_loading';
                      }
                      if (!{{(allowTransferExclusionClick ? "true" : "false")}}) {
                        return 'transfer_exclusion_visible';
                      }
                      confirmExclusion.element.click();
                      return 'transfer_exclusion_clicked';
                    }

                    const confirmInclusion = actionButtons.find(item =>
                      item.text.includes('CONFIRMARINCLUSAO'));
                    if (confirmInclusion) {
                      const fieldIdentity = input => normalizeCode([
                        input.id,
                        input.name,
                        input.getAttribute('aria-label'),
                        input.closest('.form-group')?.querySelector('label')?.innerText
                      ].filter(Boolean).join(' '));
                      const movementInputs = [...movementScope.querySelectorAll('input')]
                        .filter(visible);
                      const movementPlate = movementInputs.find(input =>
                        fieldIdentity(input).includes('PLACA'));
                      const movementRenavam = movementInputs.find(input =>
                        fieldIdentity(input).includes('RENAVAM'));
                      const identityLoaded = movementPlate && movementRenavam;
                      if (identityLoaded &&
                          (normalizeCode(movementPlate.value) !== expectedPlate ||
                           normalizeCode(movementRenavam.value) !== expectedRenavam)) {
                        return 'transfer_vehicle_loading';
                      }
                      if (!identityLoaded && !movementIdentityMatches) {
                        return 'transfer_vehicle_loading';
                      }
                      if (!{{(allowTransferInclusionClick ? "true" : "false")}}) {
                        return 'transfer_inclusion_visible';
                      }
                      confirmInclusion.element.click();
                      return 'transfer_inclusion_clicked';
                    }

                    return movementDialog ? 'transfer_waiting' : 'transfer_commit_waiting';
                  }

                  const modal = dialogs.find(element =>
                    normalizeCode(element.innerText || element.textContent).includes('DADOSDOVEICULO')) ||
                    [...document.querySelectorAll('#manterVeiculoModal')].find(visible);
                  if (!visible(modal)) return 'modal_closed';
                  const plateInput = modal.querySelector('#Placa');
                  const renavamInput = modal.querySelector('#Renavam');
                  const identityMatches =
                    normalizeCode(plateInput?.value) === expectedPlate &&
                    normalizeCode(renavamInput?.value) === expectedRenavam;
                  const chassi = modal.querySelector('#Chassi');
                  const year = modal.querySelector('#AnoFabricacao');
                  const cooperativeOwner = modal.querySelector('#PossuidorVeiculo1');
                  const save = [...modal.querySelectorAll('button')]
                    .find(button => visible(button) && normalizeCode(button.textContent) === 'SALVAR');
                  const returnedDataPresent =
                    normalizeCode(chassi?.value).length >= 5 ||
                    /^\d{4}$/.test(normalizeCode(year?.value));
                  const verifiedControlsEnabled =
                    (visible(cooperativeOwner) && !cooperativeOwner.disabled) ||
                    (save && !save.disabled);
                  const vehicleDataReady =
                    identityMatches && returnedDataPresent && verifiedControlsEnabled;
                  if (!vehicleDataReady) {
                    const plate = plateInput?.value || '';
                    const renavam = renavamInput?.value || '';
                    if (!plate && !renavam) return 'rejected';
                    return 'waiting';
                  }
                  if (visible(cooperativeOwner) && !cooperativeOwner.disabled &&
                      !cooperativeOwner.checked) {
                    cooperativeOwner.click();
                    return 'cooperative_owner_selected';
                  }
                  if (save && !save.disabled) return 'ready';
                  return 'waiting';
                })()
                """);
            }
            catch
            {
                result = null;
            }

            if (result == "ready")
            {
                return true;
            }

            if (result == "cooperative_owner_selected")
            {
                ReportStatus(
                    "Dados do veículo carregados. Marcando Cooperado como possuidor antes de salvar.",
                    OperationStatus.Information,
                    vehicle);
                await WaitForPortalIdleAsync(160);
                await Task.Delay(250);
                continue;
            }

            if (result == "transfer_stage_detected")
            {
                transferConfirmed = true;
                closedOrRejectedChecks = 0;
                ReportStatus(
                    "A ANTT já avançou para o pedido de movimentação. Retomando a sequência pela etapa exibida.",
                    OperationStatus.Information,
                    vehicle);
                await Task.Delay(StandardPortalPollDelayMs);
                continue;
            }

            if (result == "transfer_clicked")
            {
                transferDialogAttempts++;
                lastTransferDialogClickUtc = DateTime.UtcNow;
                transferConfirmed = true;
                closedOrRejectedChecks = 0;
                ReportStatus(
                    transferDialogAttempts == 1
                        ? "A placa pertence a outro transportador. O aviso foi confirmado; aguardando a etapa Confirmar Exclusão."
                        : $"O aviso permaneceu aberto; repetindo Sim ({transferDialogAttempts}/{StandardActionAttempts}).",
                    OperationStatus.Information,
                    vehicle,
                    addToHistory: transferDialogAttempts == 1);
                await Task.Delay(StandardPortalPollDelayMs);
                continue;
            }

            if (result == "transfer_exclusion_clicked")
            {
                transferExclusionAttempts++;
                lastTransferExclusionClickUtc = DateTime.UtcNow;
                closedOrRejectedChecks = 0;
                ReportStatus(
                    transferExclusionAttempts == 1
                        ? "Confirmar Exclusão acionado. Aguardando a ANTT liberar a etapa Confirmar Inclusão."
                        : $"A etapa de exclusão não avançou; repetindo Confirmar Exclusão ({transferExclusionAttempts}/{StandardActionAttempts}).",
                    OperationStatus.Information,
                    vehicle);
                await Task.Delay(StandardPortalPollDelayMs);
                continue;
            }

            if (result == "transfer_inclusion_clicked")
            {
                transferInclusionAttempts++;
                lastTransferInclusionClickUtc = DateTime.UtcNow;
                closedOrRejectedChecks = 0;
                ReportStatus(
                    transferInclusionAttempts == 1
                        ? "Confirmar Inclusão acionado. Aguardando a mensagem de sucesso da ANTT."
                        : $"A etapa de inclusão não avançou; repetindo Confirmar Inclusão ({transferInclusionAttempts}/{StandardActionAttempts}).",
                    OperationStatus.Information,
                    vehicle);
                await Task.Delay(StandardPortalPollDelayMs);
                continue;
            }

            if (result == "transfer_success")
            {
                _completedTransfers.Add(GetVehicleKey(vehicle));
                return true;
            }

            if (result is "loading" or "transfer_waiting" or "transfer_commit_waiting" or "transfer_vehicle_loading")
            {
                closedOrRejectedChecks = 0;
                if (!loadingStatusShown)
                {
                    loadingStatusShown = true;
                    ReportStatus(
                        transferConfirmed
                            ? "Aguardando a ANTT concluir a retirada do vínculo anterior e recarregar os dados do veículo."
                            : "Aguardando a ANTT concluir o carregamento dos dados do veículo.",
                        OperationStatus.Information,
                        vehicle);
                }
                else if (result == "transfer_vehicle_loading" && attempt is 20 or 40)
                {
                    ReportStatus(
                        "A etapa de inclusão da movimentação ainda está carregando os dados da placa e do RENAVAM. Aguardando antes de confirmar.",
                        OperationStatus.Information,
                        vehicle);
                }
                else if (attempt is 59 or 119 or 179)
                {
                    ReportStatus(
                        $"A ANTT ainda está processando a movimentação. Aguardando sem atualizar para não interromper a operação " +
                        $"({(attempt + 1) / 2}s de aproximadamente 120s).",
                        OperationStatus.Information,
                        vehicle);
                }
                await Task.Delay(StandardPortalPollDelayMs);
                continue;
            }

            if (result?.StartsWith("transfer_confirmation_missing:", StringComparison.Ordinal) == true)
            {
                transferMissingButtonChecks++;
                if (transferMissingButtonChecks < 10)
                {
                    await Task.Delay(StandardPortalPollDelayMs);
                    continue;
                }

                ReportStatus(
                    "A ANTT informou que a placa pertence a outro transportador, mas o botão de confirmação não foi reconhecido. Aviso: " +
                    result["transfer_confirmation_missing:".Length..],
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            transferMissingButtonChecks = 0;

            if (result?.StartsWith("error:", StringComparison.Ordinal) == true)
            {
                var portalMessage = result[6..].TrimStart('×', ' ');
                HandleInclusionPortalError(vehicle, portalMessage);
                return false;
            }

            if (result is "rejected" or "modal_closed")
            {
                closedOrRejectedChecks++;
                if (closedOrRejectedChecks < 40)
                {
                    await Task.Delay(StandardPortalPollDelayMs);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(_lastPortalErrorMessage) &&
                    DateTime.UtcNow - _lastPortalErrorAtUtc < TimeSpan.FromSeconds(8))
                {
                    HandleInclusionPortalError(vehicle, _lastPortalErrorMessage);
                    return false;
                }

                ReportStatus(
                    "A ANTT interrompeu a verificação ou fechou o formulário sem liberar o salvamento. Confira o aviso vermelho exibido no topo da página.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            closedOrRejectedChecks = 0;

            if (result == "transfer_dialog_visible" &&
                transferDialogAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastTransferDialogClickUtc >= StandardActionRetryInterval)
            {
                ReportStatus(
                    $"O aviso de movimentação permaneceu aberto após {StandardActionAttempts} tentativas no botão Sim.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result == "transfer_exclusion_visible" &&
                transferExclusionAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastTransferExclusionClickUtc >= StandardActionRetryInterval)
            {
                ReportStatus(
                    $"A transferência não avançou após {StandardActionAttempts} tentativas em Confirmar Exclusão.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result == "transfer_inclusion_visible" &&
                transferInclusionAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastTransferInclusionClickUtc >= StandardActionRetryInterval)
            {
                ReportStatus(
                    $"A transferência não avançou após {StandardActionAttempts} tentativas em Confirmar Inclusão.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result is null && attempt is 10 or 30 or 60)
            {
                ReportStatus("O portal não respondeu durante a movimentação. Mantendo a etapa e tentando novamente.", OperationStatus.Information, vehicle);
            }

            await Task.Delay(StandardPortalPollDelayMs);
        }

        if (await IsVehicleOperationRecordedAsync(vehicle))
        {
            _completedTransfers.Add(GetVehicleKey(vehicle));
            ReportStatus(
                "A movimentação demorou para responder, mas a inclusão já aparece registrada na lista do pedido.",
                OperationStatus.Information,
                vehicle);
            return true;
        }

        ReportStatus(
            "A ANTT não concluiu a movimentação após aproximadamente 2 minutos. " +
            "A página do pedido será atualizada e esta placa voltará para a fila de tentativas.",
            OperationStatus.Error,
            vehicle,
            addToHistory: true);
        return false;
    }

    private void HandleInclusionPortalError(RntrcVehicleOperation vehicle, string portalMessage)
    {
        if (IsAlreadyRegisteredMessage(portalMessage))
        {
            _handledBusinessRejections.Add(GetVehicleKey(vehicle));
            ReportStatus(
                "Placa já incluída na frota da Coopertral. ANTT: " + portalMessage,
                OperationStatus.Error,
                vehicle,
                addToHistory: ShouldAddPortalMessage(vehicle, portalMessage));
            return;
        }

        ReportStatus(
            "ANTT: " + portalMessage,
            OperationStatus.Error,
            vehicle,
            addToHistory: ShouldAddPortalMessage(vehicle, portalMessage));
    }

    private static bool IsAlreadyRegisteredMessage(string message) =>
        NormalizePortalText(message).Contains("JA CADASTRAD", StringComparison.Ordinal);

    private static string NormalizePortalText(string value)
    {
        var decomposed = (value ?? string.Empty).Normalize(NormalizationForm.FormD);
        var withoutDiacritics = string.Concat(decomposed.Where(character =>
            System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) !=
            System.Globalization.UnicodeCategory.NonSpacingMark));
        return withoutDiacritics.ToUpperInvariant();
    }

    private static string GetVehicleKey(RntrcVehicleOperation vehicle) =>
        $"{vehicle.OperationType}|{vehicle.Plate}|{vehicle.Renavam}";

    private bool ShouldAddPortalMessage(RntrcVehicleOperation? vehicle, string message) =>
        _reportedPortalMessages.Add($"{vehicle?.Plate ?? "PORTAL"}|{message}");

    private static string FormatPlateForAntt(string plate)
    {
        var normalized = string.Concat(plate.Where(char.IsLetterOrDigit)).ToUpperInvariant();
        return normalized.Length == 7 ? normalized.Insert(3, "-") : normalized;
    }

    private async Task<bool> PrepareExclusionAsync(RntrcVehicleOperation vehicle)
    {
        var plate = JsonSerializer.Serialize(vehicle.Plate);
        var renavam = JsonSerializer.Serialize(vehicle.Renavam);

        if (!IsOnVehicleOrderPage() && !await RecoverVehicleScreenAsync(vehicle))
            return false;
        await TrySetVehiclePageSize100Async(vehicle);
        if (!IsOnVehicleOrderPage() && !await RecoverVehicleScreenAsync(vehicle))
            return false;
        var returnedToFirstPage = false;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            await WaitForPortalIdleWithRetriesAsync(
                vehicle,
                "O retorno à primeira página",
                retryCount: 3,
                maximumAttemptsPerTry: 32);
            string? resetResult;
            try
            {
                resetResult = await ExecuteStringScriptAsync("""
                (() => {
                  const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                  const normalize = value => (value || '').normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                  const previous = [...document.querySelectorAll(
                    'a[href*="PageIndex="], a#Anterior, button#Anterior')]
                    .find(element => {
                      if (!visible(element) || element.disabled ||
                          element.getAttribute('aria-disabled') === 'true' ||
                          element.closest('.disabled')) return false;
                      const identity = normalize([
                        element.id,
                        element.innerText,
                        element.title,
                        element.getAttribute('aria-label'),
                        element.className
                      ].join(' '));
                      return identity.includes('ANTERIOR');
                    });
                  if (!previous) return 'first_page';
                  previous.click();
                  return 'previous_page';
                })()
                """);
            }
            catch
            {
                resetResult = null;
            }

            if (resetResult == "first_page")
            {
                returnedToFirstPage = true;
                break;
            }

            if (resetResult == "previous_page")
            {
                ReportStatus(
                    "Voltando à primeira página antes de iniciar a busca desta placa.",
                    OperationStatus.Information,
                    vehicle);
                await Task.Delay(400);
                await WaitForPortalIdleWithRetriesAsync(
                    vehicle,
                    "A página anterior da frota",
                    retryCount: 4,
                    maximumAttemptsPerTry: 32);
                continue;
            }

            ReportStatus(
                $"A ANTT não respondeu ao comando de voltar à primeira página. Repetindo ({attempt + 1}/60).",
                OperationStatus.Information,
                vehicle);
            await Task.Delay(500);
        }

        if (!returnedToFirstPage)
        {
            ReportStatus(
                "Não foi possível confirmar o retorno à primeira página da frota.",
                OperationStatus.Error,
                vehicle,
                addToHistory: true);
            return false;
        }

        var page = 0;
        var transientGridFailures = 0;
        var endOfListChecks = 0;
        while (page < 60)
        {
            if (!await WaitForPortalIdleWithRetriesAsync(
                    vehicle,
                    "A página da frota",
                    retryCount: 4,
                    maximumAttemptsPerTry: 32))
            {
                ReportStatus(
                    "A ANTT não terminou de carregar a página da frota no tempo esperado.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                (() => {
                  const normalize = value => (value || '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                  const expectedPlate = normalize({{plate}});
                  const expectedRenavam = normalize({{renavam}});
                  const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                  const table = document.querySelector('#veiculoPedidoLista') ||
                    [...document.querySelectorAll('table')].find(candidate => {
                      const candidateHeaders = [...candidate.querySelectorAll(
                        'thead th, tr:first-child th')]
                        .map(cell => normalize(cell.textContent));
                      return candidateHeaders.some(header => header.includes('PLACA')) &&
                        candidateHeaders.some(header => header.includes('RENAVAM'));
                    });
                  if (!table) return 'missing_grid';
                  let headerCells = [...table.querySelectorAll('thead th')];
                  if (!headerCells.length) {
                    const firstRow = table.querySelector('tr');
                    headerCells = firstRow ? [...firstRow.querySelectorAll('th, td')] : [];
                  }
                  const headers = headerCells.map(cell => normalize(cell.textContent));
                  const operationIndex = headers.findIndex(h => h.includes('OPERACAO'));
                  const plateIndex = headers.findIndex(h => h.includes('PLACA'));
                  const renavamIndex = headers.findIndex(h => h.includes('RENAVAM'));
                  if (plateIndex < 0 || renavamIndex < 0) return 'missing_grid';
                  const rows = [...table.querySelectorAll('tbody tr, tr')]
                    .filter((row, index, all) => row.querySelector('td') && all.indexOf(row) === index);
                  const row = rows.find(tr => {
                    const cells = [...tr.querySelectorAll('td')];
                    return normalize(cells[plateIndex]?.textContent) === expectedPlate &&
                           normalize(cells[renavamIndex]?.textContent) === expectedRenavam;
                  });
                  if (row) {
                    const cells = [...row.querySelectorAll('td')];
                    if (operationIndex >= 0 && normalize(cells[operationIndex]?.textContent) === 'EXCLUSAO') {
                      return 'already_changed';
                    }
                    const controls = [...row.querySelectorAll(
                      'a, button, input[type="button"], input[type="submit"], [role="button"]')]
                      .filter(visible);
                    const remove = controls.find(control => {
                      const identity = normalize([
                        control.innerText,
                        control.textContent,
                        control.value,
                        control.title,
                        control.getAttribute('aria-label'),
                        control.getAttribute('data-original-title'),
                        control.getAttribute('data-action'),
                        control.getAttribute('onclick'),
                        control.className
                      ].join(' '));
                      return identity.includes('EXCLUIR') || identity.includes('REMOVER') ||
                        !!control.querySelector('.fa-trash, .fa-trash-alt, [class*="trash"]');
                    });
                    if (!remove) return 'already_changed';
                    remove.click();
                    return 'found';
                  }
                  const next = [...document.querySelectorAll(
                    'a, button, input[type="button"], [role="button"]')]
                    .find(link => {
                      if (!visible(link) || link.disabled ||
                          link.classList.contains('disabled') ||
                          link.getAttribute('aria-disabled') === 'true' ||
                          link.closest('.disabled')) return false;
                      const identity = normalize([
                        link.id,
                        link.innerText,
                        link.textContent,
                        link.value,
                        link.title,
                        link.getAttribute('aria-label'),
                        link.getAttribute('rel'),
                        link.className
                      ].join(' '));
                      const href = String(link.getAttribute('href') || '').toUpperCase();
                      return identity.includes('PROXIMO') || identity.includes('NEXT') ||
                        href.includes('PAGEINDEX=');
                    });
                  if (!next) return 'not_found';
                  next.click();
                  return 'next_page';
                })()
                """);
            }
            catch
            {
                result = null;
            }

            if (result == "found")
            {
                ReportStatus(
                    "Veículo localizado. Confirmando automaticamente a exclusão dentro do pedido da ANTT.",
                    OperationStatus.Information,
                    vehicle,
                    addToHistory: true);
                return true;
            }

            if (result == "already_changed")
            {
                ReportStatus(
                    "O veículo foi localizado, mas a ação de exclusão não está disponível. Confira se ele já foi alterado neste pedido.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result == "missing_grid" || result is null)
            {
                transientGridFailures++;
                if (transientGridFailures <= 5)
                {
                    ReportStatus(
                        $"A grade da página {page + 1} ainda não respondeu. Repetindo a mesma página ({transientGridFailures}/5).",
                        OperationStatus.Information,
                        vehicle);
                    await Task.Delay(750);
                    continue;
                }

                ReportStatus(
                    "A grade da frota continuou indisponível após 5 novas tentativas.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            transientGridFailures = 0;

            if (result == "not_found")
            {
                endOfListChecks++;
                if (endOfListChecks <= 3)
                {
                    ReportStatus(
                        $"Cheguei ao fim aparente da lista. Confirmando novamente nesta página ({endOfListChecks}/3).",
                        OperationStatus.Information,
                        vehicle);
                    await Task.Delay(650);
                    continue;
                }

                ReportStatus(
                    "A combinação de placa e RENAVAM não foi localizada após percorrer e reconferir todas as páginas da frota.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result == "next_page")
            {
                page++;
                endOfListChecks = 0;
                ReportStatus(
                    $"Placa ainda não localizada. Carregando a página {page + 1} da frota.",
                    OperationStatus.Information,
                    vehicle);
                await Task.Delay(400);
                await WaitForPortalIdleWithRetriesAsync(
                    vehicle,
                    $"A página {page + 1} da frota",
                    retryCount: 4,
                    maximumAttemptsPerTry: 32);
            }

            await Task.Delay(250);
        }

        ReportStatus(
            "A busca percorreu muitas páginas sem localizar o veículo. Confira a placa e o RENAVAM.",
            OperationStatus.Error,
            vehicle,
            addToHistory: true);
        return false;
    }

    private async Task TryRunExtractOnlyFlowAsync()
    {
        if (_mappingMode || (!_extractOnlyMode && !_sendErrorReportAfterEmptyCancellation) || _automationPaused ||
            _emailSentForBatch || _emailDispatchInProgress ||
            !await _automationGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            if (_finalizationOpened)
            {
                await TryRequestExtractDownloadAsync();
                return;
            }

            if (_automaticBatchStarted)
            {
                return;
            }

            _automaticBatchStarted = true;
            var cnpj = JsonSerializer.Serialize(CoopertralCnpjDigits);
            var navigationMenuAttempts = 0;
            var transporterMenuAttempts = 0;
            var documentsMenuAttempts = 0;
            var consultAttempts = 0;
            var lastNavigationMenuClickUtc = DateTime.MinValue;
            var lastDocumentsMenuClickUtc = DateTime.MinValue;
            var lastConsultClickUtc = DateTime.MinValue;
            var lastTransporterClickUtc = DateTime.MinValue;

            for (var attempt = 0; attempt < StandardPortalPollAttempts; attempt++)
            {
                if (_emailSentForBatch || _emailDispatchInProgress || _automationPaused)
                {
                    return;
                }

                var allowNavigationMenuClick = navigationMenuAttempts < StandardActionAttempts &&
                    DateTime.UtcNow - lastNavigationMenuClickUtc >= FleetMenuRetryInterval;
                var allowDocumentsMenuClick = documentsMenuAttempts < StandardActionAttempts &&
                    DateTime.UtcNow - lastDocumentsMenuClickUtc >= FleetMenuRetryInterval;
                var allowConsultClick = consultAttempts < StandardActionAttempts &&
                    DateTime.UtcNow - lastConsultClickUtc >= ExtractConsultRetryInterval;
                var allowTransporterClick = transporterMenuAttempts < StandardActionAttempts &&
                    DateTime.UtcNow - lastTransporterClickUtc >= FleetMenuRetryInterval;
                string? result;
                try
                {
                    result = await ExecuteStringScriptAsync($$"""
                        (() => {
                          const visible = element => {
                            if (!element || !element.isConnected) return false;
                            const style = getComputedStyle(element);
                            const rect = element.getBoundingClientRect();
                            return style.display !== 'none' && style.visibility !== 'hidden' &&
                              Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0;
                          };
                          const normalize = value => (value || '').normalize('NFD')
                            .replace(/[̀-ͯ]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                          const digits = value => (value || '').replace(/\D/g, '');
                          // innerText e textContent normalmente contêm a mesma frase.
                          // Concatená-los transformava, por exemplo, "Transportador"
                          // em "TransportadorTransportador" e impedia a identificação
                          // exata dos itens mapeados do menu e do botão Consultar.
                          const textOf = element => normalize(
                            element?.innerText ||
                            element?.textContent ||
                            element?.value ||
                            element?.title ||
                            element?.getAttribute('aria-label') || '');
                          const expectedCnpj = {{cnpj}};
                          const path = location.pathname.toUpperCase();
                          const bodyText = document.body?.innerText || '';
                          const busySelectors = [
                            '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                            '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                            '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                          ];
                          const pageBusy = document.readyState === 'loading' ||
                            (window.jQuery && window.jQuery.active > 0) ||
                            busySelectors.some(selector =>
                              [...document.querySelectorAll(selector)].some(visible));
                          if (pageBusy) return 'loading';

                          const error = [...document.querySelectorAll(
                            '.toast-error, .toast-danger, .alert-danger, .validation-summary-errors, [role="alert"]')]
                            .filter(visible)
                            .find(element => {
                              const text = normalize(element.innerText || element.textContent);
                              return text && /(ERRO|FALHA|RECUSAD|IMPOSSIVEL|NAOPERMITID)/.test(text);
                            });
                          if (error) {
                            return 'error:' + String(error.innerText || error.textContent).trim().slice(0, 500);
                          }

                          if (path === '/TRANSPORTADOR/CONSULTAR') {
                            const carrierSelect = document.querySelector('#CpfCnpjTransportadorCertificado');
                            if (!carrierSelect) return 'waiting_cnpj_control';
                            const selectedOption = carrierSelect.options?.[carrierSelect.selectedIndex];
                            const fixedCarrierMatches = digits(
                              `${carrierSelect.value || ''} ${selectedOption?.value || ''} ${selectedOption?.textContent || ''}`
                            ).includes(expectedCnpj) || digits(bodyText).includes(expectedCnpj);
                            if (carrierSelect.disabled && !fixedCarrierMatches) return 'cnpj_option_missing';
                            const coopertralOption = [...carrierSelect.options]
                              .find(option => digits(`${option.value || ''} ${option.textContent || ''}`).includes(expectedCnpj));
                            if (!carrierSelect.disabled && !coopertralOption) return 'cnpj_option_missing';
                            if (!carrierSelect.disabled && carrierSelect.value !== coopertralOption.value) {
                              carrierSelect.value = coopertralOption.value;
                              carrierSelect.dispatchEvent(new Event('input', { bubbles: true }));
                              carrierSelect.dispatchEvent(new Event('change', { bubbles: true }));
                              return 'cnpj_selected';
                            }

                            const controls = [...document.querySelectorAll(
                              'a, button, input[type="button"], input[type="submit"], [role="button"]')]
                              .filter(element => visible(element) && !element.disabled &&
                                element.getAttribute('aria-disabled') !== 'true');
                            const extract = controls.find(element =>
                              textOf(element).includes('EMITIREXTRATO') &&
                              !element.closest('nav, .navbar, .sidebar, .menu'));
                            if (extract && !extract.disabled) return 'extract_ready';

                            const consult = controls.find(element => textOf(element) === 'CONSULTAR');
                            if (!consult || consult.disabled) return 'waiting_consult';
                            if (!{{(allowConsultClick ? "true" : "false")}}) return 'consult_visible';
                            consult.click();
                            return 'consult_clicked';
                          }

                          if (path === '/' || path === '') {
                            const links = [...document.querySelectorAll('a, button, [role="button"]')].filter(visible);
                            const issueDocuments = links.find(element =>
                              textOf(element) === 'EMITIRDOCUMENTOS');
                            if (issueDocuments) {
                              if (!{{(allowDocumentsMenuClick ? "true" : "false")}}) return 'documents_visible';
                              issueDocuments.click();
                              return 'documents_clicked';
                            }

                            const transporter = links.find(element => textOf(element) === 'TRANSPORTADOR');
                            if (transporter) {
                              // O primeiro clique abre um submenu de forma assíncrona. Não
                              // clique novamente em seguida, pois isso fecha o mesmo submenu.
                              if (!{{(allowTransporterClick ? "true" : "false")}}) {
                                return 'transporter_visible';
                              }
                              transporter.click();
                              return 'transporter_clicked';
                            }

                            const menu = [...document.querySelectorAll(
                              'i.fa-bars, button.navbar-toggler, [aria-label*="menu" i], [title*="menu" i]')]
                              .find(visible);
                            if (!menu) return 'waiting_home_menu';
                            if (!{{(allowNavigationMenuClick ? "true" : "false")}}) return 'menu_visible';
                            menu.click();
                            return 'menu_clicked';
                          }

                          location.assign('/');
                          return 'home_requested';
                        })()
                        """);
                }
                catch
                {
                    result = null;
                }

                if (result == "menu_clicked")
                {
                    navigationMenuAttempts++;
                    lastNavigationMenuClickUtc = DateTime.UtcNow;
                    ReportStatus("Menu do RNTRC aberto. Localizando Transportador.");
                }
                else if (result == "transporter_clicked")
                {
                    transporterMenuAttempts++;
                    lastTransporterClickUtc = DateTime.UtcNow;
                    ReportStatus("Transportador selecionado. Localizando Emitir Documentos.");
                }
                else if (result == "documents_clicked")
                {
                    documentsMenuAttempts++;
                    lastDocumentsMenuClickUtc = DateTime.UtcNow;
                    ReportStatus("Emitir Documentos selecionado. Aguardando a consulta da Coopertral.");
                }
                else if (result == "cnpj_selected")
                {
                    ReportStatus("CNPJ da Coopertral selecionado. Preparando a consulta do cadastro.");
                }
                else if (result == "consult_clicked")
                {
                    consultAttempts++;
                    lastConsultClickUtc = DateTime.UtcNow;
                    ReportStatus(consultAttempts == 1
                        ? "Consulta enviada. Aguardando os dados da Coopertral."
                        : $"A resposta não chegou; repetindo Consultar ({consultAttempts}/{StandardActionAttempts}).");
                }
                else if (result == "extract_ready")
                {
                    _finalizationOpened = true;
                    ReportStatus(
                        "Cadastro da Coopertral carregado. Solicitando o extrato atualizado pelo fluxo oficial da ANTT.",
                        OperationStatus.Success);

                    // A versão atual do portal somente prepara o PDF depois do clique
                    // em Emitir Extrato e abre /PdfViewer em uma nova janela.
                    await TryRequestExtractDownloadAsync();
                    return;
                }
                else if (result == "cnpj_option_missing")
                {
                    const string failureMessage =
                        "O CNPJ da Coopertral não está disponível para a conta gov.br conectada; o PDF não foi obtido.";
                    if (!await SendEmailWithoutPdfAsync(failureMessage))
                    {
                        _automationPaused = true;
                        ReportStatus(failureMessage, OperationStatus.Error, addToHistory: true);
                    }
                    return;
                }
                else if (result?.StartsWith("error:", StringComparison.Ordinal) == true)
                {
                    var failureMessage = "A ANTT recusou a consulta do extrato: " + result[6..];
                    if (!await SendEmailWithoutPdfAsync(failureMessage))
                    {
                        _automationPaused = true;
                        ReportStatus(failureMessage, OperationStatus.Error, addToHistory: true);
                    }
                    return;
                }

                if (result == "consult_visible" && consultAttempts >= StandardActionAttempts &&
                    DateTime.UtcNow - lastConsultClickUtc >= ExtractConsultRetryInterval)
                {
                    break;
                }

                await Task.Delay(StandardPortalPollDelayMs);
            }

            const string finalFailureMessage =
                "Não foi possível chegar à emissão do extrato após as tentativas previstas. A ANTT pode estar lenta ou ter alterado a tela.";
            ScheduleFailureDiagnostic(finalFailureMessage, null);
            if (!await SendEmailWithoutPdfAsync(finalFailureMessage))
            {
                _automationPaused = true;
                ReportStatus(finalFailureMessage, OperationStatus.Error, addToHistory: true);
            }
        }
        catch (Exception ex)
        {
            var failureMessage = "A emissão automática do extrato foi interrompida: " + ex.Message;
            if (!await SendEmailWithoutPdfAsync(failureMessage))
            {
                _automationPaused = true;
                ReportStatus(failureMessage, OperationStatus.Error, addToHistory: true);
            }
        }
        finally
        {
            _automationGate.Release();
        }
    }

    private async Task TryRunAutomaticFlowAsync()
    {
        if (_mappingMode || _automationPaused || _emailSentForBatch || _emailDispatchInProgress ||
            !await _automationGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            if (_finalizationTriggered)
            {
                await TryRequestExtractDownloadAsync();
                return;
            }

            if (_batchItemsCompleted || _automaticBatchStarted)
            {
                return;
            }

            if (!await EnsureCoopertralFleetContextAsync())
            {
                return;
            }

            _automaticBatchStarted = true;
            await ProcessAutomaticBatchAsync();
        }
        catch (Exception ex)
        {
            _automaticBatchStarted = false;
            var failureMessage =
                "A automação foi pausada porque o portal mudou ou não terminou de carregar: " + ex.Message;
            MarkVehicleBatchAbort(failureMessage, CurrentVehicle);
            _automationPaused = true;
            ReportStatus(
                failureMessage,
                OperationStatus.Error,
                CurrentVehicle,
                addToHistory: true);
            PrepareButton.IsEnabled = _currentIndex < _vehicles.Count;
            PrepareButton.Content = "Tentar novamente nesta tela";
        }
        finally
        {
            _automationGate.Release();
        }
    }

    private async Task<bool> EnsureCoopertralFleetContextAsync()
    {
        for (var pathAttempt = 1; pathAttempt <= MaximumWorkflowPathAttempts; pathAttempt++)
        {
            var outcome = await TryEnsureCoopertralFleetContextAsync(
                finalAttempt: pathAttempt == MaximumWorkflowPathAttempts);
            if (outcome == FleetContextOutcome.Ready)
            {
                return true;
            }

            if (outcome == FleetContextOutcome.DefinitiveFailure)
            {
                return false;
            }

            if (pathAttempt >= MaximumWorkflowPathAttempts)
            {
                _automationPaused = true;
                ReportStatus(
                    $"A ANTT não permitiu concluir o caminho após {MaximumWorkflowPathAttempts} execuções completas.",
                    OperationStatus.Error,
                    addToHistory: true);
                PrepareButton.IsEnabled = true;
                PrepareButton.Content = "Tentar novamente nesta tela";
                return false;
            }

            ReportStatus(
                $"A ANTT não concluiu o caminho até Criar Pedido. Reiniciando a navegação completa " +
                $"({pathAttempt + 1}/{MaximumWorkflowPathAttempts}).",
                OperationStatus.Information);
            await RecoverFleetContextPathAsync();
        }

        return false;
    }

    private async Task RecoverFleetContextPathAsync()
    {
        if (PortalWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            PortalWebView.CoreWebView2.Stop();
            PortalWebView.CoreWebView2.Navigate(PortalUrl);
            await Task.Delay(TimeSpan.FromSeconds(2));
            await WaitForPortalIdleAsync(40);
        }
        catch
        {
            // A próxima passagem refaz toda a leitura da página e da rota atual.
        }
    }

    private async Task<FleetContextOutcome> TryEnsureCoopertralFleetContextAsync(bool finalAttempt)
    {
        var source = PortalWebView.Source;
        if (source is null || !source.Host.Contains("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase))
        {
            return FleetContextOutcome.RetryableFailure;
        }

        var cnpj = JsonSerializer.Serialize(CoopertralCnpjDigits);
        var createOrderAttempts = 0;
        var lastCreateOrderClickUtc = DateTime.MinValue;
        var lastTransporterMenuClickUtc = DateTime.MinValue;
        var lastFleetMenuClickUtc = DateTime.MinValue;
        var maximumCreateWaitReported = false;
        for (var attempt = 0; attempt < StandardPortalPollAttempts; attempt++)
        {
            if (_existingOrderFinalErrorHandled || ExistingAlterationOrderDetected)
            {
                return FleetContextOutcome.DefinitiveFailure;
            }

            if (_existingOrderRetryRequested)
            {
                _existingOrderRetryRequested = false;
                string? retryResult;
                try
                {
                    retryResult = await ExecuteStringScriptAsync("""
                    (() => {
                      const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                      const normalize = value => (value || '').normalize('NFD')
                        .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                      if (location.pathname.toUpperCase().startsWith('/TRANSPORTADOR/PEDIDO/')) {
                        return 'already_on_order';
                      }
                      const createOrder = [...document.querySelectorAll('button, input[type="submit"]')]
                        .find(element => visible(element) &&
                          normalize(element.innerText || element.value) === 'CRIARPEDIDO');
                      if (!createOrder || createOrder.disabled) return 'missing';
                      createOrder.dataset.coopertralClicked = 'retry';
                      createOrder.click();
                      return 'retried';
                    })()
                    """);
                }
                catch
                {
                    retryResult = null;
                }
                if (retryResult == "retried")
                {
                    _fleetOrderSubmissionStarted = true;
                    PublishOrderLevelStatus(
                        "A ANTT informou que já existe um pedido em andamento. Realizando a segunda e última tentativa automaticamente.",
                        OperationStatus.Information);
                    await Task.Delay(1000);
                    continue;
                }

                _existingOrderRetryRequested = true;
                await Task.Delay(StandardPortalPollDelayMs);
                continue;
            }

            var allowCreateOrderClick = createOrderAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastCreateOrderClickUtc >= FleetOrderSubmitRetryInterval;
            var allowTransporterMenuClick =
                DateTime.UtcNow - lastTransporterMenuClickUtc >= FleetMenuRetryInterval;
            var allowFleetMenuClick =
                DateTime.UtcNow - lastFleetMenuClickUtc >= FleetMenuRetryInterval;
            var orderCreatedByCurrentFlow = _fleetOrderSubmissionStarted ? "true" : "false";
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                (() => {
                  const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                  const normalize = value => (value || '').normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                  const digits = value => (value || '').replace(/\D/g, '');
                  const expectedCnpj = {{cnpj}};
                  const textOf = element => normalize(
                    element?.innerText || element?.value || element?.title || element?.getAttribute('aria-label'));
                  const path = location.pathname.toUpperCase();
                  const bodyText = document.body?.innerText || '';
                  const busySelectors = [
                    '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                    '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                    '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                  ];
                  const pageBusy = document.readyState === 'loading' ||
                    (window.jQuery && window.jQuery.active > 0) ||
                    busySelectors.some(selector =>
                      [...document.querySelectorAll(selector)].some(visible));
                  if (pageBusy) return 'loading';

                  if (path.startsWith('/TRANSPORTADOR/PEDIDO/')) {
                    const addVehicle = [...document.querySelectorAll(
                      'button, a, input[type="button"], input[type="submit"], [role="button"]')]
                      .find(element => visible(element) &&
                        textOf(element).includes('ADICIONARVEICULO'));
                    if (!addVehicle) return 'waiting_add_vehicle';
                    if (addVehicle.disabled || addVehicle.getAttribute('aria-disabled') === 'true') {
                      return 'add_vehicle_disabled';
                    }
                    const correctCarrier = digits(bodyText).includes(expectedCnpj);
                    // A ANTT deixou de repetir o CNPJ em algumas versões da tela do pedido.
                    // Se este fluxo acabou de selecionar a Coopertral e criar o pedido, o
                    // endereço autenticado e o botão de veículo são evidência suficiente.
                    return correctCarrier || {{orderCreatedByCurrentFlow}}
                      ? 'ready'
                      : 'waiting_order_identity';
                  }

                  if (path === '/TRANSPORTADOR/GERENCIARFROTA') {
                    const carrierSelect = document.querySelector('#CpfCnpjTransportadorCertificado');
                    if (!carrierSelect) return 'waiting_cnpj_control';
                    const selectedOption = carrierSelect.options?.[carrierSelect.selectedIndex];
                    const fixedCarrierMatches = digits(
                      `${carrierSelect.value || ''} ${selectedOption?.value || ''} ${selectedOption?.textContent || ''}`
                    ).includes(expectedCnpj) || digits(bodyText).includes(expectedCnpj);
                    if (carrierSelect.disabled && !fixedCarrierMatches) return 'cnpj_option_missing';
                    const coopertralOption = [...carrierSelect.options]
                      .find(option => digits(`${option.value || ''} ${option.textContent || ''}`).includes(expectedCnpj));
                    if (!carrierSelect.disabled && !coopertralOption) return 'cnpj_option_missing';
                    if (!carrierSelect.disabled && carrierSelect.value !== coopertralOption.value) {
                      carrierSelect.value = coopertralOption.value;
                      carrierSelect.dispatchEvent(new Event('input', { bubbles: true }));
                      carrierSelect.dispatchEvent(new Event('change', { bubbles: true }));
                      return 'cnpj_selected';
                    }

                    const normalizedBody = normalize(bodyText);
                    if (!normalizedBody.includes('CATEGORIADOTRANSPORTADOR') ||
                        !normalizedBody.includes('COOPERATIVA')) {
                      return 'waiting_category';
                    }

                    const createOrder = [...document.querySelectorAll('button, input[type="submit"]')]
                      .find(element => visible(element) && textOf(element) === 'CRIARPEDIDO');
                    if (!createOrder || createOrder.disabled) return 'waiting_create_order';
                    if (!{{(allowCreateOrderClick ? "true" : "false")}}) return 'create_order_visible';
                    createOrder.click();
                    return 'order_submitted';
                  }

                  if (path === '/' || path === '') {
                    const fleetMenu = [...document.querySelectorAll('a[href]')]
                      .find(element => visible(element) && textOf(element) === 'GERENCIAMENTODEFROTA');
                    if (fleetMenu) {
                      if (!{{(allowFleetMenuClick ? "true" : "false")}}) return 'fleet_menu_visible';
                      fleetMenu.click();
                      return 'fleet_menu_clicked';
                    }

                    const transporterMenu = [...document.querySelectorAll('a, button')]
                      .find(element => visible(element) && textOf(element) === 'TRANSPORTADOR');
                    if (!transporterMenu) return 'waiting_transporter_menu';
                    if (!{{(allowTransporterMenuClick ? "true" : "false")}}) return 'transporter_menu_visible';
                    transporterMenu.click();
                    return 'transporter_menu_clicked';
                  }

                  location.assign('/');
                  return 'home_requested';
                })()
                """);
            }
            catch
            {
                await Task.Delay(StandardPortalPollDelayMs);
                continue;
            }

            if (result == "ready")
            {
                _activeVehicleOrderUrl = GetKnownVehicleOrderUrl();
                if (!_orderOwnershipMarked)
                {
                    _orderOwnershipMarked = await _activeOrderOwnershipService.MarkOpenedAsync(
                        _requestingGovUserName,
                        _vehicles);
                }
                ReportStatus("Pedido da Coopertral aberto. Iniciando o processamento automático das placas.");
                return FleetContextOutcome.Ready;
            }

            if (result == "cnpj_selected")
            {
                ReportStatus("CNPJ 86.442.720/0001-22 selecionado. Aguardando a categoria Cooperativa.");
            }
            else if (result == "order_submitted")
            {
                _fleetOrderSubmissionStarted = true;
                createOrderAttempts++;
                lastCreateOrderClickUtc = DateTime.UtcNow;
                ReportStatus(createOrderAttempts == 1
                    ? "Criando automaticamente o pedido de Gerenciamento de Frota para a Coopertral."
                    : $"O pedido ainda não abriu; repetindo Criar Pedido ({createOrderAttempts}/{StandardActionAttempts}).");
            }
            else if (result is "waiting_category" or "waiting_create_order")
            {
                ReportStatus("CNPJ da Coopertral selecionado. Aguardando o botão Criar Pedido ficar disponível.");
            }
            else if (result == "transporter_menu_clicked")
            {
                lastTransporterMenuClickUtc = DateTime.UtcNow;
                ReportStatus("Abrindo automaticamente o menu Transportador.");
            }
            else if (result == "fleet_menu_clicked")
            {
                lastFleetMenuClickUtc = DateTime.UtcNow;
                ReportStatus("Abrindo automaticamente Gerenciamento de Frota.");
            }
            else if (result == "cnpj_option_missing")
            {
                _automationPaused = true;
                ReportStatus(
                    "O CNPJ 86.442.720/0001-22 não apareceu na lista autorizada desta conta gov.br.",
                    OperationStatus.Error,
                    addToHistory: true);
                return FleetContextOutcome.DefinitiveFailure;
            }

            if (result == "create_order_visible" &&
                createOrderAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastCreateOrderClickUtc >= FleetOrderSubmitRetryInterval &&
                !maximumCreateWaitReported)
            {
                maximumCreateWaitReported = true;
                ReportStatus(
                    "O comando Criar Pedido já foi enviado nas tentativas de segurança. " +
                    "Aguardando a resposta final da ANTT sem reiniciar a navegação antes do prazo completo.",
                    OperationStatus.Information);
            }

            await Task.Delay(StandardPortalPollDelayMs);
        }

        if (_existingOrderFinalErrorHandled)
        {
            return FleetContextOutcome.DefinitiveFailure;
        }

        if (_existingOrderErrorCount > 0)
        {
            await FinalizeExistingFleetOrderErrorAsync(
                _lastExistingOrderMessage ?? "A ANTT continuou indicando que existe um pedido de Gerenciamento de Frota em andamento.");
            return FleetContextOutcome.DefinitiveFailure;
        }

        if (!finalAttempt)
        {
            return FleetContextOutcome.RetryableFailure;
        }

        _automationPaused = true;
        ReportStatus(
            $"A ANTT não concluiu o caminho Transportador › Gerenciamento de Frota › Criar Pedido " +
            $"após {MaximumWorkflowPathAttempts} execuções completas.",
            OperationStatus.Error,
            addToHistory: true);
        PrepareButton.IsEnabled = true;
        PrepareButton.Content = "Tentar novamente nesta tela";
        return FleetContextOutcome.DefinitiveFailure;
    }

    private async Task ProcessAutomaticBatchAsync()
    {
        if (_mappingMode)
        {
            return;
        }

        SetBusy(true);
        try
        {
            var pendingVehicles = _vehicles.ToList();
            for (var processingAttempt = 1;
                 processingAttempt <= MaximumVehicleProcessingAttempts && pendingVehicles.Count > 0;
                 processingAttempt++)
            {
                var failedThisPass = new List<RntrcVehicleOperation>();
                foreach (var vehicle in pendingVehicles)
                {
                    _currentIndex = FindVehicleIndex(vehicle);
                    _startedVehicleKeys.Add(GetVehicleKey(vehicle));
                    UpdateVehicleCard();
                    ReportStatus(
                        $"Tentativa {processingAttempt}/{MaximumVehicleProcessingAttempts} — processando " +
                        $"{(vehicle.OperationType == OperationType.Include ? "inclusão" : "exclusão")} da placa {vehicle.Plate}.",
                        OperationStatus.Information,
                        vehicle);

                    if (await ProcessVehicleAutomaticallyAsync(vehicle))
                    {
                        AddCompletedVehicle(vehicle);
                        continue;
                    }

                    var businessRejection = _handledBusinessRejections.Remove(GetVehicleKey(vehicle));
                    if (!await RecoverVehicleScreenAsync(vehicle))
                    {
                        var abortMessage =
                            $"O lote foi interrompido ao processar a placa {vehicle.Plate} porque a tela do pedido " +
                            "não pôde ser recuperada com segurança. O pedido pode permanecer Em Cadastramento; " +
                            "confira-o antes de iniciar outro.";
                        MarkVehicleBatchAbort(abortMessage, vehicle);
                        _automaticBatchStarted = false;
                        _automationPaused = true;
                        PrepareButton.IsEnabled = true;
                        PrepareButton.Content = "Tentar novamente nesta tela";
                        return;
                    }

                    if (businessRejection)
                    {
                        ReportStatus(
                            "Placa já incluída na frota da Coopertral. Nenhuma alteração foi realizada.",
                            OperationStatus.Error,
                            vehicle);
                        continue;
                    }

                    if (processingAttempt < MaximumVehicleProcessingAttempts)
                    {
                        failedThisPass.Add(vehicle);
                        ReportStatus(
                            $"A tentativa {processingAttempt}/{MaximumVehicleProcessingAttempts} falhou. " +
                            "Esta placa será repetida depois das demais.",
                            OperationStatus.Information,
                            vehicle);
                    }
                    else
                    {
                        var vehicleKey = GetVehicleKey(vehicle);
                        if (_latestVehicleErrorMessages.TryGetValue(vehicleKey, out var actualErrorMessage))
                        {
                            var errorAlreadyPersisted =
                                _persistedVehicleErrorMessages.TryGetValue(vehicleKey, out var persistedMessage) &&
                                string.Equals(persistedMessage, actualErrorMessage, StringComparison.Ordinal);
                            ReportStatus(
                                actualErrorMessage,
                                OperationStatus.Error,
                                vehicle,
                                addToHistory: !errorAlreadyPersisted);
                        }
                        else
                        {
                            ReportStatus(
                                $"A placa passou por {MaximumVehicleProcessingAttempts} tentativas, mas o portal " +
                                "não exibiu confirmação de sucesso nem uma mensagem de rejeição. As demais placas " +
                                "continuarão e somente as alterações confirmadas serão finalizadas.",
                                OperationStatus.Error,
                                vehicle,
                                addToHistory: true);
                        }
                    }
                }

                pendingVehicles = failedThisPass;
                if (pendingVehicles.Count > 0 && processingAttempt < MaximumVehicleProcessingAttempts)
                {
                    ReportStatus(
                        $"Passagem {processingAttempt} concluída. Repetindo {pendingVehicles.Count} placa(s) com erro " +
                        $"na tentativa {processingAttempt + 1}/{MaximumVehicleProcessingAttempts}.",
                        OperationStatus.Information);
                    await Task.Delay(750);
                }
            }

            _currentIndex = _vehicles.Count;
            _batchItemsCompleted = true;
            UpdateVehicleCard();
            if (_completedVehicles.Count == 0)
            {
                await CancelEmptyOrderAutomaticallyAsync();
                return;
            }

            await ConfirmAndFinalizeAutomaticallyAsync();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private int FindVehicleIndex(RntrcVehicleOperation vehicle)
    {
        for (var index = 0; index < _vehicles.Count; index++)
        {
            if (GetVehicleKey(_vehicles[index]).Equals(GetVehicleKey(vehicle), StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return _vehicles.Count;
    }

    private void MarkVehicleBatchAbort(
        string failureMessage,
        RntrcVehicleOperation? failedVehicle)
    {
        _batchFailureMessage = failureMessage;
        var completedKeys = _completedVehicles
            .Select(GetVehicleKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failedVehicleKey = failedVehicle is null ? null : GetVehicleKey(failedVehicle);

        foreach (var vehicle in _vehicles)
        {
            var vehicleKey = GetVehicleKey(vehicle);
            if (completedKeys.Contains(vehicleKey) ||
                _latestVehicleErrorMessages.ContainsKey(vehicleKey))
            {
                continue;
            }

            if (string.Equals(vehicleKey, failedVehicleKey, StringComparison.OrdinalIgnoreCase))
            {
                _latestVehicleErrorMessages[vehicleKey] = failureMessage;
            }
            else if (!_startedVehicleKeys.Contains(vehicleKey))
            {
                _latestVehicleErrorMessages[vehicleKey] =
                    "Esta placa não chegou a ser processada porque o lote foi interrompido antes da sua vez. " +
                    failureMessage;
            }
            else
            {
                _latestVehicleErrorMessages[vehicleKey] =
                    "A placa chegou a ser tentada, mas o portal foi interrompido antes de fornecer uma confirmação conclusiva. " +
                    failureMessage;
            }
        }
    }

    private bool IsOnVehicleOrderPage() =>
        PortalWebView.Source is { } source &&
        source.Host.Equals("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase) &&
        source.AbsolutePath.StartsWith("/Transportador/Pedido/", StringComparison.OrdinalIgnoreCase);

    private string? GetKnownVehicleOrderUrl()
    {
        var source = PortalWebView.Source;
        if (source is not null &&
            source.Host.Equals("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase) &&
            source.AbsolutePath.StartsWith("/Transportador/Pedido/", StringComparison.OrdinalIgnoreCase))
        {
            _activeVehicleOrderUrl = source.GetLeftPart(UriPartial.Path);
        }
        return _activeVehicleOrderUrl;
    }

    private async Task<bool> RecoverVehicleScreenAsync(RntrcVehicleOperation vehicle)
    {
        var orderUrl = GetKnownVehicleOrderUrl();

        var formClosed = await CloseVehicleFormIfOpenAsync(reportFailure: false);

        if (string.IsNullOrWhiteSpace(orderUrl) || PortalWebView.CoreWebView2 is null)
        {
            if (formClosed && IsOnVehicleOrderPage())
            {
                return true;
            }

            ReportStatus(
                "Não foi possível retornar à tela do pedido depois do erro. O lote foi encerrado para não atuar na página errada.",
                OperationStatus.Error,
                vehicle,
                addToHistory: true);
            return false;
        }

        for (var reloadAttempt = 1; reloadAttempt <= MaximumVehicleProcessingAttempts; reloadAttempt++)
        {
            ReportStatus(
                $"Preparando uma tela limpa do pedido para a próxima placa " +
                $"({reloadAttempt}/{MaximumVehicleProcessingAttempts}).",
                OperationStatus.Information,
                vehicle);
            try
            {
                PortalWebView.CoreWebView2.Stop();
                PortalWebView.CoreWebView2.Navigate(orderUrl);
                if (await WaitForCleanOrderPageAsync())
                {
                    return true;
                }
            }
            catch
            {
                // A próxima recarga faz uma nova tentativa completa na mesma tela do pedido.
            }

            await Task.Delay(750);
        }

        ReportStatus(
            "A tela do pedido continuou presa depois das tentativas de recuperação. O lote foi encerrado com segurança.",
            OperationStatus.Error,
            vehicle,
            addToHistory: true);
        return false;
    }

    private async Task<bool> WaitForCleanOrderPageAsync()
    {
        for (var poll = 0; poll < 80 && IsLoaded; poll++)
        {
            string? state;
            try
            {
                state = await ExecuteStringScriptAsync("""
                    (() => {
                      const visible = element => {
                        if (!element || !element.isConnected) return false;
                        const style = getComputedStyle(element);
                        const rect = element.getBoundingClientRect();
                        return style.display !== 'none' && style.visibility !== 'hidden' &&
                          Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0;
                      };
                      const normalize = value => (value || '').normalize('NFD')
                        .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                      if (document.readyState === 'loading' || (window.jQuery && window.jQuery.active > 0)) {
                        return 'loading';
                      }
                      if (!location.pathname.toUpperCase().startsWith('/TRANSPORTADOR/PEDIDO/')) return 'wrong_page';
                      const busySelectors = [
                        '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                        '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                        '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                      ];
                      if (busySelectors.some(selector =>
                          [...document.querySelectorAll(selector)].some(visible))) return 'loading';
                      const blockingDialog = [...document.querySelectorAll(
                        '#manterVeiculoModal, .modal, [role="dialog"], .swal2-container, .bootbox, .jconfirm')]
                        .some(visible);
                      const backdropVisible = [...document.querySelectorAll('.modal-backdrop')].some(visible);
                      if (backdropVisible && !blockingDialog) return 'orphan_backdrop';
                      return blockingDialog ? 'dialog_open' : 'ready';
                    })()
                    """);
            }
            catch
            {
                state = null;
            }

            if (state == "ready")
            {
                return true;
            }

            await Task.Delay(250);
        }

        return false;
    }

    private async Task<string?> GetVehicleCommitStateAsync(RntrcVehicleOperation vehicle)
    {
        var plate = JsonSerializer.Serialize(vehicle.Plate);
        var renavam = JsonSerializer.Serialize(vehicle.Renavam);
        var operation = JsonSerializer.Serialize(
            vehicle.OperationType == OperationType.Include ? "INCLUSAO" : "EXCLUSAO");

        try
        {
            return await ExecuteStringScriptAsync($$"""
                (() => {
                  const visible = element => {
                    if (!element || !element.isConnected) return false;
                    const style = getComputedStyle(element);
                    const rect = element.getBoundingClientRect();
                    return style.display !== 'none' && style.visibility !== 'hidden' &&
                      Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0;
                  };
                  const normalize = value => (value || '').normalize('NFD')
                    .replace(/[̀-ͯ]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                  if (!location.pathname.toUpperCase().startsWith('/TRANSPORTADOR/PEDIDO/')) {
                    return 'wrong_page';
                  }

                  const expectedPlate = normalize({{plate}});
                  const expectedRenavam = normalize({{renavam}});
                  const expectedOperation = normalize({{operation}});
                  const portalError = [...document.querySelectorAll([
                    '.toast-error', '.toast-danger', '.alert-danger',
                    '.notification-error', '.notify-error', '.swal2-error',
                    '.validation-summary-errors', '.field-validation-error',
                    '.text-danger', '[role="alert"]'
                  ].join(','))]
                    .filter(visible)
                    .find(element => {
                      const text = normalize(element.innerText || element.textContent);
                      const errorStyle = element.matches([
                        '.toast-error', '.toast-danger', '.alert-danger',
                        '.notification-error', '.notify-error', '.swal2-error',
                        '.validation-summary-errors', '.field-validation-error',
                        '.text-danger'
                      ].join(','));
                      return text && (errorStyle ||
                        /(ERRO|FALHA|INVALID|RECUSAD|NAO PERMITID|IMPOSSIVEL|INDISPONIVEL)/.test(text));
                    });
                  if (portalError) {
                    return 'portal_error:' +
                      String(portalError.innerText || portalError.textContent).trim().slice(0, 500);
                  }
                  const recorded = [...document.querySelectorAll('table tr')].some(row => {
                    if (!row.querySelector('td')) return false;
                    const cells = [...row.querySelectorAll('td')].map(cell => normalize(cell.textContent));
                    const rowText = cells.join('|');
                    return rowText.includes(expectedPlate) && rowText.includes(expectedRenavam) &&
                      rowText.includes(expectedOperation);
                  });

                  const busySelectors = [
                    '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                    '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                    '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                  ];
                  const pageBusy = document.readyState === 'loading' ||
                    (window.jQuery && window.jQuery.active > 0) ||
                    busySelectors.some(selector =>
                      [...document.querySelectorAll(selector)].some(visible));
                  const blockingDialog = [...document.querySelectorAll(
                    '#manterVeiculoModal, .modal, [role="dialog"], .swal2-container, .bootbox, .jconfirm')]
                    .some(visible);
                  const backdropVisible = [...document.querySelectorAll('.modal-backdrop')].some(visible);

                  if (backdropVisible && !blockingDialog) {
                    return recorded ? 'recorded_orphan_backdrop' : 'orphan_backdrop';
                  }
                  if (!recorded) return pageBusy || blockingDialog ? 'loading' : 'not_recorded';
                  if (pageBusy) return 'recorded_loading';
                  if (blockingDialog) return 'recorded_dialog';
                  return 'recorded_ready';
                })()
                """);
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> IsVehicleOperationRecordedAsync(RntrcVehicleOperation vehicle)
    {
        var state = await GetVehicleCommitStateAsync(vehicle);
        return state == "recorded_ready";
    }

    private async Task<bool> WaitForVehicleCommitBarrierAsync(RntrcVehicleOperation vehicle)
    {
        var stablePolls = 0;
        var orphanBackdropPolls = 0;
        var recordedAtLeastOnce = false;
        var orphanBackdropDetected = false;
        for (var attempt = 0; attempt < VehicleCommitPollAttempts && IsLoaded; attempt++)
        {
            var state = await GetVehicleCommitStateAsync(vehicle);
            if (state?.StartsWith("portal_error:", StringComparison.Ordinal) == true)
            {
                var portalMessage = state["portal_error:".Length..].Trim();
                ReportStatus(
                    "A ANTT não confirmou a alteração: " +
                    (string.IsNullOrWhiteSpace(portalMessage)
                        ? "Erro ao executar a ação solicitada."
                        : portalMessage),
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (state == "recorded_ready")
            {
                recordedAtLeastOnce = true;
                stablePolls++;
                if (stablePolls >= VehicleCommitStablePolls)
                {
                    return true;
                }
            }
            else
            {
                stablePolls = 0;
                recordedAtLeastOnce |= state?.StartsWith("recorded", StringComparison.Ordinal) == true;
            }

            if (state is "recorded_orphan_backdrop" or "orphan_backdrop")
            {
                orphanBackdropPolls++;
                if (orphanBackdropPolls >= OrphanBackdropPollsBeforeRecovery)
                {
                    orphanBackdropDetected = true;
                    ReportStatus(
                        "A ANTT deixou a tela de confirmação escurecida e sem diálogo. Recarregando o pedido para conferir a alteração antes de continuar.",
                        OperationStatus.Information,
                        vehicle);
                    break;
                }
            }
            else
            {
                orphanBackdropPolls = 0;
            }

            if (attempt is 19 or 59 or 119 or 179)
            {
                ReportStatus(
                    recordedAtLeastOnce
                        ? "A alteração já aparece no pedido. Aguardando a página da ANTT terminar de atualizar antes da próxima placa."
                        : "Aguardando a ANTT registrar a alteração e estabilizar a página do pedido.",
                    OperationStatus.Information,
                    vehicle);
            }

            await Task.Delay(StandardPortalPollDelayMs);
        }

        var orderUrl = GetKnownVehicleOrderUrl();
        if (!string.IsNullOrWhiteSpace(orderUrl) && PortalWebView.CoreWebView2 is not null)
        {
            ReportStatus(
                orphanBackdropDetected
                    ? "Recuperando a tela escurecida do pedido e confirmando se a placa já foi registrada."
                    : "A atualização da ANTT ultrapassou o tempo normal. Recarregando o pedido para confirmar a alteração antes de continuar.",
                OperationStatus.Information,
                vehicle);
            for (var reloadAttempt = 1; reloadAttempt <= MaximumVehicleProcessingAttempts; reloadAttempt++)
            {
                try
                {
                    PortalWebView.CoreWebView2.Stop();
                    PortalWebView.CoreWebView2.Navigate(orderUrl);
                    if (await WaitForCleanOrderPageAsync() &&
                        await IsVehicleOperationRecordedAsync(vehicle))
                    {
                        return true;
                    }
                }
                catch
                {
                    // A próxima tentativa recarrega novamente a mesma página do pedido.
                }

                await Task.Delay(StandardActionRetryInterval);
            }
        }

        ReportStatus(
            "A ANTT não apresentou a placa registrada em uma página estável. A próxima placa não será iniciada nesta tela.",
            OperationStatus.Error,
            vehicle,
            addToHistory: true);
        return false;
    }

    private void AddCompletedVehicle(RntrcVehicleOperation vehicle)
    {
        if (!_completedVehicles.Any(item =>
                item.OperationType == vehicle.OperationType &&
                string.Equals(item.Plate, vehicle.Plate, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Renavam, vehicle.Renavam, StringComparison.Ordinal)))
        {
            _completedVehicles.Add(vehicle);
        }
    }

    private async Task CancelEmptyOrderAutomaticallyAsync()
    {
        ReportStatus(
            $"As {_vehicles.Count} placa(s) terminaram com erro. O pedido vazio será cancelado automaticamente em 15 segundos e o extrato atual será enviado por e-mail.",
            OperationStatus.Information);
        await Task.Delay(EmptyOrderCancellationDelay);
        if (!IsLoaded)
        {
            return;
        }

        var cancelAttempts = 0;
        var confirmationAttempts = 0;
        var missingCancelChecks = 0;
        var lastCancelClickUtc = DateTime.MinValue;
        var lastConfirmationClickUtc = DateTime.MinValue;
        for (var attempt = 0; attempt < StandardPortalPollAttempts; attempt++)
        {
            var currentPath = PortalWebView.Source?.AbsolutePath.TrimEnd('/') ?? string.Empty;
            if (confirmationAttempts > 0 &&
                (string.IsNullOrEmpty(currentPath) ||
                 currentPath.Equals("/Transportador/GerenciarFrota", StringComparison.OrdinalIgnoreCase)))
            {
                await ContinueWithErrorReportAfterEmptyCancellationAsync();
                return;
            }

            var confirmationSent = confirmationAttempts > 0 ? "true" : "false";
            var allowCancelClick = cancelAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastCancelClickUtc >= StandardActionRetryInterval;
            var allowConfirmationClick = confirmationAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastConfirmationClickUtc >= StandardActionRetryInterval;
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                (() => {
                  const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                  const normalize = value => (value || '').normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                  const pageText = normalize(document.body?.innerText || '');
                  if (pageText.includes('OPEDIDOFOICANCELADOCOMSUCESSO') ||
                      pageText.includes('PEDIDOCANCELADO') ||
                      pageText.includes('SITUACAODOPEDIDOCANCELADO')) {
                    return 'cancelled';
                  }
                  const error = [...document.querySelectorAll(
                    '.toast-error, .toast-danger, .alert-danger, .validation-summary-errors, [role="alert"]')]
                    .filter(visible)
                    .find(element => {
                      const text = normalize(element.innerText || element.textContent);
                      return text && /(ERRO|FALHA|RECUSAD|IMPOSSIVEL|NAOPERMITID)/.test(text);
                    });
                  if (error) return 'error:' + String(error.innerText || error.textContent).trim().slice(0, 500);
                  const dialog = [...document.querySelectorAll('.modal, .swal2-container, [role="dialog"]')]
                    .filter(visible)
                    .find(element => {
                      const text = normalize(element.innerText || element.textContent);
                      return text.includes('CANCELARPEDIDO') ||
                        text.includes('CONFIRMAOCANCELAMENTODESSEPEDIDO');
                    });
                  if (dialog) {
                    if (!{{(allowConfirmationClick ? "true" : "false")}}) return 'confirmation_visible';
                    const confirm = [...dialog.querySelectorAll('button, input[type="submit"], input[type="button"]')]
                      .find(element => visible(element) && !element.disabled &&
                        /^(SIM|CONFIRMAR|CANCELARPEDIDO)$/.test(normalize(element.innerText || element.value)));
                    if (!confirm) return 'missing_confirmation';
                    confirm.click();
                    return 'confirmation_clicked';
                  }

                  if ({{confirmationSent}}) return 'waiting_after_confirmation';
                  const cancel = [...document.querySelectorAll('button, input[type="submit"], input[type="button"]')]
                    .find(element => visible(element) && !element.disabled &&
                      normalize(element.innerText || element.value) === 'CANCELARPEDIDO');
                  if (!cancel) return 'missing_cancel';
                  if (!{{(allowCancelClick ? "true" : "false")}}) return 'cancel_visible';
                  cancel.click();
                  return 'cancel_clicked';
                })()
                """);
            }
            catch
            {
                result = null;
            }

            if (result == "cancelled")
            {
                await ContinueWithErrorReportAfterEmptyCancellationAsync();
                return;
            }

            if (result == "cancel_clicked")
            {
                cancelAttempts++;
                lastCancelClickUtc = DateTime.UtcNow;
                ReportStatus(cancelAttempts == 1
                    ? "Cancelar Pedido acionado. Aguardando a confirmação."
                    : $"A confirmação não abriu; repetindo Cancelar Pedido ({cancelAttempts}/{StandardActionAttempts}).");
            }
            else if (result == "confirmation_clicked")
            {
                confirmationAttempts++;
                lastConfirmationClickUtc = DateTime.UtcNow;
                ReportStatus(confirmationAttempts == 1
                    ? "Cancelamento confirmado. Aguardando a resposta final da ANTT."
                    : $"O diálogo permaneceu aberto; repetindo Sim ({confirmationAttempts}/{StandardActionAttempts}).");
            }
            else if (result == "missing_cancel")
            {
                missingCancelChecks++;
                if (missingCancelChecks >= 20)
                {
                    _automationPaused = true;
                    ReportStatus(
                        "Todas as placas terminaram com erro, mas o botão Cancelar Pedido não apareceu após 10 segundos.",
                        OperationStatus.Error,
                        addToHistory: true);
                    return;
                }
            }
            else if (result?.StartsWith("error:", StringComparison.Ordinal) == true)
            {
                _automationPaused = true;
                ReportStatus("A ANTT recusou o cancelamento do pedido vazio: " + result[6..], OperationStatus.Error, addToHistory: true);
                return;
            }

            if (result == "cancel_visible" && cancelAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastCancelClickUtc >= StandardActionRetryInterval)
            {
                _automationPaused = true;
                ReportStatus($"A confirmação não abriu após {StandardActionAttempts} tentativas em Cancelar Pedido.", OperationStatus.Error, addToHistory: true);
                return;
            }

            if (result == "confirmation_visible" && confirmationAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastConfirmationClickUtc >= StandardActionRetryInterval)
            {
                _automationPaused = true;
                ReportStatus($"O pedido não foi cancelado após {StandardActionAttempts} tentativas no botão Sim.", OperationStatus.Error, addToHistory: true);
                return;
            }

            await Task.Delay(StandardPortalPollDelayMs);
        }

        _automationPaused = true;
        ReportStatus(
            confirmationAttempts > 0
                ? "A confirmação de cancelamento foi enviada, mas a ANTT não mostrou o estado cancelado no tempo esperado. Confira o pedido."
                : "A ANTT não exibiu a confirmação esperada para cancelar o pedido vazio. O pedido foi mantido aberto.",
            OperationStatus.Error,
            addToHistory: true);
    }

    private async Task ContinueWithErrorReportAfterEmptyCancellationAsync()
    {
        await _activeOrderOwnershipService.ClearAsync();
        _orderOwnershipMarked = false;
        _finalizationTriggered = true;
        _sendErrorReportAfterEmptyCancellation = true;
        BeginErrorReportExtractPerformanceMeasurement();
        _automaticBatchStarted = false;
        PrepareButton.IsEnabled = false;
        ReportStatus(
            "Pedido vazio cancelado na ANTT. Consultando o extrato atual para enviar o relatório das placas com erro.",
            OperationStatus.Success);
        _ = RunErrorReportExtractFlowAsync();
    }

    private async Task RunErrorReportExtractFlowAsync()
    {
        for (var attempt = 0; attempt < 20 && IsLoaded; attempt++)
        {
            await Task.Delay(attempt == 0 ? 750 : 250);
            if (_emailSentForBatch || _emailDispatchInProgress || _automationPaused || !IsLoaded)
            {
                return;
            }

            await TryRunExtractOnlyFlowAsync();
            if (_automaticBatchStarted || _finalizationOpened || _extractDownloadRequested ||
                _directExtractDownloadInProgress || _emailSentForBatch || _emailDispatchInProgress)
            {
                return;
            }
        }

        _automationPaused = true;
        const string failureMessage =
            "O pedido vazio foi cancelado, mas não foi possível iniciar a consulta do extrato para enviar o relatório de erros.";
        ReportStatus(
            failureMessage,
            OperationStatus.Error,
            addToHistory: true);
        await CompleteErrorReportExtractPerformanceAsync(
            succeeded: false,
            failureMessage);
    }

    private void BeginErrorReportExtractPerformanceMeasurement()
    {
        if (_errorReportExtractPerformance is not null)
        {
            return;
        }

        var startedAt = DateTime.Now;
        var measurementId = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var openingRecord = new OperationRecord(
            "EXTRATO — APÓS PEDIDO COM ERRO",
            "Início da solicitação",
            startedAt,
            OperationStatus.Information,
            $"Medição: {measurementId}. Tipo: Extrato após pedido com erro. " +
            $"Início: {startedAt:dd/MM/yyyy HH:mm:ss.fff}. Itens: 1.",
            GovUserName: _requestingGovUserName);
        _errorReportExtractPerformance = new PortalPerformanceSession(
            measurementId,
            startedAt,
            SavePortalPerformanceRecordAsync(openingRecord));
    }

    private async Task CompleteErrorReportExtractPerformanceAsync(
        bool succeeded,
        string resultSummary)
    {
        var session = _errorReportExtractPerformance;
        if (session is null || _errorReportExtractPerformanceCompleted)
        {
            return;
        }

        _errorReportExtractPerformanceCompleted = true;
        var finishedAt = DateTime.Now;
        var duration = finishedAt - session.StartedAt;
        await session.OpeningRecordWriteTask;
        var completionRecord = new OperationRecord(
            "EXTRATO — APÓS PEDIDO COM ERRO",
            $"Conclusão em {OrderPerformanceEntry.FormatDuration(duration)}",
            finishedAt,
            succeeded ? OperationStatus.Success : OperationStatus.Error,
            $"Medição: {session.MeasurementId}. Tipo: Extrato após pedido com erro. " +
            $"Início: {session.StartedAt:dd/MM/yyyy HH:mm:ss.fff}. " +
            $"Fim: {finishedAt:dd/MM/yyyy HH:mm:ss.fff}. " +
            $"Duração total: {OrderPerformanceEntry.FormatDuration(duration)}. Itens: 1. " +
            $"Resultado: {resultSummary}",
            GovUserName: _requestingGovUserName);
        await SavePortalPerformanceRecordAsync(completionRecord);
    }

    private async Task SavePortalPerformanceRecordAsync(OperationRecord record)
    {
        try
        {
            await _historyStorageService.SaveAsync(record);
        }
        catch
        {
            // A medição não pode interromper a emissão do extrato nem o envio do e-mail.
        }
    }

    private async Task<bool> CloseVehicleFormIfOpenAsync(bool reportFailure = true)
    {
        var closeAttempts = 0;
        var confirmationAttempts = 0;
        var lastCloseClickUtc = DateTime.MinValue;
        var lastConfirmationClickUtc = DateTime.MinValue;
        for (var attempt = 0; attempt < VehicleFormClosePollAttempts; attempt++)
        {
            var allowCloseClick = closeAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastCloseClickUtc >= StandardActionRetryInterval;
            var allowConfirmationClick = confirmationAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastConfirmationClickUtc >= StandardActionRetryInterval;
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                    (() => {
                      const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                      const normalize = value => (value || '').normalize('NFD')
                        .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                      const vehicleModal = [...document.querySelectorAll(
                        '#manterVeiculoModal, .modal, [role="dialog"]')]
                        .filter(visible)
                        .find(element => normalize(element.innerText || element.textContent).includes('DADOSDOVEICULO'));
                      if (!visible(vehicleModal)) return 'closed';

                      const confirmation = [...document.querySelectorAll(
                        '.bootbox.modal, .swal2-container, .jconfirm, [role="dialog"]')]
                        .filter(element => visible(element) && element !== vehicleModal)
                        .find(element => [...element.querySelectorAll(
                          'button, input[type="submit"], input[type="button"]')]
                          .some(button => visible(button) &&
                            /^(SIM|CONFIRMAR)$/.test(normalize(button.innerText || button.value))));
                      if (confirmation) {
                        if (!{{(allowConfirmationClick ? "true" : "false")}}) return 'confirmation_visible';
                        const confirm = [...confirmation.querySelectorAll(
                          'button, input[type="submit"], input[type="button"]')]
                          .find(button => visible(button) && !button.disabled &&
                            /^(SIM|CONFIRMAR)$/.test(normalize(button.innerText || button.value)));
                        if (!confirm) return 'waiting_confirmation';
                        confirm.click();
                        return 'confirmation_clicked';
                      }

                      const close = [...vehicleModal.querySelectorAll('button')]
                        .find(button => visible(button) &&
                          (normalize(button.innerText || button.title || button.getAttribute('aria-label')) === 'FECHAR' ||
                           button.classList.contains('close')));
                      if (!close || close.disabled) return 'waiting_close';
                      if (!{{(allowCloseClick ? "true" : "false")}}) return 'close_visible';
                      close.click();
                      return 'close_clicked';
                    })()
                    """);
            }
            catch
            {
                result = null;
            }

            if (result == "closed")
            {
                return true;
            }

            if (result == "close_clicked")
            {
                closeAttempts++;
                lastCloseClickUtc = DateTime.UtcNow;
            }
            else if (result == "confirmation_clicked")
            {
                confirmationAttempts++;
                lastConfirmationClickUtc = DateTime.UtcNow;
            }

            if (result == "close_visible" && closeAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastCloseClickUtc >= StandardActionRetryInterval)
            {
                break;
            }

            if (result == "confirmation_visible" && confirmationAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastConfirmationClickUtc >= StandardActionRetryInterval)
            {
                break;
            }

            await Task.Delay(StandardPortalPollDelayMs);
        }

        if (reportFailure)
        {
            ReportStatus(
                "Não foi possível fechar o formulário recusado após as tentativas automáticas.",
                OperationStatus.Error,
                CurrentVehicle,
                addToHistory: true);
        }
        return false;
    }

    private async Task<bool> ProcessVehicleAutomaticallyAsync(RntrcVehicleOperation vehicle)
    {
        var prepared = vehicle.OperationType == OperationType.Include
            ? await PrepareInclusionAsync(vehicle)
            : await PrepareExclusionAsync(vehicle);
        var completedFromOrderList = false;
        if (!prepared && await IsVehicleOperationRecordedAsync(vehicle))
        {
            completedFromOrderList = true;
            ReportStatus(
                "A etapa visual não respondeu, mas a alteração já consta na lista do pedido. Validando a estabilidade da página.",
                OperationStatus.Information,
                vehicle);
        }
        else if (!prepared)
        {
            return false;
        }

        var completedByTransfer = !completedFromOrderList &&
            vehicle.OperationType == OperationType.Include &&
            _completedTransfers.Remove(GetVehicleKey(vehicle));
        var completed = completedFromOrderList || completedByTransfer
            ? true
            : vehicle.OperationType == OperationType.Include
                ? await CompleteInclusionAutomaticallyAsync(vehicle)
                : await CompleteExclusionAutomaticallyAsync(vehicle);
        if (!completed && await IsVehicleOperationRecordedAsync(vehicle))
        {
            completed = true;
            ReportStatus(
                "A confirmação visual demorou, mas a alteração foi localizada na lista do pedido da ANTT.",
                OperationStatus.Information,
                vehicle);
        }

        if (!completed)
        {
            return false;
        }

        if (!await WaitForVehicleCommitBarrierAsync(vehicle))
        {
            return false;
        }

        ReportStatus(
            completedFromOrderList
                ? "Alteração confirmada na lista do pedido da ANTT após a recuperação da etapa visual."
                : completedByTransfer
                ? "Vínculo anterior removido e inclusão registrada na Coopertral pela sequência confirmada pela ANTT."
                : vehicle.OperationType == OperationType.Include
                ? "Inclusão registrada automaticamente no pedido da ANTT."
                : "Exclusão registrada automaticamente no pedido da ANTT.",
            OperationStatus.Success,
            vehicle,
            addToHistory: true);
        return true;
    }

    private async Task<bool> CompleteInclusionAutomaticallyAsync(RntrcVehicleOperation vehicle)
    {
        await Task.Delay(900);
        var plate = JsonSerializer.Serialize(vehicle.Plate);
        var renavam = JsonSerializer.Serialize(vehicle.Renavam);
        var saveAttempts = 0;
        var lastSaveClickUtc = DateTime.MinValue;

        for (var attempt = 0; attempt < StandardPortalPollAttempts; attempt++)
        {
            var saveAttempted = saveAttempts > 0 ? "true" : "false";
            var allowSaveClick = saveAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastSaveClickUtc >= StandardActionRetryInterval;
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                (() => {
                  const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                  const normalizeText = value => (value || '').replace(/\s+/g, ' ').trim();
                  const normalizeSearch = value => normalizeText(value).normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase();
                  const normalizeCode = value => normalizeSearch(value).replace(/[^A-Z0-9]/g, '');
                  const expectedPlate = normalizeCode({{plate}});
                  const expectedRenavam = normalizeCode({{renavam}});
                  const notices = [...document.querySelectorAll([
                    '.alert', '.toast', '[role="alert"]', '.swal2-container',
                    '.notification', '.notify', '.validation-summary-errors',
                    '.field-validation-error', '.text-danger', '.error-message'
                  ].join(','))].filter(visible);
                  const error = notices.find(element => {
                    const message = normalizeSearch(element.innerText || element.textContent);
                    const errorStyle = element.matches([
                      '.alert-danger', '.toast-error', '.toast-danger', '.swal2-error',
                      '.validation-summary-errors', '.field-validation-error',
                      '.text-danger', '.notification-error', '.notify-error', '.error-message'
                    ].join(','));
                    return message && (errorStyle ||
                      /(ERRO|FALHA|INVALID|JA CADASTRAD|DUPLICAD|OBRIGATOR|NAO LOCALIZAD|RECUSAD|BLOQUEAD|INCONSIST|IMPOSSIVEL|INDISPONIVEL|NAO PERMITID|DIVERG)/.test(message));
                  });
                  if (error) return 'error:' + normalizeText(error.innerText || error.textContent).slice(0, 500);

                  const success = notices.find(element => {
                    const message = normalizeCode(element.innerText || element.textContent);
                    const successStyle = element.matches([
                      '.alert-success', '.toast-success', '.swal2-success',
                      '.notification-success', '.notify-success'
                    ].join(','));
                    return message && (message.includes('REGISTROINCLUIDOCOMSUCESSO') ||
                      (successStyle && message.includes('INCLUID') && message.includes('SUCESSO')));
                  });
                  if ({{saveAttempted}} && success) {
                    return 'success:' + normalizeText(success.innerText || success.textContent).slice(0, 300);
                  }

                  const table = document.querySelector('#veiculoPedidoLista');
                  if ({{saveAttempted}} && table) {
                    let headerCells = [...table.querySelectorAll('thead th')];
                    if (!headerCells.length) {
                      const firstRow = table.querySelector('tr');
                      headerCells = firstRow ? [...firstRow.querySelectorAll('th, td')] : [];
                    }
                    const headers = headerCells.map(cell => normalizeCode(cell.textContent));
                    const operationIndex = headers.findIndex(header => header === 'OPERACAO');
                    const plateIndex = headers.findIndex(header => header === 'PLACA');
                    const renavamIndex = headers.findIndex(header => header === 'RENAVAM');
                    if (plateIndex >= 0 && renavamIndex >= 0) {
                      const recorded = [...table.querySelectorAll('tbody tr, tr')]
                        .filter((row, index, all) => row.querySelector('td') && all.indexOf(row) === index)
                        .some(row => {
                          const cells = [...row.querySelectorAll('td')];
                          const operation = operationIndex >= 0 ? normalizeCode(cells[operationIndex]?.textContent) : '';
                          return (!operation || operation === 'INCLUSAO') &&
                            normalizeCode(cells[plateIndex]?.textContent) === expectedPlate &&
                            normalizeCode(cells[renavamIndex]?.textContent) === expectedRenavam;
                        });
                      if (recorded) return 'recorded';
                    }
                  }

                  const busySelectors = [
                    '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                    '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                    '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                  ];
                  const pageBusy = document.readyState === 'loading' ||
                    (window.jQuery && window.jQuery.active > 0) ||
                    busySelectors.some(selector =>
                      [...document.querySelectorAll(selector)].some(visible));
                  if (pageBusy) return 'loading';

                  const modal = [...document.querySelectorAll(
                    '#manterVeiculoModal, .modal, [role="dialog"]')]
                    .filter(visible)
                    .find(element => normalizeCode(element.innerText || element.textContent).includes('DADOSDOVEICULO'));
                  if (!visible(modal)) return {{saveAttempted}} ? 'waiting_after_close' : 'waiting';

                  const plateInput = modal.querySelector('#Placa');
                  const renavamInput = modal.querySelector('#Renavam');
                  if (normalizeCode(plateInput?.value) !== expectedPlate ||
                      normalizeCode(renavamInput?.value) !== expectedRenavam) {
                    return 'vehicle_identity_not_ready';
                  }
                  const cooperativeOwner = modal.querySelector('#PossuidorVeiculo1');
                  if (!cooperativeOwner) return 'owner_missing';
                  const save = [...modal.querySelectorAll('button')]
                    .find(element => visible(element) &&
                      normalizeCode(element.innerText || element.textContent) === 'SALVAR');
                  const chassi = modal.querySelector('#Chassi');
                  const year = modal.querySelector('#AnoFabricacao');
                  const returnedDataPresent =
                    normalizeCode(chassi?.value).length >= 5 ||
                    /^\d{4}$/.test(normalizeCode(year?.value));
                  if (!returnedDataPresent ||
                      (cooperativeOwner.disabled && (!save || save.disabled))) {
                    return 'vehicle_data_not_ready';
                  }
                  if (!cooperativeOwner.disabled && !cooperativeOwner.checked) {
                    cooperativeOwner.click();
                    return 'owner_selected';
                  }

                  if (!save || save.disabled) return 'waiting';
                  if (!{{(allowSaveClick ? "true" : "false")}}) return 'save_visible';
                  save.click();
                  return 'clicked';
                })()
                """);
            }
            catch
            {
                result = null;
            }

            if (result == "recorded" || result?.StartsWith("success:", StringComparison.Ordinal) == true)
            {
                return true;
            }

            if (result == "clicked")
            {
                saveAttempts++;
                lastSaveClickUtc = DateTime.UtcNow;
                ReportStatus(
                    saveAttempts == 1
                        ? "Salvar acionado. Aguardando a confirmação da inclusão pela ANTT."
                        : $"A inclusão ainda não foi confirmada; repetindo Salvar ({saveAttempts}/{StandardActionAttempts}).",
                    OperationStatus.Information,
                    vehicle);
            }
            else if (result == "owner_selected")
            {
                ReportStatus(
                    "Cooperado confirmado. Aguardando o botão Salvar ficar disponível.",
                    OperationStatus.Information,
                    vehicle);
                await WaitForPortalIdleAsync(160);
            }
            else if (result?.StartsWith("error:", StringComparison.Ordinal) == true)
            {
                HandleInclusionPortalError(vehicle, result[6..].TrimStart('×', ' '));
                return false;
            }

            if (result == "save_visible" && saveAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastSaveClickUtc >= StandardActionRetryInterval)
            {
                ReportStatus(
                    $"A ANTT manteve o formulário aberto após {StandardActionAttempts} tentativas no botão Salvar.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result is null && attempt is 10 or 30 or 60)
            {
                ReportStatus("O portal não respondeu durante o salvamento. Mantendo a etapa e tentando novamente.", OperationStatus.Information, vehicle);
            }

            await Task.Delay(StandardPortalPollDelayMs);
        }

        ReportStatus(saveAttempts > 0
                ? "O botão Salvar foi acionado, mas a ANTT não confirmou a inclusão com a mensagem de sucesso nem exibiu a placa na lista do pedido. Confira o aviso mostrado no portal e tente novamente."
                : "A ANTT deixou campos obrigatórios sem preenchimento ou não liberou o botão Salvar. Complete o que estiver destacado e use Tentar novamente.",
            OperationStatus.Error,
            vehicle,
            addToHistory: true);
        return false;
    }

    private async Task<bool> CompleteExclusionAutomaticallyAsync(RntrcVehicleOperation vehicle)
    {
        var plate = JsonSerializer.Serialize(vehicle.Plate);
        var renavam = JsonSerializer.Serialize(vehicle.Renavam);
        var removeAttempts = 1;
        var lastRemoveClickUtc = DateTime.UtcNow;
        var confirmationAttempts = 0;
        var lastConfirmationClickUtc = DateTime.MinValue;
        const int maximumConfirmationAttempts = StandardActionAttempts;

        for (var attempt = 0; attempt < StandardPortalPollAttempts; attempt++)
        {
            var confirmationSent = confirmationAttempts > 0;
            var allowRemoveClick = removeAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastRemoveClickUtc >= StandardActionRetryInterval;
            var allowConfirmationClick = confirmationAttempts < maximumConfirmationAttempts &&
                DateTime.UtcNow - lastConfirmationClickUtc >= StandardActionRetryInterval;
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                (() => {
                  const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                  const normalize = value => (value || '').normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                  const expectedPlate = normalize({{plate}});
                  const expectedRenavam = normalize({{renavam}});
                  const notices = [...document.querySelectorAll(
                    '.toast-success, .alert-success, .notification-success, .notify-success, [role="alert"]')]
                    .filter(visible);
                  const successfulExclusion = notices.find(element => {
                    const text = normalize(element.innerText || element.textContent);
                    return text.includes('REGISTROEXCLUIDOCOMSUCESSO') ||
                      (text.includes('EXCLUID') && text.includes('SUCESSO'));
                  });
                  if ({{(confirmationSent ? "true" : "false")}} && successfulExclusion) {
                    return 'success';
                  }
                  const portalError = [...document.querySelectorAll(
                    '.toast-error, .toast-danger, .alert-danger, .validation-summary-errors, .field-validation-error, .text-danger')]
                    .filter(visible)
                    .find(element => normalize(element.innerText || element.textContent));
                  if (portalError) return 'error:' + String(portalError.innerText || portalError.textContent).trim().slice(0, 500);
                  const dialogs = [...document.querySelectorAll('.modal, .swal2-container, [role="dialog"]')].filter(visible);
                  const dialog = dialogs.find(element => {
                    const text = normalize(element.innerText);
                    const mappedConfirmation =
                      text.includes('EXCLUIRVEICULO') &&
                      text.includes('CONFIRMAAEXCLUSAODESTEREGISTRO');
                    const exclusionConfirmation =
                      (text.includes('EXCLUIR') || text.includes('EXCLUSAO') || text.includes('REMOVER')) &&
                      (text.includes('CONFIRMA') || text.includes('TEMCERTEZA'));
                    return (mappedConfirmation || exclusionConfirmation) &&
                      (!text.includes('PLACA') || text.includes(expectedPlate));
                  });
                  if (!dialog) {
                    const table = document.querySelector('#veiculoPedidoLista');
                    if (!table) return {{(confirmationSent ? "'waiting_after_close'" : "'closed'")}};
                    let headerCells = [...table.querySelectorAll('thead th')];
                    if (!headerCells.length) {
                      const firstRow = table.querySelector('tr');
                      headerCells = firstRow ? [...firstRow.querySelectorAll('th, td')] : [];
                    }
                    const headers = headerCells.map(cell => normalize(cell.textContent));
                    const operationIndex = headers.findIndex(header => header === 'OPERACAO');
                    const plateIndex = headers.findIndex(header => header === 'PLACA');
                    const renavamIndex = headers.findIndex(header => header === 'RENAVAM');
                    if (operationIndex < 0 || plateIndex < 0 || renavamIndex < 0) {
                      return {{(confirmationSent ? "'waiting_after_close'" : "'closed'")}};
                    }
                    const targetRow = [...table.querySelectorAll('tbody tr, tr')]
                      .filter((row, index, all) => row.querySelector('td') && all.indexOf(row) === index)
                      .find(row => {
                        const cells = [...row.querySelectorAll('td')];
                        return normalize(cells[plateIndex]?.textContent) === expectedPlate &&
                          normalize(cells[renavamIndex]?.textContent) === expectedRenavam;
                      });
                    if (!targetRow) return {{(confirmationSent ? "'waiting_after_close'" : "'closed'")}};
                    const cells = [...targetRow.querySelectorAll('td')];
                    if (normalize(cells[operationIndex]?.textContent) === 'EXCLUSAO') return 'recorded';
                    const remove = [...targetRow.querySelectorAll('a, button')]
                      .filter(visible)
                      .find(control => {
                        const identity = normalize([
                          control.innerText,
                          control.title,
                          control.getAttribute('aria-label'),
                          control.className
                        ].join(' '));
                        return identity.includes('EXCLUIR') || identity.includes('REMOVER') ||
                          !!control.querySelector('.fa-trash, .fa-trash-alt, [class*="trash"]');
                      });
                    if (!remove) return 'remove_missing';
                    if (!{{(allowRemoveClick ? "true" : "false")}}) return 'remove_visible';
                    remove.click();
                    return 'remove_clicked';
                  }
                  const error = [...dialog.querySelectorAll('.field-validation-error, .validation-summary-errors, .alert-danger, .text-danger')]
                    .find(element => visible(element) && normalize(element.innerText));
                  if (error) return 'error:' + String(error.innerText || '').trim().slice(0, 300);
                  const busySelectors = [
                    '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                    '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                    '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                  ];
                  const pageBusy = document.readyState === 'loading' ||
                    (window.jQuery && window.jQuery.active > 0) ||
                    busySelectors.some(selector =>
                      [...document.querySelectorAll(selector)].some(visible));
                  if (pageBusy) return 'waiting';
                  if (!{{(allowConfirmationClick ? "true" : "false")}}) return 'confirmation_visible';
                  const buttons = [...dialog.querySelectorAll('button, input[type="submit"], input[type="button"]')]
                    .filter(element => visible(element) && !element.disabled);
                  const confirm = buttons.find(element => normalize(element.innerText || element.value) === 'SIM') ||
                    buttons.find(element => /^(CONFIRMAR|EXCLUIR|REMOVER)$/.test(normalize(element.innerText || element.value)));
                  if (!confirm || confirm.disabled) return 'waiting';
                  confirm.click();
                  return 'clicked';
                })()
                """);
            }
            catch
            {
                result = null;
            }

            if (result is "recorded" or "success")
            {
                return true;
            }

            if (result == "clicked")
            {
                confirmationAttempts++;
                lastConfirmationClickUtc = DateTime.UtcNow;
                ReportStatus(
                    confirmationAttempts == 1
                        ? "Confirmação enviada à ANTT. Aguardando a exclusão ser registrada."
                        : $"A confirmação continuou aberta; repetindo o clique em Sim (tentativa {confirmationAttempts} de {maximumConfirmationAttempts}).",
                    OperationStatus.Information,
                    vehicle);
            }
            else if (result == "remove_clicked")
            {
                removeAttempts++;
                lastRemoveClickUtc = DateTime.UtcNow;
                ReportStatus(
                    $"A confirmação não abriu; repetindo a exclusão do veículo ({removeAttempts}/{StandardActionAttempts}).",
                    OperationStatus.Information,
                    vehicle);
            }
            else if (result?.StartsWith("error:", StringComparison.Ordinal) == true)
            {
                ReportStatus(
                    "A ANTT recusou a exclusão: " + result[6..],
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result == "remove_visible" && removeAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastRemoveClickUtc >= StandardActionRetryInterval)
            {
                ReportStatus(
                    $"A janela de confirmação não abriu após {StandardActionAttempts} tentativas na ação Excluir.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result == "confirmation_visible" &&
                confirmationAttempts >= maximumConfirmationAttempts &&
                DateTime.UtcNow - lastConfirmationClickUtc >= StandardActionRetryInterval)
            {
                ReportStatus(
                    $"A janela de confirmação permaneceu aberta após {maximumConfirmationAttempts} tentativas automáticas no botão Sim.",
                    OperationStatus.Error,
                    vehicle,
                    addToHistory: true);
                return false;
            }

            if (result is null && attempt is 5 or 15 or 30)
            {
                ReportStatus(
                    "O portal não respondeu durante a confirmação. Mantendo a mesma etapa e tentando novamente.",
                    OperationStatus.Information,
                    vehicle);
            }

            await Task.Delay(StandardPortalPollDelayMs);
        }

        ReportStatus(
            $"A confirmação de exclusão não terminou após {confirmationAttempts} tentativa(s). Confira o aviso da ANTT e use Tentar novamente.",
            OperationStatus.Error,
            vehicle,
            addToHistory: true);
        return false;
    }

    private async Task ConfirmAndFinalizeAutomaticallyAsync()
    {
        if (_finalizationTriggered)
        {
            return;
        }

        if (_completedVehicles.Count == 0)
        {
            await CancelEmptyOrderAutomaticallyAsync();
            return;
        }

        var operations = string.Join(
            "; ",
            _completedVehicles.Select(vehicle =>
                $"{(vehicle.OperationType == OperationType.Include ? "INCLUIR" : "EXCLUIR")} {vehicle.Plate}"));
        var failedCount = _vehicles.Count - _completedVehicles.Count;
        var resultSummary = failedCount > 0
            ? $"{_completedVehicles.Count} alteração(ões) foi(ram) registrada(s) e {failedCount} placa(s) terminou(aram) com erro."
            : "Todas as alterações foram registradas no pedido da ANTT.";
        ReportStatus(
            $"{resultSummary} Finalizando automaticamente o pedido: {operations}.",
            OperationStatus.Information);

        var openAttempts = 0;
        var confirmationAttempts = 0;
        var lastOpenClickUtc = DateTime.MinValue;
        var lastConfirmationClickUtc = DateTime.MinValue;
        var finalized = false;
        for (var attempt = 0; attempt < StandardPortalPollAttempts; attempt++)
        {
            var confirmationSent = confirmationAttempts > 0 ? "true" : "false";
            var finalizationStarted = openAttempts > 0 || confirmationAttempts > 0 ? "true" : "false";
            var allowOpenClick = openAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastOpenClickUtc >= StandardActionRetryInterval;
            var allowConfirmationClick = confirmationAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastConfirmationClickUtc >= StandardActionRetryInterval;
            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                (() => {
                  const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                  const normalize = value => (value || '').normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                  const notices = [...document.querySelectorAll(
                    '.toast, .alert, [role="alert"], .notification, .notify')].filter(visible);
                  const error = notices.find(element => {
                    const text = normalize(element.innerText || element.textContent);
                    const errorStyle = element.matches(
                      '.toast-error, .toast-danger, .alert-danger, .notification-error, .notify-error');
                    return text && (errorStyle || /(ERRO|FALHA|RECUSAD|IMPOSSIVEL|NAOPERMITID)/.test(text));
                  });
                  if (error) return 'error:' + String(error.innerText || error.textContent).trim().slice(0, 500);

                  const success = notices.some(element => {
                    const text = normalize(element.innerText || element.textContent);
                    return (text.includes('PEDIDO') && text.includes('FINALIZAD') && text.includes('SUCESSO')) ||
                      text.includes('PEDIDOFINALIZADOCOMSUCESSO');
                  });
                  const controls = [...document.querySelectorAll(
                    'a[href], button, input[type="submit"], input[type="button"]')].filter(visible);
                  const extractReady = controls.some(element =>
                    normalize(element.innerText || element.value || element.title).includes('EXTRATO'));
                  const evaluationReady = [...document.querySelectorAll(
                    '.ui-dialog, .bootbox.modal, .swal2-container, [role="dialog"]')]
                    .filter(visible)
                    .some(element => normalize(element.innerText || element.textContent).includes('AVALIACAO'));
                  const path = location.pathname.toUpperCase();
                  const summaryReady = path.startsWith('/TRANSPORTADOR/RESUMOPEDIDO/');
                  if ({{finalizationStarted}} &&
                      (success || extractReady || evaluationReady || summaryReady ||
                       !path.startsWith('/TRANSPORTADOR/PEDIDO/'))) {
                    return 'finalized';
                  }

                  if (document.readyState === 'loading' || (window.jQuery && window.jQuery.active > 0)) return 'loading';
                  const dialogs = [...document.querySelectorAll(
                    '.bootbox.modal, .modal, .swal2-container, [role="dialog"]')].filter(visible);
                  const dialog = dialogs.find(element => normalize(element.innerText).includes('FINALIZAR'));
                  if (dialog) {
                    if (!{{(allowConfirmationClick ? "true" : "false")}}) return 'confirmation_visible';
                    const confirm = [...dialog.querySelectorAll(
                      'button, input[type="submit"], input[type="button"]')]
                      .find(element => visible(element) && !element.disabled &&
                        /^(SIM|CONFIRMAR|FINALIZAR)$/.test(normalize(element.innerText || element.value)));
                    if (!confirm) return 'waiting_confirmation';
                    confirm.click();
                    return 'confirmation_clicked';
                  }

                  const button = controls.find(element =>
                    !element.disabled && normalize(element.innerText || element.value) === 'FINALIZARPEDIDO');
                  if (!button) return {{confirmationSent}} ? 'waiting_after_confirmation' : 'waiting_final_button';
                  if (!{{(allowOpenClick ? "true" : "false")}}) return 'final_button_visible';
                  button.click();
                  return 'final_button_clicked';
                })()
                """);
            }
            catch
            {
                result = null;
            }

            if (result == "finalized")
            {
                finalized = true;
                break;
            }

            if (result == "final_button_clicked")
            {
                openAttempts++;
                lastOpenClickUtc = DateTime.UtcNow;
                ReportStatus(openAttempts == 1
                    ? "Finalizar Pedido acionado. Aguardando a confirmação da ANTT."
                    : $"A confirmação não abriu; repetindo Finalizar Pedido ({openAttempts}/{StandardActionAttempts}).");
            }
            else if (result == "confirmation_clicked")
            {
                confirmationAttempts++;
                lastConfirmationClickUtc = DateTime.UtcNow;
                ReportStatus(confirmationAttempts == 1
                    ? "Confirmação final enviada. Aguardando a conclusão do pedido."
                    : $"A confirmação continuou aberta; repetindo o botão Sim ({confirmationAttempts}/{StandardActionAttempts}).");
            }
            else if (result?.StartsWith("error:", StringComparison.Ordinal) == true)
            {
                ReportStatus("A ANTT recusou a finalização: " + result[6..], OperationStatus.Error, addToHistory: true);
                _automationPaused = true;
                return;
            }

            if (result == "final_button_visible" && openAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastOpenClickUtc >= StandardActionRetryInterval)
            {
                break;
            }

            if (result == "confirmation_visible" && confirmationAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastConfirmationClickUtc >= StandardActionRetryInterval)
            {
                break;
            }

            await Task.Delay(StandardPortalPollDelayMs);
        }

        if (!finalized)
        {
            ReportStatus(
                $"A ANTT não confirmou a finalização após {openAttempts} tentativa(s) de abertura e {confirmationAttempts} tentativa(s) de confirmação.",
                OperationStatus.Error,
                addToHistory: true);
            _automationPaused = true;
            return;
        }

        _finalizationOpened = true;
        _finalizationTriggered = true;
        await _activeOrderOwnershipService.ClearAsync();
        _orderOwnershipMarked = false;
        ReportStatus(
            "Pedido confirmado na ANTT. Procurando automaticamente a emissão do extrato.",
            OperationStatus.Success,
            addToHistory: true);
        await Task.Delay(1200);
        await TryRequestExtractDownloadAsync();
    }

    private async Task TryRequestExtractDownloadAsync()
    {
        if (_extractDownloadRequested || _directExtractDownloadInProgress ||
            _emailSentForBatch || _emailDispatchInProgress)
        {
            return;
        }

        var evaluationAttempts = 0;
        var extractAttempts = 0;
        var directFallbackAttempted = false;
        var maximumExtractWaitReported = false;
        var lastEvaluationClickUtc = DateTime.MinValue;
        var lastExtractClickUtc = DateTime.MinValue;

        for (var attempt = 0; attempt < StandardPortalPollAttempts; attempt++)
        {
            if (_extractDownloadRequested || _directExtractDownloadInProgress ||
                _emailSentForBatch || _emailDispatchInProgress)
            {
                return;
            }

            if (PortalWebView.Source is { } currentUri &&
                TryGetDirectExtractUri(currentUri, out _))
            {
                if (currentUri.AbsolutePath.Equals("/PdfViewer", StringComparison.OrdinalIgnoreCase))
                {
                    // O PdfViewer inicializa a geração autenticada do documento. A
                    // ANTT passou a devolver HTTP 500 quando o endpoint final é lido
                    // antes de essa página terminar sua preparação.
                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
                _extractDownloadRequested = true;
                ReportStatus("Visualizador do extrato reconhecido. Baixando o PDF autenticado da ANTT.");
                if (!await DownloadExtractFromViewerAsync(currentUri))
                {
                    _extractDownloadRequested = false;
                }
                return;
            }

            if (_extractOnlyMode && _finalizationOpened && !directFallbackAttempted && attempt >= 20)
            {
                directFallbackAttempted = true;
                ReportStatus(
                    "O botão oficial demorou a responder. Tentando obter o mesmo extrato pelo endereço autenticado da ANTT.",
                    OperationStatus.Information);
                _extractDownloadRequested = true;
                if (await DownloadExtractFromViewerAsync(
                        CreateCurrentExtractUri(),
                        pauseAutomationOnFailure: false))
                {
                    return;
                }

                _extractDownloadRequested = false;
                ReportStatus(
                    "A contingência direta ainda não liberou o PDF. Retomando a procura pelo botão Emitir Extrato.",
                    OperationStatus.Information);
            }

            var allowEvaluationClick = evaluationAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastEvaluationClickUtc >= StandardActionRetryInterval;
            var allowExtractClick = extractAttempts < StandardActionAttempts &&
                DateTime.UtcNow - lastExtractClickUtc >= ExtractRequestRetryInterval;

            string? result;
            try
            {
                result = await ExecuteStringScriptAsync($$"""
                    (() => {
                      const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                      const normalize = value => (value || '').normalize('NFD')
                        .replace(/[\u0300-\u036f]/g, '').toUpperCase().replace(/[^A-Z0-9]/g, '');
                      const controlText = element => normalize([
                        element?.innerText,
                        element?.textContent,
                        element?.value,
                        element?.title,
                        element?.getAttribute('aria-label')
                      ].filter(Boolean).join(' '));

                      const error = [...document.querySelectorAll(
                        '.toast-error, .toast-danger, .alert-danger, .validation-summary-errors, [role="alert"]')]
                        .filter(visible)
                        .find(element => {
                          const text = normalize(element.innerText || element.textContent);
                          return text && /(ERRO|FALHA|RECUSAD|IMPOSSIVEL|NAOPERMITID)/.test(text);
                        });
                      if (error) return 'error:' + String(error.innerText || error.textContent).trim().slice(0, 500);

                      const dialogs = [...document.querySelectorAll(
                        '.ui-dialog, .bootbox.modal, .swal2-container, [role="dialog"]')].filter(visible);
                      const evaluation = dialogs.find(element => {
                        const text = normalize(element.innerText || element.textContent);
                        return text.includes('AVALIACAO') ||
                          (text.includes('AVALIAR') && text.includes('SERVICO'));
                      });
                      if (evaluation) {
                        const buttons = [...evaluation.querySelectorAll(
                          'button, input[type="button"], input[type="submit"]')].filter(visible);
                        const decline = buttons.find(element =>
                          normalize(element.innerText || element.value) === 'NAO') ||
                          buttons.find(element =>
                            normalize(element.innerText || element.value) === 'AVALIARDEPOIS');
                        if (!decline || decline.disabled) return 'waiting_evaluation';
                        if (!{{(allowEvaluationClick ? "true" : "false")}}) return 'evaluation_visible';
                        decline.click();
                        return 'evaluation_dismissed';
                      }

                      const mappedExtractSelector =
                        'div.card-body:nth-of-type(2) > div.row.pull-right:nth-of-type(3) > ' +
                        'div.col-sm-auto:nth-of-type(2) > div.form-group > button.btn.btn-blue';
                      const mappedExtractButton = document.querySelector(mappedExtractSelector);
                      const mappedExtractText = controlText(mappedExtractButton);
                      if (visible(mappedExtractButton) && !mappedExtractButton.disabled &&
                          mappedExtractButton.getAttribute('aria-disabled') !== 'true' &&
                          mappedExtractText.includes('EMITIREXTRATO')) {
                        if (!{{(allowExtractClick ? "true" : "false")}}) {
                          return 'mapped_extract_visible';
                        }
                        mappedExtractButton.scrollIntoView({ block: 'center', inline: 'center', behavior: 'auto' });
                        mappedExtractButton.click();
                        return 'mapped_clicked';
                      }

                      const candidates = [...document.querySelectorAll(
                        'a, button, input[type="button"], input[type="submit"], [role="button"]')]
                        .filter(element => visible(element) && !element.disabled &&
                          element.getAttribute('aria-disabled') !== 'true')
                        .map(element => ({ element, text: controlText(element) }))
                        .filter(item => item.text.includes('EXTRATO'));
                      const download = candidates.find(item =>
                        item.text.includes('EMITIREXTRATO') &&
                        !item.element.closest('nav, .navbar, .sidebar, .menu')) ||
                        candidates.find(item =>
                        item.text.includes('BAIXAR') || item.text.includes('DOWNLOAD') ||
                        item.text.includes('EMITIR') || item.text.includes('GERAR')) || candidates[0];
                      if (!download) return 'waiting';
                      const href = download.element.href || download.element.getAttribute('href');
                      if (href) return 'href:' + new URL(href, document.baseURI).href;
                      if (!{{(allowExtractClick ? "true" : "false")}}) return 'extract_visible';
                      download.element.scrollIntoView({ block: 'center', inline: 'center', behavior: 'auto' });
                      download.element.click();
                      return 'clicked';
                    })()
                    """);
            }
            catch
            {
                await Task.Delay(StandardPortalPollDelayMs);
                continue;
            }

            if (result == "evaluation_dismissed")
            {
                evaluationAttempts++;
                lastEvaluationClickUtc = DateTime.UtcNow;
                ReportStatus(evaluationAttempts == 1
                    ? "Avaliação opcional da ANTT fechada. Procurando o botão Emitir Extrato."
                    : $"A avaliação permaneceu aberta; repetindo Agora não ({evaluationAttempts}/{StandardActionAttempts}).");
                await Task.Delay(StandardPortalPollDelayMs);
                continue;
            }

            if (result?.StartsWith("href:", StringComparison.Ordinal) == true &&
                Uri.TryCreate(result[5..], UriKind.Absolute, out var viewerUri) &&
                TryGetDirectExtractUri(viewerUri, out _))
            {
                _extractDownloadRequested = true;
                ReportStatus("Emitir Extrato localizado. Baixando o PDF autenticado da ANTT.");
                if (!await DownloadExtractFromViewerAsync(viewerUri))
                {
                    _extractDownloadRequested = false;
                    if (_hideAutomationWindow)
                    {
                        _automationPaused = true;
                        ReportStatus(
                            "A ANTT abriu o visualizador, mas o download automático do PDF falhou após as tentativas previstas.",
                            OperationStatus.Error,
                            addToHistory: true);
                    }
                    else
                    {
                        ReportStatus(
                            "A ANTT abriu o visualizador, mas o download automático do PDF falhou. A tela oficial será aberta para permitir a tentativa manual.",
                            OperationStatus.Error,
                            addToHistory: true);
                        PortalWebView.CoreWebView2?.Navigate(viewerUri.AbsoluteUri);
                    }
                }
                return;
            }

            if (result is "clicked" or "mapped_clicked")
            {
                extractAttempts++;
                lastExtractClickUtc = DateTime.UtcNow;
                ReportStatus(extractAttempts == 1
                    ? result == "mapped_clicked"
                        ? "Botão Emitir Extrato mapeado acionado. Aguardando a abertura do PdfViewer."
                        : "Extrato solicitado à ANTT. Aguardando a nova tela ou o início do download."
                    : $"O visualizador não abriu; repetindo Emitir Extrato ({extractAttempts}/{StandardActionAttempts}).");
            }
            else if (result?.StartsWith("error:", StringComparison.Ordinal) == true)
            {
                var failureMessage = "A ANTT recusou a emissão do extrato: " + result[6..];
                if (!await SendEmailWithoutPdfAsync(failureMessage))
                {
                    _automationPaused = true;
                    ReportStatus(failureMessage, OperationStatus.Error, addToHistory: true);
                }
                return;
            }

            if (result == "evaluation_visible" && evaluationAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastEvaluationClickUtc >= StandardActionRetryInterval)
            {
                var failureMessage =
                    $"A avaliação opcional não fechou após {StandardActionAttempts} tentativas; o PDF não foi obtido.";
                if (!await SendEmailWithoutPdfAsync(failureMessage))
                {
                    _automationPaused = true;
                    ReportStatus(failureMessage, OperationStatus.Error, addToHistory: true);
                }
                return;
            }

            if ((result is "extract_visible" or "mapped_extract_visible") &&
                extractAttempts >= StandardActionAttempts &&
                DateTime.UtcNow - lastExtractClickUtc >= ExtractRequestRetryInterval &&
                !maximumExtractWaitReported)
            {
                maximumExtractWaitReported = true;
                ReportStatus(
                    "O comando Emitir Extrato já foi enviado nas tentativas de segurança. " +
                    "Aguardando o PdfViewer até o encerramento do prazo completo.",
                    OperationStatus.Information);
            }

            await Task.Delay(StandardPortalPollDelayMs);
        }

        var finalFailureMessage = _extractOnlyMode
            ? "A consulta terminou, mas não encontrei automaticamente o botão Emitir Extrato."
            : "O pedido foi finalizado, mas não encontrei automaticamente o botão do extrato.";
        ScheduleFailureDiagnostic(finalFailureMessage, null);
        if (!await SendEmailWithoutPdfAsync(finalFailureMessage))
        {
            _automationPaused = true;
            ReportStatus(finalFailureMessage, OperationStatus.Error, addToHistory: true);
        }
    }

    private void CoreWebView2_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (_mappingMode)
        {
            AppendMappingEvent(new
            {
                Type = "new-window",
                Url = Uri.TryCreate(e.Uri, UriKind.Absolute, out var mappedUri)
                    ? SanitizeMappingUrl(mappedUri)
                    : "Destino não identificado"
            });
            return;
        }

        if (_cooperadoRequests.Count > 0 &&
            Uri.TryCreate(e.Uri, UriKind.Absolute, out var cooperadoViewerUri) &&
            cooperadoViewerUri.Host.Equals("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase) &&
            cooperadoViewerUri.AbsolutePath.Equals("/PdfViewer", StringComparison.OrdinalIgnoreCase))
        {
            e.Handled = true;
            _cooperadoReportViewerUri = cooperadoViewerUri;
            return;
        }

        if (!_finalizationOpened || _emailSentForBatch || _emailDispatchInProgress ||
            (!_extractOnlyMode && !_sendErrorReportAfterEmptyCancellation && _completedVehicles.Count == 0) ||
            !Uri.TryCreate(e.Uri, UriKind.Absolute, out var viewerUri) ||
            !TryGetDirectExtractUri(viewerUri, out _))
        {
            return;
        }

        // O evento precisa terminar antes de consultarmos cookies ou executarmos
        // JavaScript no WebView2. Manter o deferral aberto durante o download pode
        // bloquear o próprio navegador e deixar a tela parada indefinidamente em
        // "PdfViewer recebido".
        e.Handled = true;
        _extractDownloadRequested = true;
        ReportStatus("PdfViewer recebido. Aguardando a ANTT preparar o arquivo para download.");
        _ = ProcessExtractViewerAsync(viewerUri);
    }

    private async Task ProcessExtractViewerAsync(Uri viewerUri)
    {
        try
        {
            // O mapeamento confirma que /PdfViewer nasce logo depois do clique. A
            // geração do PDF é assíncrona; aguardar evita consultar o endpoint
            // autenticado enquanto ele ainda responde HTTP 500.
            await Task.Delay(
                TimeSpan.FromSeconds(2),
                _userInterruptionCancellation.Token);

            if (!await DownloadExtractFromViewerAsync(viewerUri))
            {
                if (UserInterruptionRequested)
                {
                    return;
                }
                _extractDownloadRequested = false;
                _automationPaused = true;
                ReportStatus(
                    "O PdfViewer abriu, mas o arquivo não ficou disponível para download automático.",
                    OperationStatus.Error,
                    addToHistory: true);
            }
        }
        catch (OperationCanceledException) when (UserInterruptionRequested)
        {
            // Interrupção solicitada: não transforma o cancelamento em erro de PDF.
        }
        catch (Exception ex)
        {
            _extractDownloadRequested = false;
            var failureMessage =
                "Falha ao processar o visualizador do extrato da ANTT: " + ex.Message;
            if (!await SendEmailWithoutPdfAsync(failureMessage))
            {
                _automationPaused = true;
                ReportStatus(failureMessage, OperationStatus.Error, addToHistory: true);
            }
        }
    }

    private async Task<bool> DownloadExtractFromViewerAsync(
        Uri viewerUri,
        bool pauseAutomationOnFailure = true)
    {
        if (UserInterruptionRequested ||
            _directExtractDownloadInProgress ||
            PortalWebView.CoreWebView2 is null ||
            !TryGetDirectExtractUri(viewerUri, out var directExtractUri))
        {
            return false;
        }

        _directExtractDownloadInProgress = true;
        try
        {
            Exception? lastFailure = null;
            const int downloadAttempts = 4;

            for (var attempt = 1; attempt <= downloadAttempts; attempt++)
            {
                try
                {
                    var cookies = await PortalWebView.CoreWebView2.CookieManager
                        .GetCookiesAsync(directExtractUri.AbsoluteUri);
                    var cookieHeader = string.Join("; ", cookies.Select(cookie => $"{cookie.Name}={cookie.Value}"));
                    if (string.IsNullOrWhiteSpace(cookieHeader))
                    {
                        throw new InvalidOperationException(
                            "A sessão autenticada da ANTT não forneceu os cookies necessários.");
                    }

                    using var handler = new HttpClientHandler
                    {
                        AllowAutoRedirect = true,
                        AutomaticDecompression = DecompressionMethods.All,
                        UseCookies = false
                    };
                    using var client = new HttpClient(handler)
                    {
                        Timeout = TimeSpan.FromSeconds(60)
                    };
                    using var request = new HttpRequestMessage(HttpMethod.Get, directExtractUri);
                    request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                    request.Headers.TryAddWithoutValidation(
                        "Accept",
                        "application/pdf,application/octet-stream;q=0.9,*/*;q=0.8");
                    request.Headers.Referrer = PortalWebView.Source ?? viewerUri;

                    var userAgent = await ExecuteStringScriptAsync("navigator.userAgent");
                    if (!string.IsNullOrWhiteSpace(userAgent))
                    {
                        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                    }

                    using var response = await client.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        _userInterruptionCancellation.Token);
                    response.EnsureSuccessStatusCode();
                    var pdfBytes = await response.Content.ReadAsByteArrayAsync();
                    if (pdfBytes.Length < 5 ||
                        pdfBytes[0] != (byte)'%' ||
                        pdfBytes[1] != (byte)'P' ||
                        pdfBytes[2] != (byte)'D' ||
                        pdfBytes[3] != (byte)'F' ||
                        pdfBytes[4] != (byte)'-')
                    {
                        throw new InvalidDataException("A resposta recebida não é um PDF válido.");
                    }

                    var downloadPath = CreateExtractDownloadPath();
                    await File.WriteAllBytesAsync(downloadPath, pdfBytes);
                    ReportStatus("Extrato da ANTT baixado. Preparando o envio automático pelo Outlook.");
                    await SendOutlookEmailAsync(downloadPath);
                    return true;
                }
                catch (Exception ex) when (attempt < downloadAttempts && IsTransientDownloadFailure(ex))
                {
                    lastFailure = ex;
                    ReportStatus(
                        $"O download foi interrompido ou demorou demais. Nova tentativa {attempt + 1} de {downloadAttempts}.",
                        OperationStatus.Information);
                    await Task.Delay(
                        1500 * attempt,
                        _userInterruptionCancellation.Token);
                }
                catch (OperationCanceledException) when (UserInterruptionRequested)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    lastFailure = ex;
                    break;
                }
            }

            if (pauseAutomationOnFailure && !UserInterruptionRequested)
            {
                var failureMessage =
                    "Falha ao baixar o extrato da ANTT: " +
                    (lastFailure?.Message ?? "resposta não recebida");
                if (await SendEmailWithoutPdfAsync(failureMessage))
                {
                    return true;
                }

                _automationPaused = true;
                ReportStatus(failureMessage, OperationStatus.Error, addToHistory: true);
            }

            return false;
        }
        finally
        {
            _directExtractDownloadInProgress = false;
        }
    }

    private static bool IsTransientDownloadFailure(Exception exception)
    {
        if (exception is TaskCanceledException or TimeoutException or InvalidDataException)
        {
            return true;
        }

        if (exception is not HttpRequestException { StatusCode: var statusCode })
        {
            return false;
        }

        return statusCode is null or
            HttpStatusCode.RequestTimeout or
            HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;
    }

    private static bool TryGetDirectExtractUri(Uri candidateUri, out Uri directExtractUri)
    {
        directExtractUri = null!;
        if (!candidateUri.Host.Equals("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Uri resolvedUri;
        if (candidateUri.AbsolutePath.Equals("/PdfViewer", StringComparison.OrdinalIgnoreCase))
        {
            var nestedUrl = GetQueryParameter(candidateUri.Query, "url");
            if (string.IsNullOrWhiteSpace(nestedUrl))
            {
                // A versão atual da ANTT abre apenas /PdfViewer, sem repetir a URL
                // do PDF. Depois do clique oficial, o extrato da Coopertral fica
                // disponível no endpoint autenticado conhecido.
                resolvedUri = CreateCurrentExtractUri();
            }
            else if (!Uri.TryCreate(candidateUri, nestedUrl, out resolvedUri!))
            {
                return false;
            }
        }
        else
        {
            resolvedUri = candidateUri;
        }

        if (!resolvedUri.Host.Equals("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase) ||
            !resolvedUri.AbsolutePath.Equals("/Transportador/ExtratoTransportador", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(GetQueryParameter(resolvedUri.Query, "cpfCnpj"), CoopertralCnpjDigits, StringComparison.Ordinal))
        {
            return false;
        }

        directExtractUri = resolvedUri;
        return true;
    }

    private static Uri CreateCurrentExtractUri()
    {
        var fileName = Uri.EscapeDataString($"Extrato_{CoopertralRntrcNumber}.pdf");
        return new Uri(
            $"https://rntrcdigital.antt.gov.br/Transportador/ExtratoTransportador?cpfCnpj={CoopertralCnpjDigits}&filename={fileName}");
    }

    private static string? GetQueryParameter(string query, string parameterName)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            var encodedName = separator >= 0 ? part[..separator] : part;
            if (!Uri.UnescapeDataString(encodedName.Replace('+', ' '))
                    .Equals(parameterName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var encodedValue = separator >= 0 ? part[(separator + 1)..] : string.Empty;
            return Uri.UnescapeDataString(encodedValue.Replace('+', ' '));
        }

        return null;
    }

    private void NextButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentIndex >= _vehicles.Count)
        {
            return;
        }

        var current = _vehicles[_currentIndex];
        var action = current.OperationType == OperationType.Include ? "salvou a inclusão" : "confirmou a exclusão";
        var confirmation = MessageBox.Show(
            $"Confirma que você {action} da placa {current.Plate} no portal oficial da ANTT?",
            "Confirmar item do pedido",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        ReportStatus(
            current.OperationType == OperationType.Include
                ? "Inclusão confirmada pelo operador no portal da ANTT."
                : "Exclusão confirmada pelo operador no portal da ANTT.",
            OperationStatus.Success,
            current,
            addToHistory: true);
        AddCompletedVehicle(current);
        _currentIndex++;
        NextButton.IsEnabled = false;
        UpdateVehicleCard();
    }

    private async void FinalizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_mappingMode)
        {
            return;
        }

        _automationPaused = false;
        await ConfirmAndFinalizeAutomaticallyAsync();
    }

    private async void CoreWebView2_DownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (!_finalizationOpened || _emailSentForBatch || _emailDispatchInProgress ||
            (!_extractOnlyMode && !_sendErrorReportAfterEmptyCancellation && _completedVehicles.Count == 0) ||
            !IsPdfDownload(e))
        {
            return;
        }

        try
        {
            var downloadPath = CreateExtractDownloadPath();
            _extractDownloadRequested = true;
            e.ResultFilePath = downloadPath;
            e.Handled = true;
            _trackedDownloads[e.DownloadOperation] = downloadPath;
            e.DownloadOperation.StateChanged += DownloadOperation_StateChanged;
            ReportStatus("Baixando o extrato da ANTT. O e-mail será enviado automaticamente quando o PDF estiver completo.");
        }
        catch (Exception ex)
        {
            var failureMessage = "Não foi possível preparar o download do extrato: " + ex.Message;
            if (!await SendEmailWithoutPdfAsync(failureMessage))
            {
                _automationPaused = true;
                ReportStatus(failureMessage, OperationStatus.Error, addToHistory: true);
            }
        }
    }

    private void DownloadOperation_StateChanged(object? sender, object e)
    {
        if (sender is not CoreWebView2DownloadOperation operation ||
            !_trackedDownloads.TryGetValue(operation, out var downloadPath) ||
            operation.State == CoreWebView2DownloadState.InProgress)
        {
            return;
        }

        operation.StateChanged -= DownloadOperation_StateChanged;
        _trackedDownloads.Remove(operation);

        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (UserInterruptionRequested)
            {
                try
                {
                    if (File.Exists(downloadPath))
                    {
                        File.Delete(downloadPath);
                    }
                }
                catch
                {
                    // A limpeza local será repetida pelo fluxo normal do aplicativo.
                }
                return;
            }

            if (operation.State == CoreWebView2DownloadState.Interrupted)
            {
                _extractDownloadRequested = false;
                _browserDownloadRetryCount++;
                if (_browserDownloadRetryCount < StandardActionAttempts)
                {
                    ReportStatus(
                        $"O download do extrato foi interrompido ({operation.InterruptReason}). Nova tentativa {_browserDownloadRetryCount + 1} de {StandardActionAttempts}.",
                        OperationStatus.Information);
                    _ = RetryExtractAfterInterruptedDownloadAsync();
                    return;
                }

                var failureMessage =
                    $"O download do extrato foi interrompido após {StandardActionAttempts} tentativas ({operation.InterruptReason}).";
                if (!await SendEmailWithoutPdfAsync(failureMessage))
                {
                    _automationPaused = true;
                    ReportStatus(failureMessage, OperationStatus.Error, addToHistory: true);
                }
                return;
            }

            _browserDownloadRetryCount = 0;
            await SendOutlookEmailAsync(downloadPath);
        }));
    }

    private async Task RetryExtractAfterInterruptedDownloadAsync()
    {
        try
        {
            await Task.Delay(
                StandardActionRetryInterval,
                _userInterruptionCancellation.Token);
        }
        catch (OperationCanceledException) when (UserInterruptionRequested)
        {
            return;
        }
        await TryRequestExtractDownloadAsync();
    }

    private Task SendOutlookEmailAsync(string downloadPath) =>
        SendEmailAsync(downloadPath, attachmentWarning: null);

    private async Task<bool> SendEmailWithoutPdfAsync(string failureReason)
    {
        if (UserInterruptionRequested || _emailSentForBatch || _emailDispatchInProgress)
        {
            return false;
        }

        var sanitizedReason = SafeError.Sanitize(failureReason).Trim();
        var warning = GetMissingPdfEmailWarning() +
            (string.IsNullOrWhiteSpace(sanitizedReason) ? "" : " Motivo: " + sanitizedReason);
        await SendEmailAsync(downloadPath: null, attachmentWarning: warning);
        return true;
    }

    private async Task SendEmailAsync(string? downloadPath, string? attachmentWarning)
    {
        if (UserInterruptionRequested || _emailSentForBatch || _emailDispatchInProgress) return;
        var sendWithoutAttachment =
            !string.IsNullOrWhiteSpace(attachmentWarning) ||
            string.IsNullOrWhiteSpace(downloadPath) ||
            !File.Exists(downloadPath);
        if (sendWithoutAttachment && string.IsNullOrWhiteSpace(attachmentWarning))
        {
            attachmentWarning = GetMissingPdfEmailWarning();
        }

        ExtractDownloaded = !sendWithoutAttachment;
        _emailDispatchInProgress = true;
        var results = BuildFinalVehicleResults();
        var cooperadoEmailResults = CooperadoResult?.Operations
            .Select(operation => new CooperadoEmailResult(
                operation.Request.OperationType,
                CooperadoHistoryRow.FormatDocument(operation.Request.Document),
                string.IsNullOrWhiteSpace(operation.ResolvedName)
                    ? operation.Request.ExpectedName
                    : operation.ResolvedName,
                operation.Succeeded,
                operation.Message))
            .ToArray() ?? [];
        PendingEmail = new EmailDeliveryRequest
        {
            AttachmentPath = sendWithoutAttachment ? "" : downloadPath!,
            AdditionalAttachmentPaths = _emailAdditionalAttachmentPaths,
            SendWithoutAttachment = sendWithoutAttachment,
            AttachmentWarning = attachmentWarning ?? "",
            Recipients = _emailDestinationService.GetConfiguredAddresses().ToArray(),
            VehicleResults = results.ToArray(),
            CooperadoResults = cooperadoEmailResults,
            GovUserName = _requestingGovUserName,
            SubjectOverride = _cooperadoRequests.Count == 0 ? "" : _cooperadoRequests.Count == 1
                ? $"{_cooperadoRequests[0].OperationLabel.ToUpperInvariant()} NA ANTT - " +
                  $"{CooperadoHistoryRow.FormatDocument(_cooperadoRequests[0].Document)}"
                : $"ALTERAÇÕES DE COOPERADOS NA ANTT - {_cooperadoRequests.Count} ITENS",
            AnttSummary = !string.IsNullOrWhiteSpace(_emailOperationSummary)
                ? _emailOperationSummary
                : _cooperadoRequests.Count > 0
                ? $"Lote com {_cooperadoRequests.Count} alteração(ões) de cooperado concluído na ANTT."
                : _extractOnlyMode ? "Somente emissão de extrato; nenhuma alteração de frota foi solicitada."
                : _finalizationTriggered
                    ? $"Pedido concluído na ANTT: {results.Count(r => r.Succeeded)} placa(s) confirmada(s) e {results.Count(r => !r.Succeeded)} recusada(s)."
                    : "As operações não foram concluídas na ANTT; confira os resultados individuais."
        };
        try
        {
            // A pendência existe antes da auditoria e de qualquer chamada ao provedor.
            new EmailDeliveryStore().Save(PendingEmail);
            FleetAuditPreparation? preparation = null;
            var fleetMovementHistoryMessage = string.Empty;
            if (sendWithoutAttachment)
            {
                if (_cooperadoRequests.Count == 0)
                {
                    try
                    {
                        var gapStatus = await _fleetExtractAuditService.MarkExtractUnavailableAsync(
                            PendingEmail.AttachmentWarning);
                        PendingEmail.AttachmentWarning += " " + gapStatus;
                    }
                    catch (Exception markerError)
                    {
                        PendingEmail.AttachmentWarning +=
                            " Não foi possível registrar o período sem extrato neste computador: " +
                            SafeError.Message(markerError);
                    }
                }
                ReportStatus(_cooperadoRequests.Count > 0
                    ? "O comprovante PDF não foi obtido. Enviando o resumo das alterações de cooperados e o relatório histórico."
                    : "O PDF não foi obtido. Enviando por e-mail os resultados das placas com o aviso para emissão manual.");
            }
            else if (_cooperadoRequests.Count > 0)
            {
                ReportStatus("Comprovante de alterações baixado. Preparando o comprovante e o relatório histórico para envio.");
            }
            else
            {
                ReportStatus("Extrato baixado. Conferindo a frota e preparando o envio.");
                preparation = await _fleetExtractAuditService.PrepareAsync(downloadPath!, results);
                PendingEmail.FleetAudit = preparation.Result;
                PendingEmail.FleetSnapshot = preparation.Snapshot;
                PendingEmail.FleetSnapshotCommitted = preparation.SnapshotCommitted;
                new EmailDeliveryStore().Save(PendingEmail);
                // O registro pertence à comparação do extrato, não ao provedor
                // de e-mail. Assim, uma falha do Outlook/Gmail não faz a movimentação
                // desaparecer depois que a fotografia da frota já foi atualizada.
                fleetMovementHistoryMessage =
                    await SaveUnexpectedFleetMovementHistoryAsync(preparation.Result);
            }

            _userInterruptionCancellation.Token.ThrowIfCancellationRequested();

            var deliveryService = new EmailDeliveryService();
            var result = await deliveryService.SendAsync(PendingEmail);
            if (!UserInterruptionRequested &&
                !result.Sent && !result.AcceptanceUncertain &&
                result.FailureKind is OutlookFailureKind.MissingPdf or OutlookFailureKind.InvalidPdf)
            {
                sendWithoutAttachment = true;
                PendingEmail.SendWithoutAttachment = true;
                PendingEmail.AttachmentPath = "";
                PendingEmail.AttachmentSha256 = "";
                PendingEmail.AttachmentWarning = GetMissingPdfEmailWarning() + " Motivo: " + SafeError.Sanitize(result.Message);
                PendingEmail.LastError = "";
                PendingEmail.FailureKind = OutlookFailureKind.None;
                new EmailDeliveryStore().Save(PendingEmail);
                ReportStatus(_cooperadoRequests.Count > 0
                    ? "O comprovante não pôde ser anexado. Enviando o resumo das alterações e o relatório histórico."
                    : "O arquivo do extrato não pôde ser anexado. Enviando somente os resultados das placas.");
                result = await deliveryService.SendAsync(PendingEmail);
            }

            EmailSent = result.Sent;
            ExtractAttachedToEmail = result.AttachmentIncluded;
            var message = result.Message;
            if (!string.IsNullOrWhiteSpace(preparation?.SnapshotCommitMessage))
                message += " " + preparation.SnapshotCommitMessage;
            if (!string.IsNullOrWhiteSpace(fleetMovementHistoryMessage))
                message += " " + fleetMovementHistoryMessage;
            // Nunca recorrer a outro provedor quando o Outlook pode ter aceitado o envio.
            if (!UserInterruptionRequested &&
                !EmailSent && !result.AcceptanceUncertain && _allowGmailBrowserFallback &&
                result.FailureKind is OutlookFailureKind.NotInstalled or OutlookFailureKind.NoProfile or OutlookFailureKind.Temporary)
            {
                var credentials = _gmailSettingsService.TryLoad();
                if (credentials is not null)
                {
                    PendingEmail.SubmissionStarted = true;
                    new EmailDeliveryStore().Save(PendingEmail);
                    var gmail = await Task.Run(() => _gmailSmtpEmailService.SendEmail(
                        credentials,
                        PendingEmail.Recipients,
                        results,
                        sendWithoutAttachment ? null : downloadPath,
                        preparation?.Result,
                        sendWithoutAttachment,
                        PendingEmail.AttachmentWarning,
                        PendingEmail.AnttSummary,
                        PendingEmail.AdditionalAttachmentPaths,
                        PendingEmail.Subject,
                        PendingEmail.CooperadoResults));
                    message += " " + SafeError.Sanitize(gmail.Message);
                    if (gmail.Sent)
                    {
                        EmailSent = true;
                        ExtractAttachedToEmail = gmail.AttachmentIncluded;
                        EmailProviderName = "Gmail";
                    }
                    else
                    {
                        message += " A aceitação pelo Gmail é incerta; uma nova cópia não será enviada automaticamente.";
                    }
                }
            }
            _emailSentForBatch = EmailSent;
            if (EmailSent)
            {
                PendingEmail.Confirmed = true;
                new EmailDeliveryStore().Save(PendingEmail);
                if (preparation is not null && ExtractAttachedToEmail)
                {
                    if (preparation.Snapshot is not null && !PendingEmail.FleetSnapshotCommitted)
                    {
                        var commit = await _fleetExtractAuditService.CommitDetailedAsync(preparation.Snapshot);
                        message += " " + commit.Message;
                        PendingEmail.FleetSnapshotCommitted = commit.SharedSynchronized;
                        new EmailDeliveryStore().Save(PendingEmail);
                    }
                }
                if (ExtractAttachedToEmail && !string.IsNullOrWhiteSpace(downloadPath))
                    PendingEmail.AttachmentPath = downloadPath;
                message += " " + ConfirmedEmailAttachmentCleanupService.DeleteLocalCopies(
                    PendingEmail,
                    ExtractAttachedToEmail);
            }
            else
            {
                PendingEmail.LastError = SafeError.Sanitize(message);
                new EmailDeliveryStore().Save(PendingEmail);
            }
            EmailFailureMessage = EmailSent && ExtractAttachedToEmail
                ? ""
                : EmailSent
                    ? PendingEmail.AttachmentWarning
                    : result.AcceptanceUncertain
                        ? "O pedido foi concluído. O Outlook recebeu ou está processando a mensagem, mas o envio ainda não foi confirmado em Itens Enviados. O comprovante e o relatório foram preservados para verificação."
                        : PendingEmail.LastError;
            var deliveryStatus = !EmailSent && result.AcceptanceUncertain
                ? EmailFailureMessage
                : message;
            var detail = PendingEmail.AnttSummary + " " + deliveryStatus +
                (EmailSent && !ExtractAttachedToEmail
                    ? " " + PendingEmail.AttachmentWarning
                    : !EmailSent && !sendWithoutAttachment
                        ? " Somente o envio do e-mail permanece pendente. PDF preservado em: " + downloadPath
                        : !EmailSent
                            ? " O e-mail sem anexo permanece pendente."
                            : "") +
                " Lote de e-mail: " + PendingEmail.Id + ".";
            ReportStatus(
                detail,
                EmailSent ? OperationStatus.Success
                    : result.AcceptanceUncertain ? OperationStatus.Information : OperationStatus.Error);
            // Persistência aguardada: o fechamento da janela não perde o detalhe do lote com placas.
            if (!EmailSent || !ExtractAttachedToEmail || _vehicles.Count == 0)
                await _historyStorageService.SaveAsync(new OperationRecord(
                    "E-mail " + PendingEmail.Id, "Envio de extrato", DateTime.Now,
                    EmailSent && ExtractAttachedToEmail ? OperationStatus.Success : OperationStatus.Error, detail,
                    GovUserName: _requestingGovUserName));
        }
        catch (OperationCanceledException) when (UserInterruptionRequested)
        {
            EmailFailureMessage = "Envio interrompido pelo usuário antes da entrega ao provedor de e-mail.";
            if (PendingEmail is not null && !EmailSent)
            {
                PendingEmail.LastError = EmailFailureMessage;
                try { new EmailDeliveryStore().Save(PendingEmail); }
                catch { /* A pendência já havia sido salva antes da tentativa. */ }
            }
        }
        catch (Exception ex)
        {
            EmailFailureMessage = SafeError.Message(ex);
            if (!EmailSent)
            {
                PendingEmail.LastError = EmailFailureMessage;
                try { new EmailDeliveryStore().Save(PendingEmail); }
                catch (Exception storageError) { EmailFailureMessage += " " + SafeError.Message(storageError); }
            }
            ReportStatus(PendingEmail.AnttSummary + " Falha na etapa do e-mail: " + EmailFailureMessage +
                (string.IsNullOrWhiteSpace(downloadPath) ? "" : ". PDF: " + downloadPath),
                OperationStatus.Error, addToHistory: true,
                historyPlateOverride: "E-mail " + PendingEmail.Id, historyOperationLabelOverride: "Envio de extrato");
        }
        finally { _emailDispatchInProgress = false; }
        if (_sendErrorReportAfterEmptyCancellation)
        {
            var performanceSucceeded = EmailSent && ExtractAttachedToEmail;
            var performanceResult = EmailSent
                ? ExtractAttachedToEmail
                    ? $"extrato obtido e e-mail confirmado pelo {EmailProviderName}."
                    : $"e-mail confirmado pelo {EmailProviderName}, mas sem o PDF do extrato."
                : string.IsNullOrWhiteSpace(EmailFailureMessage)
                    ? "envio do relatório de erros encerrado sem confirmação."
                    : "envio não confirmado: " + EmailFailureMessage;
            await CompleteErrorReportExtractPerformanceAsync(
                performanceSucceeded,
                performanceResult);
        }
        if (!UserInterruptionRequested || !_emailDispatchInProgress)
        {
            Close();
        }
    }

    private string GetMissingPdfEmailWarning() =>
        _cooperadoRequests.Count > 0
            ? "A ANTT não disponibilizou o comprovante PDF das alterações. Este e-mail contém o resultado textual das tentativas de inclusão e exclusão de cooperados."
            : MissingFleetExtractEmailWarning;

    private async Task<string> SaveUnexpectedFleetMovementHistoryAsync(RntrcFleetAuditResult audit)
    {
        var unexpectedAdditions = audit.UnexpectedAdditions ?? [];
        if (!audit.Parsed ||
            (audit.UnexpectedRemovals.Count == 0 && unexpectedAdditions.Count == 0))
        {
            return string.Empty;
        }

        var savedRemovals = 0;
        foreach (var vehicle in audit.UnexpectedRemovals)
        {
            try
            {
                await _historyStorageService.SaveAsync(new OperationRecord(
                    vehicle.Plate,
                    "Saída não prevista",
                    DateTime.Now,
                    OperationStatus.Success,
                    "Saída não prevista confirmada pela comparação: a placa deixou de constar no extrato da frota sem corresponder a uma exclusão concluída neste pedido.",
                    Renavam: vehicle.Renavam,
                    GovUserName: string.IsNullOrWhiteSpace(AuthenticatedGovUserName)
                        ? "Conta gov.br"
                        : AuthenticatedGovUserName));
                savedRemovals++;
            }
            catch
            {
                // A auditoria e o envio continuam válidos mesmo se este item não puder ser persistido agora.
            }
        }

        var savedAdditions = 0;
        foreach (var vehicle in unexpectedAdditions)
        {
            try
            {
                await _historyStorageService.SaveAsync(new OperationRecord(
                    vehicle.Plate,
                    "Entrada não prevista",
                    DateTime.Now,
                    OperationStatus.Success,
                    "Entrada não prevista confirmada pela comparação: a placa passou a constar no extrato da frota sem corresponder a uma inclusão concluída neste pedido.",
                    Renavam: vehicle.Renavam,
                    GovUserName: string.IsNullOrWhiteSpace(AuthenticatedGovUserName)
                        ? "Conta gov.br"
                        : AuthenticatedGovUserName));
                savedAdditions++;
            }
            catch
            {
                // A auditoria e o envio continuam válidos mesmo se este item não puder ser persistido agora.
            }
        }

        var messages = new List<string>();
        if (audit.UnexpectedRemovals.Count > 0)
        {
            messages.Add(savedRemovals == audit.UnexpectedRemovals.Count
                ? $"{savedRemovals} saída(s) não prevista(s) registrada(s) individualmente no histórico."
                : $"{savedRemovals} de {audit.UnexpectedRemovals.Count} saída(s) não prevista(s) foram registradas no histórico.");
        }
        if (unexpectedAdditions.Count > 0)
        {
            messages.Add(savedAdditions == unexpectedAdditions.Count
                ? $"{savedAdditions} entrada(s) não prevista(s) registrada(s) individualmente no histórico."
                : $"{savedAdditions} de {unexpectedAdditions.Count} entrada(s) não prevista(s) foram registradas no histórico.");
        }
        return string.Join(" ", messages);
    }

    private static string BuildFleetAuditHistorySummary(RntrcFleetAuditResult audit)
    {
        if (!audit.Parsed)
        {
            return "A conferência geral da frota não foi concluída: " + audit.ErrorMessage;
        }

        if (audit.BaselineCreated)
        {
            return $"Conferência geral: {audit.CurrentVehicleCount} veículos; primeira fotografia da frota registrada.";
        }

        var additions = audit.DetectedAdditions?.Count ?? 0;
        var unexpectedAdditions = audit.UnexpectedAdditions?.Count ?? 0;
        var removals = audit.DetectedRemovalCount ??
            (audit.ExpectedRemovals.Count + audit.UnexpectedRemovals.Count);
        return $"Conferência geral: {audit.PreviousVehicleCount} + {additions} entrada(s) - " +
               $"{removals} saída(s) = {audit.CurrentVehicleCount} veículos; " +
               $"{unexpectedAdditions} entrada(s) externa(s) e " +
               $"{audit.UnexpectedRemovals.Count} retirada(s) externa(s) detectada(s).";
    }

    private IReadOnlyList<RntrcVehicleEmailResult> BuildEmailVehicleResults()
    {
        if (_vehicles.Count == 0)
        {
            return [];
        }

        var completedKeys = _completedVehicles
            .Select(GetVehicleKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _vehicles
            .Select(vehicle =>
            {
                var vehicleKey = GetVehicleKey(vehicle);
                var succeeded = completedKeys.Contains(vehicleKey);
                _latestVehicleErrorMessages.TryGetValue(vehicleKey, out var errorMessage);
                var finalErrorMessage = errorMessage;
                if (!succeeded && string.IsNullOrWhiteSpace(finalErrorMessage))
                {
                    finalErrorMessage = _startedVehicleKeys.Contains(vehicleKey)
                        ? "A placa foi tentada, mas o portal encerrou a etapa sem uma confirmação individual conclusiva."
                        : "Esta placa não chegou a ser processada antes do encerramento do lote.";
                    if (!string.IsNullOrWhiteSpace(_batchFailureMessage))
                    {
                        finalErrorMessage += " " + _batchFailureMessage;
                    }
                }
                return new RntrcVehicleEmailResult(
                    vehicle,
                    succeeded,
                    succeeded ? null : finalErrorMessage);
            })
            .ToArray();
    }

    private IReadOnlyList<RntrcVehicleEmailResult> BuildFinalVehicleResults()
    {
        var results = BuildEmailVehicleResults();
        if (_finalizationTriggered || results.All(result => !result.Succeeded))
        {
            return results;
        }

        return results
            .Select(result => result.Succeeded
                ? result with
                {
                    Succeeded = false,
                    ErrorMessage =
                        "A alteração foi preparada, mas a ANTT não confirmou a finalização do pedido. " +
                        "Confira a situação do pedido antes de tentar novamente."
                }
                : result)
            .ToArray();
    }

    private static bool IsPdfDownload(CoreWebView2DownloadStartingEventArgs e)
    {
        return e.DownloadOperation.MimeType.Contains("pdf", StringComparison.OrdinalIgnoreCase) ||
               e.ResultFilePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
               e.DownloadOperation.Uri.Contains("pdf", StringComparison.OrdinalIgnoreCase);
    }

    private static string CreateExtractDownloadPath()
    {
        var downloadsFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");
        Directory.CreateDirectory(downloadsFolder);

        var baseName = $"Extrato-RNTRC-{DateTime.Now:yyyyMMdd-HHmmss}";
        var path = Path.Combine(downloadsFolder, baseName + ".pdf");
        for (var suffix = 2; File.Exists(path); suffix++)
        {
            path = Path.Combine(downloadsFolder, $"{baseName}-{suffix}.pdf");
        }

        return path;
    }

    private void UpdateVehicleCard()
    {
        if (_keepAliveAfterLogin)
        {
            BatchSummaryText.Text = "A tela principal será aberta somente depois que o RNTRC confirmar a sessão.";
            ItemCounterText.Text = "LOGIN";
            OperationText.Text = "GOV.BR";
            PrepareButton.IsEnabled = false;
            NextButton.IsEnabled = false;
            FinalizeButton.IsEnabled = false;
            ReportStatus("Aguardando a autenticação na página oficial do gov.br.");
            return;
        }

        if (_extractOnlyMode)
        {
            BatchSummaryText.Text = "Consulta, download e envio automático";
            ItemCounterText.Text = "DOCUMENTO";
            OperationText.Text = "EXTRATO";
            OperationBadge.Background = new SolidColorBrush(Color.FromRgb(242, 233, 0));
            PlateText.Text = "Coopertral";
            RenavamText.Text = $"RNTRC {CoopertralRntrcNumber}";
            PrepareButton.IsEnabled = false;
            NextButton.IsEnabled = false;
            FinalizeButton.IsEnabled = false;
            ReportStatus("Aguardando acesso ao portal oficial para emitir o extrato atual.");
            return;
        }

        if (_cancelOpenOrderMode)
        {
            BatchSummaryText.Text = "Conta gov.br atual • pedido Em Cadastramento";
            ItemCounterText.Text = "PEDIDO";
            OperationText.Text = "CANCELAR";
            PrepareButton.IsEnabled = false;
            NextButton.IsEnabled = false;
            FinalizeButton.IsEnabled = false;
            ReportStatus("Aguardando acesso ao portal oficial para consultar o pedido em cadastramento.");
            return;
        }

        var total = _vehicles.Count;
        var inclusions = _vehicles.Count(v => v.OperationType == OperationType.Include);
        var exclusions = total - inclusions;
        BatchSummaryText.Text = total == 0
            ? _mappingMode
                ? "Modo manual: clique no portal exatamente como faria normalmente. Nada será preenchido ou confirmado pelo aplicativo."
                : "Navegação segura pelo portal oficial, sem um lote carregado."
            : $"{total} veículo(s) • {inclusions} inclusão(ões) • {exclusions} exclusão(ões)";

        if (_currentIndex >= total)
        {
            ItemCounterText.Text = total == 0 ? "SEM LOTE" : $"{total}/{total}";
            OperationText.Text = total == 0 ? "PORTAL" : "CONFERIDO";
            OperationBadge.Background = total == 0
                ? new SolidColorBrush(Color.FromRgb(236, 237, 232))
                : new SolidColorBrush(Color.FromRgb(220, 243, 229));
            PlateText.Text = total == 0 ? "—" : "Todos os itens";
            RenavamText.Text = total == 0 ? "—" : "Prontos para revisão final";
            PrepareButton.IsEnabled = false;
            NextButton.IsEnabled = false;
            FinalizeButton.IsEnabled = total > 0;
            ReportStatus(total == 0
                ? _mappingMode
                    ? "MAPEAMENTO ATIVO — automação bloqueada. Faça o procedimento manualmente e clique em FINALIZAR E SALVAR MAPEAMENTO ao terminar."
                    : "Use esta janela para acessar o RNTRC diretamente com a conta gov.br autorizada."
                : "Todos os itens foram conferidos. Revise a grade da ANTT antes de abrir a finalização.");
            return;
        }

        var vehicle = _vehicles[_currentIndex];
        ItemCounterText.Text = $"{_currentIndex + 1}/{total}";
        OperationText.Text = vehicle.OperationType == OperationType.Include ? "INCLUSÃO" : "EXCLUSÃO";
        OperationBadge.Background = vehicle.OperationType == OperationType.Include
            ? new SolidColorBrush(Color.FromRgb(242, 233, 0))
            : new SolidColorBrush(Color.FromRgb(248, 221, 220));
        PlateText.Text = vehicle.Plate;
        RenavamText.Text = vehicle.Renavam;
        PrepareButton.IsEnabled = true;
        PrepareButton.Content = vehicle.OperationType == OperationType.Include
            ? "Preencher e verificar no portal"
            : "Localizar exclusão no portal";
        FinalizeButton.IsEnabled = false;
    }

    private bool IsOnRntrcPortal()
    {
        return PortalWebView.Source?.Host.Contains("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase) == true;
    }

    private async Task<string?> ExecuteStringScriptAsync(string script)
    {
        await WaitForTermsAcceptanceAsync();
        if (PortalWebView.CoreWebView2 is null)
        {
            return null;
        }

        var json = await PortalWebView.ExecuteScriptAsync(script);
        return json == "null" ? null : JsonSerializer.Deserialize<string>(json);
    }

    private void ScheduleFailureDiagnostic(string message, RntrcVehicleOperation? vehicle)
    {
        if (_mappingMode || !_browserReady || PortalWebView.CoreWebView2 is null || !IsOnRntrcPortal())
        {
            return;
        }

        var source = SanitizeMappingUrl(PortalWebView.Source);
        var key = $"{source}|{vehicle?.Plate}|{message}";
        if (!_capturedFailureDiagnostics.Add(key))
        {
            return;
        }

        _ = CaptureFailureDiagnosticAsync(message, vehicle);
    }

    private async Task CaptureFailureDiagnosticAsync(string message, RntrcVehicleOperation? vehicle)
    {
        if (!await _failureCaptureGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Coopertral RNTRC",
                "Retornos de Erro");
            Directory.CreateDirectory(folder);
            var fileBase = $"Erro-RNTRC-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
            var screenshotFileName = fileBase + ".png";
            var screenshotPath = Path.Combine(folder, screenshotFileName);
            var stateJson = await PortalWebView.ExecuteScriptAsync("""
                (() => {
                  const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
                  const clean = value => String(value || '')
                    .replace(/\b[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}\b/g, '[EMAIL]')
                    .replace(/\b\d{3}\.?\d{3}\.?\d{3}-?\d{2}\b/g, '[CPF]')
                    .replace(/\b\d{2}\.?\d{3}\.?\d{3}\/?\d{4}-?\d{2}\b/g, '[CNPJ]')
                    .replace(/\b[A-Z]{3}-?[0-9][A-Z0-9][0-9]{2}\b/gi, '[PLACA]')
                    .replace(/\b\d{8,14}\b/g, '[DADO]')
                    .replace(/\s+/g, ' ').trim();
                  const selectorOf = element => {
                    if (element.id) return '#' + element.id;
                    if (element.name) return element.tagName.toLowerCase() + '[name="' + element.name + '"]';
                    return element.tagName.toLowerCase() +
                      ([...element.classList].slice(0, 3).map(name => '.' + name).join(''));
                  };
                  const labelOf = element => {
                    const explicit = element.id ? document.querySelector('label[for="' + CSS.escape(element.id) + '"]') : null;
                    return clean(explicit?.innerText || element.getAttribute('aria-label') ||
                      element.getAttribute('title') || element.closest('.form-group')?.querySelector('label')?.innerText);
                  };
                  const controls = [...document.querySelectorAll(
                    'button, a[href], input, select, textarea, [role="button"]')]
                    .filter(visible)
                    .slice(0, 250)
                    .map(element => ({
                      selector: selectorOf(element),
                      tag: element.tagName.toLowerCase(),
                      id: clean(element.id),
                      name: clean(element.getAttribute('name')),
                      type: clean(element.getAttribute('type')),
                      label: labelOf(element),
                      text: /^(INPUT|SELECT|TEXTAREA)$/.test(element.tagName)
                        ? '[VALOR NÃO CAPTURADO]'
                        : clean(element.innerText || element.textContent).slice(0, 250),
                      disabled: !!element.disabled
                    }));
                  const tables = [...document.querySelectorAll('table')]
                    .filter(visible)
                    .slice(0, 20)
                    .map(table => {
                      const headers = [...table.querySelectorAll('thead th, tr:first-child th')]
                        .map(cell => clean(cell.innerText || cell.textContent).slice(0, 120));
                      const firstRows = [...table.querySelectorAll('tbody tr')].slice(0, 5);
                      const actions = firstRows.flatMap(row =>
                        [...row.querySelectorAll(
                          'button, a, input[type="button"], input[type="submit"], [role="button"]')]
                          .filter(visible)
                          .map(element => ({
                            selector: selectorOf(element),
                            tag: element.tagName.toLowerCase(),
                            id: clean(element.id),
                            name: clean(element.getAttribute('name')),
                            classes: clean(element.className),
                            label: labelOf(element),
                            text: clean(element.innerText || element.textContent || element.value).slice(0, 160),
                            disabled: !!element.disabled || element.getAttribute('aria-disabled') === 'true'
                          })));
                      return {
                        selector: selectorOf(table),
                        headers,
                        rowCount: table.querySelectorAll('tbody tr').length,
                        actions
                      };
                    });
                  const dialogs = [...document.querySelectorAll(
                    '.modal, .bootbox, .swal2-container, .jconfirm, .ui-dialog, [role="dialog"]')]
                    .filter(visible)
                    .slice(0, 20)
                    .map(element => ({
                      selector: selectorOf(element),
                      text: clean(element.innerText || element.textContent).slice(0, 1500)
                    }));
                  const busySelectors = [
                    '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                    '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                    '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                  ];
                  return {
                    title: clean(document.title),
                    readyState: document.readyState,
                    viewport: { width: innerWidth, height: innerHeight },
                    jqueryActive: window.jQuery ? window.jQuery.active : null,
                    busy: busySelectors.some(selector =>
                      [...document.querySelectorAll(selector)].some(visible)),
                    dialogs,
                    tables,
                    controls,
                    pageText: clean(document.body?.innerText || '').slice(0, 5000)
                  };
                })()
                """);

            var screenshotSaved = false;
            try
            {
                await using var screenshotStream = new FileStream(
                    screenshotPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.Read);
                await PortalWebView.CoreWebView2.CapturePreviewAsync(
                    CoreWebView2CapturePreviewImageFormat.Png,
                    screenshotStream);
                screenshotSaved = true;
            }
            catch
            {
                // O relatório estrutural continua útil mesmo se a captura visual falhar.
            }

            JsonElement? portalState = null;
            try
            {
                using var stateDocument = JsonDocument.Parse(stateJson);
                portalState = stateDocument.RootElement.Clone();
            }
            catch (JsonException)
            {
                // Mantém o relatório básico se o WebView devolver um estado incompleto.
            }

            var diagnostic = new
            {
                Timestamp = DateTimeOffset.Now,
                AppVersion = typeof(RntrcPortalWindow).Assembly.GetName().Version?.ToString(),
                StepError = message,
                Operation = vehicle?.OperationType.ToString() ?? (_cancelOpenOrderMode ? "CancelOpenOrder" : "Order"),
                Vehicle = vehicle is null
                    ? null
                    : new
                    {
                        Plate = vehicle.Plate.Length > 4 ? "***" + vehicle.Plate[^4..] : "***",
                        Renavam = vehicle.Renavam.Length > 4 ? "*******" + vehicle.Renavam[^4..] : "*******"
                    },
                Url = SanitizeMappingUrl(PortalWebView.Source),
                Screenshot = screenshotSaved ? screenshotFileName : null,
                PortalState = portalState
            };
            var jsonPath = Path.Combine(folder, fileBase + ".json");
            await File.WriteAllTextAsync(
                jsonPath,
                JsonSerializer.Serialize(diagnostic, new JsonSerializerOptions { WriteIndented = true }),
                Encoding.UTF8);
        }
        catch
        {
            // O diagnóstico nunca deve interromper a automação nem substituir o erro original.
        }
        finally
        {
            _failureCaptureGate.Release();
        }
    }

    private static string CreateMappingLogPath()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Coopertral RNTRC",
            "Mapeamentos");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"Mapeamento-RNTRC-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl");
    }

    private static string SanitizeMappingUrl(Uri? uri)
    {
        if (uri is null)
        {
            return string.Empty;
        }

        var path = System.Text.RegularExpressions.Regex.Replace(
            uri.AbsolutePath,
            @"(/(?:Pedido|ResumoPedido)/)[A-Za-z0-9_-]+",
            "$1{pedido}");
        return uri.GetLeftPart(UriPartial.Authority) + path;
    }

    private void AppendMappingEvent(object payload)
    {
        if (!_mappingMode || string.IsNullOrWhiteSpace(_mappingLogPath))
        {
            return;
        }

        try
        {
            var line = JsonSerializer.Serialize(new
            {
                Timestamp = DateTimeOffset.Now,
                Event = payload
            });
            File.AppendAllText(_mappingLogPath, line + Environment.NewLine, new UTF8Encoding(false));
        }
        catch (IOException)
        {
            // A captura continua em memória da página; uma falha de arquivo não interfere no portal.
        }
    }

    private void AppendMappingSessionContext()
    {
        if (!_mappingMode || _mappingSessionContextLogged || !AuthenticatedSessionDetected)
        {
            return;
        }

        _mappingSessionContextLogged = true;
        AppendMappingEvent(new
        {
            Type = "mapping-session",
            Authentication = IsCertificateSession
                ? "CERTIFICADO"
                : IsAdministratorSession
                    ? "CPF-ADMINISTRADOR"
                    : "CPF",
            CarrierSelection = IsCertificateSession
                ? "CNPJ-FIXADO-PELO-CERTIFICADO"
                : "CNPJ-DEVE-SER-SELECIONADO"
        });
    }

    private void MappingButton_Click(object sender, RoutedEventArgs e)
    {
        AppendMappingEvent(new { Type = "mapping-finished" });
        var path = _mappingLogPath ?? "Arquivo de mapeamento indisponível.";
        MessageBox.Show(
            this,
            $"Mapeamento finalizado.\n\nEnvie este arquivo pelo chat:\n{path}",
            "Mapeamento RNTRC",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
        Close();
    }

    private async Task InstallMappingRecorderAsync()
    {
        if (!_mappingMode || PortalWebView.CoreWebView2 is null)
        {
            return;
        }

        await PortalWebView.ExecuteScriptAsync("""
            (() => {
              if (window.__coopertralMappingInstalled) return;
              window.__coopertralMappingInstalled = true;
                  const visible = element => { if (!element || !element.isConnected) return false; const style = getComputedStyle(element); const rect = element.getBoundingClientRect(); return style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0 && rect.width > 0 && rect.height > 0; };
              const clean = value => String(value || '')
                .replace(/\b[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}\b/g, '[EMAIL]')
                .replace(/\b\d{3}\.?\d{3}\.?\d{3}-?\d{2}\b/g, '[CPF]')
                .replace(/\b\d{2}\.?\d{3}\.?\d{3}\/?\d{4}-?\d{2}\b/g, '[CNPJ]')
                .replace(/\b[A-Z]{3}-?[0-9][A-Z0-9][0-9]{2}\b/gi, '[PLACA]')
                .replace(/\b\d{8,14}\b/g, '[DADO]')
                .replace(/\s+/g, ' ').trim().slice(0, 500);
              const selectorOf = element => {
                if (!(element instanceof Element)) return '';
                if (element.id) return '#' + CSS.escape(element.id);
                if (element.getAttribute('name')) {
                  return element.tagName.toLowerCase() + '[name="' +
                    CSS.escape(element.getAttribute('name')) + '"]';
                }
                const parts = [];
                let current = element;
                while (current && current !== document.body && parts.length < 5) {
                  let part = current.tagName.toLowerCase();
                  const stableClasses = [...current.classList]
                    .filter(name => !/\d{4,}/.test(name)).slice(0, 2);
                  if (stableClasses.length) part += '.' + stableClasses.map(CSS.escape).join('.');
                  const siblings = current.parentElement
                    ? [...current.parentElement.children].filter(item => item.tagName === current.tagName)
                    : [];
                  if (siblings.length > 1) part += ':nth-of-type(' + (siblings.indexOf(current) + 1) + ')';
                  parts.unshift(part);
                  current = current.parentElement;
                }
                return parts.join(' > ');
              };
              const labelOf = element => {
                if (!(element instanceof Element)) return '';
                const id = element.id;
                const explicit = id ? document.querySelector('label[for="' + CSS.escape(id) + '"]') : null;
                return clean(explicit?.innerText || element.getAttribute('aria-label') ||
                  element.getAttribute('title') || element.closest('.form-group')?.querySelector('label')?.innerText);
              };
              const emit = data => window.chrome.webview.postMessage(JSON.stringify({
                Source: 'coopertral-rntrc-mapping',
                Type: 'mapping',
                ...data
              }));
              const capture = event => {
                const raw = event.target instanceof Element ? event.target : null;
                const element = raw?.closest('button, a, input, select, textarea, [role="button"]') || raw;
                if (!element) return;
                const dialog = element.closest(
                  '.modal, .bootbox, .swal2-container, .jconfirm, .ui-dialog, [role="dialog"]');
                const dialogText = clean(dialog?.innerText || dialog?.textContent);
                emit({
                  EventType: event.type,
                  Selector: selectorOf(element),
                  Tag: element.tagName?.toLowerCase() || '',
                  Id: clean(element.id),
                  Name: clean(element.getAttribute('name')),
                  Role: clean(element.getAttribute('role')),
                  Label: labelOf(element),
                  Text: /^(INPUT|TEXTAREA|SELECT)$/.test(element.tagName)
                    ? '[VALOR NÃO CAPTURADO]'
                    : clean(element.innerText || element.textContent),
                  Dialogs: dialogText ? [dialogText] : []
                });
              };
              document.addEventListener('click', capture, true);
              document.addEventListener('change', capture, true);

              let lastState = '';
              let stateTimer = 0;
              const publishState = () => {
                clearTimeout(stateTimer);
                stateTimer = setTimeout(() => {
                  const busySelectors = [
                    '#loading', '#loader', '#divLoading', '.loading-overlay', '.loading-container',
                    '.blockUI.blockOverlay', '.blockOverlay', '.k-loading-mask', '.preloader',
                    '.spinner-border', '.spinner-grow', '[aria-busy="true"]'
                  ];
                  const busy = (window.jQuery && window.jQuery.active > 0) ||
                    busySelectors.some(selector =>
                      [...document.querySelectorAll(selector)].some(visible));
                  const dialogs = [...document.querySelectorAll(
                    '.modal, .swal2-container, [role="dialog"], .alert, [role="alert"]')]
                    .filter(visible)
                    .map(element => clean(element.innerText || element.textContent))
                    .filter(Boolean)
                    .slice(0, 5);
                  const state = JSON.stringify({ busy: !!busy, dialogs });
                  if (state === lastState) return;
                  lastState = state;
                  emit({ EventType: 'state', Busy: !!busy, Dialogs: dialogs });
                }, 180);
              };
              new MutationObserver(publishState).observe(document.documentElement, {
                childList: true, subtree: true, characterData: true, attributes: true,
                attributeFilter: ['class', 'style', 'aria-busy', 'disabled']
              });
              emit({ EventType: 'recorder-installed', Title: clean(document.title) });
              publishState();
            })()
            """);
    }

    private async Task InstallPortalErrorMonitorAsync()
    {
        if (PortalWebView.CoreWebView2 is null)
        {
            return;
        }

        await PortalWebView.ExecuteScriptAsync("""
            (() => {
              if (window.__coopertralErrorMonitorInstalled) return;
              window.__coopertralErrorMonitorInstalled = true;
              const seen = new Map();
              const visible = element => {
                if (!element || !element.isConnected) return false;
                const style = getComputedStyle(element);
                const rect = element.getBoundingClientRect();
                return style.display !== 'none' &&
                  style.visibility !== 'hidden' &&
                  Number(style.opacity || 1) > 0 &&
                  rect.width > 0 &&
                  rect.height > 0;
              };
              const selector = [
                '.alert',
                '.alert-danger',
                '.alert-error',
                '[role="alert"]',
                '.validation-summary-errors',
                '.field-validation-error',
                '.toast-error',
                '.toast-danger',
                '.notification-error',
                '.notify-error',
                '.error-message',
                '.swal2-validation-message',
                '.modal .text-danger'
              ].join(',');
              const publishErrors = () => {
                document.querySelectorAll(selector).forEach(element => {
                  if (!visible(element)) return;
                  const message = (element.innerText || element.textContent || '')
                    .replace(/\s+/g, ' ').replace(/^×\s*/, '').trim().slice(0, 600);
                  const normalized = message.normalize('NFD')
                    .replace(/[\u0300-\u036f]/g, '').toUpperCase();
                  const isKnownError = element.matches(
                    '.alert-danger, .alert-error, .validation-summary-errors, .field-validation-error, .toast-error, .toast-danger, .notification-error, .notify-error, .error-message, .swal2-validation-message, .modal .text-danger') ||
                    /(ERRO|FALHA|INVALID|JA CADASTRAD|DUPLICAD|OBRIGATOR|NAO LOCALIZAD|RECUSAD|BLOQUEAD|INCONSIST|IMPOSSIVEL|INDISPONIVEL|NAO PERMITID|DIVERG)/.test(normalized);
                  const now = Date.now();
                  const lastSeen = seen.get(message) || 0;
                  if (!message || !isKnownError || now - lastSeen < 500) return;
                  seen.set(message, now);
                  window.chrome.webview.postMessage(JSON.stringify({
                    Source: 'coopertral-rntrc-monitor',
                    Type: 'error',
                    Message: message
                  }));
                });
              };
              new MutationObserver(publishErrors).observe(document.documentElement, {
                childList: true,
                subtree: true,
                characterData: true,
                attributes: true,
                attributeFilter: ['class', 'style']
              });
              publishErrors();
            })()
            """);
    }

    private async void CoreWebView2_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!Uri.TryCreate(e.Source, UriKind.Absolute, out var source) ||
            !source.Host.Equals("rntrcdigital.antt.gov.br", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var payload = JsonSerializer.Deserialize<PortalMonitorMessage>(e.TryGetWebMessageAsString());
            if (_mappingMode &&
                payload is { Source: "coopertral-rntrc-mapping", Type: "mapping" })
            {
                AppendMappingEvent(new
                {
                    Type = "browser",
                    payload.EventType,
                    Url = SanitizeMappingUrl(source),
                    payload.Title,
                    payload.Selector,
                    payload.Tag,
                    payload.Id,
                    payload.Name,
                    payload.Role,
                    payload.Label,
                    payload.Text,
                    payload.Busy,
                    payload.Dialogs
                });
                return;
            }

            if (payload is not { Source: "coopertral-rntrc-monitor", Type: "error" } ||
                string.IsNullOrWhiteSpace(payload.Message))
            {
                return;
            }

            if (IsExistingFleetOrderMessage(payload.Message))
            {
                await HandleExistingFleetOrderErrorAsync(payload.Message);
                return;
            }
            if (_vehicles.Count > 0 && IsExistingAlterationOrderMessage(payload.Message))
            {
                if (!ExistingAlterationOrderDetected)
                {
                    ExistingAlterationOrderDetected = true;
                    ExistingAlterationOrderMessage = payload.Message;
                    _automaticBatchStarted = false;
                    PublishOrderLevelStatus(
                        "A ANTT informou que já existe um pedido de Alteração de Dados em andamento. " +
                        "Verificando a titularidade antes de prosseguir com as placas.",
                        OperationStatus.Information);
                    _automationPaused = true;
                    _ = Dispatcher.BeginInvoke(Close);
                }
                return;
            }

            _lastPortalErrorMessage = payload.Message;
            _lastPortalErrorAtUtc = DateTime.UtcNow;
            var vehicle = CurrentVehicle;
            var alreadyRegistered = vehicle?.OperationType == OperationType.Include &&
                IsAlreadyRegisteredMessage(payload.Message);
            if (alreadyRegistered && vehicle is not null)
            {
                _handledBusinessRejections.Add(GetVehicleKey(vehicle));
            }

            ReportStatus(
                alreadyRegistered
                    ? "Placa já incluída na frota da Coopertral. ANTT: " + payload.Message
                    : "ANTT: " + payload.Message,
                OperationStatus.Error,
                vehicle,
                addToHistory: ShouldAddPortalMessage(vehicle, payload.Message));
        }
        catch (JsonException)
        {
            // Ignora mensagens que não foram produzidas pelo monitor instalado pelo aplicativo.
        }
    }

    private static bool IsExistingFleetOrderMessage(string message)
    {
        var normalized = NormalizePortalText(message);
        return normalized.Contains("JA EXISTE UM PEDIDO DE GERENCIAMENTO DE FROTA EM ANDAMENTO", StringComparison.Ordinal);
    }

    private static bool IsExistingAlterationOrderMessage(string message)
    {
        var normalized = NormalizePortalText(message);
        return normalized.Contains(
            "JA EXISTE UM PEDIDO DE ALTERACAO DE DADOS EM ANDAMENTO",
            StringComparison.Ordinal);
    }

    private async Task HandleExistingFleetOrderErrorAsync(string portalMessage)
    {
        if (_existingOrderFinalErrorHandled)
        {
            return;
        }

        _existingOrderErrorCount++;
        _lastExistingOrderMessage = portalMessage;
        if (_existingOrderErrorCount == 1)
        {
            _existingOrderRetryRequested = true;
            PublishOrderLevelStatus(
                "A ANTT informou que já existe um pedido de Gerenciamento de Frota em andamento. " +
                "O aplicativo fará mais uma tentativa antes de encerrar.",
                OperationStatus.Information);
            return;
        }

        await FinalizeExistingFleetOrderErrorAsync(portalMessage);
    }

    private async Task FinalizeExistingFleetOrderErrorAsync(string portalMessage)
    {
        if (_existingOrderFinalErrorHandled)
        {
            return;
        }

        _existingOrderFinalErrorHandled = true;
        _automaticBatchStarted = false;

        var ownership = await _activeOrderOwnershipService.TryGetLatestAsync();
        var ownershipMessage = BuildActiveOrderOwnershipMessage(ownership);

        var message =
            "A ANTT recusou as duas tentativas porque já existe um pedido de Gerenciamento de Frota em andamento. " +
            ownershipMessage + " " +
            "Entre em contato com o responsável, pois somente a conta que abriu o pedido consegue finalizá-lo ou cancelá-lo. " +
            "Esta tentativa foi encerrada sem alterar o pedido existente.\n\nANTT: " + portalMessage;
        ExistingFleetOrderDetected = true;
        ExistingFleetOrderMessage = message;
        _batchFailureMessage = message;
        _automationPaused = true;

        PublishOrderLevelStatus(
            message,
            OperationStatus.Error,
            addToHistory: ShouldAddPortalMessage(null, portalMessage));

        _ = Dispatcher.BeginInvoke(Close);
    }

    private static string BuildActiveOrderOwnershipMessage(ActiveOrderOwnershipMarker? ownership)
    {
        if (ownership is null)
        {
            return "O marcador compartilhado não identificou o responsável; o pedido pode ter sido aberto fora do aplicativo ou por uma versão antiga.";
        }

        var openedAt = ownership.OpenedAtUtc.ToLocalTime();
        var vehicleSummary = ownership.Vehicles.Count switch
        {
            0 => string.Empty,
            1 => " O marcador contém 1 placa.",
            var count => $" O marcador contém {count} placas."
        };
        return
            $"O último marcador compartilhado indica abertura por {ownership.GovUserName}, " +
            $"no computador {ownership.ComputerName}, em {openedAt:dd/MM/yyyy 'às' HH:mm}." +
            vehicleSummary;
    }

    private void PublishOrderLevelStatus(
        string message,
        OperationStatus status,
        bool addToHistory = false)
    {
        StatusText.Text = message;
        PortalActivityBar.Visibility = status == OperationStatus.Error || _emailSentForBatch
            ? Visibility.Collapsed : Visibility.Visible;
        (StatusPanel.Background, StatusPanel.BorderBrush) = status switch
        {
            OperationStatus.Error =>
                (new SolidColorBrush(Color.FromRgb(251, 232, 231)), new SolidColorBrush(Color.FromRgb(220, 151, 147))),
            OperationStatus.Success =>
                (new SolidColorBrush(Color.FromRgb(232, 244, 237)), new SolidColorBrush(Color.FromRgb(153, 202, 176))),
            _ =>
                (new SolidColorBrush(Color.FromRgb(255, 253, 230)), new SolidColorBrush(Color.FromRgb(231, 221, 24)))
        };

        var activity = new PortalActivity(
            "PEDIDO",
            "Gerenciamento de Frota",
            status,
            message);
        ProcessingStatusChanged?.Invoke(this, activity);
        if (addToHistory)
        {
            ActivityLogged?.Invoke(this, activity);
        }

        if (status == OperationStatus.Error)
        {
            ScheduleFailureDiagnostic(message, null);
        }
    }

    private void SetBusy(bool busy)
    {
        PrepareButton.IsEnabled = !busy && _currentIndex < _vehicles.Count;
        if (busy)
        {
            ReportStatus("Aguardando a resposta do portal oficial...");
        }
    }

    private RntrcVehicleOperation? CurrentVehicle =>
        _currentIndex < _vehicles.Count ? _vehicles[_currentIndex] : null;

    private void ReportStatus(
        string message,
        OperationStatus status = OperationStatus.Information,
        RntrcVehicleOperation? vehicle = null,
        bool addToHistory = false,
        string? historyPlateOverride = null,
        string? historyOperationLabelOverride = null)
    {
        StatusText.Text = message;
        (StatusPanel.Background, StatusPanel.BorderBrush) = status switch
        {
            OperationStatus.Error =>
                (new SolidColorBrush(Color.FromRgb(251, 232, 231)), new SolidColorBrush(Color.FromRgb(220, 151, 147))),
            OperationStatus.Success =>
                (new SolidColorBrush(Color.FromRgb(232, 244, 237)), new SolidColorBrush(Color.FromRgb(153, 202, 176))),
            _ =>
                (new SolidColorBrush(Color.FromRgb(255, 253, 230)), new SolidColorBrush(Color.FromRgb(231, 221, 24)))
        };

        var processingVehicle = vehicle ?? CurrentVehicle;
        var processingCooperado = processingVehicle is null && _cooperadoRequests.Count > 0
            ? _activeCooperadoRequest
            : null;
        // Mensagens gerais de envio/cancelamento não devem apagar o motivo
        // específico da recusa da placa no histórico e no e-mail.
        var vehicleForError = vehicle ??
            (_automaticBatchStarted && !_batchItemsCompleted ? processingVehicle : null);
        if (status == OperationStatus.Error && vehicleForError is not null && !_emailDispatchInProgress)
        {
            var vehicleKey = GetVehicleKey(vehicleForError);
            if (!_latestVehicleErrorMessages.TryGetValue(vehicleKey, out var previous) ||
                !IsAlreadyRegisteredMessage(previous) || IsAlreadyRegisteredMessage(message))
                _latestVehicleErrorMessages[vehicleKey] = message;
        }
        ProcessingStatusChanged?.Invoke(this, new PortalActivity(
            processingVehicle?.Plate ?? processingCooperado?.Document ??
            (_cancelOpenOrderMode ? "PEDIDO" : _extractOnlyMode ? "EXTRATO" : "PORTAL"),
            processingVehicle is null
                ? processingCooperado is not null
                    ? processingCooperado.OperationType == OperationType.Include
                        ? "Inclusão de cooperado"
                        : "Exclusão de cooperado"
                    : _cancelOpenOrderMode ? "Cancelamento de pedido" : _extractOnlyMode ? "Emissão de extrato" : "Sessão RNTRC"
                : processingVehicle.OperationType == OperationType.Include ? "Inclusão" : "Exclusão",
            status,
            message));

        if (!addToHistory)
        {
            if (status == OperationStatus.Error)
            {
                ScheduleFailureDiagnostic(message, processingVehicle);
            }
            return;
        }

        ActivityLogged?.Invoke(this, new PortalActivity(
            historyPlateOverride ?? processingVehicle?.Plate ??
                (_cancelOpenOrderMode ? "PEDIDO" : _extractOnlyMode ? "EXTRATO" : "PORTAL"),
            historyOperationLabelOverride ?? (processingVehicle is null
                ? _cancelOpenOrderMode ? "Cancelamento de pedido" : _extractOnlyMode ? "Emissão de extrato" : "Sessão RNTRC"
                : processingVehicle.OperationType == OperationType.Include ? "Inclusão" : "Exclusão"),
            status,
            message));
        if (status == OperationStatus.Error)
        {
            if (processingVehicle is not null)
            {
                _persistedVehicleErrorMessages[GetVehicleKey(processingVehicle)] = message;
            }
            ScheduleFailureDiagnostic(message, processingVehicle);
        }
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_browserReady && PortalWebView.CanGoBack)
        {
            PortalWebView.GoBack();
        }
    }

    private async void ClearPortalCookiesButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_keepAliveAfterLogin || _clearingPortalCookies)
        {
            return;
        }

        _clearingPortalCookies = true;
        ClearPortalCookiesButton.IsEnabled = false;
        try
        {
            ReportStatus("Limpando somente os cookies da sessão do portal...");
            await EnsureBrowserInitializedAsync();
            await PortalWebView.CoreWebView2!.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.Cookies);

            ReportStatus("Cookies removidos. Reiniciando o aplicativo para abrir uma sessão limpa...");
            await Task.Delay(300);
            if (Application.Current is not App app)
            {
                throw new InvalidOperationException(
                    "O aplicativo não encontrou o processo principal para realizar o reinício.");
            }

            app.RestartApplication();
        }
        catch (Exception ex)
        {
            _clearingPortalCookies = false;
            ClearPortalCookiesButton.IsEnabled = true;
            ReportStatus(
                "Os cookies não puderam ser limpos com segurança: " + ex.Message,
                OperationStatus.Error,
                addToHistory: true);
        }
    }
    private async void ReloadButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _portalAvailabilityRetryCount = 0;
            ReportStatus("Tentando abrir novamente o acesso oficial do RNTRC.");
            await EnsureBrowserInitializedAsync();

            var targetUrl = _keepAliveAfterLogin && !_authenticationCompletedRaised
                ? PortalUrl
                : PortalWebView.Source?.AbsoluteUri;
            PortalWebView.CoreWebView2!.Navigate(
                string.IsNullOrWhiteSpace(targetUrl) || targetUrl == "about:blank"
                    ? PortalUrl
                    : targetUrl);
        }
        catch (Exception ex)
        {
            _browserReady = false;
            ReportStatus(
                "A nova tentativa de abertura falhou: " + ex.Message,
                OperationStatus.Error,
                addToHistory: true);
        }
    }

    private sealed record PortalMonitorMessage(
        string Source,
        string Type,
        string? Message = null,
        string? EventType = null,
        string? Title = null,
        string? Selector = null,
        string? Tag = null,
        string? Id = null,
        string? Name = null,
        string? Role = null,
        string? Label = null,
        string? Text = null,
        bool? Busy = null,
        IReadOnlyList<string>? Dialogs = null);
}
