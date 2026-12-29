using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orchestrator.Application.Abstractions;
using Orchestrator.Application.Artifacts;
using Orchestrator.Application.Processes;

namespace Orchestrator.Infrastructure.Persistence;

public sealed class RetentionOptions
{
    public bool Enabled { get; set; } = true;
    public int SweepMinutes { get; set; } = 60;
    /// <summary>Published outbox rows (pending ones are never removed).</summary>
    public int OutboxDays { get; set; } = 7;
    /// <summary>Must be longer than any message can wait in a queue: it is what makes redeliveries harmless.</summary>
    public int InboxDays { get; set; } = 30;
    /// <summary>Uploaded documents stop being usable after 24 h; at least two days are always kept.</summary>
    public int UploadDays { get; set; } = 7;
    public int NotificationSinkHours { get; set; } = 24;
}

/// <summary>Removes technical rows that only grow. The journal, operations and artifacts of processes are never touched.</summary>
public sealed class DataRetentionCleaner(OrchestratorDbContext db, IArtifactStore store, IClock clock, IOptions<RetentionOptions> options,
    IOptions<IdempotencyOptions> idempotency, ILogger<DataRetentionCleaner> log)
{
    private const int Batch = 5000;

    public async Task<int> CleanAsync(CancellationToken ct)
    {
        var o = options.Value;
        var now = clock.UtcNow;
        var removed = await DeleteAsync("outbox_event", "published_at", now.AddDays(-Math.Max(1, o.OutboxDays)), ct);
        removed += await DeleteAsync("inbox_message", "received_at", now.AddDays(-Math.Max(1, o.InboxDays)), ct);
        removed += await DeleteAsync("idempotency_record", "created_at", now.AddHours(-Math.Max(1, idempotency.Value.RetentionHours)), ct);
        removed += await DeleteAsync("notification_sink", "created_at", now.AddHours(-Math.Max(1, o.NotificationSinkHours)), ct);
        return removed + await DeleteUploadsAsync(now.AddDays(-Math.Max(2, o.UploadDays)), ct);
    }

    /// <summary>Small batches, so the sweep never holds locks for long. Table and column names are constants of this class.</summary>
    private async Task<int> DeleteAsync(string table, string column, DateTime cutoff, CancellationToken ct)
    {
        var total = 0;
        for (int n; ; total += n)
        {
            n = await db.Database.ExecuteSqlRawAsync(
                $"DELETE FROM {table} WHERE ctid = ANY(ARRAY(SELECT ctid FROM {table} WHERE {column} < {{0}} LIMIT {Batch} FOR UPDATE SKIP LOCKED))", [cutoff], ct);
            if (n < Batch) return total + n;
        }
    }

    private async Task<int> DeleteUploadsAsync(DateTime cutoff, CancellationToken ct)
    {
        // A process still in CREATED (e.g. its download is in the DLQ) may need the upload when it is reprocessed.
        var expired = await db.Uploads.FromSqlRaw("""
            SELECT * FROM document_upload u WHERE u.created_at < {0} AND NOT EXISTS (
                SELECT 1 FROM signature_process p WHERE p.business_status = 'CREATED' AND p.request_json #>> '{{document,source,uploadId}}' = u.id)
            """, cutoff).AsNoTracking().Take(500).ToListAsync(ct);
        var removed = 0;
        foreach (var u in expired)
        {
            try
            {
                await store.DeleteAsync(u.StorageKey, ct); // object first: a failure keeps the row, so the next sweep tries again
                removed += await db.Uploads.Where(x => x.Id == u.Id).ExecuteDeleteAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Could not remove expired upload {UploadId}", u.Id); }
        }
        return removed;
    }
}

/// <summary>Runs the cleanup periodically (Worker). Safe with several instances.</summary>
public sealed class DataRetentionService(IServiceScopeFactory scopes, IOptions<RetentionOptions> options, ILogger<DataRetentionService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!options.Value.Enabled) return;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, options.Value.SweepMinutes)), stop);
                using var scope = scopes.CreateScope();
                var removed = await scope.ServiceProvider.GetRequiredService<DataRetentionCleaner>().CleanAsync(stop);
                if (removed > 0) log.LogInformation("Data retention removed {Count} row(s)", removed);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { log.LogWarning(ex, "Data retention sweep failed"); }
        }
    }
}
