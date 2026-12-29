using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orchestrator.Application.Abstractions;
using Orchestrator.Application.Callbacks;
using Orchestrator.Application.Processes;
using Orchestrator.Application.Reconciliation;
using Orchestrator.Application.Resilience;
using Orchestrator.Domain.Entities;
using Orchestrator.Domain.StateMachines;

namespace Orchestrator.Application.Workflow;

public sealed class ExpirationOptions
{
    /// <summary>Deadline of processes that do not inform expiresAt.</summary>
    public double DefaultDays { get; set; } = 30;
    public double MaxDays { get; set; } = 365;
    public double SweepSeconds { get; set; } = 60;
    /// <summary>How long after the deadline to keep asking an unreachable provider before expiring without its answer.</summary>
    public double ProviderGraceHours { get; set; } = 24;
}

/// <summary>What ending a process early has in common (cancellation and expiration).</summary>
public static class ProcessEnding
{
    /// <summary>Ends the process and drops its pending work; callbacks already scheduled are still delivered.</summary>
    public static async Task<int> EndAsync(IOrchestratorDb db, SignatureProcess p, BusinessStatus to, DateTime now, CancellationToken ct)
    {
        p.TransitionBusiness(to, now);
        p.OperationalStatus = OperationalStatus.READY;
        var pending = await db.Operations.Where(o => o.ProcessId == p.Id && o.Type != OperationType.CALLBACK_SEND && o.Type != OperationType.PROVIDER_CANCEL
                                                     && (o.Status == OperationStatus.NOT_STARTED || o.Status == OperationStatus.RETRY_PENDING)).ToListAsync(ct);
        foreach (var o in pending) { o.Status = OperationStatus.CANCELLED; o.UpdatedAt = now; }
        return pending.Count;
    }
}

/// <summary>Expires processes that were not signed by their deadline: cancels at the provider and notifies the callback.</summary>
public sealed class ExpirationService(IOrchestratorDb db, ReconciliationService reconciliation, EventRecorder recorder, CallbackEmitter callbacks,
    RetryPolicy retry, IClock clock, IOptions<ExpirationOptions> options, ILogger<ExpirationService> log)
{
    /// <summary>Once everybody signed there is nothing left to expire: the process only has to be finished.</summary>
    public static readonly BusinessStatus[] Expirable =
        [BusinessStatus.CREATED, BusinessStatus.DOCUMENT_RECEIVED, BusinessStatus.VALIDATING, BusinessStatus.READY_FOR_SIGNATURE,
            BusinessStatus.SIGNATURE_IN_PROGRESS, BusinessStatus.PARTIALLY_SIGNED];

    public async Task<IReadOnlyList<string>> FindDueAsync(CancellationToken ct)
    {
        var (now, states) = (clock.UtcNow, Expirable);
        return await db.Processes.AsNoTracking().Where(p => p.ExpiresAt <= now && states.Contains(p.BusinessStatus))
            .OrderBy(p => p.ExpiresAt).Select(p => p.Id).Take(100).ToListAsync(ct);
    }

    /// <returns>True when the process expired now.</returns>
    public async Task<bool> ExpireAsync(string processId, CancellationToken ct)
    {
        var corr = "expire_" + Guid.NewGuid().ToString("N")[..16];
        if (!await db.Processes.AnyAsync(p => p.Id == processId && p.ExpiresAt <= clock.UtcNow && Expirable.Contains(p.BusinessStatus), ct)) return false;
        // The last signature may have arrived after our last status check: the provider has the final word.
        var reconciled = await reconciliation.ReconcileAsync(processId, ReconcileOutcomes.Scheduled, corr, ct);
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var now = clock.UtcNow;
            var p = await db.Processes.FirstOrDefaultAsync(x => x.Id == processId, ct);
            if (p is null || p.ExpiresAt is not { } deadline || deadline > now || !Expirable.Contains(p.BusinessStatus)) return false;
            if (reconciled.Outcome == ReconcileOutcomes.ProviderError && now - deadline < TimeSpan.FromHours(options.Value.ProviderGraceHours))
            {
                log.LogWarning("Process {ProcessId} is past its deadline, but the provider did not answer; trying again later", processId);
                return false;
            }

            var from = p.BusinessStatus;
            var cancelled = await ProcessEnding.EndAsync(db, p, BusinessStatus.EXPIRED, now, ct);
            var ev = recorder.Journal(p.Id, "PROCESS_EXPIRED", "SYSTEM", "expiration-worker", corr, null, new { expiresAt = deadline, from = from.ToString(), cancelledOperations = cancelled });
            await callbacks.EmitAsync(p, BusinessStatus.EXPIRED, corr, ev.Id, ct);
            if (await db.ProviderProcesses.AnyAsync(x => x.ProcessId == p.Id, ct))
                await ProviderCancellation.ScheduleAsync(db, recorder, retry, p.Id, corr, ev.Id, now, ct);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (attempt < 5 && (ex is DbUpdateConcurrencyException || DbErrors.IsUniqueViolation(ex))) { continue; }
            return true;
        }
    }
}
