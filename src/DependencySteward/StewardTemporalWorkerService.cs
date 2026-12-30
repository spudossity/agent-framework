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

    [LoggerMessage(Level = LogLevel.Error, Message = "Temporal worker is still running {Timeout} after stop was requested; failing the host instead of starting a second worker")]
    private static partial void LogWorkerStillRunning(ILogger logger, TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Temporal worker is still running {Timeout} after stop was requested during host shutdown")]
    private static partial void LogWorkerStillRunningOnShutdown(ILogger logger, TimeSpan timeout);

    internal TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(10);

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
                await DisposeAsync(worker, stoppingToken);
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

    private async Task DisposeAsync(TemporalWorkerService? worker, CancellationToken stoppingToken)
    {
        if (worker is null)
        {
            return;
        }

        var execute = worker.ExecuteTask;
        using var timeout = new CancellationTokenSource(StopTimeout);
        try
        {
            await worker.StopAsync(timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            LogWorkerStopFailed(logger, ex);
        }

        if (execute is { IsCompleted: false })
        {
            try
            {
                await execute.WaitAsync(timeout.Token);
            }
            catch (Exception)
            {
                // A faulted or timed-out wait is judged by IsCompleted below.
            }
        }

        if (execute is { IsCompleted: false })
        {
            // The old worker may still be polling: never dispose it and never start a replacement.
            if (stoppingToken.IsCancellationRequested)
            {
                LogWorkerStillRunningOnShutdown(logger, StopTimeout);
                return;
            }
            LogWorkerStillRunning(logger, StopTimeout);
            throw new InvalidOperationException("The previous Temporal worker did not stop; refusing to start a second worker.");
        }

        worker.Dispose();
    }
}
