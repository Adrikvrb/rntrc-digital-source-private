using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

public sealed class GmailBrowserEmailService
{
    public GmailBrowserFallbackResult OpenCompose(
        IReadOnlyList<string> recipients,
        IReadOnlyList<RntrcVehicleEmailResult> vehicleResults,
        string attachmentPath,
        RntrcFleetAuditResult? fleetAudit = null)
    {
        if (recipients.Count == 0)
        {
            return new GmailBrowserFallbackResult(false, false, "Nenhum destinatário foi configurado.");
        }

        if (!File.Exists(attachmentPath))
        {
            return new GmailBrowserFallbackResult(false, false, "O PDF do extrato não foi encontrado.");
        }

        try
        {
            var recipientLine = string.Join(",", recipients);
            var subject = OutlookEmailService.BuildSubject(vehicleResults);
            var body = OutlookEmailService.BuildPlainTextBody(vehicleResults, fleetAudit);
            var gmailUrl =
                "https://mail.google.com/mail/?view=cm&fs=1&tf=1" +
                $"&to={Uri.EscapeDataString(recipientLine)}" +
                $"&su={Uri.EscapeDataString(subject)}" +
                $"&body={Uri.EscapeDataString(body)}";

            var attachmentCopied = TryCopyAttachmentToClipboard(attachmentPath);
            Process.Start(new ProcessStartInfo(gmailUrl)
            {
                UseShellExecute = true
            });

            var message = attachmentCopied
                ? "O Gmail foi aberto no navegador com destinatários, assunto e texto preenchidos. O PDF está copiado na área de transferência; cole-o na mensagem, confira o anexo e clique em Enviar."
                : $"O Gmail foi aberto no navegador com o e-mail preenchido. Anexe o PDF salvo em {attachmentPath} e clique em Enviar.";
            return new GmailBrowserFallbackResult(true, attachmentCopied, message);
        }
        catch (Exception ex)
        {
            return new GmailBrowserFallbackResult(
                false,
                false,
                "Não foi possível abrir o Gmail no navegador. O extrato permanece em Downloads. Motivo: " + ex.Message);
        }
    }

    private static bool TryCopyAttachmentToClipboard(string attachmentPath)
    {
        try
        {
            var files = new StringCollection
            {
                attachmentPath
            };
            Clipboard.SetFileDropList(files);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

public sealed record GmailBrowserFallbackResult(bool Opened, bool AttachmentCopied, string Message);
