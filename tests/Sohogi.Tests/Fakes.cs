using Sohogi.Core.Llm;
using Sohogi.Core.Search;

namespace Sohogi.Tests;

/// <summary>Scripted model: answers based on which agent's system prompt it receives.</summary>
public sealed class FakeLlmClient : ILlmClient
{
    private readonly Dictionary<string, Queue<string>> _replies = new();
    public List<(string Agent, string UserMessage)> Calls { get; } = [];

    public string ProviderName => "fake";
    public string Model => "fake-model";

    public FakeLlmClient Reply(string agentMarker, params string[] replies)
    {
        _replies[agentMarker] = new Queue<string>(replies);
        return this;
    }

    public Task<string> CompleteAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default)
    {
        var system = messages.First(m => m.Role == "system").Content;
        var user = messages.Last(m => m.Role == "user").Content;
        foreach (var (marker, queue) in _replies)
        {
            if (!system.Contains(marker)) continue;
            lock (Calls) Calls.Add((marker, user));
            // Keep returning the last scripted reply once the queue is down to one.
            var reply = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            return Task.FromResult(reply);
        }
        throw new InvalidOperationException("No scripted reply for prompt: " + system[..Math.Min(60, system.Length)]);
    }
}

public sealed class FakeSearchProvider(Dictionary<string, SourceDocument[]> results) : ISearchProvider
{
    public string Name => "fake";

    public Task<IReadOnlyList<SourceDocument>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SourceDocument>>(
            results.TryGetValue(query, out var docs) ? docs.Take(maxResults).ToList() : []);
}

/// <summary>Returns queued HTTP responses so the LLM client can be tested without a network.</summary>
public sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new(responses);
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(_responses.Dequeue());
    }
}
