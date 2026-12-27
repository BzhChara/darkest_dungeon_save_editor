using System.Globalization;
using System.Resources;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace DarkestDungeonSaveEditor.Core;

/// <summary>Shared UI and diagnostic text. Resource selection never changes save serialization.</summary>
public static class EditorText
{
    private static readonly ResourceManager Resources = new(
        "DarkestDungeonSaveEditor.Core.Localization.Strings", typeof(EditorText).Assembly);

    private static CultureInfo? _culture;
    public static CultureInfo Culture => Volatile.Read(ref _culture) ?? CultureInfo.CurrentUICulture;
    public static CultureInfo SystemCulture { get; private set; } = CultureInfo.CurrentUICulture;
    public static event EventHandler? CultureChanged;

    public static bool IsChinese => Culture.TwoLetterISOLanguageName == "zh";

    public static string Get(string key) => Get(key, Culture);

    internal const int SharingViolation = unchecked((int)0x80070020);

    // JsonElement.GetString decodes lazily and reports invalid UTF-8 or unpaired escapes
    // as InvalidOperationException even after the document has parsed successfully.
    internal static string JsonReadError(Exception error) =>
        error is InvalidOperationException ? Get("Resource_InvalidJsonText") : ReadError(error);

    // Only collapse path errors when the caller already supplies the file name.
    internal static string ReadError(Exception error) => error switch
    {
        FileNotFoundException => Get("Resource_FileMissing"),
        DirectoryNotFoundException => Get("Resource_DirectoryMissing"),
        UnauthorizedAccessException => Get("Resource_AccessDenied"),
        IOException { HResult: SharingViolation } => Get("Resource_FileInUse"),
        _ => DescribeError(error)
    };

    // Status messages can carry their own localized field, path and instructions.
    // JSON counts from zero, XML from one.
    public static string StatusError(Exception error) => error is JsonException { InnerException: JsonException }
        ? error.Message // ReadResourceFile already includes the file path and formatted position.
        : DescribeError(error);

    private static string DescribeError(Exception error) => error switch
    {
        JsonException { LineNumber: long line, BytePositionInLine: long offset } =>
            Format("Resource_JsonPosition", line + 1, offset + 1),
        XmlException { LineNumber: > 0 } xml => Format("Resource_XmlPosition", xml.LineNumber, xml.LinePosition),
        XmlException => Get("Resource_InvalidXml"),
        DecoderFallbackException or EncoderFallbackException => Get("Resource_Encoding"),
        RegexMatchTimeoutException => Get("Resource_PatternTimeout"),
        _ => error.Message
    };

    internal static string Get(string key, CultureInfo culture) => Resources.GetString(key, culture)
        ?? throw new MissingManifestResourceException($"Missing editor text resource: {key}");

    public static string Format(string key, params object?[] arguments) =>
        Format(Culture, key, arguments);

    internal static string Format(CultureInfo culture, string key, params object?[] arguments) =>
        string.Format(culture, Get(key, culture), arguments);

    public static CultureInfo ResolveCulture(string preference, CultureInfo systemCulture) =>
        CultureInfo.GetCultureInfo(preference switch
        {
            "zh-CN" => "zh-CN",
            "en" => "en",
            _ => systemCulture.TwoLetterISOLanguageName == "zh" ? "zh-CN" : "en"
        });

    public static void Initialize(string preference, CultureInfo systemCulture)
    {
        var culture = ResolveCulture(preference, systemCulture);
        var previous = Culture;
        SystemCulture = systemCulture;
        // UI culture flows with ExecutionContext. A process-wide selection also reaches
        // callbacks and async operations started before the user changed the language.
        Volatile.Write(ref _culture, culture);
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
        // Do not change CurrentCulture: native file parsing/writing uses its existing invariant rules.
        if (!Equals(previous, culture)) CultureChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string QuirkCountdown(int remaining, HeroQuirkEvolutionDurationType type)
    {
        var unit = type switch
        {
            HeroQuirkEvolutionDurationType.CombatEnd => remaining == 1 ? "QuirkEvolution_OneCombat" : "QuirkEvolution_CombatEnd",
            HeroQuirkEvolutionDurationType.QuestEnd => remaining == 1 ? "QuirkEvolution_OneQuest" : "QuirkEvolution_QuestEnd",
            _ => remaining == 1 ? "QuirkEvolution_OneTurn" : "QuirkEvolution_Turns"
        };
        return $"{remaining} {Get(unit)}";
    }

    public static string ContentName(BilingualContentName name, string fallbackId) =>
        ContentName(name.Chinese, name.English, fallbackId);

    public static string ContentNameWithId(BilingualContentName name, string id)
    {
        var label = ContentName(name, id);
        return label == id ? id : $"{label} ({id})";
    }

    public static string ContentName(string chinese, string english, string fallbackId)
    {
        var preferred = IsChinese ? chinese : english;
        var alternate = IsChinese ? english : chinese;
        return !string.IsNullOrWhiteSpace(preferred) ? preferred :
            !string.IsNullOrWhiteSpace(alternate) ? alternate : fallbackId;
    }
}
