using System.Net;
using Sohogi.Core.Llm;
using Sohogi.Core.Orchestration;
using Sohogi.Core.Search;

namespace Sohogi.Tests;

public class InfrastructureTests
{
    private sealed record Sample(string Name, int Count);

    [Theory]
    [InlineData("""{"name": "a", "count": 2}""")]
    [InlineData("Sure! ```json\n{\"name\": \"a\", \"count\": 2,}\n``` Hope that helps.")]
    public void JsonExtractor_handles_prose_fences_and_trailing_commas(string text)
    {
        Assert.True(JsonExtractor.TryExtract<Sample>(text, out var value));
        Assert.Equal(new Sample("a", 2), value);
    }

    [Fact]
    public void JsonExtractor_returns_false_for_non_json()
    {
        Assert.False(JsonExtractor.TryExtract<Sample>("no json here", out _));
    }

    [Fact]
    public void Citations_finds_out_of_range_numbers_but_ignores_markdown_links()
    {
        var invalid = Citations.FindInvalid("A [1] B [3] C [0] D [2](https://x)", sourceCount: 2);
        Assert.Equal(new[] { 0, 3 }, invalid);
    }

    [Fact]
    public void ParseContent_strips_reasoning_blocks()
    {
        const string body = """{"choices":[{"message":{"role":"assistant","content":"<think>hmm</think>\nHello"}}]}""";
        Assert.Equal("Hello", OpenAiCompatibleClient.ParseContent(body));
    }

    [Fact]
    public async Task Client_retries_rate_limits_then_succeeds()
    {
        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        limited.Headers.Add("Retry-After", "0");
        var ok = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"Hi"}}]}""")
        };
        var handler = new QueueHandler(limited, ok);
        var client = new OpenAiCompatibleClient(new HttpClient(handler), "test",
            new LlmProviderOptions { BaseUrl = "https://example.test/v1/", Model = "m", ApiKey = "secret" });

        var reply = await client.CompleteAsync([ChatMessage.FromUser("hello")]);

        Assert.Equal("Hi", reply);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("https://example.test/v1/chat/completions", handler.Requests[0].RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Requests[0].Headers.Authorization!.Scheme);
    }

    [Fact]
    public async Task Client_throws_clear_error_on_auth_failure()
    {
        var handler = new QueueHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("bad key") });
        var client = new OpenAiCompatibleClient(new HttpClient(handler), "groq",
            new LlmProviderOptions { BaseUrl = "https://example.test/v1", Model = "m" });

        var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync([ChatMessage.FromUser("x")]));
        Assert.Contains("401", ex.Message);
    }

    [Fact]
    public async Task Unreachable_local_model_gives_actionable_error()
    {
        var client = new OpenAiCompatibleClient(new HttpClient(new FailingHandler()), "ollama",
            new LlmProviderOptions { BaseUrl = "http://localhost:11434/v1", Model = "m", MaxRetries = 1 });

        var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync([ChatMessage.FromUser("x")]));
        Assert.Contains("Groq or Gemini", ex.Message);
    }

    [Fact]
    public async Task Client_switches_to_a_live_model_when_configured_one_is_retired()
    {
        var retired = new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{"error":{"message":"The model `old-70b` does not exist","code":"model_not_found"}}""")
        };
        var models = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"whisper-large-v3"},{"id":"llama-3.1-8b-instant"},{"id":"openai/gpt-oss-120b"}]}""")
        };
        var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"choices":[{"message":{"content":"Hi"}}]}""") };
        var handler = new QueueHandler(retired, models, ok);
        var client = new OpenAiCompatibleClient(new HttpClient(handler), "groq", new LlmProviderOptions
        {
            BaseUrl = "https://example.test/v1", Model = "old-70b", ApiKey = "k",
            ModelPreferences = ["llama-3.3-70b", "gpt-oss-120b", "llama"]
        });

        var reply = await client.CompleteAsync([ChatMessage.FromUser("hello")]);

        Assert.Equal("Hi", reply);
        Assert.Equal("openai/gpt-oss-120b", client.Model);
        Assert.Equal("https://example.test/v1/models", handler.Requests[1].RequestUri!.ToString());
    }

    [Fact]
    public void PickModel_strips_gemini_prefix_and_skips_non_chat_models()
    {
        var ids = OpenAiCompatibleClient.ParseModelIds("""{"data":[{"id":"models/gemini-3.8-flash-tts"},{"id":"models/gemini-3.7-flash"},{"id":"models/gemini-3.8-flash"}]}""");
        Assert.Equal("gemini-3.8-flash", OpenAiCompatibleClient.PickModel(ids, ["gemini-3.8-flash", "flash"], exclude: null));
        Assert.Equal("gemini-3.7-flash", OpenAiCompatibleClient.PickModel(ids, ["gemini-3.8-flash", "flash"], exclude: "gemini-3.8-flash"));
    }

    [Theory]
    [InlineData("Rate limit reached. Please try again in 3.6525s. Need more tokens?", 3652.5)]
    [InlineData("Quota exceeded. Please retry in 12s.", 12000)]
    [InlineData("try again in 450ms", 450)]
    public void ParseRetryHint_reads_provider_wait_times(string body, double expectedMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), OpenAiCompatibleClient.ParseRetryHint(body));
    }

    [Fact]
    public async Task Rate_limit_error_is_friendly_after_retries_run_out()
    {
        HttpResponseMessage Limited() => new(HttpStatusCode.TooManyRequests) { Content = new StringContent("try again in 0ms") };
        var handler = new QueueHandler(Limited(), Limited());
        var client = new OpenAiCompatibleClient(new HttpClient(handler), "groq",
            new LlmProviderOptions { BaseUrl = "https://example.test/v1", Model = "m", MaxRetries = 1, MaxRateLimitRetries = 2 });

        var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync([ChatMessage.FromUser("x")]));
        Assert.Contains("rate limit", ex.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public void Disabled_provider_is_not_configured()
    {
        Assert.False(new LlmProviderOptions { BaseUrl = "http://localhost:11434/v1", Model = "m", Enabled = false }.IsConfigured);
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused");
    }

    [Fact]
    public void Provider_requires_key_only_when_configured_to()
    {
        Assert.True(new LlmProviderOptions { BaseUrl = "http://localhost:11434/v1", Model = "llama3.1:8b" }.IsConfigured);
        Assert.False(new LlmProviderOptions { BaseUrl = "https://api.groq.com/openai/v1", Model = "m", RequiresApiKey = true }.IsConfigured);
    }

    [Fact]
    public void Wikipedia_parsers_read_search_and_page_responses()
    {
        const string search = """{"query":{"search":[{"title":"Unified Payments Interface"},{"title":"NPCI"}]}}""";
        const string page = """{"query":{"pages":[{"pageid":1,"title":"Unified Payments Interface","fullurl":"https://en.wikipedia.org/wiki/Unified_Payments_Interface","extract":"UPI is an instant payment system."}]}}""";

        Assert.Equal(new[] { "Unified Payments Interface", "NPCI" }, WikipediaSearchProvider.ParseSearchTitles(search));
        var doc = WikipediaSearchProvider.ParsePage(page, maxChars: 10)!;
        Assert.Equal("Unified Payments Interface", doc.Title);
        Assert.Equal("UPI is an …", doc.Content);
    }
}
