using Sohogi.Core.Llm;

namespace Sohogi.Api;

public sealed record ProviderInfo(string Key, string DisplayName, string Model, bool Configured);

public interface ILlmClientFactory
{
    string DefaultProvider { get; }
    IReadOnlyList<ProviderInfo> List();
    bool TryCreate(string? providerKey, out ILlmClient? client, out string error);
}

/// <summary>Builds an <see cref="ILlmClient"/> for whichever provider the user picks in the UI.</summary>
public sealed class LlmClientFactory(IHttpClientFactory httpClientFactory, LlmOptions options) : ILlmClientFactory
{
    public string DefaultProvider
    {
        get
        {
            // Prefer the configured default; otherwise fall back to the first usable provider.
            if (options.Providers.TryGetValue(options.DefaultProvider, out var p) && p.IsConfigured)
                return options.DefaultProvider;
            return options.Providers.FirstOrDefault(kv => kv.Value.IsConfigured).Key ?? options.DefaultProvider;
        }
    }

    public IReadOnlyList<ProviderInfo> List() =>
        options.Providers
            .Select(kv => new ProviderInfo(kv.Key,
                string.IsNullOrWhiteSpace(kv.Value.DisplayName) ? kv.Key : kv.Value.DisplayName,
                kv.Value.Model, kv.Value.IsConfigured))
            .ToList();

    public bool TryCreate(string? providerKey, out ILlmClient? client, out string error)
    {
        client = null;
        var key = string.IsNullOrWhiteSpace(providerKey) ? DefaultProvider : providerKey;

        if (!options.Providers.TryGetValue(key, out var provider))
        {
            error = $"Unknown provider '{key}'.";
            return false;
        }
        if (!provider.IsConfigured)
        {
            error = $"Provider '{key}' needs an API key. Set Llm__Providers__{key}__ApiKey.";
            return false;
        }

        var http = httpClientFactory.CreateClient("llm");
        http.Timeout = TimeSpan.FromSeconds(Math.Max(10, provider.TimeoutSeconds));
        client = new OpenAiCompatibleClient(http, key, provider);
        error = "";
        return true;
    }
}
