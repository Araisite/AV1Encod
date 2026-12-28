using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;

namespace AV1Encod;

/// <summary>Fenêtre de choix des pistes audio / sous-titres d'un fichier de la file (modèles : Models/TrackPicker.cs).</summary>
public partial class TrackPickerWindow : Window
{
    readonly TrackGroup _audio = null!, _subs = null!;
    readonly CheckBox _defSubChk = null!;

    public bool AllAudio { get; private set; }
    public bool AllSubs { get; private set; }
    public bool KeepDefaultSub { get; private set; }
    public bool ApplyToAll { get; private set; }

    public TrackPickerWindow() => InitializeComponent(); // concepteur visuel

    /// <param name="applyToAllByDefault">case « appliquer aussi aux autres » cochée d'office (épisodes d'une même série)</param>
    public TrackPickerWindow(QueueItem item, bool allAudio, bool allSubs, bool keepDefaultSub, int otherFiles, bool applyToAllByDefault)
    {
        InitializeComponent();
        var src = item.Source!;
        FileText.Text = $"{item.FileName}   ·   {src.Summary}";

        _defSubChk = new CheckBox
        {
            Content = T("Keep the source’s “default” subtitle as the default track"),
            IsChecked = keepDefaultSub,
            Margin = new Thickness(0, 10, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(_defSubChk, T("E.g. a “forced” subtitle is shown automatically during foreign-language scenes"));
        _audio = new TrackGroup(true, src.AudioTracks, allAudio, null);
        _subs = new TrackGroup(false, src.SubtitleTracks, allSubs, _defSubChk);
        AudioGroup.Content = _audio;
        SubsGroup.Content = _subs;

        ApplyAllChk.IsVisible = otherFiles > 0;
        ApplyAllChk.IsChecked = otherFiles > 0 && applyToAllByDefault;
        ApplyAllText.Text = T("Also apply to the {0} other file(s) in the queue — tracks matched by language, title and codec (otherwise by position)", otherFiles);
    }

    async void Ok_Click(object? sender, RoutedEventArgs e)
    {
        if (!_audio.KeepAll && _audio.Rows.Count > 0 && !_audio.Rows.Any(r => r.IsChecked) &&
            await Dialog.ShowAsync(this, T("No audio track is checked: the file will have no sound.\n\nContinue?"), Title,
                AskButtons.YesNo, AskIcon.Warning) != Answer.Yes)
            return;
        _audio.Commit();
        _subs.Commit();
        AllAudio = _audio.KeepAll;
        AllSubs = _subs.KeepAll;
        KeepDefaultSub = _defSubChk.IsChecked == true;
        ApplyToAll = ApplyAllChk.IsChecked == true && ApplyAllChk.IsVisible;
        Close(true);
    }

    void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
}
