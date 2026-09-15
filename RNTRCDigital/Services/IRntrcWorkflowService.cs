using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

public interface IRntrcWorkflowService
{
    Task<RntrcBatchResult> ExecuteAsync(
        RntrcBatchRequest request,
        IProgress<WorkflowProgress> progress,
        CancellationToken cancellationToken);
}
