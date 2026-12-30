using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using AgentSdk.A2A;
using AgentSdk.Contracts;
using AgentSdk.Observability;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Client.Schedules;
using Temporalio.Common;
using Temporalio.Exceptions;
using Temporalio.Workflows;

namespace DependencySteward;

internal sealed record StewardScheduleOptions(TimeSpan Interval)
{
    internal const string EnvironmentVariable = "STEWARD_SCHEDULE_INTERVAL_MINUTES";

    internal static StewardScheduleOptions Parse(string? value)
    {
        if (value is null)
        {
            return new StewardScheduleOptions(TimeSpan.FromMinutes(180));
        }
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes is < 1 or > 1440)
        {
            throw new InvalidOperationException($"{EnvironmentVariable} must be a whole number of minutes from 1 to 1440, got '{value}'");
        }
        return new StewardScheduleOptions(TimeSpan.FromMinutes(minutes));
    }
}

[Workflow("StewardScheduledRunWorkflow")]
internal sealed class StewardScheduledRunWorkflow
{
    private static readonly string[] Skills = ["triage_renovate_prs", "check_acr_mirrors"];

    [WorkflowRun]
    [SuppressMessage("Performance", "CA1822", Justification = "Temporal [WorkflowRun] must be an instance method")]
    public async Task<IReadOnlyList<AgentTaskResult>> RunAsync()
    {
        var results = new List<AgentTaskResult>();
        var failed = new List<string>();
        foreach (var skill in Skills)
        {
            var request = new AgentTaskRequest
            {
                TaskId = Workflow.NewGuid(),
                CallerAgent = "dependency-steward",
                SkillId = skill,
                Input = JsonDocument.Parse("{}").RootElement.Clone(),
                Budget = new TaskBudget(1000, 4),
            };
            try
            {
                results.Add(await Workflow.ExecuteActivityAsync(
                    (StewardActivities a) => a.RunSkillAsync(request),
                    StewardActivities.Options));
            }
            catch (ActivityFailureException ex) when (ex.InnerException is not CanceledFailureException && !Workflow.CancellationToken.IsCancellationRequested)
            {
                failed.Add(skill);
            }
        }
        if (failed.Count > 0)
        {
            throw new ApplicationFailureException("Scheduled steward skills failed: " + string.Join(", ", failed));
        }
        return results;
    }
}

internal sealed partial class StewardScheduleService : BackgroundService
{
    internal const string ScheduleId = "dependency-steward-schedule";
    internal const string ResultTag = "steward.schedule.result";

    private const string AgentName = "dependency-steward";
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OverdueGrace = TimeSpan.FromMinutes(30);
    private static readonly SearchAttributeKey<string> AgentNameKey = SearchAttributeKey.CreateKeyword("AgentName");
    private static readonly SearchAttributeKey<string> SkillIdKey = SearchAttributeKey.CreateKeyword("SkillId");

    private readonly IServiceProvider _services;
    private readonly StewardScheduleOptions _options;
    private readonly ILogger<StewardScheduleService> _logger;
    private readonly Meter _meter = new(Telemetry.SourceName);
    private readonly Counter<long> _reconciliations;
    private volatile Snapshot? _snapshot;

    internal StewardScheduleService(
        IServiceProvider services,
        StewardScheduleOptions options,
        ILogger<StewardScheduleService> logger)
    {
        _services = services;
        _options = options;
        _logger = logger;
        _reconciliations = _meter.CreateCounter<long>("steward.schedule.reconciliations");
        _meter.CreateObservableGauge<int>("steward.schedule.overdue", ObserveOverdue);
    }

    internal TimeSpan ReconcileInterval { get; init; } = TimeSpan.FromSeconds(60); // shorten only in tests

    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System; // replace only in tests

    private sealed record Snapshot(bool Paused, DateTimeOffset LastAction);

