using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RepoVouch.Infrastructure.Configuration;

namespace RepoVouch.Infrastructure.Worker;

/// <summary>Background service that drains the check queue with <c>REPOVOUCH_WORKER_CONCURRENCY</c> parallel loops.</summary>
public sealed class CheckWorker(IServiceScopeFactory scopes, RepoVouchSettings settings, WorkerSignal signal, ILogger<CheckWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (settings.WorkerConcurrency <= 0)
        {
            log.LogInformation("Check worker disabled (REPOVOUCH_WORKER_CONCURRENCY=0)");
            return;
        }

        try
        {
            using var scope = scopes.CreateScope();
            var recovered = await scope.ServiceProvider.GetRequiredService<CheckProcessor>().RecoverInterruptedAsync(stoppingToken);
            if (recovered > 0) log.LogInformation("Re-queued {Count} interrupted check requests", recovered);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Could not recover interrupted check requests");
        }

        log.LogInformation("Check worker started with concurrency {Concurrency}", settings.WorkerConcurrency);
        await Task.WhenAll(Enumerable.Range(0, settings.WorkerConcurrency).Select(_ => LoopAsync(stoppingToken)));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var idle = TimeSpan.FromMilliseconds(settings.WorkerPollIntervalMs);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<CheckProcessor>();
                if (!await processor.ProcessNextAsync(ct)) await signal.WaitAsync(idle, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Check worker loop error");
                try
                {
                    await Task.Delay(idle, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
