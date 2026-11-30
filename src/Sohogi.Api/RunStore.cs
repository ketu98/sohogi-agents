using System.Collections.Concurrent;
using Sohogi.Core.Llm;
using Sohogi.Core.Orchestration;
using Sohogi.Core.Search;

namespace Sohogi.Api;

public enum RunStatus { Running, Completed, Failed }

public sealed class RunsOptions
{
    public int MaxConcurrentRuns { get; set; } = 2;
    public int MaxQuestionLength { get; set; } = 500;
}

/// <summary>
/// One research run. Events are kept so a client that connects late (or reconnects)
/// gets the full history, then waits for new events.
/// </summary>
public sealed class RunState : IRunReporter
{
    private readonly List<RunEvent> _events = [];
    private readonly object _lock = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RunState(Guid id, string question, string provider)
    {
        Id = id;
        Question = question;
        Provider = provider;
    }

    public Guid Id { get; }
    public string Question { get; }
    public string Provider { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public RunStatus Status { get; private set; } = RunStatus.Running;
    public ResearchReport? Result { get; private set; }
    public string? Error { get; private set; }
    public bool IsFinished => Status != RunStatus.Running;

    public void Report(RunEvent runEvent)
    {
        TaskCompletionSource toSignal;
        lock (_lock)
        {
            _events.Add(runEvent);
            toSignal = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        toSignal.TrySetResult();
    }

    public void Complete(ResearchReport report)
    {
        Result = report;
        Status = RunStatus.Completed;
        Report(RunEvent.Create(RunEventType.RunCompleted, AgentNames.SuperAgent, $"Done in {report.DurationSeconds}s"));
    }

    public void Fail(string error)
    {
        Error = error;
        Status = RunStatus.Failed;
        Report(RunEvent.Create(RunEventType.RunFailed, AgentNames.SuperAgent, error));
    }

    /// <summary>Returns events from <paramref name="fromIndex"/> on, plus a task that completes when more arrive.</summary>
    public (IReadOnlyList<RunEvent> Events, Task Changed) GetEventsSince(int fromIndex)
    {
        lock (_lock)
        {
            var events = fromIndex < _events.Count ? _events.GetRange(fromIndex, _events.Count - fromIndex) : [];
            return (events, _changed.Task);
        }
    }
}

/// <summary>In-memory store that starts runs in the background and limits how many run at once.</summary>
public sealed class RunStore(
    ILlmClientFactory llmFactory,
    ISearchProvider search,
    OrchestratorOptions orchestratorOptions,
    RunsOptions runsOptions,
    ILogger<RunStore> logger)
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<Guid, RunState> _runs = new();
    private readonly SemaphoreSlim _slots = new(Math.Max(1, runsOptions.MaxConcurrentRuns));

    public RunState? Get(Guid id) => _runs.TryGetValue(id, out var run) ? run : null;

    public StartResult Start(string? question, string? providerKey)
    {
        question = question?.Trim() ?? "";
        if (question.Length < 5)
            return StartResult.Fail(StatusCodes.Status400BadRequest, "Please ask a question of at least 5 characters.");
        if (question.Length > runsOptions.MaxQuestionLength)
            return StartResult.Fail(StatusCodes.Status400BadRequest, $"Questions are limited to {runsOptions.MaxQuestionLength} characters.");
        if (!llmFactory.TryCreate(providerKey, out var llm, out var error))
            return StartResult.Fail(StatusCodes.Status400BadRequest, error);
        if (!_slots.Wait(0))
            return StartResult.Fail(StatusCodes.Status429TooManyRequests, "The agents are busy with other runs. Try again in a minute.");

        Cleanup();
        var run = new RunState(Guid.NewGuid(), question, llm!.ProviderName);
        _runs[run.Id] = run;

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                var orchestrator = new ResearchOrchestrator(llm, search, orchestratorOptions);
                run.Complete(await orchestrator.RunAsync(question, run, cts.Token));
            }
            catch (LlmException ex)
            {
                logger.LogWarning(ex, "Run {RunId} failed at the model", run.Id);
                run.Fail(ex.Message);
            }
            catch (OperationCanceledException)
            {
                run.Fail("The run took too long and was stopped.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Run {RunId} failed", run.Id);
                run.Fail("Something went wrong while the agents were working. Please try again.");
            }
            finally
            {
                _slots.Release();
            }
        });

        return StartResult.Ok(run);
    }

    private void Cleanup()
    {
        var cutoff = DateTimeOffset.UtcNow - Retention;
        foreach (var (id, run) in _runs)
            if (run.IsFinished && run.StartedAt < cutoff)
                _runs.TryRemove(id, out _);
    }
}

public sealed record StartResult(RunState? Run, int StatusCode, string? Error)
{
    public static StartResult Ok(RunState run) => new(run, StatusCodes.Status202Accepted, null);
    public static StartResult Fail(int statusCode, string error) => new(null, statusCode, error);
}
