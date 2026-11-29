using System.Globalization;
using System.Text.Json;
using Microsoft.Win32;
#if !AVALONIA
using System.Windows;
using System.Windows.Markup;
#endif

namespace AV1Encod;

/// <summary>
/// Interface traduite. Les textes sont écrits en anglais dans le code : <c>T("Analysis cancelled")</c> en C#,
/// <c>{l:T 'Settings'}</c> en XAML. Les traductions sont dans Resources\fr.json et Resources\es.json (anglais → langue),
/// incluses dans l'exe ; tools\check-translations.ps1 (lancé par build.ps1) vérifie qu'aucun texte n'y manque.
/// </summary>
public static class Loc
{
    public sealed record Language(string Code, string Name);

    /// <summary>Langues proposées, chacune écrite dans sa propre langue.</summary>
    public static readonly Language[] Languages = [new("fr", "Français"), new("en", "English"), new("es", "Español")];

    static Dictionary<string, string> _texts = [];

    /// <summary>Code de la langue de l'interface : fr, en ou es.</summary>
    public static string Current { get; private set; } = "en";

    /// <summary>Traduction d'un texte anglais (le texte lui-même s'il n'est pas traduit).</summary>
    public static string T(string text) => _texts.TryGetValue(text, out var t) ? t : text;

    /// <summary>Traduction puis <see cref="string.Format(IFormatProvider, string, object[])"/> : <c>T("{0} file(s) added", n)</c>.</summary>
    public static string T(string text, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(text), args);

    /// <summary>
    /// Choisit la langue au démarrage, avant d'ouvrir une fenêtre : celle des paramètres, sinon celle choisie à
    /// l'installation (MSI), sinon celle de Windows, sinon l'anglais.
    /// </summary>
    public static void Init(string? saved)
    {
        var code = Supported(saved) ?? Supported(InstallerLanguage()) ?? Supported(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName) ?? "en";
        Current = code;
        _texts = code == "en" ? [] : Load(code);

        // nombres et dates : réglages régionaux de Windows s'ils sont dans la même langue (fr-CA, en-GB…), sinon ceux de la langue
        var culture = CultureInfo.CurrentCulture.TwoLetterISOLanguageName == code
            ? CultureInfo.CurrentCulture
            : CultureInfo.GetCultureInfo(code switch { "fr" => "fr-FR", "es" => "es-ES", _ => "en-US" });
        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture = culture;
#if !AVALONIA
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(culture.IetfLanguageTag)));
#endif
    }

    static string? Supported(string? code) =>
        code is null ? null : Languages.FirstOrDefault(l => l.Code.Equals(code.Trim(), StringComparison.OrdinalIgnoreCase))?.Code;

    /// <summary>Langue choisie dans l'installateur MSI (installer\Package.wxs).</summary>
    static string? InstallerLanguage()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Araisite\AV1 Encod");
            return key?.GetValue("Language") as string;
        }
        catch { return null; }
    }

    static Dictionary<string, string> Load(string code)
    {
        try
        {
            using var s = typeof(Loc).Assembly.GetManifestResourceStream($"AV1Encod.Resources.{code}.json");
            if (s is not null) return JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? [];
        }
        catch { }
        return [];
    }
}

#if !AVALONIA
/// <summary>Texte traduit en XAML : <c>Content="{l:T 'Settings'}"</c> (avec xmlns:l="clr-namespace:AV1Encod").</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string text) : MarkupExtension
{
    public string Text { get; set; } = text;

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(Text);
}
#endif
