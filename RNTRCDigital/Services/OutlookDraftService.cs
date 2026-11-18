using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

public sealed class OutlookEmailService
{
    private static readonly object OutlookSync = new();
    private static object? _outlookApplication;

    public OutlookSendResult SendEmail(
        IReadOnlyList<string> recipients,
        IReadOnlyList<RntrcVehicleEmailResult> vehicleResults,
        string? attachmentPath,
        RntrcFleetAuditResult? fleetAudit = null) =>
        new EmailDeliveryService().Send(new EmailDeliveryRequest
        {
            Recipients = recipients.ToArray(), VehicleResults = vehicleResults.ToArray(),
            AttachmentPath = attachmentPath ?? "", FleetAudit = fleetAudit,
            SendWithoutAttachment = string.IsNullOrWhiteSpace(attachmentPath) || !File.Exists(attachmentPath),
            AttachmentWarning = string.IsNullOrWhiteSpace(attachmentPath) || !File.Exists(attachmentPath)
                ? "Não foi possível enviar o PDF. Tente enviá-lo através do botão ‘Baixar e Enviar Extrato Atual’."
                : ""
        });

    public DateTime? FindMostRecentRntrcExtractEmail(DateTime startsAt, DateTime endsAt)
    {
        if (!HasConfiguredOutlookProfile())
        {
            return null;
        }

        lock (OutlookSync)
        {
            object? outlookNamespace = null;
            object? inbox = null;
            object? sentItems = null;
            try
            {
                var outlookType = Type.GetTypeFromProgID("Outlook.Application");
                if (outlookType is null)
                {
                    return null;
                }

                _outlookApplication ??= Activator.CreateInstance(outlookType);
                if (_outlookApplication is null)
                {
                    return null;
                }

                dynamic outlook = _outlookApplication;
                outlookNamespace = outlook.GetNamespace("MAPI");
                dynamic session = outlookNamespace;
                inbox = session.GetDefaultFolder(6);
                sentItems = session.GetDefaultFolder(5);
                var receivedMatch = FindMostRecentExtractInFolder(
                    inbox,
                    "[ReceivedTime]",
                    startsAt,
                    endsAt);
                var sentMatch = FindMostRecentExtractInFolder(
                    sentItems,
                    "[SentOn]",
                    startsAt,
                    endsAt);
                if (receivedMatch.HasValue && sentMatch.HasValue)
                {
                    return receivedMatch.Value >= sentMatch.Value ? receivedMatch : sentMatch;
                }

                return receivedMatch ?? sentMatch;
            }
            catch
            {
                ResetOutlookApplication();
                return null;
            }
            finally
            {
                ReleaseComObject(sentItems);
                ReleaseComObject(inbox);
                ReleaseComObject(outlookNamespace);
            }
        }
    }

