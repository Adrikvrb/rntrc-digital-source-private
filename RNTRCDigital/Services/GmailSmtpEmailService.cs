using System.IO;
using System.Net;
using System.Net.Mail;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

public sealed class GmailSmtpEmailService
{
    public GmailSmtpSendResult SendEmail(
        GmailCredentials credentials,
        IReadOnlyList<string> recipients,
        IReadOnlyList<RntrcVehicleEmailResult> vehicleResults,
        string? attachmentPath,
        RntrcFleetAuditResult? fleetAudit = null,
        bool sendWithoutAttachment = false,
        string? attachmentWarning = null,
        string? anttSummary = null,
        IReadOnlyList<string>? additionalAttachmentPaths = null,
        string? subject = null,
        IReadOnlyList<CooperadoEmailResult>? cooperadoResults = null)
    {
        if (recipients.Count == 0)
        {
            return new GmailSmtpSendResult(false, false, "Nenhum destinatário foi configurado.");
        }

        if (!sendWithoutAttachment && !File.Exists(attachmentPath))
        {
            return new GmailSmtpSendResult(false, false, "O PDF do extrato não foi encontrado.");
        }

        try
        {
            using var message = new MailMessage
            {
                From = new MailAddress(credentials.Email, "Coopertral RNTRC Digital"),
                Subject = string.IsNullOrWhiteSpace(subject)
                    ? OutlookEmailService.BuildSubject(vehicleResults)
                    : subject,
                Body = OutlookEmailService.BuildHtmlBody(
                    vehicleResults,
                    fleetAudit,
                    attachmentIncluded: !sendWithoutAttachment,
                    attachmentWarning: attachmentWarning,
                    anttSummary: anttSummary,
                    cooperadoResults: cooperadoResults),
                IsBodyHtml = true
            };
            foreach (var recipient in recipients)
            {
                message.To.Add(recipient);
            }

            if (!sendWithoutAttachment)
            {
                message.Attachments.Add(new Attachment(attachmentPath!));
            }
            foreach (var additionalPath in additionalAttachmentPaths ?? [])
            {
                if (File.Exists(additionalPath)) message.Attachments.Add(new Attachment(additionalPath));
            }
            using var smtp = new SmtpClient("smtp.gmail.com", 587)
            {
                EnableSsl = true,
                UseDefaultCredentials = false,
                Credentials = new NetworkCredential(credentials.Email, credentials.AppPassword),
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 60000
            };
            smtp.Send(message);
            return sendWithoutAttachment
                ? new GmailSmtpSendResult(
                    true,
                    false,
                    $"E-mail com os resultados enviado automaticamente pelo Gmail, sem o PDF do extrato, para {recipients.Count} destinatários.")
                : new GmailSmtpSendResult(
                    true,
                    true,
                    $"E-mail com o extrato enviado automaticamente pelo Gmail para {recipients.Count} destinatários.");
        }
        catch (Exception ex)
        {
            return new GmailSmtpSendResult(
                false,
                false,
                "O Gmail recusou o envio automático. Motivo: " + ex.Message);
        }
    }
}

public sealed record GmailSmtpSendResult(bool Sent, bool AttachmentIncluded, string Message);
