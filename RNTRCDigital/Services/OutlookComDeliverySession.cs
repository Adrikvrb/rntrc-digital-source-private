using System.IO;
using System.Runtime.InteropServices;

namespace RNTRCDigital.Services;

// Uma instância vive em uma única thread STA e só usa as pastas do perfil de envio.
internal sealed class OutlookComDeliverySession : IOutlookDeliverySession
{
    private object? _app;
    private object? _session;
    private object? _sent;
    private object? _outbox;
    private object? _drafts;

    public OutlookComDeliverySession()
    {
        try
        {
            var type = Type.GetTypeFromProgID("Outlook.Application")
                ?? throw new OutlookDeliveryException(OutlookFailureKind.NotInstalled, "O Outlook clássico não está instalado neste computador.");
            if (!OutlookEmailService.HasConfiguredOutlookProfile())
                throw new OutlookDeliveryException(OutlookFailureKind.NoProfile, "O Outlook clássico não possui conta/perfil configurado neste computador.");
            _app = Activator.CreateInstance(type)
                ?? throw new OutlookDeliveryException(OutlookFailureKind.Temporary, "O Outlook clássico está temporariamente indisponível.");
            _session = ((dynamic)_app).GetNamespace("MAPI");
            object? accounts = null;
            try
            {
                accounts = ((dynamic)_session).Accounts;
                if ((int)((dynamic)accounts).Count == 0)
                    throw new OutlookDeliveryException(OutlookFailureKind.NoProfile, "O perfil do Outlook não possui uma conta de envio configurada.");
            }
            finally { Release(accounts); }
            _sent = ((dynamic)_session).GetDefaultFolder(5);
            _outbox = ((dynamic)_session).GetDefaultFolder(4);
            _drafts = ((dynamic)_session).GetDefaultFolder(16);
        }
        catch { Dispose(); throw; }
    }

    public MailDeliveryObservation Inspect(EmailDeliveryRequest request)
    {
        var sent = Find(_sent!, request, MailDeliveryState.Sent);
        if (sent is not null) return sent;
        var queued = Find(_outbox!, request, MailDeliveryState.Queued);
        if (queued is not null) return queued;
        return Find(_drafts!, request, MailDeliveryState.Draft) ?? new(MailDeliveryState.Missing);
    }

    private static MailDeliveryObservation? Find(object folder, EmailDeliveryRequest request, MailDeliveryState state)
    {
        object? items = null;
        object? matches = null;
        try
        {
            items = ((dynamic)folder).Items;
            matches = ((dynamic)items).Restrict("[Subject] = '" + request.Subject.Replace("'", "''") + "'");
            var count = (int)((dynamic)matches).Count;
            for (var index = 1; index <= count; index++)
            {
                object? item = null;
                object? attachments = null;
                try
                {
                    item = ((dynamic)matches).Item(index);
                    if (state == MailDeliveryState.Sent && !(bool)((dynamic)item).Sent) continue;
                    if (state == MailDeliveryState.Sent && !request.SendWithoutAttachment)
                    {
                        if (!(bool)((dynamic)item).Sent) continue;
                        attachments = ((dynamic)item).Attachments;
                        var attached = false;
                        for (var j = 1; j <= (int)((dynamic)attachments).Count; j++)
                        {
                            object? attachment = null;
                            try
                            {
                                attachment = ((dynamic)attachments).Item(j);
                                attached |= string.Equals((string)((dynamic)attachment).FileName,
                                    Path.GetFileName(request.AttachmentPath), StringComparison.OrdinalIgnoreCase) &&
                                    (int)((dynamic)attachment).Size > 0;
                            }
                            finally { Release(attachment); }
                        }
                        if (!attached) throw new OutlookDeliveryException(OutlookFailureKind.Uncertain,
                            "O e-mail foi localizado em Itens Enviados, mas o anexo PDF não pôde ser confirmado.");
                    }
                    var observed = state == MailDeliveryState.Draft && (bool)((dynamic)item).Submitted
                        ? MailDeliveryState.Queued : state;
                    return new(observed, (string)((dynamic)item).EntryID);
                }
                finally { Release(attachments); Release(item); }
            }
            return null;
        }
        finally { Release(matches); Release(items); }
    }

    public void Submit(EmailDeliveryRequest request, MailDeliveryObservation observation, Action beforeSend)
    {
        object? item = null;
        object? attachments = null;
        object? recipients = null;
        try
        {
            item = observation.State == MailDeliveryState.Draft
                ? ((dynamic)_session!).GetItemFromID(observation.EntryId, ((dynamic)_drafts!).StoreID)
                : ((dynamic)_app!).CreateItem(0);
            dynamic mail = item;
            if ((bool)mail.Submitted) throw new OutlookDeliveryException(OutlookFailureKind.Uncertain,
                "O Outlook já está processando este e-mail. Aguarde a confirmação em Itens Enviados.");
            mail.To = string.Join("; ", request.Recipients);
            mail.Subject = request.Subject;
            mail.HTMLBody = OutlookEmailService.BuildHtmlBody(
                request.VehicleResults,
                request.FleetAudit,
                attachmentIncluded: !request.SendWithoutAttachment,
                attachmentWarning: request.AttachmentWarning);
            mail.DeleteAfterSubmit = false;
            mail.SaveSentMessageFolder = _sent!;
            attachments = mail.Attachments;
            // Rascunhos deste lote são reutilizados; o anexo deve corresponder ao PDF preservado.
            while ((int)((dynamic)attachments).Count > 0) ((dynamic)attachments).Remove(1);
            if (!request.SendWithoutAttachment)
            {
                object? added = null;
                try { added = ((dynamic)attachments).Add(request.AttachmentPath); }
                finally { Release(added); }
            }
            recipients = mail.Recipients;
            if (!(bool)((dynamic)recipients).ResolveAll())
                throw new OutlookDeliveryException(OutlookFailureKind.InvalidRecipient, "O Outlook não reconheceu um ou mais destinatários configurados.");
            mail.Save();
            beforeSend();
            mail.Send();
        }
        finally { Release(recipients); Release(attachments); Release(item); }
    }

    private static void Release(object? value)
    {
        try { if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }
        catch (COMException) { }
    }
    public void Dispose()
    {
        Release(_drafts); Release(_outbox); Release(_sent); Release(_session); Release(_app);
        _drafts = _outbox = _sent = _session = _app = null;
    }
}
