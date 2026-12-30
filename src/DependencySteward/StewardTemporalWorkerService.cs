using System.Diagnostics;
using Temporalio.Api.WorkflowService.V1;
using Temporalio.Client;
using Temporalio.Extensions.Hosting;

namespace DependencySteward;

internal sealed partial class StewardTemporalWorkerService(
    IServiceProvider services,
    Func<IServiceProvider, TemporalWorkerService> createWorker,
    ILogger<StewardTemporalWorkerService> logger) : BackgroundService
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HealthyRun = TimeSpan.FromSeconds(60);

    [LoggerMessage(Level = LogLevel.Error, Message = "Temporal worker exited unexpectedly; replacing it")]
    private static partial void LogWorkerExited(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Temporal worker is not running; retrying in {Delay}")]
    private static partial void LogWorkerNotRunning(ILogger logger, Exception exception, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Temporal worker did not stop cleanly")]
    private static partial void LogWorkerStopFailed(ILogger logger, Exception exception);

    internal TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    internal Func<IServiceProvider, TemporalWorkerService> CreateWorker => createWorker;

    private volatile bool _running;

    /// <summary>True only while an inner Temporal worker is started and has not exited.</summary>
    internal bool IsRunning => _running;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var delay = InitialRetryDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            TemporalWorkerService? worker = null;
            var started = Stopwatch.StartNew();
            try
            {
                await ConnectAsync(stoppingToken);
                worker = createWorker(services);
                await worker.StartAsync(stoppingToken);
                started.Restart();
                _running = true;
                var exited = worker.ExecuteTask ?? Task.CompletedTask;
                await Task.WhenAny(exited, Task.Delay(Timeout.Infinite, stoppingToken));
                if (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                await exited;
                LogWorkerExited(logger);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogWorkerNotRunning(logger, ex, delay);
            }
            finally
            {
                _running = false;
                await DisposeAsync(worker);
            }

            if (worker is not null && started.Elapsed >= HealthyRun)
            {
                delay = InitialRetryDelay;
            }
            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }

    private async Task ConnectAsync(CancellationToken stoppingToken)
    {
        var client = services.GetRequiredService<ITemporalClient>();
        await client.Connection.WorkflowService
            .GetSystemInfoAsync(new GetSystemInfoRequest(), new RpcOptions { Timeout = ConnectTimeout, CancellationToken = stoppingToken })
            .WaitAsync(ConnectTimeout, stoppingToken);
    }

    private async Task DisposeAsync(TemporalWorkerService? worker)
    {
        if (worker is null)
        {
            return;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.StopAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            LogWorkerStopFailed(logger, ex);
        }
        finally
        {
            worker.Dispose();
        }
    }
}
