using static ImageFile;

public class Command_LocalesExportAchievementImages : AchievementImagesCommandBase
{
    public override string Name => "locales export achievement-images";

    public override string Description
        => "Downloads the image of every Game Center achievement into one folder, '<vendor_identifier>.png' each, ready to be redrawn and imported back.";

    public override void PrintHelp()
    {
        Console.WriteLine("locales export achievement-images [--dir <path>] [--from <locale>] [--achievement <id[,id...]>] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("Every achievement language has its own image. The export takes the one of 'DefaultLocale' (or --from), falling back to whichever language has an image, and writes a 'images.csv' next to the files: which language it came from, how many languages the achievement has and how many of them carry an image.");
        CommandLinesUtils.PrintDescription("App Store Connect never hands back the uploaded file. The image service is asked for the asset's own size as png, so the pixels are what is online; the bytes are a re-encode.");
        CommandLinesUtils.PrintDescription("Read only towards App Store Connect. An existing '<vendor_identifier>.png' in the folder is overwritten.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("--dir <path>", $"Folder to write into. Default is '{DefaultFolderName}' next to config.json, then the Desktop.");
        CommandLinesUtils.PrintOption("--from <locale>", "Take the image of this language instead of 'DefaultLocale'.");
        CommandLinesUtils.PrintOption("--achievement <id[,id...]>", "Only these achievements, a comma separated list of vendor identifiers.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    protected override async Task InternalExecuteAsync()
    {
        var from = Args.TryGetOption("--from", "");
        var dir = ResolveImagesDir();

        try
        {
            if (File.Exists(dir))
            {
                Console.WriteLine($"[ERROR] '{dir}' is a file, not a folder to write the images into.");
                return;
            }

            var achievements = await GetAchievementsAsync(Verbose);
            if (achievements is null)
                return;

            achievements = FilterAchievements(achievements);

            if (achievements.Count == 0)
            {
                Console.WriteLine("   -> no achievements to export.");
                return;
            }

            Directory.CreateDirectory(dir);
            Console.WriteLine($"   -> Downloading into {Path.GetFullPath(dir)}...");

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };

            var rows = new List<List<string>>();
            var failed = new List<string>();

            foreach (var achievement in achievements)
            {
                var source = string.IsNullOrWhiteSpace(from) ? FindImageSource(achievement) : achievement.Find(from);
                var image = source is null ? null : achievement.ImageOf(source);
                var withImage = achievement.Localizations.Count(l => achievement.ImageOf(l) is not null);

                if (image is null)
                {
                    Console.WriteLine($"      [SKIP] {achievement.VendorIdentifier} has no image to download.");
                    failed.Add($"{achievement.VendorIdentifier} (no image)");
                    continue;
                }

                try
                {
                    var downloaded = await DownloadImageAsync(http, image);

                    if (downloaded is null)
                    {
                        Console.WriteLine($"      [SKIP] {achievement.VendorIdentifier}: the image is not downloadable yet.");
                        failed.Add($"{achievement.VendorIdentifier} (not ready)");
                        continue;
                    }

                    var file = achievement.VendorIdentifier + ".png";
                    await File.WriteAllBytesAsync(Path.Combine(dir, file), downloaded.Value.Bytes);

                    var info = Inspect(downloaded.Value.Bytes);

                    rows.Add(new List<string>
                    {
                        achievement.VendorIdentifier,
                        achievement.ReferenceName,
                        source!.Attributes?.Locale ?? "",
                        file,
                        downloaded.Value.FileName,
                        achievement.Localizations.Count.ToString(),
                        withImage.ToString(),
                        Sha256Of(downloaded.Value.Bytes),
                    });

                    if (Verbose)
                        Console.WriteLine($"      {achievement.VendorIdentifier,-24} {info?.Width}x{info?.Height} {downloaded.Value.Bytes.Length / 1024,5} KB  {withImage}/{achievement.Localizations.Count} language(s) with an image  {achievement.ReferenceName}");
                }
                catch (Exception ex)
                {
                    PrintApiError($"failed to download the image of {achievement.VendorIdentifier}", ex);
                    failed.Add(achievement.VendorIdentifier);
                }
            }

            await CommandLinesUtils.SaveCsv(
                Path.Combine(dir, ManifestFileName),
                new List<string> { "VendorIdentifier", "ReferenceName", "Locale", "File", "UploadedFileName", "Languages", "LanguagesWithImage", "FileSha256" },
                rows
            );

            Console.WriteLine();
            Console.WriteLine($"written:  {Path.GetFullPath(dir)}");
            Console.WriteLine($"{rows.Count} of {achievements.Count} image(s).");

            var incomplete = achievements.Where(a => a.Localizations.Any(l => a.ImageOf(l) is null)).ToList();
            if (incomplete.Count > 0)
                Console.WriteLine($"{incomplete.Count} achievement(s) have a language without an image: {string.Join(", ", incomplete.Select(a => a.VendorIdentifier))}");

            if (failed.Count > 0)
                Console.WriteLine($"not exported: {string.Join(", ", failed)}");
        }
        catch (Exception ex)
        {
            PrintApiError("failed to export achievement images", ex);
        }
    }
}
