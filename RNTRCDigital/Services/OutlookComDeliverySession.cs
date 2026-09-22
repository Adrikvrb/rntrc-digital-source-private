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
        var sent = Find(_sent!, request, MailDeliveryState.Sent, isOutbox: false);
        if (sent is not null) return sent;
        var queued = Find(_outbox!, request, MailDeliveryState.Queued, isOutbox: true);
        if (queued is not null) return queued;
        return Find(_drafts!, request, MailDeliveryState.Draft, isOutbox: false) ?? new(MailDeliveryState.Missing);
    }

    private static MailDeliveryObservation? Find(
        object folder,
        EmailDeliveryRequest request,
        MailDeliveryState state,
        bool isOutbox)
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
                    var submitted = (bool)((dynamic)item).Submitted;
                    var observed = state switch
                    {
                        // Um item pode estar fisicamente na Caixa de Saída sem que mail.Send()
                        // tenha sido aceito. Enviar/Receber não processa esse item; o retry deve
                        // reutilizá-lo e chamar Send novamente.
                        MailDeliveryState.Queued when !submitted => MailDeliveryState.Draft,
                        MailDeliveryState.Draft when submitted => MailDeliveryState.Queued,
                        _ => state
                    };
                    return new(
                        observed,
                        (string)((dynamic)item).EntryID,
                        (string)((dynamic)folder).StoreID,
                        isOutbox);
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
        try
        {
            item = OpenObservedOrNew(observation);
            if (observation.IsOutbox)
            {
                // Uma mensagem não submetida precisa sair da Caixa de Saída antes de ser
                // reconstruída. O objeto retornado por Move representa o novo rascunho.
                object? outboxItem = item;
                item = null;
                try { item = ((dynamic)outboxItem!).Move(_drafts!); }
                finally { Release(outboxItem); }
            }
            PrepareMessage(item!, request);
            beforeSend();
            ((dynamic)item!).Send();
        }
        finally { Release(item); }
    }

    public void PreserveAsDraft(EmailDeliveryRequest request, MailDeliveryObservation observation)
    {
        object? item = null;
        try
        {
            item = OpenObservedOrNew(observation);
            if (observation.IsOutbox)
            {
                object? outboxItem = item;
                item = null;
                try { item = ((dynamic)outboxItem!).Move(_drafts!); }
                finally { Release(outboxItem); }
            }
            PrepareMessage(item!, request);
        }
        finally { Release(item); }
    }

    private object OpenObservedOrNew(MailDeliveryObservation observation)
    {
        if (observation.State == MailDeliveryState.Draft &&
            !string.IsNullOrWhiteSpace(observation.EntryId))
        {
            return string.IsNullOrWhiteSpace(observation.StoreId)
                ? ((dynamic)_session!).GetItemFromID(observation.EntryId)
                : ((dynamic)_session!).GetItemFromID(observation.EntryId, observation.StoreId);
        }
        return ((dynamic)_app!).CreateItem(0);
    }

    private void PrepareMessage(object item, EmailDeliveryRequest request)
    {
        object? attachments = null;
        object? recipients = null;
        try
        {
            dynamic mail = item;
            if ((bool)mail.Submitted) throw new OutlookDeliveryException(OutlookFailureKind.Uncertain,
                "O Outlook já está processando este e-mail. Aguarde a confirmação em Itens Enviados.");
            mail.To = string.Join("; ", request.Recipients);
            mail.Subject = request.Subject;
            mail.HTMLBody = OutlookEmailService.BuildHtmlBody(
                request.VehicleResults,
                request.FleetAudit,
                attachmentIncluded: !request.SendWithoutAttachment,
                attachmentWarning: request.AttachmentWarning,
                anttSummary: request.AnttSummary,
                cooperadoResults: request.CooperadoResults);
            mail.DeleteAfterSubmit = false;
            mail.SaveSentMessageFolder = _sent!;
            attachments = mail.Attachments;
            // O rascunho é reconstruído a cada tentativa para não reutilizar anexo incompleto.
            while ((int)((dynamic)attachments).Count > 0) ((dynamic)attachments).Remove(1);
            if (!request.SendWithoutAttachment)
            {
                object? added = null;
                try { added = ((dynamic)attachments).Add(request.AttachmentPath); }
                finally { Release(added); }
            }
            foreach (var additionalPath in request.AdditionalAttachmentPaths
                         .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path)))
            {
                object? added = null;
                try { added = ((dynamic)attachments).Add(additionalPath); }
                finally { Release(added); }
            }
            recipients = mail.Recipients;
            if (!(bool)((dynamic)recipients).ResolveAll())
                throw new OutlookDeliveryException(OutlookFailureKind.InvalidRecipient, "O Outlook não reconheceu um ou mais destinatários configurados.");
            mail.Save();
        }
        finally { Release(recipients); Release(attachments); }
    }

    public void RequestSynchronization()
    {
        try
        {
            ((dynamic)_session!).SendAndReceive(false);
        }
        catch (COMException ex)
        {
            throw new OutlookDeliveryException(
                OutlookFailureKind.Temporary,
                "O Outlook não conseguiu iniciar Enviar/Receber agora. " + SafeError.Message(ex));
        }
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
