using System.Windows;
using System.Windows.Controls;
using AV1Encod.Services;

namespace AV1Encod;

/// <summary>Fenêtre de choix des pistes audio / sous-titres d'un fichier de la file.</summary>
public partial class TrackPickerWindow : Window
{
    readonly TrackGroup _audio, _subs;
    readonly CheckBox _defSubChk;

    public bool AllAudio { get; private set; }
    public bool AllSubs { get; private set; }
    public bool KeepDefaultSub { get; private set; }
    public bool ApplyToAll { get; private set; }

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
            ToolTip = T("E.g. a “forced” subtitle is shown automatically during foreign-language scenes"),
        };
        _audio = new TrackGroup(true, src.AudioTracks, allAudio, null);
        _subs = new TrackGroup(false, src.SubtitleTracks, allSubs, _defSubChk);
        AudioGroup.Content = _audio;
        SubsGroup.Content = _subs;

        ApplyAllChk.Visibility = otherFiles > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyAllChk.IsChecked = otherFiles > 0 && applyToAllByDefault;
        ApplyAllText.Text = T("Also apply to the {0} other file(s) in the queue — tracks matched by language, title and codec (otherwise by position)", otherFiles);
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!_audio.KeepAll && _audio.Rows.Count > 0 && !_audio.Rows.Any(r => r.IsChecked) &&
            MessageBox.Show(this, T("No audio track is checked: the file will have no sound.\n\nContinue?"), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        _audio.Commit();
        _subs.Commit();
        AllAudio = _audio.KeepAll;
        AllSubs = _subs.KeepAll;
        KeepDefaultSub = _defSubChk.IsChecked == true;
        ApplyToAll = ApplyAllChk.IsChecked == true && ApplyAllChk.Visibility == Visibility.Visible;
        DialogResult = true;
    }
}
