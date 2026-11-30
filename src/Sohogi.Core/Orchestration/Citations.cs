using System.Text.RegularExpressions;

namespace Sohogi.Core.Orchestration;

/// <summary>Citation helpers: remapping a Researcher's local [S1] labels and validating [n] references.</summary>
public static partial class Citations
{
    /// <summary>Rewrites local labels like [S2] into global numbers like [7]. Unknown labels are dropped.</summary>
    public static string RemapLocalLabels(string text, IReadOnlyDictionary<int, int> localToGlobal) =>
        LocalLabel().Replace(text, m =>
            int.TryParse(m.Groups[1].Value, out var local) && localToGlobal.TryGetValue(local, out var global)
                ? $"[{global}]"
                : "");

    /// <summary>Returns citation numbers used in the text that don't exist in the source list.</summary>
    public static IReadOnlyList<int> FindInvalid(string markdown, int sourceCount) =>
        GlobalRef().Matches(markdown)
            .Select(m => int.Parse(m.Groups[1].Value))
            .Where(n => n < 1 || n > sourceCount)
            .Distinct()
            .OrderBy(n => n)
            .ToList();

    public static int CountCitations(string markdown) => GlobalRef().Matches(markdown).Count;

    [GeneratedRegex(@"\[S(\d+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex LocalLabel();

    [GeneratedRegex(@"\[(\d{1,3})\](?!\()")]
    private static partial Regex GlobalRef();
}
