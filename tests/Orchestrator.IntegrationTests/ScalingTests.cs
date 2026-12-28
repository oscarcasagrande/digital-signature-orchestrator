using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orchestrator.Application.Abstractions;
using Orchestrator.Application.Artifacts;
using Orchestrator.Domain.Entities;
using Orchestrator.Domain.StateMachines;
using Orchestrator.Infrastructure.Persistence;
using Xunit;

namespace Orchestrator.IntegrationTests;

[Collection("integration")]
public class ScalingTests(TestFixture f)
{
    [Fact]
    public async Task Slow_downloads_of_different_processes_run_at_the_same_time()
    {
        var ids = new List<string>();
        for (var i = 0; i < 5; i++) ids.Add(await f.CreateProcessAsync(documentUrl: f.OriginUrl + "/slow/4000"));
        await Task.WhenAll(ids.Select(id => f.WaitForStatusAsync(id, "COMPLETED")));

        await using var scope = f.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var stored = await db.Artifacts.Where(a => ids.Contains(a.ProcessId) && a.Type == ArtifactType.ORIGINAL_DOCUMENT).Select(a => a.CreatedAt).ToListAsync();
        // One after the other the first and the last would be 16 s apart.
        (stored.Max() - stored.Min()).Should().BeLessThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task Retention_removes_only_expired_technical_rows_and_unused_uploads()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var (now, old) = (DateTime.UtcNow, DateTime.UtcNow.AddDays(-60));
        await using var scope = f.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IArtifactStore>();

        OutboxEvent Outbox(string id, DateTime created, DateTime? published) => new()
        { Id = id + tag, AggregateId = "x", Type = "T", Queue = "none", AvailableAt = now.AddDays(1), CreatedAt = created, PublishedAt = published };
        db.Outbox.AddRange(Outbox("old", old, old), Outbox("new", now, now), Outbox("pending", old, null));
        db.Inbox.AddRange(new InboxMessage { Consumer = "t", MessageId = "old" + tag, ReceivedAt = old }, new InboxMessage { Consumer = "t", MessageId = "new" + tag, ReceivedAt = now });
        db.Idempotency.AddRange(new IdempotencyRecord { Key = "old" + tag, RequestHash = "h", ProcessId = "x", CreatedAt = old },
            new IdempotencyRecord { Key = "new" + tag, RequestHash = "h", ProcessId = "x", CreatedAt = now });
        foreach (var (name, created) in new[] { ("old", old), ("new", now), ("needed", old) })
        {
            await store.PutAsync("uploads/" + name + tag, [1], "application/pdf", default);
            db.Uploads.Add(new DocumentUpload { Id = name + tag, FileName = "a.pdf", ContentType = "application/pdf", Size = 1, Sha256 = "h", StorageKey = "uploads/" + name + tag, CreatedAt = created });
        }
        db.Processes.Add(new SignatureProcess
        {
            Id = "sig_" + tag, ExternalId = "R", SignatureType = "SIMPLE", CorrelationId = "c", CreatedAt = old, UpdatedAt = old, BusinessStatus = BusinessStatus.CREATED,
            RequestJson = "{\"document\":{\"fileName\":\"a\",\"source\":{\"type\":\"UPLOAD\",\"uploadId\":\"needed" + tag + "\"}}}"
        });
        await db.SaveChangesAsync();

        (await scope.ServiceProvider.GetRequiredService<DataRetentionCleaner>().CleanAsync(default)).Should().BeGreaterThanOrEqualTo(4);

        (await db.Outbox.Where(o => o.Id.EndsWith(tag)).Select(o => o.Id).ToListAsync()).Should().BeEquivalentTo("new" + tag, "pending" + tag);
        (await db.Inbox.Where(o => o.MessageId.EndsWith(tag)).Select(o => o.MessageId).ToListAsync()).Should().Equal("new" + tag);
        (await db.Idempotency.Where(o => o.Key.EndsWith(tag)).Select(o => o.Key).ToListAsync()).Should().Equal("new" + tag);
        (await db.Uploads.Where(o => o.Id.EndsWith(tag)).Select(o => o.Id).ToListAsync()).Should().BeEquivalentTo("new" + tag, "needed" + tag);
        (await store.ExistsAsync("uploads/old" + tag, default)).Should().BeFalse();
        (await store.ExistsAsync("uploads/needed" + tag, default)).Should().BeTrue();
    }
}
