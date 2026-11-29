namespace AV1Encod.Services;

/// <summary>
/// Installe les outils externes (HandBrakeCLI, FFmpeg) sans droits administrateur : avec winget sous Windows,
/// avec Homebrew sous macOS.
/// </summary>
public static class ToolInstaller
{
    /// <param name="WingetId">paquet winget (Windows)</param>
    /// <param name="BrewFormula">formule Homebrew (macOS)</param>
    public sealed record Package(string WingetId, string BrewFormula, string Label, string[] Provides, string ManualUrl);

    public static readonly Package[] Packages =
    [
        new("HandBrake.HandBrake.CLI", "handbrake", "HandBrake CLI", ["HandBrakeCLI"], "https://handbrake.fr/downloads2.php"),
        new("Gyan.FFmpeg", "ffmpeg", "FFmpeg (ffprobe + ffmpeg)", ["ffprobe", "ffmpeg"],
            OperatingSystem.IsWindows() ? "https://www.gyan.dev/ffmpeg/builds/" : "https://ffmpeg.org/download.html#build-mac"),
    ];

    /// <summary>Gestionnaire de paquets utilisable sur ce poste : winget (Windows) ou brew (macOS), null s'il n'y en a pas.</summary>
    public static string? FindPackageManager() => OperatingSystem.IsWindows() ? ToolLocator.FindWinget() : ToolLocator.FindBrew();

    public static string? FindWinget() => ToolLocator.FindWinget();

    /// <summary>Paquets dont au moins un outil est introuvable.</summary>
    public static List<Package> Missing() =>
        Packages.Where(p => p.Provides.Any(t => ToolLocator.Find(t) is null)).ToList();

    /// <returns>true si les outils du paquet sont trouvés après l'installation</returns>
    public static async Task<bool> InstallAsync(Package p, Action<string> onLine, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var winget = FindWinget() ?? throw new InvalidOperationException(T("winget was not found on this PC."));
            await ProcessRunner.RunStreamingAsync(winget,
                ["install", "-e", "--id", p.WingetId, "--accept-source-agreements", "--accept-package-agreements", "--disable-interactivity", "--silent"],
                onLine, onLine, false, ct);
        }
        else
        {
            var brew = ToolLocator.FindBrew() ?? throw new InvalidOperationException(T("Homebrew was not found on this Mac."));
            await ProcessRunner.RunStreamingAsync(brew, ["install", "--formula", p.BrewFormula], onLine, onLine, false, ct);
        }
        // le code de sortie n'est pas fiable (« déjà installé »…) : on vérifie directement
        return p.Provides.All(t => ToolLocator.Find(t) is not null);
    }
}
