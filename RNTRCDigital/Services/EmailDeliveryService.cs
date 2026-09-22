using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

public enum OutlookFailureKind { None, NotInstalled, NoProfile, InvalidRecipient, MissingPdf, InvalidPdf, Temporary, Uncertain, Permanent }
public enum MailDeliveryState { Missing, Draft, Queued, Sent }
public sealed record MailDeliveryObservation(
    MailDeliveryState State,
    string? EntryId = null,
    string? StoreId = null,
    bool IsOutbox = false);
public sealed record CooperadoEmailResult(
    OperationType OperationType,
    string Document,
    string Name,
    bool Succeeded,
    string Message);
public interface IOutlookDeliverySession : IDisposable
{
    MailDeliveryObservation Inspect(EmailDeliveryRequest request);
    void Submit(EmailDeliveryRequest request, MailDeliveryObservation observation, Action beforeSend);
    void PreserveAsDraft(EmailDeliveryRequest request, MailDeliveryObservation observation) { }
    void RequestSynchronization() { }
}
public sealed class EmailDeliveryRequest : INotifyPropertyChanged
{
    private bool _isRetrying;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string AttachmentPath { get; set; } = "";
    public string AttachmentSha256 { get; set; } = "";
    public string[] AdditionalAttachmentPaths { get; set; } = [];
    public bool SendWithoutAttachment { get; set; }
    public string AttachmentWarning { get; set; } = "";
    public string[] Recipients { get; set; } = [];
    public RntrcVehicleEmailResult[] VehicleResults { get; set; } = [];
    public CooperadoEmailResult[] CooperadoResults { get; set; } = [];
    public RntrcFleetAuditResult? FleetAudit { get; set; }
    public StoredFleetSnapshot? FleetSnapshot { get; set; }
    public bool FleetSnapshotCommitted { get; set; }
    public string GovUserName { get; set; } = "";
    public string AnttSummary { get; set; } = "";
    public string SubjectOverride { get; set; } = "";
    public string LastError { get; set; } = "";
    public bool SubmissionStarted { get; set; }
    public bool RecoveryDraftPrepared { get; set; }
    public bool Confirmed { get; set; }
    public OutlookFailureKind FailureKind { get; set; }
    [JsonIgnore]
    public bool IsRetrying
    {
        get => _isRetrying;
        set
        {
            if (_isRetrying == value) return;
            _isRetrying = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RetryButtonText));
        }
    }
    [JsonIgnore]
    public string RetryButtonText => IsRetrying
        ? "Verificando e enviando..."
        : "Verificar e tentar enviar novamente";
    public string PendingDescription => RecoveryDraftPrepared
        ? "O e-mail foi preservado em Rascunhos. Na próxima tentativa, o texto e os anexos serão reconstruídos antes do envio."
        : SendWithoutAttachment
            ? "O e-mail textual com as alterações permanece pendente. Ele informa que o extrato da ANTT não ficou disponível."
            : SubmissionStarted
                ? "O Outlook está processando este e-mail. O sistema continuará verificando a Caixa de Saída e os Itens Enviados."
                : "O envio do e-mail permanece pendente.";
    public string AttachmentDescription => string.IsNullOrWhiteSpace(AttachmentPath)
        ? ""
        : "PDF preservado: " + AttachmentPath;
    public string Subject => (string.IsNullOrWhiteSpace(SubjectOverride)
        ? OutlookEmailService.BuildSubject(VehicleResults)
        : SubjectOverride.Trim()) + " [RNTRC-" + Id + "]";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class EmailDeliveryStore
{
    private readonly string _root;
    public EmailDeliveryStore(string? root = null)
    {
        _root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Coopertral", "RNTRCDigital", "EmailsPendentes");
    }
    public void Save(EmailDeliveryRequest request)
    {
        Directory.CreateDirectory(_root);
        if (!Guid.TryParseExact(request.Id, "N", out _)) throw new InvalidDataException("Identificador de envio inválido.");
        var target = Path.Combine(_root, request.Id + ".json");
        var temporary = target + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(request));
        File.Move(temporary, target, true);
    }
    public IReadOnlyList<EmailDeliveryRequest> LoadPending()
    {
        if (!Directory.Exists(_root)) return [];
        var result = new List<EmailDeliveryRequest>();
        foreach (var file in Directory.EnumerateFiles(_root, "*.json"))
        {
            // Uma pendência ilegível deve ser mostrada ao usuário, nunca desaparecer silenciosamente.
            var request = JsonSerializer.Deserialize<EmailDeliveryRequest>(File.ReadAllText(file))
                ?? throw new InvalidDataException("Não foi possível ler a pendência de e-mail: " + file);
            if (!request.Confirmed) result.Add(request);
        }
        return result.OrderBy(item => item.CreatedAt).ToArray();
    }
}

