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
        ShowOperationView();
        OperationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        CooperadoNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        CooperadoPanel.Visibility = Visibility.Visible;
        CooperadoPanel.SetAvailability(CanManageCooperados, _isRunning || IsUpdateRestartCommitted);
        await CooperadoPanel.RefreshAsync();
    }

    private async void HistoryCooperadosMenuButton_Click(object sender, RoutedEventArgs e)
    {
        HistoryMenuPopup.IsOpen = false;
        ShowOperationView();
        OperationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        HistoryNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        CooperadoHistoryPanel.Visibility = Visibility.Visible;
        CooperadoHistoryPanel.SetAvailability(CanManageCooperados, _isRunning || IsUpdateRestartCommitted);
        await CooperadoHistoryPanel.RefreshAsync();
    }

    private async void CooperadoHistoryPanel_PrepareRequested(CooperadoRequest request)
    {
        await ShowCooperadoOperationViewAsync();
        CooperadoPanel.PrepareRequest(request.Document, request.ExpectedName, request.OperationType);
    }

    private async void CooperadoPanel_BatchRequested(IReadOnlyList<CooperadoRequest> requests) =>
        await RunCooperadoOperationAsync(requests);

    private async void CooperadoPanel_RefreshAnttRequested() => await RefreshCooperadoCatalogAsync();

    private bool CanStartCooperadoActivity() =>
        !_isRunning && !IsUpdateRestartCommitted && CanManageCooperados;

    private async Task RefreshCooperadoCatalogAsync()
    {
        if (!CanStartCooperadoActivity()) return;
        _isRunning = true;
        UpdateFormState();
        CooperadoPanel.SetStatus("Preparando a leitura completa dos cooperados na ANTT.");
        RntrcPortalWindow? portalWindow = null;
        try
        {
            portalWindow = new RntrcPortalWindow(
                cooperadoCatalogMode: true, allowCooperadoOperation: true,
                hideAutomationWindow: !_isAdministrator,
                authenticatedGovUserName: _authenticatedGovUserName,
                authorizedCooperadoSession: _govSessionWindow) { Owner = this };
            portalWindow.ProcessingStatusChanged += CooperadoPortal_ProcessingStatusChanged;
            await ShowPortalWindowUntilClosedAsync(portalWindow);
            if (portalWindow.AuthenticationRequired)
            {
                InvalidateGovSession("Sessão expirada — entre novamente");
                return;
            }
            var result = portalWindow.CooperadoResult;
            CooperadoPanel.SetStatus(result?.Message ?? "A leitura terminou sem confirmação da ANTT.",
                result?.Succeeded == true ? OperationStatus.Success : OperationStatus.Error);
            if (result?.Succeeded == true) CooperadoPanel.ShowCatalog();
        }
        catch (Exception ex) { CooperadoPanel.SetStatus(SafeError.Message(ex), OperationStatus.Error); }
        finally
        {
            if (portalWindow is not null) portalWindow.ProcessingStatusChanged -= CooperadoPortal_ProcessingStatusChanged;
            _isRunning = false;
            UpdateFormState();
            await CooperadoPanel.RefreshAsync();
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
        _isRunning = true;
        UpdateFormState();
        CooperadoPanel.SetStatus($"Preparando um pedido com {requests.Count} alteração(ões) de cooperado.");
        RntrcPortalWindow? portalWindow = null;
        try
        {
            portalWindow = new RntrcPortalWindow(
                cooperadoRequests: requests, allowCooperadoOperation: true,
                hideAutomationWindow: !_isAdministrator,
                allowGmailBrowserFallback: _isAdministrator,
                authenticatedGovUserName: _authenticatedGovUserName,
                authorizedCooperadoSession: _govSessionWindow) { Owner = this };
            portalWindow.ProcessingStatusChanged += CooperadoPortal_ProcessingStatusChanged;
            await ShowPortalWindowUntilClosedAsync(portalWindow);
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
            var message = result.Message + (portalWindow.EmailSent
                ? portalWindow.ExtractAttachedToEmail ? $" Comprovante de alterações e relatório histórico enviados pelo {portalWindow.EmailProviderName}."
                    : " O e-mail e o relatório histórico foram enviados sem o comprovante PDF da ANTT."
                : hasConfirmedChanges
                    ? " O pedido foi finalizado, mas o e-mail permanece pendente. " + portalWindow.EmailFailureMessage
                    : " O resumo das falhas permanece pendente de envio por e-mail. " + portalWindow.EmailFailureMessage);
            CooperadoPanel.ApplyBatchResult(result.Operations);
            CooperadoPanel.SetStatus(message, portalWindow.EmailSent && portalWindow.ExtractAttachedToEmail
                ? OperationStatus.Success : OperationStatus.Error);
        }
        catch (Exception ex) { CooperadoPanel.SetStatus(SafeError.Message(ex), OperationStatus.Error); }
        finally
        {
            if (portalWindow is not null) portalWindow.ProcessingStatusChanged -= CooperadoPortal_ProcessingStatusChanged;
            _isRunning = false;
            UpdateFormState();
            await CooperadoPanel.RefreshAsync();
            await RefreshHistoryAsync();
            QueuePendingUpdateRestart();
        }
    }

    private async Task<string> CancelOpenCooperadoOrderAfterFailureAsync()
    {
        var cancellationWindow = new RntrcPortalWindow(
            cancelOpenOrderMode: true,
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
        CooperadoPanel.SetStatus(activity.Message, activity.Status);
}
