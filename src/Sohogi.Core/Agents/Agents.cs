using System.Text;
using Sohogi.Core.Llm;
using Sohogi.Core.Orchestration;
using Sohogi.Core.Search;

namespace Sohogi.Core.Agents;

/// <summary>Plans the work: splits a question into focused research tasks.</summary>
public sealed class SuperAgent(ILlmClient llm, OrchestratorOptions options)
{
    public const string PromptTemplate = """
        You are the Super Agent of Sohogi, a team of AI research agents. You lead Researchers, an Analyst, a Writer and a Reviewer.
        Break the user's question into focused research tasks for your Researchers.
        Reply with JSON only, in exactly this shape:
        {"goal": "one sentence describing what a great answer must cover",
         "tasks": [{"question": "a focused sub-question", "searchQuery": "2-6 word encyclopedia search query"}]}
        Rules:
        - Between 2 and {MAX} tasks, each covering a different angle of the question.
        - searchQuery must be a short keyword phrase likely to match an encyclopedia article title, not a full sentence.
        """;

    public async Task<ResearchPlan> PlanAsync(string question, CancellationToken ct)
    {
        var prompt = PromptTemplate.Replace("{MAX}", options.MaxTasks.ToString());
        var reply = await llm.CompleteAsync([ChatMessage.FromSystem(prompt), ChatMessage.FromUser(question)], ct);

        if (JsonExtractor.TryExtract<PlanDto>(reply, out var dto) && dto?.Tasks is { Count: > 0 })
        {
            var tasks = dto.Tasks
                .Where(t => !string.IsNullOrWhiteSpace(t.Question))
                .Take(options.MaxTasks)
                .Select(t => new ResearchTask(t.Question!.Trim(),
                    string.IsNullOrWhiteSpace(t.SearchQuery) ? t.Question!.Trim() : t.SearchQuery.Trim()))
                .ToList();
            if (tasks.Count > 0)
                return new ResearchPlan(string.IsNullOrWhiteSpace(dto.Goal) ? question : dto.Goal.Trim(), tasks);
        }

        // Fallback keeps the run alive when a small local model returns malformed JSON.
        return new ResearchPlan(question, [new ResearchTask(question, question)]);
    }

    private sealed class PlanDto
    {
        public string? Goal { get; set; }
        public List<TaskDto>? Tasks { get; set; }
    }

    private sealed class TaskDto
    {
        public string? Question { get; set; }
        public string? SearchQuery { get; set; }
    }
}

public sealed record ResearchResult(ResearchTask Task, string Notes, IReadOnlyList<SourceDocument> Documents);

/// <summary>Searches for sources and writes cited notes for one sub-question.</summary>
public sealed class ResearcherAgent(ILlmClient llm, ISearchProvider search)
{
    public const string Prompt = """
        You are a Researcher in the Sohogi agent team.
        Using ONLY the numbered sources provided, write concise research notes that answer the sub-question.
        - Write 4 to 8 bullet points.
        - Cite every fact with its source label, for example [S1] or [S2].
        - Include concrete numbers, dates and names where the sources give them.
        - If the sources do not answer the sub-question, say so plainly.
        - Never invent facts or sources.
        """;

    // ~2,500 chars per source keeps each Researcher call around 2k tokens, friendly to free-tier limits.
    private const int MaxCharsPerSourceForModel = 2500;

    public async Task<ResearchResult> ResearchAsync(ResearchTask task, int maxSources, CancellationToken ct)
    {
        IReadOnlyList<SourceDocument> docs;
        try
        {
            docs = await search.SearchAsync(task.SearchQuery, maxSources, ct);
        }
        catch (HttpRequestException)
        {
            docs = [];
        }

        if (docs.Count == 0)
            return new ResearchResult(task, "- No sources were found for this sub-question.", docs);

        var input = new StringBuilder()
            .AppendLine($"Sub-question: {task.Question}")
            .AppendLine()
            .AppendLine("Sources:");
        for (var i = 0; i < docs.Count; i++)
        {
            var content = docs[i].Content.Length > MaxCharsPerSourceForModel
                ? docs[i].Content[..MaxCharsPerSourceForModel] + "…"
                : docs[i].Content;
            input.AppendLine($"[S{i + 1}] {docs[i].Title}").AppendLine(content).AppendLine();
        }

        var notes = await llm.CompleteAsync([ChatMessage.FromSystem(Prompt), ChatMessage.FromUser(input.ToString())], ct);
        return new ResearchResult(task, notes.Trim(), docs);
    }
}

/// <summary>Synthesises all findings: agreements, conflicts, key numbers and gaps.</summary>
public sealed class AnalystAgent(ILlmClient llm)
{
    public const string Prompt = """
        You are the Analyst in the Sohogi agent team.
        You receive research notes from several Researchers, with citations like [3].
        Produce a concise analysis for the Writer:
        1. Key findings (keep every citation number exactly as given).
        2. Where sources agree or conflict.
        3. The most important numbers or facts.
        4. Gaps the report should acknowledge.
        Do not add facts that are not in the notes.
        """;

