#if AVALONIA
using Avalonia.Media;
using Avalonia.Media.Immutable;
#else
using System.Windows.Media;
#endif

namespace AV1Encod;

/// <summary>Couleurs d'état partagées par la file, le rapport, l'historique et les paramètres (pinceaux figés, utilisables depuis tout thread).</summary>
public static class Palette
{
#if AVALONIA
    public static readonly IBrush Green = Frozen(22, 128, 61);
    public static readonly IBrush Orange = Frozen(217, 119, 6);
    public static readonly IBrush Red = Frozen(220, 38, 38);
    public static readonly IBrush Gray = Frozen(107, 114, 128);
    public static readonly IBrush Blue = Frozen(37, 99, 235);
    public static readonly IBrush Heading = Frozen(30, 64, 175);
    public static readonly IBrush Text = Frozen(31, 41, 55);

    static IBrush Frozen(byte r, byte g, byte b) => new ImmutableSolidColorBrush(Color.FromRgb(r, g, b));
#else
    public static readonly SolidColorBrush Green = Frozen(22, 128, 61);
    public static readonly SolidColorBrush Orange = Frozen(217, 119, 6);
    public static readonly SolidColorBrush Red = Frozen(220, 38, 38);
    public static readonly SolidColorBrush Gray = Frozen(107, 114, 128);
    public static readonly SolidColorBrush Blue = Frozen(37, 99, 235);
    public static readonly SolidColorBrush Heading = Frozen(30, 64, 175);
    public static readonly SolidColorBrush Text = Frozen(31, 41, 55);

    static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
#endif
}
