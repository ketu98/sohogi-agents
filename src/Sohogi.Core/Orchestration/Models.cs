namespace Sohogi.Core.Orchestration;

public static class AgentNames
{
    public const string SuperAgent = "Super Agent";
    public const string Researcher = "Researcher";
    public const string Analyst = "Analyst";
    public const string Writer = "Writer";
    public const string Reviewer = "Reviewer";
}

public enum RunEventType
{
    AgentStarted,
    AgentProgress,
    AgentCompleted,
    AgentFailed,
    ReportReady,
    RunCompleted,
    RunFailed
}

/// <summary>A progress event streamed to the UI while agents work.</summary>
public sealed record RunEvent(RunEventType Type, string Agent, string Message, DateTimeOffset Timestamp, object? Data = null)
{
    public static RunEvent Create(RunEventType type, string agent, string message, object? data = null) =>
        new(type, agent, message, DateTimeOffset.UtcNow, data);
}

public interface IRunReporter
{
    void Report(RunEvent runEvent);
}

public sealed class NullRunReporter : IRunReporter
{
    public static readonly NullRunReporter Instance = new();
    public void Report(RunEvent runEvent) { }
}

/// <summary>One unit of work the Super Agent hands to a Researcher.</summary>
public sealed record ResearchTask(string Question, string SearchQuery);

public sealed record ResearchPlan(string Goal, IReadOnlyList<ResearchTask> Tasks);

/// <summary>A source as it appears in the final report, numbered for citations.</summary>
public sealed record CitedSource(int Number, string Title, string Url);

/// <summary>What one Researcher found, with citations already mapped to global source numbers.</summary>
public sealed record Finding(ResearchTask Task, string Notes, IReadOnlyList<CitedSource> Sources);

public sealed record Review(bool Approved, int Score, string Feedback);

public sealed record ResearchReport(
    string Question,
    string Markdown,
    IReadOnlyList<CitedSource> Sources,
    int Revisions,
    bool Approved,
    int ReviewScore,
    double DurationSeconds,
    string Provider,
    string Model);

public sealed class OrchestratorOptions
{
    public int MaxTasks { get; set; } = 4;
    public int MaxParallelResearch { get; set; } = 3;
    public int SourcesPerTask { get; set; } = 3;
    public int MaxRevisions { get; set; } = 2;
    public int MinApprovalScore { get; set; } = 7;
}
