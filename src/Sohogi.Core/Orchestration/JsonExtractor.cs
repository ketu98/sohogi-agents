using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sohogi.Core.Orchestration;

/// <summary>
/// Pulls a JSON object out of free-form model output. Models often wrap JSON in prose
/// or ```json fences, so we take the outermost {...} span and parse it leniently.
/// </summary>
public static partial class JsonExtractor
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public static bool TryExtract<T>(string text, out T? value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var cleaned = Fence().Replace(text, "");
        var start = cleaned.IndexOf('{');
        var end = cleaned.LastIndexOf('}');
        if (start < 0 || end <= start) return false;

        try
        {
            value = JsonSerializer.Deserialize<T>(cleaned[start..(end + 1)], Options);
            return value is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex("```(?:json)?", RegexOptions.IgnoreCase)]
    private static partial Regex Fence();
}
