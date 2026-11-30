using System.Diagnostics;
using Sohogi.Core.Agents;
using Sohogi.Core.Llm;
using Sohogi.Core.Search;

namespace Sohogi.Core.Orchestration;

/// <summary>
/// Runs the agent team: Super Agent plans → Researchers work in parallel → Analyst synthesises
/// → Writer drafts → Reviewer scores, looping back to the Writer until approved or out of revisions.
/// Every step is reported as a <see cref="RunEvent"/> so the UI can show the agents live.
/// </summary>
public sealed class ResearchOrchestrator
{
    private readonly ILlmClient _llm;
    private readonly OrchestratorOptions _options;
    private readonly SuperAgent _superAgent;
    private readonly ResearcherAgent _researcher;
    private readonly AnalystAgent _analyst;
    private readonly WriterAgent _writer;
    private readonly ReviewerAgent _reviewer;

    public ResearchOrchestrator(ILlmClient llm, ISearchProvider search, OrchestratorOptions options)
    {
        _llm = llm;
        _options = options;
        _superAgent = new SuperAgent(llm, options);
        _researcher = new ResearcherAgent(llm, search);
        _analyst = new AnalystAgent(llm);
        _writer = new WriterAgent(llm);
        _reviewer = new ReviewerAgent(llm, options);
    }

    public async Task<ResearchReport> RunAsync(string question, IRunReporter? reporter = null, CancellationToken ct = default)
    {
        reporter ??= NullRunReporter.Instance;
        var stopwatch = Stopwatch.StartNew();

        // 1. Plan
        reporter.Report(RunEvent.Create(RunEventType.AgentStarted, AgentNames.SuperAgent, "Planning the research"));
        var plan = await _superAgent.PlanAsync(question, ct);
        reporter.Report(RunEvent.Create(RunEventType.AgentCompleted, AgentNames.SuperAgent,
            $"Split the question into {plan.Tasks.Count} research task(s)", plan));

        // 2. Research in parallel, bounded so free-tier APIs aren't flooded
        reporter.Report(RunEvent.Create(RunEventType.AgentStarted, AgentNames.Researcher,
            $"Researching {plan.Tasks.Count} task(s), up to {_options.MaxParallelResearch} at a time"));
        using var gate = new SemaphoreSlim(Math.Max(1, _options.MaxParallelResearch));
        var results = await Task.WhenAll(plan.Tasks.Select(async (task, i) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                reporter.Report(RunEvent.Create(RunEventType.AgentProgress, AgentNames.Researcher,
                    $"Task {i + 1}: searching “{task.SearchQuery}”"));
                var result = await _researcher.ResearchAsync(task, _options.SourcesPerTask, ct);
                reporter.Report(RunEvent.Create(RunEventType.AgentProgress, AgentNames.Researcher,
                    result.Documents.Count == 0
                        ? $"Task {i + 1}: found no sources"
                        : $"Task {i + 1}: read {result.Documents.Count} source(s) and wrote notes"));
                return result;
            }
            finally
            {
                gate.Release();
            }
        }));

        var (findings, sources) = NumberSources(results);
        reporter.Report(RunEvent.Create(RunEventType.AgentCompleted, AgentNames.Researcher,
            $"Collected {sources.Count} unique source(s)", sources));

        // 3. Analyse
        reporter.Report(RunEvent.Create(RunEventType.AgentStarted, AgentNames.Analyst, "Synthesising the findings"));
        var analysis = await _analyst.AnalyzeAsync(question, plan, findings, ct);
        reporter.Report(RunEvent.Create(RunEventType.AgentCompleted, AgentNames.Analyst, "Analysis ready for the Writer"));

        // 4. Write → review loop
        reporter.Report(RunEvent.Create(RunEventType.AgentStarted, AgentNames.Writer, "Writing the first draft"));
        var draft = await _writer.WriteAsync(question, plan, analysis, findings, sources, null, null, ct);
        reporter.Report(RunEvent.Create(RunEventType.AgentCompleted, AgentNames.Writer, "First draft ready"));

        var revisions = 0;
        Review review;
        while (true)
        {
            reporter.Report(RunEvent.Create(RunEventType.AgentStarted, AgentNames.Reviewer, "Reviewing the draft"));
            review = await _reviewer.ReviewAsync(question, draft, sources, ct);
            reporter.Report(RunEvent.Create(RunEventType.AgentCompleted, AgentNames.Reviewer,
                review.Approved
                    ? $"Approved with a score of {review.Score}/10"
                    : $"Score {review.Score}/10, changes requested: {review.Feedback}",
                review));

            if (review.Approved || revisions >= _options.MaxRevisions) break;

            revisions++;
            reporter.Report(RunEvent.Create(RunEventType.AgentStarted, AgentNames.Writer, $"Revising the draft (round {revisions})"));
            draft = await _writer.WriteAsync(question, plan, analysis, findings, sources, draft, review.Feedback, ct);
            reporter.Report(RunEvent.Create(RunEventType.AgentCompleted, AgentNames.Writer, $"Revision {revisions} ready"));
        }

        // 5. Super Agent signs off
        reporter.Report(RunEvent.Create(RunEventType.AgentCompleted, AgentNames.SuperAgent,
            review.Approved
                ? "Report approved by the Reviewer and delivered"
                : $"Delivered the best draft after {revisions} revision(s)"));

        var report = new ResearchReport(question, draft.Trim(), sources, revisions, review.Approved, review.Score,
            Math.Round(stopwatch.Elapsed.TotalSeconds, 1), _llm.ProviderName, _llm.Model);
        reporter.Report(RunEvent.Create(RunEventType.ReportReady, AgentNames.SuperAgent, "Report ready", report));
        return report;
    }

    /// <summary>
    /// Gives every unique source one global number and rewrites each Researcher's
    /// local [S1] labels to those numbers, so the Writer can cite consistently.
    /// </summary>
    public static (IReadOnlyList<Finding> Findings, IReadOnlyList<CitedSource> Sources) NumberSources(IEnumerable<ResearchResult> results)
    {
        var sources = new List<CitedSource>();
        var numberByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var findings = new List<Finding>();

        foreach (var result in results)
        {
            var localToGlobal = new Dictionary<int, int>();
            var cited = new List<CitedSource>();
            for (var i = 0; i < result.Documents.Count; i++)
            {
                var doc = result.Documents[i];
                var key = string.IsNullOrWhiteSpace(doc.Url) ? doc.Title : doc.Url;
                if (!numberByKey.TryGetValue(key, out var number))
                {
                    number = sources.Count + 1;
                    numberByKey[key] = number;
                    sources.Add(new CitedSource(number, doc.Title, doc.Url));
                }
                localToGlobal[i + 1] = number;
                cited.Add(sources[number - 1]);
            }
            findings.Add(new Finding(result.Task, Citations.RemapLocalLabels(result.Notes, localToGlobal), cited));
        }

        return (findings, sources);
    }
}