public static class SafeError
{
    public static string Message(Exception error)
    {
        var cause = error.GetBaseException();
        var message = Sanitize(cause.Message);
        // OutlookDeliveryException já descreve a situação e carrega o código
        // COM original quando relevante. Seu HResult genérico só duplicava o aviso.
        if (cause is OutlookDeliveryException ||
            message.Contains($"0x{cause.HResult:X8}", StringComparison.OrdinalIgnoreCase))
            return message;
        return message + $" (código 0x{cause.HResult:X8})";
    }

    public static string Sanitize(string? text)
    {
        var value = text ?? "";
        value = Regex.Replace(value, @"(?im)\b(authorization|proxy-authorization|cookie|set-cookie)\s*[:=][^\r\n]*",
            "$1: [REMOVIDO]");
        value = Regex.Replace(value, """(?i)\b(password|passwd|senha(?:\s+de\s+app)?|app[_ -]?password|access[_ -]?token|refresh[_ -]?token|client[_ -]?secret|token|secret)\b["']?\s*[:=]\s*("[^"]*"|'[^']*'|[^\s;,]+)""",
            "$1=[REMOVIDO]");
        value = Regex.Replace(value, @"(?i)Bearer\s+\S+", "Bearer [REMOVIDO]");
        value = Regex.Replace(value, @"(?i)(https?://)[^\s/@]+:[^\s/@]+@", "$1[REMOVIDO]@");
        value = Regex.Replace(value, @"(?i)(https?://[^\s?]+)\?[^\s]+", "$1?[REMOVIDO]");
        return value;
    }
}

public static class ConfirmedEmailAttachmentCleanupService
{
    public static string DeleteLocalCopies(
        EmailDeliveryRequest request,
        bool primaryAttachmentIncluded)
    {
        if (!request.Confirmed) return "";

        var deletedPrimary = false;
        var deletedAdditional = 0;
        var failures = new List<string>();
        var processedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (primaryAttachmentIncluded && !string.IsNullOrWhiteSpace(request.AttachmentPath))
        {
            var primaryResult = TryDelete(request.AttachmentPath, processedPaths);
            deletedPrimary = primaryResult.Deleted;
            if (!string.IsNullOrWhiteSpace(primaryResult.Error))
                failures.Add("extrato: " + primaryResult.Error);
        }

        foreach (var path in request.AdditionalAttachmentPaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var additionalResult = TryDelete(path, processedPaths);
            if (additionalResult.Deleted) deletedAdditional++;
            if (!string.IsNullOrWhiteSpace(additionalResult.Error))
                failures.Add(Path.GetFileName(path) + ": " + additionalResult.Error);
        }

        var details = new List<string>();
        if (deletedPrimary)
            details.Add("A cópia local do extrato foi excluída após a confirmação do envio.");
        if (deletedAdditional > 0)
            details.Add(deletedAdditional == 1
                ? "O relatório local de cooperados foi excluído após a confirmação do envio."
                : $"Os {deletedAdditional} relatórios locais de cooperados foram excluídos após a confirmação do envio.");
        if (failures.Count > 0)
            details.Add("O e-mail foi confirmado, mas alguns arquivos locais permaneceram: " +
                        string.Join("; ", failures) + ".");
        return string.Join(" ", details);
    }