    private static DateTime? FindMostRecentExtractInFolder(
        object folderObject,
        string dateProperty,
        DateTime startsAt,
        DateTime endsAt)
    {
        object? itemsObject = null;
        try
        {
            dynamic folder = folderObject;
            itemsObject = folder.Items;
            dynamic items = itemsObject;
            items.Sort(dateProperty, true);
            var count = Math.Min((int)items.Count, 150);
            for (var index = 1; index <= count; index++)
            {
                object? itemObject = null;
                try
                {
                    itemObject = items.Item(index);
                    dynamic item = itemObject;
                    var timestamp = dateProperty == "[SentOn]"
                        ? (DateTime)item.SentOn
                        : (DateTime)item.ReceivedTime;
                    if (timestamp < startsAt)
                    {
                        break;
                    }

                    var subject = Convert.ToString(item.Subject, CultureInfo.InvariantCulture) ?? string.Empty;
                    if (timestamp <= endsAt && IsRntrcExtractSubject(subject))
                    {
                        return timestamp;
                    }
                }
                catch
                {
                    // Itens que não são mensagens podem não expor assunto ou data.
                }
                finally
                {
                    ReleaseComObject(itemObject);
                }
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseComObject(itemsObject);
        }

        return null;
    }

    private static bool IsRntrcExtractSubject(string subject)
    {
        var normalized = subject.ToUpperInvariant();
        return
            (normalized.Contains("EXTRATO", StringComparison.Ordinal) &&
             normalized.Contains("RNTRC", StringComparison.Ordinal) &&
             normalized.Contains("COOPERTRAL", StringComparison.Ordinal)) ||
            (normalized.Contains("ANTT", StringComparison.Ordinal) &&
             normalized.Contains("PLACA", StringComparison.Ordinal) &&
             (normalized.Contains("INCLUS", StringComparison.Ordinal) ||
              normalized.Contains("EXCLUS", StringComparison.Ordinal)));
    }

    private static void ResetOutlookApplication()
    {
        var failedApplication = _outlookApplication;
        _outlookApplication = null;
        ReleaseComObject(failedApplication);
    }

    internal static bool HasConfiguredOutlookProfile()
    {
        var profileRegistryPaths = new[]
        {
            @"Software\Microsoft\Office\16.0\Outlook\Profiles",
            @"Software\Microsoft\Office\15.0\Outlook\Profiles",
            @"Software\Microsoft\Office\14.0\Outlook\Profiles",
            @"Software\Microsoft\Windows NT\CurrentVersion\Windows Messaging Subsystem\Profiles"
        };

        try
        {
            foreach (var registryPath in profileRegistryPaths)
            {
                using var profilesKey = Registry.CurrentUser.OpenSubKey(registryPath);
                if (profilesKey?.GetSubKeyNames().Length > 0)
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            // Se o Registro estiver bloqueado, deixa o Outlook fazer a verificação normal.
            return true;
        }
    }

    internal static string BuildSubject(IReadOnlyList<RntrcVehicleEmailResult> vehicleResults)
    {
        if (vehicleResults.Count == 0)
        {
            return "EXTRATO ATUALIZADO DO RNTRC - COOPERTRAL";
        }

        var vehicles = vehicleResults.Select(result => result.Vehicle).ToArray();
        var hasInclusion = vehicles.Any(vehicle => vehicle.OperationType == OperationType.Include);
        var hasExclusion = vehicles.Any(vehicle => vehicle.OperationType == OperationType.Exclude);
        var operation = hasInclusion && hasExclusion
            ? "INCLUSÃO/EXCLUSÃO"
            : hasInclusion ? "INCLUSÃO" : "EXCLUSÃO";
        var plates = string.Join(" | ", vehicles.Select(vehicle => vehicle.Plate));

        return $"{operation} DE PLACA NA ANTT {plates}";
    }

    internal static string BuildHtmlBody(
        IReadOnlyList<RntrcVehicleEmailResult> vehicleResults,
        RntrcFleetAuditResult? fleetAudit = null,
        bool attachmentIncluded = true,
        string? attachmentWarning = null,
        string? anttSummary = null,
        IReadOnlyList<CooperadoEmailResult>? cooperadoResults = null)
    {
        var operations = vehicleResults.Count == 0
            ? string.Empty
            : string.Join(
                string.Empty,
                vehicleResults.Select(result =>
                {
                    var vehicle = result.Vehicle;
                    var plate = WebUtility.HtmlEncode(vehicle.Plate);
                    var renavam = WebUtility.HtmlEncode(vehicle.Renavam);
                    if (!result.Succeeded)
                    {
                        var error = WebUtility.HtmlEncode(
                            string.IsNullOrWhiteSpace(result.ErrorMessage)
                                ? "A operação não foi concluída e a ANTT não informou o motivo."
                                : result.ErrorMessage);
                        return $"<div style=\"margin:0;line-height:1.45;\">" +
                               "<span style=\"color:#C62828;font-weight:700;\">ERRO</span>" +
                               $" - PLACA {plate} - RENAVAN {renavam} - {error}</div>";
                    }

                    var inclusion = vehicle.OperationType == OperationType.Include;
                    var operation = inclusion ? "INCLUSÃO" : "EXCLUSÃO";
                    var color = inclusion ? "#0067C0" : "#C62828";
                    return $"<div style=\"margin:0;line-height:1.45;\">" +
                           $"<span style=\"color:{color};font-weight:700;\">{operation}</span>" +
                           $" - PLACA {plate} - RENAVAN {renavam}</div>";
                }));
        var operationSection = string.IsNullOrEmpty(operations)
            ? string.Empty
            : $"<div style=\"margin:0 0 16px 0;\">{operations}</div>";
        var cooperadoItems = cooperadoResults ?? [];
        var cooperadoSection = cooperadoItems.Count == 0
            ? string.Empty
            : "<div style=\"margin:0 0 16px 0;padding:12px 14px;border:1px solid #D8D9D5;" +
              "background:#F7F7F3;line-height:1.45;\">" +
              (cooperadoItems.All(item => item.Succeeded)
                  ? "<strong>ALTERAÇÕES DE COOPERADOS CONFIRMADAS PELA ANTT</strong>"
                  : "<strong>RESULTADO DAS ALTERAÇÕES DE COOPERADOS NA ANTT</strong>") +
              "<div style=\"margin-top:8px;\">" +
              string.Join(string.Empty, cooperadoItems.Select(result =>
              {
                  var operation = result.OperationType == OperationType.Include ? "INCLUSÃO" : "EXCLUSÃO";
                  var label = result.Succeeded ? operation : "NÃO CONCLUÍDA — " + operation;
                  var color = result.Succeeded
                      ? result.OperationType == OperationType.Include ? "#0067C0" : "#C62828"
                      : "#C62828";
                  var document = WebUtility.HtmlEncode(result.Document);
                  var name = WebUtility.HtmlEncode(result.Name.Trim().ToUpperInvariant());
                  var error = result.Succeeded || string.IsNullOrWhiteSpace(result.Message)
                      ? string.Empty
                      : "<br><span style=\"color:#C62828;\">" +
                        WebUtility.HtmlEncode(result.Message) + "</span>";
                  return "<div style=\"margin:0 0 6px 0;\">" +
                         $"<span style=\"color:{color};font-weight:700;\">{label}</span>" +
                         $" — CPF/CNPJ: <strong>{document}</strong> — NOME: <strong>{name}</strong>{error}</div>";
              })) +
              "</div><div style=\"margin-top:10px;padding-top:10px;border-top:1px solid #D8D9D5;\">" +
              "<strong>CONFERÊNCIA DO COOPERADO:</strong> O CPF/CNPJ é o identificador principal " +
              "validado pela ANTT. O nome é exibido somente para conferência e pode apresentar pequenas variações." +
              "</div></div>";
        var summarySection = string.IsNullOrWhiteSpace(anttSummary) ||
            (cooperadoItems.Count > 0 && cooperadoItems.All(item => item.Succeeded))
            ? string.Empty
            : "<div style=\"margin:0 0 16px 0;padding:12px 14px;border:1px solid #D8D9D5;" +
              "background:#F7F7F3;line-height:1.45;\"><strong>RESUMO DO PEDIDO NA ANTT</strong><br>" +
              WebUtility.HtmlEncode(anttSummary).Replace("\r\n", "<br>").Replace("\n", "<br>") + "</div>";

        var attachmentSection = attachmentIncluded
            ? cooperadoItems.Count > 0
                ? "<p style=\"margin:0 0 16px 0;\">Seguem em anexo o comprovante das alterações " +
                  "emitido pela ANTT e o relatório histórico de cooperados.</p>"
                : "<p style=\"margin:0 0 16px 0;\">Segue em anexo o extrato atualizado do RNTRC.</p>"
            : "<div style=\"margin:0 0 16px 0;padding:12px 14px;border:1px solid #E5A000;" +
              "background:#FFF4CE;color:#7A4B00;font-weight:700;line-height:1.45;\">" +
              WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(attachmentWarning)
                  ? "Não foi possível enviar o PDF. Tente enviá-lo através do botão ‘Baixar e Enviar Extrato Atual’."
                  : attachmentWarning) + "</div>";

        return "<html><body style=\"font-family:Calibri,Arial,sans-serif;font-size:11pt;color:#111111;\">" +
               "<p style=\"margin:0 0 16px 0;\">Prezados,</p>" +
               summarySection +
               cooperadoSection +
               operationSection +
               BuildFleetAuditHtml(fleetAudit) +
               attachmentSection +
               "<p style=\"margin:0;\">Atenciosamente,</p>" +
               "</body></html>";
    }

    internal static string BuildPlainTextBody(
        IReadOnlyList<RntrcVehicleEmailResult> vehicleResults,
        RntrcFleetAuditResult? fleetAudit = null,
        bool attachmentIncluded = true,
        string? attachmentWarning = null,
        string? anttSummary = null,
        IReadOnlyList<CooperadoEmailResult>? cooperadoResults = null)
    {
        var operations = vehicleResults.Count == 0
            ? string.Empty
            : string.Join(
                Environment.NewLine,
                vehicleResults.Select(result =>
                {
                    var vehicle = result.Vehicle;
                    if (!result.Succeeded)
                    {
                        var error = string.IsNullOrWhiteSpace(result.ErrorMessage)
                            ? "A operação não foi concluída e a ANTT não informou o motivo."
                            : result.ErrorMessage;
                        return $"ERRO - PLACA {vehicle.Plate} - RENAVAN {vehicle.Renavam} - {error}";
                    }

                    var operation = vehicle.OperationType == OperationType.Include ? "INCLUSÃO" : "EXCLUSÃO";
                    return $"{operation} - PLACA {vehicle.Plate} - RENAVAN {vehicle.Renavam}";
                }));
        var operationSection = string.IsNullOrEmpty(operations)
            ? string.Empty
            : operations + Environment.NewLine + Environment.NewLine;
        var cooperadoItems = cooperadoResults ?? [];
        var cooperadoSection = cooperadoItems.Count == 0
            ? string.Empty
            : (cooperadoItems.All(item => item.Succeeded)
                ? "ALTERAÇÕES DE COOPERADOS CONFIRMADAS PELA ANTT"
                : "RESULTADO DAS ALTERAÇÕES DE COOPERADOS NA ANTT") + Environment.NewLine +
              string.Join(Environment.NewLine, cooperadoItems.Select(result =>
              {
                  var operation = result.OperationType == OperationType.Include ? "INCLUSÃO" : "EXCLUSÃO";
                  var label = result.Succeeded ? operation : "NÃO CONCLUÍDA — " + operation;
                  var error = result.Succeeded || string.IsNullOrWhiteSpace(result.Message)
                      ? string.Empty
                      : " — " + result.Message;
                  return $"{label} — CPF/CNPJ: {result.Document} — NOME: " +
                         result.Name.Trim().ToUpperInvariant() + error;
              })) + Environment.NewLine + Environment.NewLine +
              "CONFERÊNCIA DO COOPERADO: O CPF/CNPJ é o identificador principal validado pela ANTT. " +
              "O nome é exibido somente para conferência e pode apresentar pequenas variações." +
              Environment.NewLine + Environment.NewLine;
        var summarySection = string.IsNullOrWhiteSpace(anttSummary) ||
            (cooperadoItems.Count > 0 && cooperadoItems.All(item => item.Succeeded))
            ? string.Empty
            : "RESUMO DO PEDIDO NA ANTT" + Environment.NewLine + anttSummary.Trim() +
              Environment.NewLine + Environment.NewLine;

        var attachmentSection = attachmentIncluded
            ? cooperadoItems.Count > 0
                ? "Seguem em anexo o comprovante das alterações emitido pela ANTT e o relatório histórico de cooperados."
                : "Segue em anexo o extrato atualizado do RNTRC."
            : string.IsNullOrWhiteSpace(attachmentWarning)
                ? "Não foi possível enviar o PDF. Tente enviá-lo através do botão ‘Baixar e Enviar Extrato Atual’."
                : attachmentWarning;

        return "Prezados," + Environment.NewLine + Environment.NewLine +
               summarySection +
               cooperadoSection +
               operationSection +
               BuildFleetAuditPlainText(fleetAudit) +
               attachmentSection + Environment.NewLine + Environment.NewLine +
               "Atenciosamente,";
    }

    private static string BuildFleetAuditHtml(RntrcFleetAuditResult? audit)
    {
        if (audit is null)
        {
            return string.Empty;
        }

        const string heading =
            "<div style=\"margin:18px 0 6px 0;font-weight:700;\">CONFERÊNCIA GERAL DA FROTA</div>";
        var coverageWarning = string.IsNullOrWhiteSpace(audit.ComparisonCoverageWarning)
            ? string.Empty
            : "<div style=\"margin:0 0 12px 0;padding:10px 12px;border:1px solid #E5A000;" +
              "background:#FFF4CE;color:#7A4B00;font-weight:700;line-height:1.45;\">" +
              WebUtility.HtmlEncode(audit.ComparisonCoverageWarning) + "</div>";
        if (!audit.Parsed)
        {
            var error = WebUtility.HtmlEncode(
                string.IsNullOrWhiteSpace(audit.ErrorMessage)
                    ? "O formato do extrato não pôde ser interpretado."
                    : audit.ErrorMessage);
            return heading + coverageWarning +
                   $"<div style=\"margin:0 0 16px 0;color:#9A6700;\">A conferência automática não foi concluída: {error}</div>";
        }

        var culture = CultureInfo.GetCultureInfo("pt-BR");
        var count = audit.CurrentVehicleCount.ToString("N0", culture);
        if (audit.BaselineCreated)
        {
            return heading + coverageWarning +
                   $"<div style=\"margin:0 0 16px 0;color:#4F5358;\">{count} veículos foram conferidos. " +
                   "Esta é a primeira fotografia da frota; as próximas emissões apontarão todas as entradas e saídas do RNTRC.</div>";
        }

        var additions = audit.DetectedAdditions ?? [];
        var expectedAdditions = audit.ExpectedAdditions ?? [];
        var unexpectedAdditions = audit.UnexpectedAdditions ?? [];
        var hasAdditionClassification =
            audit.ExpectedAdditions is not null && audit.UnexpectedAdditions is not null;
        var totalRemovals = audit.DetectedRemovalCount ?? (audit.ExpectedRemovals.Count + audit.UnexpectedRemovals.Count);
        var previousCount = audit.PreviousVehicleCount.ToString("N0", culture);
        var details =
            $"<div style=\"margin:0;line-height:1.45;color:#4F5358;\">Veículos conferidos: {count} (extrato anterior: {previousCount}).</div>" +
            $"<div style=\"margin:0 0 6px 0;line-height:1.45;color:#4F5358;font-weight:700;\">" +
            $"Conciliação: {previousCount} + {additions.Count} entrada(s) - {totalRemovals} saída(s) = {count}.</div>";
        if (audit.ExpectedRemovals.Count > 0)
        {
            details +=
                $"<div style=\"margin:0;line-height:1.45;color:#4F5358;\">{audit.ExpectedRemovals.Count} retirada(s) correspondem a exclusões concluídas neste pedido.</div>";
        }
        if (expectedAdditions.Count > 0)
        {
            details +=
                $"<div style=\"margin:0;line-height:1.45;color:#4F5358;\">{expectedAdditions.Count} entrada(s) correspondem a inclusões concluídas neste pedido.</div>";
        }
        else if (additions.Count > 0 && !hasAdditionClassification)
        {
            details +=
                "<div style=\"margin:6px 0 2px 0;line-height:1.45;color:#4F5358;\">" +
                "As entradas deste comparativo foram preservadas apenas na conciliação numérica porque o registro foi criado por uma versão anterior.</div>";
        }

        var additionsSection = unexpectedAdditions.Count == 0
            ? hasAdditionClassification
                ? "<div style=\"margin:6px 0 2px 0;line-height:1.45;color:#18794E;font-weight:700;\">Nenhuma entrada externa foi identificada desde o extrato anterior.</div>"
                : string.Empty
            : "<div style=\"margin:6px 0 2px 0;color:#1268A8;font-weight:700;\">ATENÇÃO: PLACAS QUE PASSARAM A CONSTAR NA FROTA SEM INCLUSÃO NESTE PEDIDO</div>" +
              "<div style=\"margin:0 0 8px 0;\">" +
              string.Join(string.Empty, unexpectedAdditions.Select(vehicle =>
                  "<div style=\"margin:0;line-height:1.45;color:#1268A8;font-weight:700;\">" +
                  $"ENTRADA NÃO PREVISTA - PLACA {WebUtility.HtmlEncode(vehicle.Plate)} - RENAVAN {WebUtility.HtmlEncode(vehicle.Renavam)}</div>")) +
              "</div>";
        var removalsSection = audit.UnexpectedRemovals.Count == 0
            ? "<div style=\"margin:6px 0 16px 0;line-height:1.45;color:#18794E;font-weight:700;\">Nenhuma retirada externa foi identificada desde o extrato anterior.</div>"
            : "<div style=\"margin:6px 0 2px 0;color:#C62828;font-weight:700;\">ATENÇÃO: PLACAS QUE NÃO CONSTAM MAIS NA FROTA</div>" +
              "<div style=\"margin:0 0 16px 0;\">" +
              string.Join(string.Empty, audit.UnexpectedRemovals.Select(vehicle =>
                  "<div style=\"margin:0;line-height:1.45;color:#C62828;font-weight:700;\">" +
                  $"RETIRADA NÃO PREVISTA - PLACA {WebUtility.HtmlEncode(vehicle.Plate)} - RENAVAN {WebUtility.HtmlEncode(vehicle.Renavam)}</div>")) +
              "</div>";
        return heading + coverageWarning + details + additionsSection + removalsSection;
    }
    private static string BuildFleetAuditPlainText(RntrcFleetAuditResult? audit)
    {
        if (audit is null)
        {
            return string.Empty;
        }

        var culture = CultureInfo.GetCultureInfo("pt-BR");
        var lines = new List<string> { "CONFERÊNCIA GERAL DA FROTA" };
        if (!string.IsNullOrWhiteSpace(audit.ComparisonCoverageWarning))
        {
            lines.Add(audit.ComparisonCoverageWarning);
        }
        if (!audit.Parsed)
        {
            lines.Add("A conferência automática não foi concluída: " +
                      (string.IsNullOrWhiteSpace(audit.ErrorMessage)
                          ? "o formato do extrato não pôde ser interpretado."
                          : audit.ErrorMessage));
        }
        else if (audit.BaselineCreated)
        {
            lines.Add($"{audit.CurrentVehicleCount.ToString("N0", culture)} veículos foram conferidos.");
            lines.Add("Esta é a primeira fotografia da frota; as próximas emissões apontarão todas as entradas e saídas do RNTRC.");
        }
        else
        {
            var additions = audit.DetectedAdditions ?? [];
            var expectedAdditions = audit.ExpectedAdditions ?? [];
            var unexpectedAdditions = audit.UnexpectedAdditions ?? [];
            var hasAdditionClassification =
                audit.ExpectedAdditions is not null && audit.UnexpectedAdditions is not null;
            var totalRemovals = audit.DetectedRemovalCount ?? (audit.ExpectedRemovals.Count + audit.UnexpectedRemovals.Count);
            lines.Add(
                $"Veículos conferidos: {audit.CurrentVehicleCount.ToString("N0", culture)} " +
                $"(extrato anterior: {audit.PreviousVehicleCount.ToString("N0", culture)}).");
            lines.Add(
                $"Conciliação: {audit.PreviousVehicleCount.ToString("N0", culture)} + " +
                $"{additions.Count} entrada(s) - {totalRemovals} saída(s) = " +
                $"{audit.CurrentVehicleCount.ToString("N0", culture)}.");
            if (audit.ExpectedRemovals.Count > 0)
            {
                lines.Add($"{audit.ExpectedRemovals.Count} retirada(s) correspondem a exclusões concluídas neste pedido.");
            }
            if (expectedAdditions.Count > 0)
            {
                lines.Add($"{expectedAdditions.Count} entrada(s) correspondem a inclusões concluídas neste pedido.");
            }
            else if (additions.Count > 0 && !hasAdditionClassification)
            {
                lines.Add("As entradas deste comparativo foram preservadas apenas na conciliação numérica porque o registro foi criado por uma versão anterior.");
            }
            if (unexpectedAdditions.Count == 0)
            {
                if (hasAdditionClassification)
                    lines.Add("Nenhuma entrada externa foi identificada desde o extrato anterior.");
            }
            else
            {
                lines.Add("ATENÇÃO: PLACAS QUE PASSARAM A CONSTAR NA FROTA SEM INCLUSÃO NESTE PEDIDO");
                lines.AddRange(unexpectedAdditions.Select(vehicle =>
                    $"ENTRADA NÃO PREVISTA - PLACA {vehicle.Plate} - RENAVAN {vehicle.Renavam}"));
            }
            if (audit.UnexpectedRemovals.Count == 0)
            {
                lines.Add("Nenhuma retirada externa foi identificada desde o extrato anterior.");
            }
            else
            {
                lines.Add("ATENÇÃO: PLACAS QUE NÃO CONSTAM MAIS NA FROTA");
                lines.AddRange(audit.UnexpectedRemovals.Select(vehicle =>
                    $"RETIRADA NÃO PREVISTA - PLACA {vehicle.Plate} - RENAVAN {vehicle.Renavam}"));
            }
        }

        return string.Join(Environment.NewLine, lines) +
               Environment.NewLine + Environment.NewLine;
    }
    private static void ReleaseComObject(object? instance)
    {
        try
        {
            if (instance is not null && Marshal.IsComObject(instance))
            {
                Marshal.FinalReleaseComObject(instance);
            }
        }
        catch (COMException)
        {
            // O Outlook já liberou o objeto depois de receber o comando de envio.
        }
    }
}

public sealed record OutlookSendResult(bool Sent, bool AttachmentIncluded, string Message, OutlookFailureKind FailureKind = OutlookFailureKind.None, bool AcceptanceUncertain = false);
