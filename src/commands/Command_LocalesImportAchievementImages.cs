using System.Text.Json.Nodes;
using static ImageFile;

public class Command_LocalesImportAchievementImages : AchievementImagesCommandBase
{
    private class LocalImage
    {
        public required string VendorIdentifier { get; init; }
        public required string Path { get; init; }
        public required byte[] Bytes { get; init; }
        public required string Sha256 { get; init; }

        public string UploadName => $"{VendorIdentifier}-{Sha256[..8]}{System.IO.Path.GetExtension(Path).ToLowerInvariant()}";
    }

    private record Planned(Achievement Achievement, LocalImage Image, List<Localization> Targets, int Unchanged);

    private bool _deleteFirst;

    public override string Name => "locales import achievement-images";

    public override string Description
        => "Uploads '<vendor_identifier>.png' from a folder to every language of each Game Center achievement, replacing the image each language has now.";

    public override void PrintHelp()
    {
        Console.WriteLine("locales import achievement-images [--dir <path>] [--achievement <id[,id...]>] [--locales <code[,code...]>] [-n] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription($"Reads the folder 'locales export achievement-images' writes: one '<vendor_identifier>.png' or '.jpg' per achievement. An achievement with no file keeps its images, a file for a vendor identifier the app does not have is skipped with a warning.");
        CommandLinesUtils.PrintDescription($"Checked before anything is sent, and the whole run refused on any failure: png or jpeg with the matching extension, exactly {RequiredSize}x{RequiredSize}, RGB, at least {MinPpi} ppi where the file states it, one file per achievement and no two identical images.");
        CommandLinesUtils.PrintDescription("A file is uploaded as '<vendor_identifier>-<hash>.png', so a language whose image already carries that name and size is skipped: re-running after a partial failure sends only what is missing.");
        CommandLinesUtils.PrintDescription("A language of a live achievement shows its new image right away, with no review. Nothing here creates an achievement version or submits anything.");
        CommandLinesUtils.PrintDescription("After the uploads every touched achievement is read back, and a language that does not show the new image is named.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("--dir <path>", $"Folder to read from. Default is '{DefaultFolderName}' next to config.json, then the Desktop.");
        CommandLinesUtils.PrintOption("--achievement <id[,id...]>", "Only these achievements, a comma separated list of vendor identifiers. Default is every file in the folder.");
        CommandLinesUtils.PrintOption("--locales <code[,code...]>", "Only these languages of each achievement. Default is every language it has.");
        CommandLinesUtils.PrintOption("-n|--dry-run", "Check the files and print every language that would get a new image, without sending a single write request.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    protected override async Task InternalExecuteAsync()
    {
        var dir = ResolveImagesDir();

        try
        {
            if (!Directory.Exists(dir))
            {
                Console.WriteLine($"[ERROR] no folder at {Path.GetFullPath(dir)}");
                Console.WriteLine("        run 'locales export achievement-images' first, or pass --dir <path>");
                return;
            }

            var images = await CollectAsync(dir);
            if (images is null)
                return;

            if (images.Count == 0)
            {
                Console.WriteLine($"no images found in {Path.GetFullPath(dir)}. expected '<vendor_identifier>.png'.");
                return;
            }

            Console.WriteLine($"   -> {images.Count} local image(s), checking: png or jpeg, {RequiredSize}x{RequiredSize}, RGB, at least {MinPpi} ppi, no two alike...");

            if (!Validate(images))
            {
                Console.WriteLine();
                Console.WriteLine("nothing was sent. Fix the files above and run again.");
                return;
            }

            if (DryRun)
                Console.WriteLine("   -> DRY RUN, nothing will be written.");

            var achievements = await GetAchievementsAsync(Verbose);
            if (achievements is null)
                return;

            var byId = achievements.ToDictionary(a => a.VendorIdentifier, StringComparer.Ordinal);

            foreach (var image in images.Where(i => !byId.ContainsKey(i.VendorIdentifier)))
                Console.WriteLine($"Warning: no achievement '{image.VendorIdentifier}', {Path.GetFileName(image.Path)} skipped.");

            var locales = ParseList("--locales");

            var plan = images
                .Where(i => byId.ContainsKey(i.VendorIdentifier))
                .Select(i => PlanFor(byId[i.VendorIdentifier], i, locales))
                .ToList();

            var missing = achievements.Count(a => images.All(i => i.VendorIdentifier != a.VendorIdentifier));

            PrintPlan(plan, missing);

            var work = plan.Where(p => p.Targets.Count > 0).ToList();

            if (work.Count == 0)
            {
                Console.WriteLine();
                Console.WriteLine("every language already has its image. Nothing to send.");
                return;
            }

            if (DryRun)
            {
                Console.WriteLine();
                Console.WriteLine("dry run, nothing was sent.");
                return;
            }

            var updated = new List<string>();
            var failed = new List<string>();

            foreach (var item in work)
            {
                Console.WriteLine($"      {item.Achievement.VendorIdentifier}: {item.Targets.Count} language(s){(AscHttp.HourRemaining is { } left ? $", hourly quota left {left}" : "")}");

                foreach (var target in item.Targets)
                {
                    var key = $"{item.Achievement.VendorIdentifier} [{target.Attributes?.Locale}]";

                    try
                    {
                        await ReplaceImageAsync(item.Achievement, target, item.Image);
                        updated.Add(key);
                    }
                    catch (Exception ex)
                    {
                        PrintApiError($"failed to replace the image of {key}", ex);
                        failed.Add(key);
                    }
                }
            }

            var mismatched = await VerifyAsync(work);

            PrintSummary(updated, new List<string>(), new List<string>(), failed);

            Console.WriteLine();
            Console.WriteLine(mismatched.Count == 0
                ? $"read back: every language of the {work.Count} achievement(s) shows its new image."
                : $"read back: {mismatched.Count} language(s) do not show the new image: {string.Join(", ", mismatched)}");
        }
        catch (Exception ex)
        {
            PrintApiError("failed to import achievement images", ex);
        }
    }

    private async Task<List<LocalImage>?> CollectAsync(string dir)
    {
        var files = Directory.EnumerateFiles(dir)
            .Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        var twice = files
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .ToList();

        foreach (var group in twice)
            Console.WriteLine($"[ERROR] {string.Join(" and ", group.Select(Path.GetFileName))} are two images for one achievement. Keep one.");

        if (twice.Count > 0)
            return null;

        var wanted = AchievementFilter;
        var images = new List<LocalImage>();

        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (wanted.Count > 0 && !wanted.Contains(id))
                continue;

            var bytes = await File.ReadAllBytesAsync(file);
            images.Add(new LocalImage { VendorIdentifier = id, Path = file, Bytes = bytes, Sha256 = Sha256Of(bytes) });
        }

        foreach (var id in wanted.Where(w => images.All(i => i.VendorIdentifier != w)))
            Console.WriteLine($"Warning: --achievement '{id}' has no file in the folder.");

        return images;
    }

    private bool Validate(List<LocalImage> images)
    {
        var valid = true;
        var transparent = new List<string>();

        foreach (var image in images)
        {
            var file = Path.GetFileName(image.Path);
            var extension = Path.GetExtension(image.Path).ToLowerInvariant();
            var info = Inspect(image.Bytes);

            if (info is null)
            {
                Console.WriteLine($"[ERROR] {file} is neither a png nor a jpeg App Store Connect can read.");
                valid = false;
                continue;
            }

            if (IsPng(image.Bytes) != (extension == ".png"))
            {
                Console.WriteLine($"[ERROR] {file} is a {(IsPng(image.Bytes) ? "png" : "jpeg")} with the wrong extension.");
                valid = false;
            }

            if (info.Width != RequiredSize || info.Height != RequiredSize)
            {
                Console.WriteLine($"[ERROR] {file} is {info.Width}x{info.Height}, App Store Connect wants exactly {RequiredSize}x{RequiredSize}.");
                valid = false;
            }

            if (!info.IsRgb)
            {
                Console.WriteLine($"[ERROR] {file} is not an RGB image (grayscale or palette), App Store Connect wants RGB.");
                valid = false;
            }

            if (info.Ppi is { } ppi && ppi < MinPpi - 0.5)
            {
                Console.WriteLine($"[ERROR] {file} is {ppi:0} ppi, App Store Connect wants at least {MinPpi}.");
                valid = false;
            }

            if (info.HasAlpha)
                transparent.Add(file);
        }

        if (transparent.Count > 0)
            Console.WriteLine($"Warning: {transparent.Count} file(s) have transparency. App Store Connect has taken such images before; flatten them if an upload is refused.");

        foreach (var group in images.GroupBy(i => i.Sha256).Where(g => g.Count() > 1))
        {
            Console.WriteLine($"[ERROR] identical images: {string.Join(", ", group.Select(i => Path.GetFileName(i.Path)))}. Every achievement needs its own.");
            valid = false;
        }

        return valid;
    }

    private static Planned PlanFor(Achievement achievement, LocalImage image, List<string> locales)
    {
        var languages = achievement.Localizations
            .Where(l => locales.Count == 0 || locales.Contains(l.Attributes?.Locale ?? "", StringComparer.OrdinalIgnoreCase))
            .ToList();

        var targets = languages.Where(l => !HasImage(achievement, l, image)).ToList();

        return new Planned(achievement, image, targets, languages.Count - targets.Count);
    }

    private static bool HasImage(Achievement achievement, Localization localization, LocalImage image)
    {
        var current = achievement.ImageOf(localization)?["attributes"];

        var state = (string?)current?["assetDeliveryState"]?["state"];

        return string.Equals((string?)current?["fileName"], image.UploadName, StringComparison.Ordinal)
            && (long?)current?["fileSize"] == image.Bytes.Length
            && state is not ("AWAITING_UPLOAD" or "FAILED");
    }

    private void PrintPlan(List<Planned> plan, int missing)
    {
        Console.WriteLine();
        Console.WriteLine("plan:");

        foreach (var item in plan)
        {
            var current = item.Targets
                .Select(t => (string?)item.Achievement.ImageOf(t)?["attributes"]?["fileName"] ?? "(none)")
                .Distinct()
                .ToList();

            var note = item.Targets.Count == 0
                ? $"{item.Unchanged} language(s), all up to date"
                : $"{item.Targets.Count} language(s) to replace, {item.Unchanged} up to date, now: {string.Join(", ", current.Take(3))}{(current.Count > 3 ? ", ..." : "")}";

            Console.WriteLine($"        {item.Achievement.VendorIdentifier,-22} {item.Image.Bytes.Length / 1024,5} KB  {item.Achievement.ReferenceName,-32} {note}");

            if (Verbose)
            {
                foreach (var target in item.Targets)
                    Console.WriteLine($"           {target.Attributes?.Locale,-10} {(string?)item.Achievement.ImageOf(target)?["attributes"]?["fileName"] ?? "(none)"} -> {item.Image.UploadName}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{plan.Sum(p => p.Targets.Count)} language(s) of {plan.Count(p => p.Targets.Count > 0)} achievement(s) to replace, {plan.Sum(p => p.Unchanged)} already up to date.");

        if (missing > 0)
            Console.WriteLine($"{missing} achievement(s) have no local file and keep their images.");
    }

    private async Task ReplaceImageAsync(Achievement achievement, Localization target, LocalImage image)
    {
        var existingId = (string?)achievement.ImageOf(target)?["id"];

        if (existingId is not null && _deleteFirst)
            await Http.DeleteAsync($"/v1/gameCenterAchievementImages/{existingId}");

        try
        {
            await CopyImageAsync(achievement, target, image.Bytes, image.UploadName, Verbose);
        }
        // a language holds one image, and creating a second answers 409; the old one has to go first,
        // and once that is known the rest of the run deletes first instead of paying for the refusal
        catch (AscApiException ex) when (ex.StatusCode == 409 && existingId is not null && !_deleteFirst)
        {
            _deleteFirst = true;

            if (Verbose)
                Console.WriteLine($"         409 on create, the existing image goes first: {ex.FirstErrorDetail}");

            await Http.DeleteAsync($"/v1/gameCenterAchievementImages/{existingId}");
            await CopyImageAsync(achievement, target, image.Bytes, image.UploadName, Verbose);
        }
    }

    private async Task<List<string>> VerifyAsync(List<Planned> work)
    {
        Console.WriteLine();
        Console.WriteLine("   -> Reading the achievements back...");

        var mismatched = new List<string>();

        foreach (var item in work)
        {
            await LoadLocalizationsAsync(item.Achievement, false);

            foreach (var localization in item.Achievement.Localizations.Where(l => item.Targets.Any(t => t.Id == l.Id)))
            {
                if (HasImage(item.Achievement, localization, item.Image))
                    continue;

                var image = item.Achievement.ImageOf(localization)?["attributes"];
                var state = (string?)image?["assetDeliveryState"]?["state"];
                mismatched.Add($"{item.Achievement.VendorIdentifier} [{localization.Attributes?.Locale}] ({(string?)image?["fileName"] ?? "no image"}{(state is null ? "" : ", " + state)})");
            }
        }

        return mismatched;
    }
}
