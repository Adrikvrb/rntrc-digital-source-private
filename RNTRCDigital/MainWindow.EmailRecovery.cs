using System.IO;
using System.Windows;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class MainWindow
{
    private readonly EmailDeliveryStore _emailDeliveryStore = new();

    private void CaptureEmailOutcome(RntrcPortalWindow portal)
    {
        RefreshPendingEmailAlert();
        if (portal.PendingEmail is { Confirmed: false } pending &&
            !string.IsNullOrWhiteSpace(portal.EmailFailureMessage))
        {
            // Também mostra a pendência se a gravação local encontrou um problema.
            var items = (PendingEmailList.ItemsSource as IEnumerable<EmailDeliveryRequest> ?? []).ToList();
            if (!items.Any(item => item.Id == pending.Id)) items.Add(pending);
            PendingEmailList.ItemsSource = items;
            PendingEmailAlert.Visibility = Visibility.Visible;
        }
    }

    private void RefreshPendingEmailAlert()
    {
        try
        {
            var pending = _emailDeliveryStore.LoadPending();
            PendingEmailList.ItemsSource = pending;
            PendingEmailAlert.Visibility = pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            PendingEmailStorageError.Text = "";
        }
        catch (Exception ex)
        {
            PendingEmailAlert.Visibility = Visibility.Visible;
            PendingEmailStorageError.Text = "Não foi possível ler as pendências: " + SafeError.Message(ex);
        }
    }

    private async void RetryEmail_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || IsUpdateRestartCommitted ||
            sender is not FrameworkElement { DataContext: EmailDeliveryRequest pending }) return;
        _isRunning = true;
        UpdateFormState();
        try
        {
            // Sem portal, pedido, inclusão, exclusão, emissão ou novo download.
            var result = await new EmailDeliveryService(_emailDeliveryStore).SendAsync(pending);
            var detail = pending.AnttSummary + " " + result.Message +
                " Lote: " + pending.Id + "." +
                (string.IsNullOrWhiteSpace(pending.AttachmentPath) ? "" : " PDF: " + pending.AttachmentPath);
            if (result.Sent && result.AttachmentIncluded &&
                !string.IsNullOrWhiteSpace(pending.AttachmentPath))
            {
                try { File.Delete(pending.AttachmentPath); }
                catch (Exception ex) { detail += " A cópia local permanece: " + SafeError.Message(ex); }
            }
            if (result.Sent && !result.AttachmentIncluded)
            {
                detail += " " + (string.IsNullOrWhiteSpace(pending.AttachmentWarning)
                    ? "Não foi possível enviar o PDF. Use o botão “Baixar e Enviar Extrato Atual”."
                    : pending.AttachmentWarning);
            }
            var deliveryComplete = result.Sent && result.AttachmentIncluded;
            var record = await _historyStorageService.SaveAsync(new OperationRecord(
                "E-mail " + pending.Id, "Reenvio de extrato", DateTime.Now,
                deliveryComplete ? OperationStatus.Success : OperationStatus.Error,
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
            RefreshPendingEmailAlert();
            _isRunning = false;
            UpdateFormState();
            QueuePendingUpdateRestart();
        }
    }
}
