using System.Text;

namespace Doover.Config;

/// <summary>
/// The name conversions that keep a C# schema and a Python one describing the
/// same config.
/// <para>
/// pydoover derives the JSON key from the display title
/// (<c>"Sensor Minimum mA"</c> → <c>sensor_minimum_ma</c>). Here the
/// <em>property name</em> is the source: <c>SensorMinimumMa</c> gives both the
/// key <c>sensor_minimum_ma</c> and the title <c>"Sensor Minimum Ma"</c>. A
/// hand-written title is checked to sanitize back to the same key, so the two
/// languages cannot silently diverge.
/// </para>
/// </summary>
public static class ConfigNaming
{
    /// <summary>
    /// Port of pydoover <c>utils.sanitize_display_name</c>: spaces become
    /// underscores, everything outside <c>[0-9a-zA-Z_]</c> is dropped, and the
    /// result is lowercased.
    /// </summary>
    public static string SanitizeDisplayName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c == ' ')
            {
                builder.Append('_');
            }
            else if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }

    /// <summary>pydoover <c>check_key</c>: keys may only contain <c>[ a-zA-Z0-9_-]</c>.</summary>
    public static bool IsValidKey(string key) =>
        key.Length > 0 && key.All(c => c is ' ' or '-' or '_' || char.IsAsciiLetterOrDigit(c));

    /// <summary>
    /// <c>AiPin</c> → <c>ai_pin</c>, <c>AIPin</c> → <c>ai_pin</c>,
    /// <c>SensorMinimumMA</c> → <c>sensor_minimum_ma</c>. Runs of capitals stay
    /// together, so an acronym does not shatter into single letters.
    /// </summary>
    public static string ToSnakeCase(string name) =>
        string.Join('_', SplitWords(name)).ToLowerInvariant();

    /// <summary>
    /// <c>AiPin</c> → <c>"Ai Pin"</c>, <c>AIPin</c> → <c>"AI Pin"</c> — the same
    /// word split as <see cref="ToSnakeCase"/>, with the original casing kept.
    /// </summary>
    public static string ToDisplayTitle(string name) => string.Join(' ', SplitWords(name));

    /// <summary>
    /// The default enum choice string: split the member name on camel-case
    /// boundaries (<c>RadarInverted</c> → <c>"Radar Inverted"</c>), matching the
    /// choices a pydoover <c>config.Enum</c> would carry.
    /// </summary>
    public static string CamelToTitle(string name) => ToDisplayTitle(name);

    private static List<string> SplitWords(string name)
    {
        var words = new List<string>();
        var current = new StringBuilder();

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is '_' or ' ' or '-')
            {
                Flush();
                continue;
            }

            if (char.IsUpper(c) && current.Length > 0)
            {
                var previous = name[i - 1];
                var startsNewWord =
                    !char.IsUpper(previous)
                    // The last capital of a run belongs to the word that follows
                    // it: `AIPin` is AI + Pin, not AIP + in.
                    || (i + 1 < name.Length && char.IsLower(name[i + 1]));
                if (startsNewWord)
                {
                    Flush();
                }
            }

            current.Append(c);
        }

        Flush();
        return words;

        void Flush()
        {
            if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
    }
}
