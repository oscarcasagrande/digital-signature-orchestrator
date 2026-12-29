using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orchestrator.Application.Abstractions;
using Orchestrator.Application.Processes;
using Orchestrator.Application.Resilience;
using Orchestrator.Domain.Entities;
using Orchestrator.Domain.StateMachines;

namespace Orchestrator.Application.Workflow;

/// <summary>
/// State of an operation that reschedules itself while it waits (kept in its input_json): PROVIDER_STATUS_CHECK waits for the signers and
/// PROVIDER_CREATE_PROCESS for the identity proofing of the signers.
/// <paramref name="MessageId"/> is the only message allowed to run it: rescheduling or waking the operation makes older messages stale,
/// so a process never ends up with two polling chains.
/// </summary>
public sealed record PollState(int Polls = 0, int Progress = 0, string? MessageId = null)
{
    public static bool AppliesTo(OperationType type) => type is OperationType.PROVIDER_STATUS_CHECK or OperationType.PROVIDER_CREATE_PROCESS;

    public static PollState Of(Operation op) =>
        op.InputJson is null ? new() : JsonSerializer.Deserialize<PollState>(op.InputJson) ?? new();

    public void SaveTo(Operation op) => op.InputJson = JsonSerializer.Serialize(this);

    /// <summary>Interval grows 1.5x per check without news, up to the ceiling, and never goes below what the provider allows.</summary>
    public static TimeSpan Delay(int polls, WorkflowOptions o, TimeSpan providerFloor)
    {
        var ceiling = Math.Max(o.PollIntervalSeconds, o.MaxPollIntervalSeconds);
        var seconds = Math.Min(ceiling, o.PollIntervalSeconds * Math.Pow(1.5, Math.Clamp(polls, 0, 40)));
        return TimeSpan.FromSeconds(Math.Max(seconds, providerFloor.TotalSeconds));
    }

    /// <summary>Runs the waiting operation now (something changed on our side, e.g. a signer confirmed a code or was identified).</summary>
    public static async Task WakeAsync(IOrchestratorDb db, EventRecorder recorder, string processId, OperationType type, string correlationId, string? causationId, DateTime now, CancellationToken ct)
    {
        var op = await db.Operations.FirstOrDefaultAsync(o => o.ProcessId == processId && o.Type == type && o.Status == OperationStatus.NOT_STARTED, ct);
        if (op is null) return; // running a retry, or not scheduled yet: it will see the change by itself
        op.NextRetryAt = null;
        op.UpdatedAt = now;
        recorder.EnqueueOperation(op, correlationId, causationId, now);
    }
}

/// <summary>Durable cancellation at the provider: used when the direct call failed or the document may have been sent after the process ended.</summary>
public static class ProviderCancellation
{
    public static async Task ScheduleAsync(IOrchestratorDb db, EventRecorder recorder, RetryPolicy retry, string processId, string correlationId, string? causationId, DateTime now, CancellationToken ct)
    {
        if (await db.Operations.AnyAsync(o => o.ProcessId == processId && o.Type == OperationType.PROVIDER_CANCEL, ct)) return;
        var op = CreateProcessHandler.NewOperation(processId, OperationType.PROVIDER_CANCEL, 0, now, retry.MaxAttemptsFor(OperationType.PROVIDER_CANCEL));
        db.Operations.Add(op);
        recorder.EnqueueOperation(op, correlationId, causationId, now);
    }
}
