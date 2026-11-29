using Avalonia.Markup.Xaml;

namespace AV1Encod;

/// <summary>Texte traduit en XAML : <c>Content="{l:T 'Settings'}"</c> (avec xmlns:l="using:AV1Encod").</summary>
public sealed class TExtension(string text) : MarkupExtension
{
    public string Text { get; set; } = text;

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(Text);
}
