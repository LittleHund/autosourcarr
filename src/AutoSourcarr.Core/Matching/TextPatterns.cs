using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoSourcarr.Core.Matching;

internal static class TextPatterns
{
    private static readonly IReadOnlyDictionary<string, Regex> Patterns = Load();
    public static Regex Get(string name) => Patterns[name];

    private static IReadOnlyDictionary<string, Regex> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AutoSourcarr.Core.Matching.patterns.json")
            ?? throw new InvalidDataException("Missing matching expressions.");
        using var json = JsonDocument.Parse(stream);
        return json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p =>
        {
            var options = RegexOptions.Compiled | RegexOptions.CultureInvariant;
            if (p.Value.GetProperty("ignoreCase").GetBoolean()) options |= RegexOptions.IgnoreCase;
            if (p.Value.GetProperty("multiline").GetBoolean()) options |= RegexOptions.Multiline;
            return new Regex(p.Value.GetProperty("pattern").GetString()!, options, TimeSpan.FromSeconds(2));
        }, StringComparer.Ordinal);
    }
}
