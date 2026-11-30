using Sohogi.Core.Agents;
using Sohogi.Core.Orchestration;
using Sohogi.Core.Search;

namespace Sohogi.Tests;

public class OrchestratorTests
{
    private const string Plan = """
        Here is the plan:
        ```json
        {"goal": "Explain UPI's growth",
         "tasks": [
           {"question": "What is UPI?", "searchQuery": "Unified Payments Interface"},
           {"question": "Who runs UPI?", "searchQuery": "NPCI"}
         ]}
        ```
        """;

    private static FakeSearchProvider Search() => new(new()
    {
        ["Unified Payments Interface"] =
        [
            new SourceDocument("Unified Payments Interface", "https://en.wikipedia.org/wiki/UPI", "UPI launched in 2016."),
            new SourceDocument("NPCI", "https://en.wikipedia.org/wiki/NPCI", "NPCI operates UPI.")
        ],
        // Shares a source with the first task, so de-duplication is exercised.
        ["NPCI"] = [new SourceDocument("NPCI", "https://en.wikipedia.org/wiki/NPCI", "NPCI operates UPI.")]
    });

    [Fact]
    public async Task Runs_full_pipeline_and_revises_until_reviewer_approves()
    {
        var llm = new FakeLlmClient()
            .Reply("Super Agent of Sohogi", Plan)
            .Reply("You are a Researcher", "- UPI launched in 2016 [S1]\n- Run by NPCI [S2]")
            .Reply("You are the Analyst", "Key findings: launched 2016 [1], run by NPCI [2].")
            .Reply("You are the Writer", "# UPI\n## Summary\nUPI launched in 2016 [1].", "# UPI\n## Summary\nUPI launched in 2016 [1] and is run by NPCI [2].")
            .Reply("You are the Reviewer",
                """{"score": 5, "approved": false, "feedback": "Mention who runs it."}""",
                """{"score": 9, "approved": true, "feedback": ""}""");
        var events = new List<RunEvent>();
        var reporter = new ListReporter(events);

        var report = await new ResearchOrchestrator(llm, Search(), new OrchestratorOptions()).RunAsync("How did UPI grow?", reporter);

        Assert.True(report.Approved);
        Assert.Equal(1, report.Revisions);
        Assert.Equal(9, report.ReviewScore);
        Assert.Contains("NPCI [2]", report.Markdown);
        Assert.Equal(2, report.Sources.Count); // NPCI de-duplicated across tasks
        Assert.Equal(2, llm.Calls.Count(c => c.Agent == "You are a Researcher"));
        Assert.Contains(events, e => e.Type == RunEventType.ReportReady);
        Assert.Contains(llm.Calls, c => c.Agent == "You are the Writer" && c.UserMessage.Contains("Mention who runs it."));
    }

    [Fact]
    public async Task Stops_after_max_revisions_and_delivers_best_draft()
    {
        var llm = new FakeLlmClient()
            .Reply("Super Agent of Sohogi", Plan)
            .Reply("You are a Researcher", "- fact [S1]")
            .Reply("You are the Analyst", "analysis")
            .Reply("You are the Writer", "# Draft\nClaim [1].")
            .Reply("You are the Reviewer", """{"score": 4, "approved": false, "feedback": "Needs more depth."}""");

        var report = await new ResearchOrchestrator(llm, Search(), new OrchestratorOptions { MaxRevisions = 2 }).RunAsync("q?");

        Assert.False(report.Approved);
        Assert.Equal(2, report.Revisions);
    }

    [Fact]
    public async Task Super_agent_falls_back_to_single_task_on_malformed_json()
    {
        var llm = new FakeLlmClient().Reply("Super Agent of Sohogi", "Sorry, I can't produce JSON today.");
        var plan = await new SuperAgent(llm, new OrchestratorOptions()).PlanAsync("What is UPI?", CancellationToken.None);

        var task = Assert.Single(plan.Tasks);
        Assert.Equal("What is UPI?", task.Question);
    }

    [Fact]
    public async Task Reviewer_rejects_citations_that_do_not_exist_even_if_model_approves()
    {
        var llm = new FakeLlmClient().Reply("You are the Reviewer", """{"score": 10, "approved": true, "feedback": "Great"}""");
        var sources = new[] { new CitedSource(1, "A", "https://a"), new CitedSource(2, "B", "https://b") };

        var review = await new ReviewerAgent(llm, new OrchestratorOptions())
            .ReviewAsync("q", "Fact one [1]. Made-up fact [9].", sources, CancellationToken.None);

        Assert.False(review.Approved);
        Assert.Contains("[9]", review.Feedback);
    }

    [Fact]
    public void NumberSources_maps_local_labels_to_global_numbers()
    {
        var shared = new SourceDocument("Shared", "https://shared", "x");
        var results = new[]
        {
            new ResearchResult(new ResearchTask("a", "a"), "A [S1] B [S2]", [new SourceDocument("First", "https://first", "x"), shared]),
            new ResearchResult(new ResearchTask("b", "b"), "C [S1] D [S2] E [S9]", [shared, new SourceDocument("Third", "https://third", "x")])
        };

        var (findings, sources) = ResearchOrchestrator.NumberSources(results);

        Assert.Equal(3, sources.Count);
        Assert.Equal("A [1] B [2]", findings[0].Notes);
        Assert.Equal("C [2] D [3] E ", findings[1].Notes); // unknown label dropped
    }

    private sealed class ListReporter(List<RunEvent> events) : IRunReporter
    {
        public void Report(RunEvent runEvent)
        {
            lock (events) events.Add(runEvent);
        }
    }
}
