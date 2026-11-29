namespace AV1Encod.Services;

public static class ToolLocator
{
    static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>
    /// Dossiers de Homebrew (Apple Silicon puis Intel). Une appli lancée depuis le Finder ne reçoit pas le PATH du
    /// terminal : on les ajoute explicitement.
    /// </summary>
    static readonly string[] MacDirs = ["/opt/homebrew/bin", "/usr/local/bin", "/opt/local/bin"];

    /// <summary>
    /// Cherche un exécutable : dossier de l'appli, PATH, emplacements d'installation courants
    /// (Windows : paquets WinGet ; macOS : Homebrew, ou outils rangés dans le paquet .app).
    /// </summary>
    public static string? Find(string name)
    {
        if (!OperatingSystem.IsWindows()) return FindUnix(name);

        var exe = name + ".exe";
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, exe),
            Path.Combine(AppContext.BaseDirectory, "tools", exe),
        };
        candidates.AddRange(InPath(exe));

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        candidates.AddRange([
            Path.Combine(pf, "HandBrake", exe),
            Path.Combine(pf, "HandBrakeCLI", exe),
            Path.Combine(pf, "ffmpeg", "bin", exe),
            Path.Combine(@"C:\ffmpeg\bin", exe),
            Path.Combine(LocalAppData, "Microsoft", "WinGet", "Links", exe),
        ]);
        if (FirstExisting(candidates) is { } found) return found;

        var winget = Path.Combine(LocalAppData, "Microsoft", "WinGet", "Packages");
        try
        {
            if (Directory.Exists(winget))
                return Directory.EnumerateFiles(winget, exe, SearchOption.AllDirectories).FirstOrDefault();
        }
        catch { }
        return null;
    }

    static string? FindUnix(string name)
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, name),
            Path.Combine(AppContext.BaseDirectory, "tools", name),
        };
        candidates.AddRange(MacDirs.Select(d => Path.Combine(d, name)));
        candidates.AddRange(InPath(name));
        candidates.Add(Path.Combine("/Applications", name));
        return FirstExisting(candidates);
    }

    /// <summary>
    /// winget lui-même : l'alias installé par Windows (App Installer), sinon le PATH. Jamais le dossier de l'appli,
    /// où un « winget.exe » téléchargé par erreur (dossier Téléchargements) serait lancé à sa place.
    /// </summary>
    public static string? FindWinget() => !OperatingSystem.IsWindows() ? null :
        FirstExisting(InPath("winget.exe").Prepend(Path.Combine(LocalAppData, "Microsoft", "WindowsApps", "winget.exe")));

    /// <summary>Homebrew (macOS) : seulement ses emplacements officiels, jamais le dossier de l'appli.</summary>
    public static string? FindBrew() => OperatingSystem.IsWindows() ? null :
        FirstExisting(["/opt/homebrew/bin/brew", "/usr/local/bin/brew", "/home/linuxbrew/.linuxbrew/bin/brew"]);

    /// <summary>
    /// Emplacements du PATH, en ignorant les entrées relatives (« . », « bin ») : elles désigneraient le dossier
    /// courant, qui peut être n'importe lequel.
    /// </summary>
    static IEnumerable<string> InPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Trim().Trim('"'))
            .Where(d => d.Length > 0 && Path.IsPathFullyQualified(d))
            .Select(d => Path.Combine(d, exe));

    static string? FirstExisting(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            try { if (File.Exists(p)) return p; } catch { }
        }
        return null;
    }
}
