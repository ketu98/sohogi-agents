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
    private readonly SemaphoreSlim _resolveLock = new(1, 1);
    private string _model;
    private bool _modelResolved;

    public OpenAiCompatibleClient(HttpClient http, string providerName, LlmProviderOptions options)
    {
        _http = http;
        _options = options;
        _model = options.Model;
        ProviderName = providerName;
    }

    public string ProviderName { get; }
    /// <summary>The model actually in use (may differ from config after auto-resolution).</summary>
    public string Model => _model;

    public async Task<string> CompleteAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default)
    {
        if (IsAuto(_model))
            await ResolveModelAsync(cancellationToken);
        return await SendAsync(messages, allowModelFallback: true, cancellationToken);
    }

    private async Task<string> SendAsync(IReadOnlyList<ChatMessage> messages, bool allowModelFallback, CancellationToken cancellationToken)
    {
        var url = _options.BaseUrl.TrimEnd('/') + "/chat/completions";
        var payload = new
        {
            model = _model,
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

                // The provider retired this model: find a live one and try once more.
                if (allowModelFallback && IsModelUnavailable(response.StatusCode, body))
                {
                    var failed = _model;
                    await ResolveModelAsync(cancellationToken, exclude: failed);
                    if (!string.Equals(_model, failed, StringComparison.OrdinalIgnoreCase))
                        return await SendAsync(messages, allowModelFallback: false, cancellationToken);
                }

                // Free tiers rate-limit per minute, so 429s get more patience than server errors.
                var rateLimited = response.StatusCode == HttpStatusCode.TooManyRequests;
                var transient = rateLimited || (int)response.StatusCode >= 500;
                var allowed = rateLimited ? Math.Max(attempts, _options.MaxRateLimitRetries) : attempts;
                if (transient && attempt < allowed)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? ParseRetryHint(body);
                    await DelayAsync(attempt, wait, cancellationToken, rateLimited);
                    continue;
                }

                if (rateLimited)
                    throw new LlmException(
                        $"{ProviderName}'s free-tier rate limit was hit and didn't clear in time. " +
                        "Wait a minute and try again, or switch to another model.");

                throw new LlmException($"{ProviderName} returned {(int)response.StatusCode}: {Truncate(body, 300)}");
            }
        }
    }

    private static bool IsAuto(string model) => string.IsNullOrWhiteSpace(model) || model.Equals("auto", StringComparison.OrdinalIgnoreCase);

    public static bool IsModelUnavailable(HttpStatusCode status, string body) =>
        (status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest) &&
        (body.Contains("model_not_found", StringComparison.OrdinalIgnoreCase) ||
         body.Contains("decommissioned", StringComparison.OrdinalIgnoreCase) ||
         body.Contains("no longer available", StringComparison.OrdinalIgnoreCase) ||
         (status == HttpStatusCode.NotFound && body.Contains("model", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Asks the provider which models are live and switches to the best preferred one.</summary>
    private async Task ResolveModelAsync(CancellationToken ct, string? exclude = null)
    {
        await _resolveLock.WaitAsync(ct);
        try
        {
            // Another agent running in parallel may already have switched models.
            if (_modelResolved && !string.Equals(_model, exclude, StringComparison.OrdinalIgnoreCase) && !IsAuto(_model))
                return;

            using var request = new HttpRequestMessage(HttpMethod.Get, _options.BaseUrl.TrimEnd('/') + "/models");
            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

            IReadOnlyList<string> available;
            try
            {
                using var response = await _http.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode) return;
                available = ParseModelIds(await response.Content.ReadAsStringAsync(ct));
            }
            catch (HttpRequestException)
            {
                return;
            }

            var choice = PickModel(available, _options.ModelPreferences, exclude);
            if (choice is not null)
            {
                _model = choice;
                _modelResolved = true;
            }
        }
        finally
        {
            _resolveLock.Release();
        }
    }

    public static IReadOnlyList<string> ParseModelIds(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data)) return [];
        return data.EnumerateArray()
            .Select(m => m.TryGetProperty("id", out var id) ? id.GetString() : null)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!.StartsWith("models/", StringComparison.Ordinal) ? id["models/".Length..] : id!)
            .ToList();
    }

    private static readonly string[] NonChatMarkers =
        ["whisper", "tts", "embed", "guard", "image", "imagen", "audio", "live", "vision-preview", "veo", "omni", "transcribe", "moderation", "aqa", "learnlm"];

    /// <summary>Takes the first live model matching the preference list, skipping non-chat models.</summary>
    public static string? PickModel(IReadOnlyList<string> available, IReadOnlyList<string> preferences, string? exclude)
    {
        var candidates = available
            .Where(id => !string.Equals(id, exclude, StringComparison.OrdinalIgnoreCase))
            .Where(id => !NonChatMarkers.Any(m => id.Contains(m, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var preference in preferences)
        {
            var match = candidates
                .Where(id => id.Contains(preference, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(id => id, StringComparer.OrdinalIgnoreCase) // newest version numbers first
                .FirstOrDefault();
            if (match is not null) return match;
        }
        return candidates.FirstOrDefault();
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

    private static Task DelayAsync(int attempt, TimeSpan? retryAfter, CancellationToken ct, bool rateLimited = false)
    {
        var delay = retryAfter.HasValue
            ? retryAfter.Value + TimeSpan.FromMilliseconds(500 + Random.Shared.Next(1500)) // jitter so parallel agents don't retry in lockstep
            : TimeSpan.FromSeconds(Math.Pow(2, attempt));
        var cap = rateLimited ? TimeSpan.FromSeconds(65) : TimeSpan.FromSeconds(30);
        return Task.Delay(delay > cap ? cap : delay, ct);
    }

    /// <summary>Reads hints like "try again in 3.65s" (Groq) or "retry in 12s" (Gemini) from an error body.</summary>
    public static TimeSpan? ParseRetryHint(string body)
    {
        var m = RetryHint().Match(body);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
            return null;
        return m.Groups[2].Value.Equals("ms", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromMilliseconds(value)
            : TimeSpan.FromSeconds(value);
    }

    [GeneratedRegex(@"(?:try again|retry) in (\d+(?:\.\d+)?)\s*(ms|s)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RetryHint();

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    [GeneratedRegex("<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();
}
