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
    {
        if (!CanManageCooperados) return;
        ShowOperationView();
        OperationView.Visibility = Visibility.Collapsed;
        OperationNavButton.Style = (Style)FindResource("NavButtonStyle");
        CooperadoNavButton.Style = (Style)FindResource("NavButtonActiveStyle");
        CooperadoPanel.Visibility = Visibility.Visible;
        CooperadoPanel.SetAvailability(true, _isRunning || IsUpdateRestartCommitted);
        await CooperadoPanel.RefreshAsync();
    }

    private async void CooperadoPanel_OperationRequested(CooperadoRequest request) =>
        await RunCooperadoOperationAsync(request);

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

    private async Task RunCooperadoOperationAsync(CooperadoRequest request)
    {
        if (!CanStartCooperadoActivity()) return;
        if (!CooperadoRequest.IsValidDocument(request.Document) || string.IsNullOrWhiteSpace(request.ExpectedName))
        {
            CooperadoPanel.SetStatus("Informe o CPF/CNPJ válido e o nome completo do cooperado.", OperationStatus.Error);
            return;
        }
        _isRunning = true;
        UpdateFormState();
        CooperadoPanel.SetStatus(request.OperationLabel + ": preparando o pedido de alteração de dados.");
        RntrcPortalWindow? portalWindow = null;
        try
        {
            portalWindow = new RntrcPortalWindow(
                cooperadoRequest: request, allowCooperadoOperation: true,
                hideAutomationWindow: !_isAdministrator,
                allowGmailBrowserFallback: _isAdministrator,
                authenticatedGovUserName: _authenticatedGovUserName,
                authorizedCooperadoSession: _govSessionWindow) { Owner = this };
            portalWindow.ProcessingStatusChanged += CooperadoPortal_ProcessingStatusChanged;
            await ShowPortalWindowUntilClosedAsync(portalWindow);
            CaptureEmailOutcome(portalWindow);
            if (portalWindow.AuthenticationRequired)
            {
                InvalidateGovSession("Sessão expirada — entre novamente");
                return;
            }
            var result = portalWindow.CooperadoResult;
            if (result?.Succeeded != true)
            {
                CooperadoPanel.SetStatus(result?.Message ?? "A operação terminou sem confirmação da ANTT.", OperationStatus.Error);
                return;
            }
            var message = result.Message + (portalWindow.EmailSent
                ? portalWindow.ExtractAttachedToEmail ? $" Extrato enviado pelo {portalWindow.EmailProviderName}."
                    : " O e-mail foi enviado sem PDF; use “Baixar e Enviar Extrato Atual”."
                : " A alteração foi concluída, mas o e-mail permanece pendente. " + portalWindow.EmailFailureMessage);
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

    private void CooperadoPortal_ProcessingStatusChanged(object? sender, PortalActivity activity) =>
        CooperadoPanel.SetStatus(activity.Message, activity.Status);
}