    private static (bool Deleted, string Error) TryDelete(
        string path,
        HashSet<string> processedPaths)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            return (false, SafeError.Message(ex));
        }

        if (!processedPaths.Add(fullPath) || !File.Exists(fullPath))
            return (false, "");

        const int deletionAttempts = 3;
        for (var attempt = 1; attempt <= deletionAttempts; attempt++)
        {
            try
            {
                File.Delete(fullPath);
                return (true, "");
            }
            catch (IOException) when (attempt < deletionAttempts)
            {
                Thread.Sleep(250 * attempt);
            }
            catch (UnauthorizedAccessException) when (attempt < deletionAttempts)
            {
                Thread.Sleep(250 * attempt);
            }
            catch (Exception ex)
            {
                return (false, SafeError.Message(ex));
            }
        }

        return (false, "não pôde ser excluído após 3 tentativas");
    }
}

public sealed class OutlookDeliveryException(OutlookFailureKind kind, string message) : Exception(message)
{
    public OutlookFailureKind Kind { get; } = kind;
}

public sealed class EmailDeliveryService
{
    private static readonly SemaphoreSlim SendGate = new(1, 1);
    private readonly EmailDeliveryStore _store;
    private readonly Func<IOutlookDeliverySession> _openSession;
    private readonly Action<TimeSpan> _delay;
    public EmailDeliveryService(EmailDeliveryStore? store = null,
        Func<IOutlookDeliverySession>? openSession = null, Action<TimeSpan>? delay = null)
    {
        _store = store ?? new EmailDeliveryStore();
        _openSession = openSession ?? (() => new OutlookComDeliverySession());
        _delay = delay ?? Thread.Sleep;
    }

