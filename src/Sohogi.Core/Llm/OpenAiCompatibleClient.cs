using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sohogi.Core.Llm;

/// <summary>
/// Calls any OpenAI-compatible /chat/completions endpoint with plain HttpClient.
/// Retries rate limits (429) and transient server errors with exponential backoff,
/// and strips &lt;think&gt; blocks that local reasoning models emit.
/// </summary>
public sealed partial class OpenAiCompatibleClient : ILlmClient
{
    private readonly HttpClient _http;
    private readonly LlmProviderOptions _options;

    public OpenAiCompatibleClient(HttpClient http, string providerName, LlmProviderOptions options)
    {
        _http = http;
        _options = options;
        ProviderName = providerName;
    }

    public string ProviderName { get; }
    public string Model => _options.Model;

    public async Task<string> CompleteAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default)
    {
        var url = _options.BaseUrl.TrimEnd('/') + "/chat/completions";
        var payload = new
        {
            model = _options.Model,
            temperature = _options.Temperature,
            stream = false,
            messages = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray()
        };
        // Buffered (not chunked) body: some self-hosted OpenAI-compatible servers reject chunked uploads.
        var json = JsonSerializer.Serialize(payload);

        var attempts = Math.Max(1, _options.MaxRetries);
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException) when (attempt < attempts)
            {
                await DelayAsync(attempt, null, cancellationToken);
                continue;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new LlmException($"{ProviderName} did not respond within {_http.Timeout.TotalSeconds:0}s. Try a smaller/faster model.", ex);
            }
            catch (HttpRequestException ex)
            {
                if (_options.IsLocal)
                    throw new LlmException(
                        $"{ProviderName} isn't running on this server ({_options.BaseUrl}). " +
                        "On the hosted demo, choose a cloud model like Groq or Gemini. Locally, start Ollama first.", ex);
                throw new LlmException($"Could not reach {ProviderName} at {_options.BaseUrl}: {ex.Message}", ex);
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode)
                    return ParseContent(body);

                var transient = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                if (transient && attempt < attempts)
                {
                    await DelayAsync(attempt, response.Headers.RetryAfter?.Delta, cancellationToken);
                    continue;
                }

                throw new LlmException($"{ProviderName} returned {(int)response.StatusCode}: {Truncate(body, 300)}");
            }
        }
    }

    /// <summary>Extracts the assistant text from a chat-completion response body.</summary>
    public static string ParseContent(string responseBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            return ThinkBlock().Replace(content, "").Trim();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException)
        {
            throw new LlmException($"Unexpected response from model: {Truncate(responseBody, 300)}", ex);
        }
    }

    private static Task DelayAsync(int attempt, TimeSpan? retryAfter, CancellationToken ct)
    {
        var delay = retryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
        if (delay > TimeSpan.FromSeconds(30)) delay = TimeSpan.FromSeconds(30);
        return Task.Delay(delay, ct);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    [GeneratedRegex("<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();
}