    [LoggerMessage(Level = LogLevel.Information, Message = "Steward schedule {ScheduleId} {Result}")]
    private static partial void LogChanged(ILogger logger, string scheduleId, string result);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Steward schedule {ScheduleId} unchanged")]
    private static partial void LogUnchanged(ILogger logger, string scheduleId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Steward schedule reconciliation failed; retrying in {Delay}")]
    private static partial void LogFailed(ILogger logger, Exception exception, TimeSpan delay);

    public override void Dispose()
    {
        _meter.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        _snapshot ??= new Snapshot(false, TimeProvider.GetUtcNow());
        var retryDelay = InitialRetryDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                await ReconcileAsync(stoppingToken);
                retryDelay = InitialRetryDelay;
                wait = ReconcileInterval;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogFailed(_logger, ex, retryDelay);
                wait = retryDelay;
                retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
            }

            try
            {
                await Task.Delay(wait, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        try
        {
            var client = _services.GetRequiredService<ITemporalClient>();
            var result = await ReconcileCoreAsync(client, ct);
            _reconciliations.Add(1, new KeyValuePair<string, object?>(ResultTag, result));
            if (result == "unchanged")
            {
                LogUnchanged(_logger, ScheduleId);
            }
            else
            {
                LogChanged(_logger, ScheduleId, result);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _reconciliations.Add(
                1,
                new KeyValuePair<string, object?>(ResultTag, "failed"),
                new KeyValuePair<string, object?>("error.type", ex.GetType().Name));
            throw;
        }
    }

    private static bool IsNotFound(RpcException ex) => ex.Code == RpcException.StatusCode.NotFound;

    private async Task<string> ReconcileCoreAsync(ITemporalClient client, CancellationToken ct)
    {
        var rpc = new RpcOptions { Timeout = RpcTimeout, CancellationToken = ct };
        var handle = client.GetScheduleHandle(ScheduleId);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            ScheduleDescription description;
            try
            {
                description = await handle.DescribeAsync(rpc);
            }
            catch (RpcException ex) when (IsNotFound(ex))
            {
                try
                {
                    await client.CreateScheduleAsync(
                        ScheduleId,
                        Desired(new ScheduleState()),
                        new ScheduleOptions { TriggerImmediately = true, Rpc = rpc });
                    _snapshot = new Snapshot(false, TimeProvider.GetUtcNow());
                    return "created";
                }
                catch (ScheduleAlreadyRunningException)
                {
                    continue;
                }
            }

            _snapshot = SnapshotOf(description);
            if (Matches(description.Schedule))
            {
                return "unchanged";
            }
            try
            {
                await handle.UpdateAsync(
                    input => Task.FromResult<ScheduleUpdate?>(new ScheduleUpdate(Desired(input.Description.Schedule.State))),
                    rpc);
                return "updated";
            }
            catch (RpcException ex) when (IsNotFound(ex))
            {
            }
        }
        throw new InvalidOperationException($"Schedule {ScheduleId} did not reconcile after repeated attempts");
    }

    private static Snapshot SnapshotOf(ScheduleDescription description)
    {
        DateTimeOffset last = description.Info.CreatedAt;
        foreach (var action in description.Info.RecentActions)
        {
            DateTimeOffset started = action.StartedAt;
            if (started > last)
            {
                last = started;
            }
        }
        return new Snapshot(description.Schedule.State.Paused, last);
    }

    private int ObserveOverdue()
    {
        var snapshot = _snapshot;
        if (snapshot is { Paused: true })
        {
            return 0;
        }
        if (snapshot is null)
        {
            return 0;
        }
        return TimeProvider.GetUtcNow() - snapshot.LastAction > _options.Interval + OverdueGrace ? 1 : 0;
    }

    private static SearchAttributeCollection DesiredSearchAttributes() =>
        new SearchAttributeCollection.Builder()
            .Set(AgentNameKey, AgentName)
            .Set(SkillIdKey, "scheduled_run")
            .ToSearchAttributeCollection();

    private Schedule Desired(ScheduleState state) => new(
        ScheduleActionStartWorkflow.Create(
            "StewardScheduledRunWorkflow",
            Array.Empty<object?>(),
            new WorkflowOptions($"agent:{AgentName}:scheduled", TaskQueues.For(AgentName))
            {
                ExecutionTimeout = TimeSpan.FromMinutes(90),
                TypedSearchAttributes = DesiredSearchAttributes(),
            }),
        new ScheduleSpec
        {
            Intervals = [new ScheduleIntervalSpec(_options.Interval, TimeSpan.Zero)],
        })
    {
        Policy = new SchedulePolicy
        {
            Overlap = ScheduleOverlapPolicy.Skip,
            CatchupWindow = TimeSpan.FromMinutes(5),
            PauseOnFailure = false,
        },
        State = state,
    };

    private bool Matches(Schedule actual)
    {
        if (actual.Action is not ScheduleActionStartWorkflow action
            || action.Workflow != "StewardScheduledRunWorkflow"
            || action.Args.Count != 0
            || action.Options.Id != $"agent:{AgentName}:scheduled"
            || action.Options.TaskQueue != TaskQueues.For(AgentName)
            || action.Options.ExecutionTimeout != TimeSpan.FromMinutes(90))
        {
            return false;
        }
        var attributes = action.Options.TypedSearchAttributes;
        if (attributes is null
            || attributes.Count != 2
            || !attributes.ContainsKey(AgentNameKey) || attributes.Get(AgentNameKey) != AgentName
            || !attributes.ContainsKey(SkillIdKey) || attributes.Get(SkillIdKey) != "scheduled_run")
        {
            return false;
        }
        var spec = actual.Spec;
        if (spec.Intervals.Count != 1
            || spec.Calendars.Count != 0
            || spec.CronExpressions.Count != 0
            || (spec.Jitter is not null && spec.Jitter != TimeSpan.Zero))
        {
            return false;
        }
        var interval = spec.Intervals.Single();
        if (interval.Every != _options.Interval || (interval.Offset is not null && interval.Offset != TimeSpan.Zero))
        {
            return false;
        }
        return actual.Policy.Overlap == ScheduleOverlapPolicy.Skip
            && actual.Policy.CatchupWindow == TimeSpan.FromMinutes(5)
            && !actual.Policy.PauseOnFailure;
    }
}