    public async Task<OutlookSendResult> SendAsync(
        EmailDeliveryRequest request,
        bool allowExplicitResubmission = false)
    {
        await SendGate.WaitAsync();
        try
        {
            var completion = new TaskCompletionSource<OutlookSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { completion.SetResult(Send(request, allowExplicitResubmission)); }
                catch (Exception ex) { completion.SetException(ex); }
            }) { IsBackground = true, Name = "RNTRC Outlook" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return await completion.Task;
        }
        finally { SendGate.Release(); }
    }

    public async Task<OutlookSendResult> ReconcileAsync(
        EmailDeliveryRequest request,
        bool requestSynchronization = false)
    {
        await SendGate.WaitAsync();
        try
        {
            var completion = new TaskCompletionSource<OutlookSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { completion.SetResult(Reconcile(request, requestSynchronization)); }
                catch (Exception ex) { completion.SetException(ex); }
            }) { IsBackground = true, Name = "RNTRC Outlook reconciliation" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return await completion.Task;
        }
        finally { SendGate.Release(); }
    }

    public OutlookSendResult Reconcile(
        EmailDeliveryRequest request,
        bool requestSynchronization = false)
    {
        if (request.Confirmed)
            return new(true, !request.SendWithoutAttachment, "Envio já confirmado.");
        try
        {
            using var session = _openSession();
            var observation = session.Inspect(request);
            if (observation.State == MailDeliveryState.Sent) return Confirm(request);
            if (observation.State == MailDeliveryState.Queued && requestSynchronization)
            {
                session.RequestSynchronization();
                for (var check = 0; check < 8; check++)
                {
                    _delay(TimeSpan.FromSeconds(1));
                    observation = session.Inspect(request);
                    if (observation.State == MailDeliveryState.Sent) return Confirm(request);
                }
            }
            var message = observation.State switch
            {
                MailDeliveryState.Queued =>
                    "O e-mail continua na Caixa de Saída do Outlook. Nenhuma nova cópia foi criada.",
                MailDeliveryState.Draft =>
                    "O e-mail está salvo em Rascunhos e ainda não foi entregue ao Outlook para envio.",
                _ => "O e-mail ainda não foi localizado em Itens Enviados."
            };
            return new(false, false, message, OutlookFailureKind.Uncertain,
                observation.State == MailDeliveryState.Queued || request.SubmissionStarted);
        }
        catch (Exception ex)
        {
            return new(false, false, SafeError.Message(ex), Classify(ex), request.SubmissionStarted);
        }
    }

    // Usado também pelos testes com uma caixa postal simulada, sem Outlook ou ANTT.
    public OutlookSendResult Send(
        EmailDeliveryRequest request,
        bool allowExplicitResubmission = false)
    {
        if (request.Confirmed)
            return new(true, !request.SendWithoutAttachment,
                "Envio já confirmado. Nenhum novo e-mail foi criado.");

        try
        {
            if (!request.SendWithoutAttachment)
            {
                ValidatePdf(request);
            }
            else
            {
                request.AttachmentPath = "";
                request.AttachmentSha256 = "";
            }

            if (request.Recipients.Length == 0)
                throw new OutlookDeliveryException(
                    OutlookFailureKind.InvalidRecipient,
                    "Nenhum destinatário foi configurado para o extrato.");

            _store.Save(request); // Persistir antes de qualquer efeito no Outlook.
        }
        catch (Exception ex)
        {
            return Fail(request, ex);
        }

        Exception? lastError = null;
        const int maximumAttempts = 5;

        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            var submissionCallInProgress = false;
            try
            {
                using var session = _openSession();
                var observation = session.Inspect(request);

                if (observation.State == MailDeliveryState.Sent)
                    return Confirm(request);

                // Se o Outlook já aceitou a mensagem, nunca a submeta novamente.
                // Apenas peça Enviar/Receber e aguarde a confirmação em Enviados.
                if (observation.State == MailDeliveryState.Queued)
                {
                    try
                    {
                        session.RequestSynchronization();
                    }
                    catch (OutlookDeliveryException ex)
                        when (ex.Kind == OutlookFailureKind.Temporary)
                    {
                        // Pode estar inicializando; a inspeção abaixo é suficiente.
                    }

                    for (var check = 0; check < 12; check++)
                    {
                        _delay(TimeSpan.FromSeconds(1));
                        observation = session.Inspect(request);
                        if (observation.State == MailDeliveryState.Sent)
                            return Confirm(request);
                    }

                    return Fail(request, new OutlookDeliveryException(
                        OutlookFailureKind.Uncertain,
                        "O Outlook mantém este e-mail na Caixa de Saída. Nenhuma nova cópia foi criada; " +
                        "o sistema continuará verificando os Itens Enviados."));
                }

                // Draft + SubmissionStarted significa que a mensagem foi preservada, mas o Outlook
                // comprovadamente ainda não a submeteu (Submitted == false). Nesse caso é seguro
                // reutilizar o MESMO rascunho, sem criar uma segunda mensagem.
                if (observation.State == MailDeliveryState.Draft && request.SubmissionStarted)
                {
                    request.SubmissionStarted = false;
                    request.RecoveryDraftPrepared = true;
                    request.LastError = "";
                    request.FailureKind = OutlookFailureKind.None;
                    _store.Save(request);
                }

                if (request.SubmissionStarted && !allowExplicitResubmission)
                {
                    return Fail(request, new OutlookDeliveryException(
                        OutlookFailureKind.Uncertain,
                        "Uma tentativa já foi entregue ao Outlook, mas não foi localizada em Itens Enviados. " +
                        "A aceitação é incerta; o reenvio foi bloqueado para evitar duplicidade. " + request.LastError));
                }

                if (request.SubmissionStarted)
                {
                    request.SubmissionStarted = false;
                    request.LastError = "";
                    request.FailureKind = OutlookFailureKind.None;
                    _store.Save(request);
                }

                submissionCallInProgress = true;
                session.Submit(request, observation, () =>
                {
                    request.SubmissionStarted = true;
                    request.RecoveryDraftPrepared = false;
                    _store.Save(request);
                });
                submissionCallInProgress = false;

                // Quando o Outlook estava fechado, o COM pode ter acabado de iniciá-lo.
                // Pedir Enviar/Receber acelera a saída da mensagem sem criar outra cópia.
                try
                {
                    session.RequestSynchronization();
                }
                catch (OutlookDeliveryException ex)
                    when (ex.Kind == OutlookFailureKind.Temporary)
                {
                    // O Outlook ainda pode estar inicializando; continue conferindo o estado.
                }

                for (var check = 0; check < 12; check++)
                {
                    _delay(TimeSpan.FromSeconds(1));
                    observation = session.Inspect(request);
                    if (observation.State == MailDeliveryState.Sent)
                        return Confirm(request);

                    // Se já foi para a Caixa de Saída, não reenvie. Continue aguardando.
                    if (observation.State == MailDeliveryState.Queued)
                    {
                        if (check == 5)
                        {
                            try
                            {
                                session.RequestSynchronization();
                            }
                            catch (OutlookDeliveryException ex)
                                when (ex.Kind == OutlookFailureKind.Temporary)
                            {
                                // A próxima inspeção decidirá o estado.
                            }
                        }
                        continue;
                    }

                    // Se continua em Draft, dê alguns segundos para a inicialização do Outlook
                    // antes de decidir repetir a submissão.
                    if (observation.State == MailDeliveryState.Draft && check < 3)
                    {
                        continue;
                    }
                }

                if (observation.State == MailDeliveryState.Draft)
                {
                    request.SubmissionStarted = false;
                    request.RecoveryDraftPrepared = true;
                    request.LastError =
                        "O Outlook ainda estava inicializando e manteve temporariamente a mensagem em Rascunhos.";
                    request.FailureKind = OutlookFailureKind.Temporary;
                    _store.Save(request);

                    if (attempt < maximumAttempts)
                    {
                        _delay(TimeSpan.FromSeconds(2));
                        continue; // próxima tentativa EXTERNA: reutiliza o mesmo rascunho
                    }

                    return PreserveDraftForRetry(request, session, observation);
                }

                if (observation.State == MailDeliveryState.Queued)
                {
                    return Fail(request, new OutlookDeliveryException(
                        OutlookFailureKind.Uncertain,
                        "O Outlook recebeu o comando e mantém este e-mail na Caixa de Saída. " +
                        "Nenhuma nova cópia foi criada; aguarde a confirmação em Itens Enviados."));
                }

                return Fail(request, new OutlookDeliveryException(
                    OutlookFailureKind.Uncertain,
                    "O Outlook recebeu o comando de envio, mas ainda não confirmou este e-mail em Itens Enviados. " +
                    "O PDF foi preservado para evitar perda ou envio duplicado."));
            }
            catch (Exception ex)
            {
                lastError = ex;
                request.LastError = SafeError.Message(ex);

                // Apenas RPC rejeitado/ocupado garante que o comando não foi aceito.
                if (submissionCallInProgress && request.SubmissionStarted && IsRejectedCall(ex))
                    request.SubmissionStarted = false;

                request.FailureKind = Classify(ex);
                _store.Save(request);

                if (request.FailureKind != OutlookFailureKind.Temporary || attempt == maximumAttempts)
                    break;

                _delay(TimeSpan.FromMilliseconds(750 * attempt));
            }
        }

        // Mesmo depois de erro definitivo ou na última tentativa, confira a possível aceitação.
        if (request.SubmissionStarted)
        {
            try
            {
                using var session = _openSession();
                var observation = session.Inspect(request);
                if (observation.State == MailDeliveryState.Sent)
                    return Confirm(request);

                if (observation.State == MailDeliveryState.Queued)
                {
                    return Fail(request, new OutlookDeliveryException(
                        OutlookFailureKind.Uncertain,
                        "O Outlook ainda mantém este e-mail na Caixa de Saída. Nenhuma nova cópia foi criada."));
                }

                if (observation.State == MailDeliveryState.Draft)
                    return PreserveDraftForRetry(request, session, observation);
            }
            catch (Exception checkError)
            {
                request.LastError += " Consulta de Itens Enviados: " + SafeError.Message(checkError);
            }

            return Fail(request, new OutlookDeliveryException(
                OutlookFailureKind.Uncertain,
                "O envio não pôde ser confirmado. " + request.LastError));
        }

        return Fail(request,
            lastError ?? new InvalidOperationException("Falha de envio sem detalhe retornado pelo Outlook."));
    }

    private OutlookSendResult Confirm(EmailDeliveryRequest request)
    {
        request.Confirmed = true;
        request.RecoveryDraftPrepared = false;
        request.LastError = "";
        request.FailureKind = OutlookFailureKind.None;
        _store.Save(request);
        return request.SendWithoutAttachment
            ? new(true, false,
                "E-mail com os resultados confirmado em Itens Enviados do Outlook, sem o PDF do extrato. Lote " + request.Id + ".")
            : new(true, true, "Envio com PDF confirmado em Itens Enviados do Outlook. Lote " + request.Id + ".");
    }
    private OutlookSendResult PreserveDraftForRetry(
        EmailDeliveryRequest request,
        IOutlookDeliverySession session,
        MailDeliveryObservation observation)
    {
        try
        {
            session.PreserveAsDraft(request, observation);
            request.SubmissionStarted = false;
            request.RecoveryDraftPrepared = true;
            _store.Save(request);
            return Fail(request, new OutlookDeliveryException(
                OutlookFailureKind.Uncertain,
                "O Outlook não concluiu o envio. A mesma mensagem foi preservada em Rascunhos; " +
                "na próxima tentativa, o sistema reconstruirá o texto e os anexos antes de enviar."));
        }
        catch (Exception ex)
        {
            return Fail(request, new OutlookDeliveryException(
                OutlookFailureKind.Uncertain,
                "O Outlook não concluiu o envio e não foi possível devolver a mensagem para Rascunhos. " +
                SafeError.Message(ex)));
        }
    }
    private OutlookSendResult Fail(EmailDeliveryRequest request, Exception error)
    {
        request.LastError = SafeError.Message(error);
        request.FailureKind = Classify(error);
        try { _store.Save(request); }
        catch (Exception storeError) { request.LastError += " Falha ao preservar a pendência: " + SafeError.Message(storeError); }
        return new(false, false, request.LastError, request.FailureKind,
            request.SubmissionStarted || request.FailureKind == OutlookFailureKind.Uncertain);
    }
    private static void ValidatePdf(EmailDeliveryRequest request)
    {
        if (!File.Exists(request.AttachmentPath))
            throw new OutlookDeliveryException(OutlookFailureKind.MissingPdf,
                "O PDF não foi encontrado em " + request.AttachmentPath + ". Recupere o arquivo original antes do reenvio.");
        using var stream = File.OpenRead(request.AttachmentPath);
        Span<byte> signature = stackalloc byte[5];
        if (stream.Read(signature) != 5 || !signature.SequenceEqual("%PDF-"u8))
            throw new OutlookDeliveryException(OutlookFailureKind.InvalidPdf, "O arquivo preservado não contém um PDF válido.");
        stream.Position = 0;
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        if (request.AttachmentSha256.Length > 0 && request.AttachmentSha256 != hash)
            throw new OutlookDeliveryException(OutlookFailureKind.InvalidPdf, "O PDF foi alterado desde a primeira tentativa. Reenvio bloqueado.");
        request.AttachmentSha256 = hash;
    }
    private static bool IsRejectedCall(Exception ex) =>
        ex.HResult is unchecked((int)0x80010001) or unchecked((int)0x8001010A);
    public static OutlookFailureKind Classify(Exception ex) => ex switch
    {
        OutlookDeliveryException delivery => delivery.Kind,
        FileNotFoundException => OutlookFailureKind.MissingPdf,
        COMException com when com.HResult is unchecked((int)0x80040154) => OutlookFailureKind.NotInstalled,
        COMException com when com.HResult is unchecked((int)0x8004010F) or unchecked((int)0x80040111) => OutlookFailureKind.NoProfile,
        COMException com when com.HResult is unchecked((int)0x80070057) => OutlookFailureKind.InvalidRecipient,
        COMException => OutlookFailureKind.Temporary,
        _ => OutlookFailureKind.Permanent
    };
}
