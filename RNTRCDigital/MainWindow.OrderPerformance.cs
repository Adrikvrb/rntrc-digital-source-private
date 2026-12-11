using System.Diagnostics;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class MainWindow
{
    private sealed record OrderPerformanceSession(
        string MeasurementId,
        string Category,
        string DisplayLabel,
        DateTime StartedAt,
        int ItemCount,
        Task OpeningRecordWriteTask);

    private OrderPerformanceSession BeginVehicleOrderPerformanceMeasurement(
        IReadOnlyList<RntrcVehicleOperation> vehicles)
    {
        var hasInclusions = vehicles.Any(vehicle => vehicle.OperationType == OperationType.Include);
        var hasExclusions = vehicles.Any(vehicle => vehicle.OperationType == OperationType.Exclude);
        var category = hasInclusions && hasExclusions
            ? "Pedido misto de placas"
            : hasInclusions
                ? "Inclusão de placa"
                : "Exclusão de placa";
        var displayLabel = hasInclusions && hasExclusions
            ? "PEDIDO — PLACAS MISTAS"
            : hasInclusions
                ? "PEDIDO — INCLUSÃO DE PLACA"
                : "PEDIDO — EXCLUSÃO DE PLACA";

        return BeginOrderPerformanceMeasurement(category, displayLabel, vehicles.Count);
    }

    private OrderPerformanceSession BeginCooperadoOrderPerformanceMeasurement(
        IReadOnlyList<CooperadoRequest> requests)
    {
        var hasInclusions = requests.Any(request => request.OperationType == OperationType.Include);
        var hasExclusions = requests.Any(request => request.OperationType == OperationType.Exclude);
        var category = hasInclusions && hasExclusions
            ? "Pedido misto de cooperados"
            : hasInclusions
                ? "Inclusão de cooperado"
                : "Exclusão de cooperado";
        var displayLabel = hasInclusions && hasExclusions
            ? "PEDIDO — COOPERADOS MISTOS"
            : hasInclusions
                ? "PEDIDO — INCLUSÃO DE COOPERADO"
                : "PEDIDO — EXCLUSÃO DE COOPERADO";

        return BeginOrderPerformanceMeasurement(category, displayLabel, requests.Count);
    }

    private OrderPerformanceSession BeginExtractPerformanceMeasurement(
        string category,
        string displayLabel) =>
        BeginOrderPerformanceMeasurement(
            category,
            displayLabel,
            itemCount: 1,
            openingOperationLabel: "Início da solicitação");

    private OrderPerformanceSession BeginScheduledExtractPerformanceMeasurement(
        ScheduledExtractLease lease)
    {
        var category = lease.IsCatchUp
            ? "Recuperação do extrato das 01:00"
            : $"Extrato agendado — {lease.ScheduledAt:HH:mm}";
        var displayLabel = lease.IsCatchUp
            ? "EXTRATO — RECUPERAÇÃO DAS 01:00"
            : $"EXTRATO — AGENDADO {lease.ScheduledAt:HH:mm}";
        return BeginExtractPerformanceMeasurement(category, displayLabel);
    }

    private OrderPerformanceSession BeginOrderPerformanceMeasurement(
        string category,
        string displayLabel,
        int itemCount,
        string openingOperationLabel = "Abertura do pedido")
    {
        var startedAt = DateTime.Now;
        var measurementId = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var openingRecord = new OperationRecord(
            displayLabel,
            openingOperationLabel,
            startedAt,
            OperationStatus.Information,
            $"Medição: {measurementId}. Tipo: {category}. " +
            $"Início: {startedAt:dd/MM/yyyy HH:mm:ss.fff}. Itens: {itemCount}.",
            GovUserName: _authenticatedGovUserName);

        // A gravação começa em paralelo para não atrasar a abertura do portal.
        var openingWriteTask = SaveOrderPerformanceRecordAsync(openingRecord);
        return new OrderPerformanceSession(
            measurementId,
            category,
            displayLabel,
            startedAt,
            itemCount,
            openingWriteTask);
    }

    private async Task CompleteOrderPerformanceMeasurementAsync(
        OrderPerformanceSession session,
        bool succeeded,
        string resultSummary,
        DateTime? measuredFinishedAt = null)
    {
        var finishedAt = measuredFinishedAt ?? DateTime.Now;
        var duration = finishedAt - session.StartedAt;

        // Preserva a ordem abertura -> conclusão até em execuções muito rápidas.
        await session.OpeningRecordWriteTask;
        var completionRecord = new OperationRecord(
            session.DisplayLabel,
            $"Conclusão em {FormatOrderDuration(duration)}",
            finishedAt,
            succeeded ? OperationStatus.Success : OperationStatus.Error,
            $"Medição: {session.MeasurementId}. Tipo: {session.Category}. " +
            $"Início: {session.StartedAt:dd/MM/yyyy HH:mm:ss.fff}. " +
            $"Fim: {finishedAt:dd/MM/yyyy HH:mm:ss.fff}. " +
            $"Duração total: {FormatOrderDuration(duration)}. Itens: {session.ItemCount}. " +
            $"Resultado: {resultSummary}",
            GovUserName: _authenticatedGovUserName);
        await SaveOrderPerformanceRecordAsync(completionRecord);
    }

    private async Task SaveOrderPerformanceRecordAsync(OperationRecord record)
    {
        try
        {
            var storedRecord = await _historyStorageService.SaveAsync(record);
            await Dispatcher.InvokeAsync(() =>
            {
                if (_operations.All(existing => !string.Equals(existing.Id, storedRecord.Id,
                        StringComparison.OrdinalIgnoreCase)))
                {
                    _operations.Insert(0, storedRecord);
                    UpdateEmptyStates();
                }
            });
        }
        catch (Exception ex)
        {
            // A medição jamais pode interromper ou invalidar o pedido real.
            Debug.WriteLine($"Não foi possível gravar a medição de desempenho: {ex}");
        }
    }

    private static string FormatOrderDuration(TimeSpan duration)
    {
        var totalHours = Math.Max(0, (int)duration.TotalHours);
        return $"{totalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}.{duration.Milliseconds:000}";
    }

    private static string DescribeVehicleOrderPerformanceResult(
        RntrcPortalWindow? portalWindow,
        bool wasInterrupted)
    {
        if (wasInterrupted)
        {
            return "execução interrompida pelo usuário; o cancelamento automático foi solicitado.";
        }

        if (portalWindow is null)
        {
            return "execução encerrada antes da abertura da janela segura.";
        }

        if (portalWindow.AuthenticationRequired)
        {
            return "sessão gov.br expirada antes da conclusão.";
        }

        if (portalWindow.ExistingFleetOrderDetected)
        {
            return "pedido não iniciado porque a ANTT informou outro pedido de frota em andamento.";
        }

        var results = portalWindow.FinalVehicleResults;
        var confirmed = results.Count(result => result.Succeeded);
        var failed = results.Count - confirmed;
        if (!portalWindow.OrderFinalizationConfirmed)
        {
            return $"conclusão do pedido não confirmada pela ANTT; {confirmed} item(ns) confirmado(s) e {failed} com erro.";
        }

        var emailResult = portalWindow.EmailSent || portalWindow.PendingEmail?.Confirmed == true
            ? "e-mail confirmado"
            : "e-mail pendente ou não enviado";
        return $"pedido finalizado pela ANTT; {confirmed} item(ns) confirmado(s), {failed} com erro; {emailResult}.";
    }

    private static string DescribeCooperadoOrderPerformanceResult(
        RntrcPortalWindow? portalWindow,
        bool wasInterrupted)
    {
        if (wasInterrupted)
        {
            return "execução interrompida pelo usuário; o cancelamento automático foi solicitado.";
        }

        if (portalWindow is null)
        {
            return "execução encerrada antes da abertura da janela segura.";
        }

        if (portalWindow.AuthenticationRequired)
        {
            return "sessão gov.br expirada antes da conclusão.";
        }

        var result = portalWindow.CooperadoResult;
        if (result is null)
        {
            return "execução encerrada sem resultado de cooperados confirmado pela ANTT.";
        }

        var confirmed = result.Operations.Count(operation => operation.Succeeded);
        var failed = result.Operations.Count - confirmed;
        return result.Succeeded
            ? $"pedido finalizado pela ANTT; {confirmed} item(ns) confirmado(s) e {failed} com erro."
            : $"pedido não concluído pela ANTT; {confirmed} item(ns) confirmado(s) e {failed} com erro. {result.Message}";
    }

    private static string DescribeExtractPerformanceResult(
        RntrcPortalWindow? portalWindow,
        bool wasInterrupted,
        string? contextualResult = null)
    {
        if (wasInterrupted)
        {
            return "solicitação de extrato interrompida pelo usuário.";
        }

        if (portalWindow is null)
        {
            return "execução encerrada antes da abertura da janela segura.";
        }

        if (portalWindow.AuthenticationRequired)
        {
            return "sessão gov.br expirada antes da conclusão do extrato.";
        }

        if (portalWindow.ScheduledExtractAlreadyCovered)
        {
            return string.IsNullOrWhiteSpace(contextualResult)
                ? "horário já atendido por outro extrato; nenhum envio duplicado foi realizado."
                : contextualResult;
        }

        if (portalWindow.EmailSent)
        {
            var attachmentResult = portalWindow.ExtractAttachedToEmail
                ? "PDF anexado"
                : "aviso enviado sem o PDF";
            return $"e-mail confirmado pelo {portalWindow.EmailProviderName}; {attachmentResult}." +
                   (string.IsNullOrWhiteSpace(contextualResult) ? "" : " " + contextualResult);
        }

        if (portalWindow.GmailFallbackOpened)
        {
            return "Gmail aberto para conclusão manual; envio automático não confirmado.";
        }

        if (!string.IsNullOrWhiteSpace(contextualResult))
        {
            return contextualResult;
        }

        return string.IsNullOrWhiteSpace(portalWindow.EmailFailureMessage)
            ? "solicitação encerrada sem confirmação do envio do extrato."
            : "envio não confirmado: " + portalWindow.EmailFailureMessage;
    }
}
