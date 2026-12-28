using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Setplecs.Core.Localization;

/// <summary>
/// User-facing texts. The source code contains the English text, which is also the key; es.json holds the Spanish one.
/// A text without a translation is shown in English.
/// </summary>
public static class L
{
    public const string English = "en";
    public const string Spanish = "es";

    /// <summary>Setting that stores the chosen language ("en" or "es"). Without it, Setplecs follows Windows.</summary>
    public const string Setting = "ui.language";

    private static readonly Lazy<Dictionary<string, string>> Es = new(Load);

    public static string Language { get; private set; } = English;

    /// <summary>Culture for numbers and dates in texts.</summary>
    public static CultureInfo Culture => CultureInfo.GetCultureInfo(Language == Spanish ? "es-ES" : "en-US");

    /// <summary>Chooses the language: the saved one or, on first use, Spanish if Windows is in Spanish and English otherwise.</summary>
    public static void Use(string? saved) => Language = saved is English or Spanish ? saved : FromSystem();

    public static string FromSystem() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == Spanish ? Spanish : English;

    /// <summary>Translates a fixed text.</summary>
    public static string T(string text) =>
        Language == Spanish && Es.Value.TryGetValue(text, out var es) ? es : text;

    /// <summary>Translates a text with values. The key is the format, for example "Error {0}: {1}".</summary>
    public static string F(FormattableString text) =>
        string.Format(CultureInfo.CurrentCulture, T(text.Format), text.GetArguments());

    /// <summary>All translations, for the tests.</summary>
    public static IReadOnlyDictionary<string, string> SpanishTexts => Es.Value;

    private static Dictionary<string, string> Load()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Setplecs.Localization.es.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(s)!;
    }
}
