#if AVALONIA
using Avalonia;
using Avalonia.Media;
using Brush = Avalonia.Media.IBrush;
using FontWeights = Avalonia.Media.FontWeight;
#else
using System.Windows;
using System.Windows.Media;
#endif

namespace AV1Encod;

public enum Level { Ok, Warn, Error, Info, Head }

public sealed class ReportItem(Level level, string text)
{
    public Level Level { get; } = level;
    public string Text { get; } = text;

    public string Symbol => Level switch { Level.Ok => "✔", Level.Warn => "⚠", Level.Error => "✖", _ => "" };
    public Brush SymbolBrush => Level switch { Level.Ok => Palette.Green, Level.Warn => Palette.Orange, Level.Error => Palette.Red, _ => Palette.Gray };
    public Brush TextBrush => Level switch { Level.Head => Palette.Heading, Level.Info => Palette.Gray, Level.Error => Palette.Red, _ => Palette.Text };
    public FontWeight Weight => Level == Level.Head ? FontWeights.SemiBold : FontWeights.Normal;
    public double Size => Level == Level.Head ? 14.5 : 13;
    public Thickness Margin => Level == Level.Head ? new Thickness(0, 14, 0, 4) : new Thickness(0, 1, 0, 1);
    public int TextColumn => Level == Level.Head ? 0 : 1;
    public int TextSpan => Level == Level.Head ? 2 : 1;

    public override string ToString() => Level switch
    {
        Level.Head => $"\n== {Text} ==",
        Level.Info => $"   {Text}",
        _ => $"{Symbol}  {Text}",
    };
}

/// <summary>Accumule les lignes du rapport et compte erreurs / avertissements.</summary>
public sealed class Reporter(IList<ReportItem> items)
{
    public int Errors { get; private set; }
    public int Warnings { get; private set; }

    /// <summary>Si non nul, chaque ligne y est aussi recopiée (mise en cache de la vérif. approfondie).</summary>
    public List<(Level, string)>? Capture { get; set; }

    public void Add(Level level, string text)
    {
        if (level == Level.Error) Errors++;
        else if (level == Level.Warn) Warnings++;
        Capture?.Add((level, text));
        items.Add(new ReportItem(level, text));
    }

    public void Ok(string t) => Add(Level.Ok, t);
    public void Warn(string t) => Add(Level.Warn, t);
    public void Error(string t) => Add(Level.Error, t);
    public void Info(string t) => Add(Level.Info, t);
    public void Head(string t) => Add(Level.Head, t);
}
