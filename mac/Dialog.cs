using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AV1Encod;

/// <summary>Boîte de message (Avalonia n'en fournit pas) : modale sur la fenêtre parente, boutons à la manière de macOS.</summary>
public static class Dialog
{
    public static async Task<Answer> ShowAsync(Window owner, string text, string? title = null,
        AskButtons buttons = AskButtons.Ok, AskIcon icon = AskIcon.None)
    {
        var result = Answer.None;
        var win = new Window
        {
            Title = title ?? "AV1 Encod",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var (symbol, color) = icon switch
        {
            AskIcon.Info => ("ℹ", "#2563EB"),
            AskIcon.Question => ("?", "#2563EB"),
            AskIcon.Warning => ("⚠", "#D97706"),
            AskIcon.Error => ("✖", "#DC2626"),
            _ => ("", "#000000"),
        };

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(22, 20, 22, 12) };
        if (symbol.Length > 0)
            body.Children.Add(new TextBlock
            {
                Text = symbol, FontSize = 26, FontWeight = FontWeight.Bold, Foreground = Brush.Parse(color),
                Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top,
            });
        var scroll = new ScrollViewer
        {
            MaxHeight = 460,
            Content = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
        };
        Grid.SetColumn(scroll, 1);
        body.Children.Add(scroll);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8,
            Margin = new Thickness(22, 4, 22, 18),
        };

        void Add(string label, Answer r, bool primary = false, bool cancel = false)
        {
            var b = new Button { Content = label, MinWidth = 90, IsDefault = primary, IsCancel = cancel, HorizontalContentAlignment = HorizontalAlignment.Center };
            if (primary) b.Classes.Add("primary");
            b.Click += (_, _) => { result = r; win.Close(); };
            row.Children.Add(b);
        }

        // macOS : bouton principal à droite, « Annuler » à sa gauche
        switch (buttons)
        {
            case AskButtons.Ok:
                Add(T("OK"), Answer.Ok, primary: true, cancel: true);
                break;
            case AskButtons.YesNo:
                Add(T("No"), Answer.No, cancel: true);
                Add(T("Yes"), Answer.Yes, primary: true);
                break;
            case AskButtons.YesNoCancel:
                Add(T("Cancel"), Answer.Cancel, cancel: true);
                Add(T("No"), Answer.No);
                Add(T("Yes"), Answer.Yes, primary: true);
                break;
        }

        var root = new DockPanel();
        DockPanel.SetDock(row, Dock.Bottom);
        root.Children.Add(row);
        root.Children.Add(body);
        win.Content = root;

        await win.ShowDialog(owner);
        // fenêtre fermée sans bouton (Échap, croix) : « Annuler » / « Non »
        return result != Answer.None ? result
             : buttons == AskButtons.YesNoCancel ? Answer.Cancel
             : buttons == AskButtons.YesNo ? Answer.No : Answer.Ok;
    }
}
