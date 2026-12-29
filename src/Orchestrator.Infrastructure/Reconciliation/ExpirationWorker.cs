using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orchestrator.Application.Processes;
using Orchestrator.Application.Workflow;

namespace Orchestrator.Infrastructure.Reconciliation;

/// <summary>Periodically expires the processes past their deadline (Worker). Safe with several instances: the process version decides who wins.</summary>
public sealed class ExpirationWorker(IServiceScopeFactory scopes, IOptions<ExpirationOptions> options, ILogger<ExpirationWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.2, options.Value.SweepSeconds)), stop);
                await SweepAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { log.LogWarning(ex, "Expiration sweep failed"); }
        }
    }

    public async Task<int> SweepAsync(CancellationToken ct)
    {
        IReadOnlyList<string> due;
        using (var scope = scopes.CreateScope()) due = await scope.ServiceProvider.GetRequiredService<ExpirationService>().FindDueAsync(ct);
        var expired = 0;
        foreach (var id in due)
        {
            try
            {
                using var scope = scopes.CreateScope();
                if (!await scope.ServiceProvider.GetRequiredService<ExpirationService>().ExpireAsync(id, ct)) continue;
                expired++;
                log.LogInformation("Process {ProcessId} expired", id);
            }
            catch (ConflictException) { /* finished in the meantime */ }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Could not expire process {ProcessId}", id); }
        }
        return expired;
    }
}
