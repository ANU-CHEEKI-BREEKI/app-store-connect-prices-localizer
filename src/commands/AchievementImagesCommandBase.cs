public abstract class AchievementImagesCommandBase : GameCenterCommandBase
{
    protected const string DefaultFolderName = "achievement-images";
    protected const string ManifestFileName = "images.csv";

    protected const int RequiredSize = 1024;
    protected const double MinPpi = 72;

    protected override TextField[] Fields => Array.Empty<TextField>();

    protected string ResolveImagesDir()
    {
        var explicitPath = Args.TryGetOption("--dir", "");
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return explicitPath;

        if (!string.IsNullOrWhiteSpace(Config.ConfigDirectory) && Directory.Exists(Config.ConfigDirectory))
            return Path.Combine(Config.ConfigDirectory, DefaultFolderName);

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), DefaultFolderName);
    }

    protected HashSet<string> AchievementFilter => new(ParseList("--achievement"), StringComparer.Ordinal);

    protected List<Achievement> FilterAchievements(List<Achievement> achievements)
    {
        var wanted = AchievementFilter;
        if (wanted.Count == 0)
            return achievements;

        foreach (var id in wanted.Where(w => achievements.All(a => a.VendorIdentifier != w)))
            Console.WriteLine($"Warning: --achievement '{id}' matched no achievement.");

        return achievements.Where(a => wanted.Contains(a.VendorIdentifier)).ToList();
    }
}
