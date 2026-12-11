using System.Windows;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class MainWindow
{
    private CooperadoCatalogStorageService? _cooperadoCatalogStorageService;
    private CooperadoCatalogStorageService CooperadoCatalogStorageService =>
        _cooperadoCatalogStorageService ??= new CooperadoCatalogStorageService(_historyStorageService);
    private bool CanManageCooperados =>
        _govSessionAuthenticated && _govSessionWindow?.CanManageCooperados == true;

    private async void CooperadoNavButton_Click(object sender, RoutedEventArgs e)
        => await ShowCooperadoOperationViewAsync();

    private async Task ShowCooperadoOperationViewAsync()
    {
        if (!CanManageCooperados) return;
        ShowOperationView();
        SetMainSectionHeading("Operações com cooperados",
            "Prepare pedidos de inclusão ou exclusão de cooperados, identificados pelo CPF/CNPJ.");
        QuickCatalogMenuPopup.IsOpen = false;
        OperationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        CooperadoNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        CooperadoPanel.Visibility = Visibility.Visible;
        QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
        CooperadoPanel.SetAvailability(CanManageCooperados, _isRunning || IsUpdateRestartCommitted);
        await CooperadoPanel.RefreshAsync();
    }

    private async void HistoryCooperadosMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanManageCooperados) return;
        HistoryMenuPopup.IsOpen = false;
        QuickCatalogMenuPopup.IsOpen = false;
        ShowOperationView();
        SetMainSectionHeading("Histórico de cooperados",
            "Veja operações realizadas e a última base completa conferida diretamente na ANTT.");
        OperationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        HistoryNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        CooperadoHistoryPanel.Visibility = Visibility.Visible;
        QuickCooperadoCatalogPanel.Visibility = Visibility.Collapsed;
        CooperadoHistoryPanel.SetAvailability(CanManageCooperados, _isRunning || IsUpdateRestartCommitted);
        await CooperadoHistoryPanel.RefreshAsync();
    }

    private async void CooperadoHistoryPanel_PrepareRequested(CooperadoRequest request)
    {
        if (!CanManageCooperados) return;
        await ShowCooperadoOperationViewAsync();
        CooperadoPanel.PrepareRequest(request.Document, request.ExpectedName, request.OperationType);
    }

    private async void CooperadoPanel_BatchRequested(IReadOnlyList<CooperadoRequest> requests) =>
        await RunCooperadoOperationAsync(requests);

    private async void CooperadoPanel_RefreshAnttRequested() => await RefreshCooperadoCatalogAsync();
    private async void CooperadoHistoryPanel_RefreshAnttRequested() =>
        await RefreshCooperadoCatalogAsync(CooperadoHistoryPanel);
    private async void QuickCooperadoCatalogPanel_RefreshAnttRequested() =>
        await RefreshCooperadoCatalogAsync(QuickCooperadoCatalogPanel);

    private async void QuickCooperadoCatalogMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanManageCooperados) return;
        QuickCatalogMenuPopup.IsOpen = false;
        ShowOperationView();
        SetMainSectionHeading("Cadastro rápido de cooperados",
            "Use a carga inicial importada da ANTT e as alterações confirmadas para preparar uma nova operação.");
        OperationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        QuickVehicleCatalogNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        QuickCooperadoCatalogPanel.Visibility = Visibility.Visible;
        QuickCooperadoCatalogPanel.SetAvailability(CanManageCooperados, _isRunning || IsUpdateRestartCommitted);
        QuickCooperadoCatalogPanel.ShowCatalog();
        await QuickCooperadoCatalogPanel.RefreshAsync();
    }

    private bool CanStartCooperadoActivity() =>
        !_isRunning && !IsUpdateRestartCommitted && CanManageCooperados;

    private async Task RefreshCooperadoCatalogAsync(CooperadoView? sourcePanel = null)
    {
        if (!CanStartCooperadoActivity()) return;
        sourcePanel ??= CooperadoPanel;
        _isRunning = true;
        UpdateFormState();
        sourcePanel.SetStatus("Preparando a leitura completa dos cooperados na ANTT.");
        RntrcPortalWindow? portalWindow = null;
        EventHandler<PortalActivity> progressHandler = (_, activity) =>
            sourcePanel.SetStatus(activity.Message, activity.Status);
        try
        {
            portalWindow = new RntrcPortalWindow(
                cooperadoCatalogMode: true, allowCooperadoOperation: true,
                hideAutomationWindow: !_isAdministrator,
                authenticatedGovUserName: _authenticatedGovUserName,
                authorizedCooperadoSession: _govSessionWindow) { Owner = this };
            portalWindow.ProcessingStatusChanged += progressHandler;
            SetActiveOperationPortalWindow(portalWindow);
            await ShowPortalWindowUntilClosedAsync(portalWindow);
            if (OperationWasInterrupted(portalWindow))
            {
                return;
            }
            if (portalWindow.AuthenticationRequired)
            {
                InvalidateGovSession("Sessão expirada — entre novamente");
                return;
            }
            var result = portalWindow.CooperadoResult;
            sourcePanel.SetStatus(result?.Message ?? "A leitura terminou sem confirmação da ANTT.",
                result?.Succeeded == true ? OperationStatus.Success : OperationStatus.Error);
            if (result?.Succeeded == true) sourcePanel.ShowCatalog();
        }
        catch (Exception ex) { sourcePanel.SetStatus(SafeError.Message(ex), OperationStatus.Error); }
        finally
        {
            if (ReferenceEquals(_activeOperationPortalWindow, portalWindow))
            {
                SetActiveOperationPortalWindow(null);
            }
            if (portalWindow is not null) portalWindow.ProcessingStatusChanged -= progressHandler;
            await CompleteRequestedInterruptionAsync();
            _isRunning = false;
            UpdateFormState();
            await CooperadoPanel.RefreshAsync();
            await CooperadoHistoryPanel.RefreshAsync();
            await QuickCooperadoCatalogPanel.RefreshAsync();
            QueuePendingUpdateRestart();
        }
    }

    private async Task RunCooperadoOperationAsync(IReadOnlyList<CooperadoRequest> requests)
    {
        if (!CanStartCooperadoActivity()) return;
        if (requests.Count == 0 || requests.Any(request =>
                !CooperadoRequest.IsValidDocument(request.Document) || string.IsNullOrWhiteSpace(request.ExpectedName)))
        {
            CooperadoPanel.SetStatus("Preencha um CPF/CNPJ válido e um nome completo de referência em todos os itens. O CPF/CNPJ é o identificador principal.", OperationStatus.Error);
            return;
        }
        CooperadoPanel.BeginBatch(requests);
        _isRunning = true;
        UpdateFormState();
        CooperadoPanel.SetStatus($"Preparando um pedido com {requests.Count} alteração(ões) de cooperado.");
        RntrcPortalWindow? portalWindow = null;
        IReadOnlyList<CooperadoOperationResult> confirmedCatalogChanges = [];
        var performanceMeasurement = BeginCooperadoOrderPerformanceMeasurement(requests);
        DateTime? portalExecutionFinishedAt = null;
        try
        {
            portalWindow = new RntrcPortalWindow(
                cooperadoRequests: requests, allowCooperadoOperation: true,
                hideAutomationWindow: !_isAdministrator,
                allowGmailBrowserFallback: _isAdministrator,
                authenticatedGovUserName: _authenticatedGovUserName,
                authorizedCooperadoSession: _govSessionWindow) { Owner = this };
            portalWindow.ProcessingStatusChanged += CooperadoPortal_ProcessingStatusChanged;
            SetActiveOperationPortalWindow(portalWindow);
            await ShowPortalWindowUntilClosedAsync(portalWindow);
            portalExecutionFinishedAt = DateTime.Now;
            if (OperationWasInterrupted(portalWindow))
            {
                return;
            }
            CooperadoPanel.BindEmailId(portalWindow.PendingEmail?.Id);
            await CaptureEmailOutcomeAsync(portalWindow);
            if (portalWindow.AuthenticationRequired)
            {
                InvalidateGovSession("Sessão expirada — entre novamente");
                return;
            }
            var result = portalWindow.CooperadoResult;
            if (result?.Succeeded != true)
            {
                var failureMessage = result?.Message ?? "A operação terminou sem confirmação da ANTT.";
                if (result?.OrderMayRemainOpen == true)
                {
                    CooperadoPanel.SetStatus(
                        failureMessage + " Procurando e cancelando o pedido Em Cadastramento.",
                        OperationStatus.Error);
                    failureMessage += " " + await CancelOpenCooperadoOrderAfterFailureAsync();
                }
                CooperadoPanel.FailBatch(result?.Operations ?? [], failureMessage);
                CooperadoPanel.SetStatus(failureMessage, OperationStatus.Error);
                MessageBox.Show(
                    this,
                    failureMessage,
                    "Operação de cooperado não concluída",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }
            var hasConfirmedChanges = result.Operations.Any(operation => operation.Succeeded);
            var hasFailedChanges = result.Operations.Any(operation => !operation.Succeeded);
            confirmedCatalogChanges = result.Operations;
            var emailConfirmed = portalWindow.EmailSent || portalWindow.PendingEmail?.Confirmed == true;
            var pdfAttached = portalWindow.ExtractAttachedToEmail ||
                              (emailConfirmed && portalWindow.PendingEmail?.SendWithoutAttachment == false);
            var message = result.Message + (emailConfirmed
                ? pdfAttached ? $" Comprovante de alterações e relatório histórico enviados pelo {(portalWindow.EmailSent ? portalWindow.EmailProviderName : "Outlook")}."
                    : " O e-mail e o relatório histórico foram enviados sem o comprovante PDF da ANTT."
                : hasConfirmedChanges
                    ? " O pedido foi finalizado na ANTT. A confirmação do e-mail permanece pendente; o sistema continuará verificando o Outlook. " + portalWindow.EmailFailureMessage
                    : " O resumo das falhas permanece pendente de envio por e-mail. " + portalWindow.EmailFailureMessage);
            CooperadoPanel.ApplyBatchResult(result.Operations);
            CooperadoPanel.CompleteBatch(
                result.Operations,
                emailConfirmed,
                pdfAttached);
            CooperadoPanel.SetStatus(message, hasFailedChanges
                ? OperationStatus.Error : emailConfirmed
                ? OperationStatus.Success
                : portalWindow.PendingEmail?.SubmissionStarted == true
                    ? OperationStatus.Information : OperationStatus.Error);
            ShowCooperadoBatchErrors(result.Operations);
        }
        catch (Exception ex)
        {
            var message = SafeError.Message(ex);
            CooperadoPanel.FailBatch([], message);
            CooperadoPanel.SetStatus(message, OperationStatus.Error);
            MessageBox.Show(this, message, "Falha na operação de cooperados",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            var wasInterrupted = _operationInterruptionRequested ||
                portalWindow?.UserInterruptionRequested == true;
            if (ReferenceEquals(_activeOperationPortalWindow, portalWindow))
            {
                SetActiveOperationPortalWindow(null);
            }
            if (portalWindow is not null) portalWindow.ProcessingStatusChanged -= CooperadoPortal_ProcessingStatusChanged;
            await CompleteRequestedInterruptionAsync();
            var performanceResult = DescribeCooperadoOrderPerformanceResult(portalWindow, wasInterrupted);
            var cooperadoResult = portalWindow?.CooperadoResult;
            var performanceSucceeded = !wasInterrupted && cooperadoResult?.Succeeded == true &&
                cooperadoResult.Operations.All(operation => operation.Succeeded);
            _ = CompleteOrderPerformanceMeasurementAsync(
                performanceMeasurement,
                performanceSucceeded,
                performanceResult,
                wasInterrupted ? null : portalExecutionFinishedAt);
            _isRunning = false;
            UpdateFormState();
            await CooperadoPanel.RefreshAsync();
            await CooperadoHistoryPanel.RefreshAsync();
            await QuickCooperadoCatalogPanel.RefreshAsync();
            QuickCooperadoCatalogPanel.ApplyConfirmedQuickCatalogChanges(confirmedCatalogChanges);
            await RefreshHistoryAsync();
            QueuePendingUpdateRestart();
        }
    }

    private void ShowCooperadoBatchErrors(IReadOnlyList<CooperadoOperationResult> operations)
    {
        var failures = operations.Where(operation => !operation.Succeeded)
            .Select(operation => $"• {CooperadoHistoryRow.FormatDocument(operation.Request.Document)} " +
                $"— {operation.Request.ExpectedName}: {operation.Message}")
            .ToArray();
        if (failures.Length == 0) return;
        MessageBox.Show(this,
            "A ANTT não concluiu as seguintes alterações de cooperados:\n\n" +
            string.Join("\n", failures) + "\n\nO motivo também consta no histórico e no e-mail de resultado.",
            "Cooperado não incluído/excluído", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async Task<string> CancelOpenCooperadoOrderAfterFailureAsync()
    {
        var cancellationWindow = new RntrcPortalWindow(
            cancelOpenOrderMode: true,
            cancelOnlyAlterationOrder: true,
            hideAutomationWindow: !_isAdministrator,
            authenticatedGovUserName: _authenticatedGovUserName)
        {
            Owner = this
        };
        cancellationWindow.ProcessingStatusChanged += CooperadoPortal_ProcessingStatusChanged;
        try
        {
            await ShowPortalWindowUntilClosedAsync(cancellationWindow);
            if (cancellationWindow.AuthenticationRequired)
            {
                InvalidateGovSession("Sessão expirada — entre novamente");
                return "A sessão gov.br expirou antes de confirmar o cancelamento do pedido.";
            }
            if (cancellationWindow.OpenOrderCancelled)
                return "O pedido Em Cadastramento foi cancelado automaticamente na ANTT.";
            if (cancellationWindow.NoOpenOrderFound)
                return "Nenhum pedido Em Cadastramento permaneceu aberto para esta conta.";
            if (!string.IsNullOrWhiteSpace(cancellationWindow.OpenOrderCancellationFailureMessage))
                return "Não foi possível cancelar automaticamente o pedido: " +
                       cancellationWindow.OpenOrderCancellationFailureMessage;
            return "O cancelamento automático não recebeu uma confirmação final da ANTT; consulte Acompanhamento de Pedidos.";
        }
        catch (Exception ex)
        {
            return "Falha ao executar o cancelamento automático: " + SafeError.Message(ex);
        }
        finally
        {
            cancellationWindow.ProcessingStatusChanged -= CooperadoPortal_ProcessingStatusChanged;
            if (cancellationWindow.IsLoaded) cancellationWindow.Close();
        }
    }

    private void CooperadoPortal_ProcessingStatusChanged(object? sender, PortalActivity activity) =>
        CooperadoPanel.UpdateProgress(activity);
}