    public Task<string> AnalyzeAsync(string question, ResearchPlan plan, IReadOnlyList<Finding> findings, CancellationToken ct)
    {
        var input = new StringBuilder()
            .AppendLine($"Question: {question}")
            .AppendLine($"Goal: {plan.Goal}")
            .AppendLine()
            .Append(Formatting.Findings(findings));
        return llm.CompleteAsync([ChatMessage.FromSystem(Prompt), ChatMessage.FromUser(input.ToString())], ct);
    }
}

/// <summary>Writes (and revises) the Markdown report.</summary>
public sealed class WriterAgent(ILlmClient llm)
{
    public const string Prompt = """
        You are the Writer in the Sohogi agent team. Write a clear, well-structured research report in Markdown.
        Format:
        - Start with a "# " title.
        - Then "## Summary" with 2 to 4 sentences.
        - Then 2 to 4 "## " sections covering the analysis.
        - End with "## Conclusion".
        Rules:
        - Cite facts with source numbers in square brackets, like [2], using ONLY the numbered sources listed.
        - Do not add a sources or references section; it is added automatically.
        - Do not invent facts. If something is uncertain or missing, say so.
        - 400 to 700 words.
        """;

    public Task<string> WriteAsync(
        string question, ResearchPlan plan, string analysis, IReadOnlyList<Finding> findings,
        IReadOnlyList<CitedSource> sources, string? previousDraft, string? feedback, CancellationToken ct)
    {
        var input = new StringBuilder()
            .AppendLine($"Question: {question}")
            .AppendLine($"Goal: {plan.Goal}")
            .AppendLine()
            .AppendLine("Analysis:").AppendLine(analysis).AppendLine()
            .Append(Formatting.Findings(findings))
            .AppendLine("Numbered sources you may cite:")
            .Append(Formatting.SourceList(sources));

        if (previousDraft is not null)
        {
            input.AppendLine()
                .AppendLine("Your previous draft:").AppendLine(previousDraft).AppendLine()
                .AppendLine("Reviewer feedback to address:").AppendLine(feedback ?? "")
                .AppendLine()
                .AppendLine("Revise the draft to address the feedback. Return the full revised report only.");
        }

        return llm.CompleteAsync([ChatMessage.FromSystem(Prompt), ChatMessage.FromUser(input.ToString())], ct);
    }
}

/// <summary>Scores the draft and decides whether it needs another revision.</summary>
public sealed class ReviewerAgent(ILlmClient llm, OrchestratorOptions options)
{
    public const string Prompt = """
        You are the Reviewer in the Sohogi agent team, a strict editor.
        Check the draft report against the question and the numbered sources:
        - Does it directly answer the question?
        - Is every factual claim cited with a valid source number?
        - Are there unsupported, vague or contradictory claims?
        - Is it well structured and clear?
        Reply with JSON only:
        {"score": <1-10>, "approved": <true|false>, "feedback": "specific, actionable changes"}
        """;

    public async Task<Review> ReviewAsync(string question, string draft, IReadOnlyList<CitedSource> sources, CancellationToken ct)
    {
        var input = new StringBuilder()
            .AppendLine($"Question: {question}").AppendLine()
            .AppendLine("Numbered sources:").Append(Formatting.SourceList(sources)).AppendLine()
            .AppendLine("Draft report:").AppendLine(draft);

        var reply = await llm.CompleteAsync([ChatMessage.FromSystem(Prompt), ChatMessage.FromUser(input.ToString())], ct);

        var score = 7;
        var feedback = "";
        if (JsonExtractor.TryExtract<ReviewDto>(reply, out var dto) && dto is not null)
        {
            score = Math.Clamp(dto.Score ?? score, 1, 10);
            feedback = dto.Feedback?.Trim() ?? "";
        }

        // Deterministic checks the model can't talk its way past.
        var problems = new List<string>();
        var invalid = Citations.FindInvalid(draft, sources.Count);
        if (invalid.Count > 0)
            problems.Add($"Citations {string.Join(", ", invalid.Select(n => $"[{n}]"))} do not match any source; use only [1]-[{sources.Count}].");
        if (sources.Count > 0 && Citations.CountCitations(draft) == 0)
            problems.Add("The report has no citations; cite sources for factual claims.");

        if (problems.Count > 0)
        {
            score = Math.Min(score, options.MinApprovalScore - 1);
            feedback = string.Join(" ", problems.Prepend(feedback).Where(s => s.Length > 0));
        }

        return new Review(score >= options.MinApprovalScore && problems.Count == 0, score, feedback);
    }

    private sealed class ReviewDto
    {
        public int? Score { get; set; }
        public bool? Approved { get; set; }
        public string? Feedback { get; set; }
    }
}

internal static class Formatting
{
    public static string Findings(IReadOnlyList<Finding> findings)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < findings.Count; i++)
        {
            sb.AppendLine($"Research notes {i + 1} — {findings[i].Task.Question}")
              .AppendLine(findings[i].Notes)
              .AppendLine();
        }
        return sb.ToString();
    }

    public static string SourceList(IReadOnlyList<CitedSource> sources)
    {
        if (sources.Count == 0) return "(no sources were found)\n";
        var sb = new StringBuilder();
        foreach (var s in sources) sb.AppendLine($"[{s.Number}] {s.Title}");
        return sb.ToString();
    }
}
