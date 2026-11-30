using System.Text.Json;

namespace Sohogi.Core.Search;

/// <summary>A document the Researcher agent can read and cite.</summary>
public sealed record SourceDocument(string Title, string Url, string Content);

public interface ISearchProvider
{
    string Name { get; }
    Task<IReadOnlyList<SourceDocument>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default);
}

/// <summary>
/// Free, key-less search over Wikipedia via the MediaWiki API.
/// Finds matching articles, then fetches each article's plain text in parallel.
/// </summary>
public sealed class WikipediaSearchProvider(HttpClient http, string language = "en", int maxCharsPerDocument = 6000) : ISearchProvider
{
    public string Name => "Wikipedia";

    private string ApiBase => $"https://{language}.wikipedia.org/w/api.php";

    public async Task<IReadOnlyList<SourceDocument>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        var searchUrl = $"{ApiBase}?action=query&list=search&format=json&formatversion=2&srlimit={maxResults}&srsearch={Uri.EscapeDataString(query)}";
        var titles = ParseSearchTitles(await http.GetStringAsync(searchUrl, cancellationToken));

        var pages = await Task.WhenAll(titles.Select(async title =>
        {
            var pageUrl = $"{ApiBase}?action=query&prop=extracts|info&inprop=url&explaintext=1&redirects=1&format=json&formatversion=2&titles={Uri.EscapeDataString(title)}";
            try
            {
                return ParsePage(await http.GetStringAsync(pageUrl, cancellationToken), maxCharsPerDocument);
            }
            catch (HttpRequestException)
            {
                return null; // one failed page shouldn't sink the whole search
            }
        }));

        return pages.Where(p => p is not null && p.Content.Length > 0).Cast<SourceDocument>().ToList();
    }

    public static IReadOnlyList<string> ParseSearchTitles(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("query", out var q) || !q.TryGetProperty("search", out var results))
            return [];
        return results.EnumerateArray()
            .Select(r => r.TryGetProperty("title", out var t) ? t.GetString() : null)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Cast<string>()
            .ToList();
    }

    public static SourceDocument? ParsePage(string json, int maxChars)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("query", out var q) || !q.TryGetProperty("pages", out var pages))
            return null;

        foreach (var page in pages.EnumerateArray())
        {
            if (page.TryGetProperty("missing", out _)) continue;
            var title = page.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            var url = page.TryGetProperty("fullurl", out var u) ? u.GetString() ?? "" : "";
            var text = page.TryGetProperty("extract", out var e) ? e.GetString() ?? "" : "";
            text = text.Trim();
            if (text.Length > maxChars) text = text[..maxChars] + "…";
            return new SourceDocument(title, url, text);
        }
        return null;
    }
}
