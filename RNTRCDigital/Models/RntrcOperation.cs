namespace RNTRCDigital.Models;

public enum OperationType
{
    Include,
    Exclude
}

public sealed record RntrcVehicleOperation(string Plate, string Renavam, OperationType OperationType);
public sealed record RntrcVehicleEmailResult(
    RntrcVehicleOperation Vehicle,
    bool Succeeded,
    string? ErrorMessage = null);
public sealed record RntrcFleetVehicle(
    string Plate,
    string Renavam,
    string State,
    string VehicleType);
public sealed record RntrcFleetAuditResult(
    bool Parsed,
    bool BaselineCreated,
    int CurrentVehicleCount,
    int PreviousVehicleCount,
    IReadOnlyList<RntrcFleetVehicle> UnexpectedRemovals,
    IReadOnlyList<RntrcFleetVehicle> ExpectedRemovals,
    string? ErrorMessage = null,
    string? ComparisonCoverageWarning = null,
    IReadOnlyList<RntrcFleetVehicle>? DetectedAdditions = null,
    int? DetectedRemovalCount = null,
    IReadOnlyList<RntrcFleetVehicle>? UnexpectedAdditions = null,
    IReadOnlyList<RntrcFleetVehicle>? ExpectedAdditions = null);
public sealed record RntrcBatchRequest(IReadOnlyList<RntrcVehicleOperation> Vehicles);
public sealed record RntrcBatchResult(IReadOnlyList<RntrcVehicleOperation> Vehicles, bool Completed);
public sealed record WorkflowProgress(int Step, int Percent, string Message);
