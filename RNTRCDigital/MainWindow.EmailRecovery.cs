using System.IO;
using System.Windows;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class MainWindow
{
    private readonly EmailDeliveryStore _emailDeliveryStore = new();
    private readonly SemaphoreSlim _pendingEmailReconcileGate = new(1, 1);
    private readonly HashSet<string> _dismissedPendingEmailIds = new(StringComparer.Ordinal);

    private async Task CaptureEmailOutcomeAsync(RntrcPortalWindow portal)
    {
        RefreshPendingEmailAlert();
        if (portal.PendingEmail is { Confirmed: false } pending &&
            !string.IsNullOrWhiteSpace(portal.EmailFailureMessage))
        {
            _dismissedPendingEmailIds.Remove(pending.Id);
            // Também mostra a pendência se a gravação local encontrou um problema.
            var items = (PendingEmailList.ItemsSource as IEnumerable<EmailDeliveryRequest> ?? []).ToList();
            if (!items.Any(item => item.Id == pending.Id)) items.Add(pending);
            PendingEmailList.ItemsSource = items;
            PendingEmailAlert.Visibility = Visibility.Visible;
        }
        await ReconcilePendingEmailAlertAsync();
    }

    private void RefreshPendingEmailAlert()
    {
        try
        {
            var pending = _emailDeliveryStore.LoadPending();
            var visible = pending.Where(item => !_dismissedPendingEmailIds.Contains(item.Id)).ToArray();
            PendingEmailList.ItemsSource = visible;
            PendingEmailAlert.Visibility = visible.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            PendingEmailStorageError.Text = "";
        }
        catch (Exception ex)
        {
            PendingEmailAlert.Visibility = Visibility.Visible;
            PendingEmailStorageError.Text = "Não foi possível ler as pendências: " + SafeError.Message(ex);
        }
    }

    private void ClosePendingEmailAlert_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in PendingEmailList.ItemsSource as IEnumerable<EmailDeliveryRequest> ?? [])
            _dismissedPendingEmailIds.Add(item.Id);
        PendingEmailAlert.Visibility = Visibility.Collapsed;
    }

    private async Task ReconcilePendingEmailAlertAsync(bool requestSynchronization = false)
    {
        if (!await _pendingEmailReconcileGate.WaitAsync(0)) return;
        try
        {
            var pendingItems = _emailDeliveryStore.LoadPending();
            if (pendingItems.Count == 0) return;
            var deliveryService = new EmailDeliveryService(_emailDeliveryStore);
            foreach (var pending in pendingItems.Where(item => item.SubmissionStarted))
            {
                var result = await deliveryService.ReconcileAsync(pending, requestSynchronization);
                if (result.Sent)
                {
                    await CompleteConfirmedEmailArtifactsAsync(pending, result);
                    if (pending.CooperadoResults.Length > 0)
                        CooperadoPanel.ConfirmEmailDelivery(pending.Id, result.AttachmentIncluded);
                    _dismissedPendingEmailIds.Remove(pending.Id);
                }
            }
        }
        catch
        {
            // A faixa continua exibindo a pendência original; a próxima atualização tenta novamente.
        }
        finally
        {
            _pendingEmailReconcileGate.Release();
            RefreshPendingEmailAlert();
        }
    }

    private async Task<string> CompleteConfirmedEmailArtifactsAsync(
        EmailDeliveryRequest pending,
        OutlookSendResult result)
    {
        if (!result.Sent) return "";
        var detail = "";
        if (result.AttachmentIncluded && pending.FleetSnapshot is not null && !pending.FleetSnapshotCommitted)
        {
            var auditService = new FleetExtractAuditService(_historyStorageService);
            var commit = await auditService.CommitDetailedAsync(pending.FleetSnapshot);
            detail += " " + commit.Message;
            pending.FleetSnapshotCommitted = commit.SharedSynchronized;
            _emailDeliveryStore.Save(pending);
        }
        detail += " " + ConfirmedEmailAttachmentCleanupService.DeleteLocalCopies(
            pending,
            result.AttachmentIncluded);
        return detail.Trim();
    }

    private async void RetryEmail_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || IsUpdateRestartCommitted ||
            sender is not FrameworkElement { DataContext: EmailDeliveryRequest pending }) return;
        pending.IsRetrying = true;
        _isRunning = true;
        UpdateFormState();
        try
        {
            // Sem portal, pedido, inclusão, exclusão, emissão ou novo download.
            var deliveryService = new EmailDeliveryService(_emailDeliveryStore);
            var result = await deliveryService.SendAsync(pending, allowExplicitResubmission: true);
            if (!result.Sent &&
                result.FailureKind is OutlookFailureKind.MissingPdf or OutlookFailureKind.InvalidPdf)
            {
                pending.SendWithoutAttachment = true;
                pending.AttachmentPath = "";
                pending.AttachmentSha256 = "";
                pending.AttachmentWarning =
                    "Não foi possível anexar o PDF preservado. O e-mail contém o resumo das modificações realizadas. Motivo: " +
                    SafeError.Sanitize(result.Message);
                pending.SubmissionStarted = false;
                pending.LastError = "";
                pending.FailureKind = OutlookFailureKind.None;
                _emailDeliveryStore.Save(pending);
                result = await deliveryService.SendAsync(pending, allowExplicitResubmission: true);
            }
            var detail = pending.AnttSummary + " " + result.Message +
                " Lote: " + pending.Id + "." +
                (string.IsNullOrWhiteSpace(pending.AttachmentPath) ? "" : " PDF: " + pending.AttachmentPath);
            var completionDetail = await CompleteConfirmedEmailArtifactsAsync(pending, result);
            if (result.Sent && pending.CooperadoResults.Length > 0)
                CooperadoPanel.ConfirmEmailDelivery(pending.Id, result.AttachmentIncluded);
            if (!string.IsNullOrWhiteSpace(completionDetail)) detail += " " + completionDetail;
            if (result.Sent && !result.AttachmentIncluded)
            {
                detail += " " + (string.IsNullOrWhiteSpace(pending.AttachmentWarning)
                    ? "Não foi possível enviar o PDF. Use o botão “Baixar e Enviar Extrato Atual”."
                    : pending.AttachmentWarning);
            }
            var deliveryComplete = result.Sent && result.AttachmentIncluded;
            var record = await _historyStorageService.SaveAsync(new OperationRecord(
                "E-mail " + pending.Id, "Reenvio de extrato", DateTime.Now,
                result.Sent ? OperationStatus.Success : OperationStatus.Error,
                detail, GovUserName: pending.GovUserName));
            _operations.Insert(0, record);
            MessageBox.Show(
                this,
                detail,
                deliveryComplete ? "Envio confirmado" : result.Sent ? "E-mail enviado sem PDF" : "E-mail pendente",
                MessageBoxButton.OK,
                deliveryComplete ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, SafeError.Message(ex), "Não foi possível concluir o reenvio",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            pending.IsRetrying = false;
            RefreshPendingEmailAlert();
            _isRunning = false;
            UpdateFormState();
            QueuePendingUpdateRestart();
        }
    }
}
