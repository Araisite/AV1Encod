namespace AV1Encod.Services;

public static class ToolLocator
{
    static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>Cherche un exécutable : dossier de l'appli, PATH, emplacements d'installation courants, paquets WinGet.</summary>
    public static string? Find(string name)
    {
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

    /// <summary>
    /// winget lui-même : l'alias installé par Windows (App Installer), sinon le PATH. Jamais le dossier de l'appli,
    /// où un « winget.exe » téléchargé par erreur (dossier Téléchargements) serait lancé à sa place.
    /// </summary>
    public static string? FindWinget() =>
        FirstExisting(InPath("winget.exe").Prepend(Path.Combine(LocalAppData, "Microsoft", "WindowsApps", "winget.exe")));

    /// <summary>
    /// Emplacements du PATH, en ignorant les entrées relatives (« . », « bin ») : elles désigneraient le dossier
    /// courant, qui peut être n'importe lequel.
    /// </summary>
    static IEnumerable<string> InPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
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
