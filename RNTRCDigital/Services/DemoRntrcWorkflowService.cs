using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

public sealed class DemoRntrcWorkflowService : IRntrcWorkflowService
{
    public async Task<RntrcBatchResult> ExecuteAsync(
        RntrcBatchRequest request,
        IProgress<WorkflowProgress> progress,
        CancellationToken cancellationToken)
    {
        var vehicleCount = request.Vehicles.Count;
        var steps = new (int Percent, string Message)[]
        {
            (12, $"Validando {vehicleCount} veículo(s) do pedido"),
            (34, "Simulando uma sessão protegida"),
            (58, "Simulando a atualização conjunta da frota"),
            (80, "Simulando o download do extrato"),
            (100, "Simulando o envio ao cadastro")
        };

        for (var index = 0; index < steps.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = steps[index];
            progress.Report(new WorkflowProgress(index + 1, step.Percent, step.Message));
            await Task.Delay(650, cancellationToken);
        }

        return new RntrcBatchResult(request.Vehicles, Completed: true);
    }
}
