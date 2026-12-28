using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
#if AVALONIA
using Brush = Avalonia.Media.IBrush;
#else
using System.Windows.Media;
#endif
using AV1Encod.Services;

namespace AV1Encod;

public enum QueueStatus { Pending, Analyzing, Ready, Warning, Error, Skipped, Encoding, Done, Failed, Cancelled }

/// <summary>Un fichier de la file d'attente (un film, ou un épisode de série).</summary>
public sealed class QueueItem : INotifyPropertyChanged
{
    public QueueItem(string path)
    {
        SourcePath = path;
        FileName = Path.GetFileName(path);
        try { Size = new FileInfo(path).Length; } catch { }
    }

    public string SourcePath { get; }
    public string FileName { get; }
    public long Size { get; }
    public string SizeText => Fmt.Size(Size);

    /// <summary>Rapport d'analyse puis de vérification de ce fichier.</summary>
    public ObservableCollection<ReportItem> Report { get; } = [];

    /// <summary>true tant que l'utilisateur n'a pas choisi lui-même la destination.</summary>
    public bool DestAuto { get; set; } = true;
    public string? LogPath { get; set; }
    /// <summary>Infos TVmaze de la série (si la recherche en ligne est activée).</summary>
    public SeriesMeta? Online { get; set; }

    EncodeSettings _settings = new();
    /// <summary>Réglages d'encodage propres à ce fichier.</summary>
    public EncodeSettings Settings
    {
        get => _settings;
        set { Set(ref _settings, value); Notify(nameof(SettingsText)); Notify(nameof(SettingsDetails)); }
    }
    public string SettingsText => Settings.Summary;
    public string SettingsDetails => Settings.Details;

    string _dest = "";
    public string DestPath { get => _dest; set => Set(ref _dest, value); }

    SourceInfo? _source;
    public SourceInfo? Source
    {
        get => _source;
        set { Set(ref _source, value); Notify(nameof(DurationText)); Notify(nameof(Summary)); }
    }
    public string DurationText => Source is { Duration: > 0 } s ? Fmt.Dur(s.Duration) : "";
    public string Summary => Source?.Summary ?? "";

    QueueStatus _status;
    public QueueStatus Status { get => _status; private set { Set(ref _status, value); Notify(nameof(StatusBrush)); } }

    string _statusText = T("Waiting");
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    public void SetStatus(QueueStatus status, string text)
    {
        Status = status;
        StatusText = text;
    }

    public Brush StatusBrush => Status switch
    {
        QueueStatus.Ready or QueueStatus.Done => Palette.Green,
        QueueStatus.Warning => Palette.Orange,
        QueueStatus.Error or QueueStatus.Failed => Palette.Red,
        QueueStatus.Encoding or QueueStatus.Analyzing => Palette.Blue,
        _ => Palette.Gray,
    };

    /// <summary>Encodable : analysé sans erreur bloquante et pas encore traité.</summary>
    public bool IsRunnable => Status is QueueStatus.Ready or QueueStatus.Warning;

    double _progress;
    public double Progress { get => _progress; set => Set(ref _progress, value); }

    string _result = "";
    public string Result { get => _result; set => Set(ref _result, value); }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Notify(name!);
    }
}
