namespace Sohogi.Core.Llm;

/// <summary>A single chat message sent to a language model.</summary>
public sealed record ChatMessage(string Role, string Content)
{
    public static ChatMessage FromSystem(string content) => new("system", content);
    public static ChatMessage FromUser(string content) => new("user", content);
    public static ChatMessage FromAssistant(string content) => new("assistant", content);
}

/// <summary>Minimal abstraction over any chat-completion model, so agents never depend on a vendor SDK.</summary>
public interface ILlmClient
{
    string ProviderName { get; }
    string Model { get; }
    Task<string> CompleteAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken = default);
}

public sealed class LlmException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Configuration for all model providers. Bound from the "Llm" config section.</summary>
public sealed class LlmOptions
{
    public string DefaultProvider { get; set; } = "ollama";
    public Dictionary<string, LlmProviderOptions> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// One OpenAI-compatible endpoint. Ollama, Groq, Gemini, OpenAI and Azure OpenAI (v1 API)
/// all speak the same /chat/completions protocol, so one client covers every provider.
/// </summary>
public sealed class LlmProviderOptions
{
    public string DisplayName { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string? ApiKey { get; set; }
    public bool RequiresApiKey { get; set; }
    public double Temperature { get; set; } = 0.3;
    public int TimeoutSeconds { get; set; } = 180;
    public int MaxRetries { get; set; } = 3;

    /// <summary>Extra patience for 429s: free tiers limit tokens per minute and ask you to wait seconds.</summary>
    public int MaxRateLimitRetries { get; set; } = 8;

    /// <summary>
    /// Ordered name fragments used to pick a replacement when <see cref="Model"/> is "auto" or has been
    /// retired by the provider, e.g. ["llama-3.3-70b", "gpt-oss-120b", "llama"]. The client asks the
    /// provider's /models endpoint which models are live and takes the first match.
    /// </summary>
    public List<string> ModelPreferences { get; set; } = [];

    /// <summary>Set to false to hide a provider, e.g. Ollama on a cloud host where it isn't installed.</summary>
    public bool Enabled { get; set; } = true;

    public bool IsLocal => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback;

    public bool IsConfigured =>
        Enabled &&
        !string.IsNullOrWhiteSpace(BaseUrl) &&
        !string.IsNullOrWhiteSpace(Model) &&
        (!RequiresApiKey || !string.IsNullOrWhiteSpace(ApiKey));
}
