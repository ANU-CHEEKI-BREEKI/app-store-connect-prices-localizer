using System.Text.Json.Nodes;

public class Command_ImportHeader : HeadersCommandBase
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProcessingLimit = TimeSpan.FromMinutes(30);

    private static readonly string[] BlockedStates = { "FAILED", "REJECTED", "ARCHIVED" };
    private static readonly string[] PosterEditableStates = { "AWAITING_UPLOAD", "UPLOAD_COMPLETE", "COMPLETE", "PREPARE_FOR_SUBMISSION" };

    public override string Name => "import-header";
    public override string Description => "Uploads a video or an image into the app's asset library and places it as the product page header (the wide one on top of the page, iOS 27) in the primary language of the editable version; the other languages show that one by themselves.";

    private bool _isWriting;

    private record LocalHeader(string FileName, byte[] Bytes, bool IsVideo, string? TimeCode, string? ReferenceName);

    private record Job(string Locale, string LocalizationId, string Group, List<HeaderPlacement> Old);

    public override void PrintHelp()
    {
        Console.WriteLine("import-header <path-to-file> [--poster <seconds|HH:MM:SS:FF>] [--locales <a,b,c>] [--replace] [--name <reference name>] [--version <x.y.z>] [-n] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("The file is checked against Apple's current requirements before anything is sent; 'list-headers' prints them. Size, length, frame rate and tracks of a video are read with ffprobe (part of ffmpeg). Without it only the file type and the file size are checked, and the command says so.");
        CommandLinesUtils.PrintDescription("Running it again continues where it stopped: a file with the same name and size that is already in the library is used, not uploaded twice, and a language that already shows it is left alone.");
        CommandLinesUtils.PrintDescription("A language that shows another header keeps it unless '--replace' is given. The old header is taken off only after Apple has processed the new one, and stays in the library.");
        CommandLinesUtils.PrintDescription("Nothing is submitted. The header goes to review together with the version it is placed on.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("<path-to-file>", "The video or the image to upload.");
        CommandLinesUtils.PrintOption("--file <path>", "Same as the positional path argument.");
        CommandLinesUtils.PrintOption("--poster <time>", "The frame shown while the video does not play: seconds (6.72) or a timecode (00:00:06:43, the last part counts frames). Default is the one Apple picks. It belongs to the video, so it is the same in every language.");
        CommandLinesUtils.PrintOption("--locales <a,b,c>", "These languages, comma separated, or 'all'. Only for a header that differs by language: default is the primary language, and every language without a header of its own shows that one.");
        CommandLinesUtils.PrintOption("--replace", "Take off the header a language shows now and put this one in its place.");
        CommandLinesUtils.PrintOption("--name <reference name>", "The name in the asset library, seen only in App Store Connect. Default is the file name.");
        CommandLinesUtils.PrintOption("--version <x.y.z>", "Place it on this exact app store version instead of the editable one.");
        CommandLinesUtils.PrintOption("-n", "Dry run: check everything and print every request that would be sent, without writing.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    protected override async Task InternalExecuteAsync()
    {
        var dryRun = Args.HasFlag("-n") || Args.HasFlag("--dry-run");

        try
        {
            if (!HasAppId())
                return;

            Console.WriteLine("   -> Importing the product page header...");

            var path = Args.TryGetOption("--file", GetPositionalPath());
            if (!File.Exists(path))
            {
                Console.WriteLine(string.IsNullOrWhiteSpace(path)
                    ? "[ERROR] no file. pass it as the first argument or with --file."
                    : $"[ERROR] file '{Path.GetFullPath(path)}' does not exist.");
                return;
            }

            var rules = await GetRulesAsync();

            var header = await CheckFileAsync(path, rules);
            if (header is null)
            {
                PrintRules(rules);
                return;
            }

            var target = await ResolveTargetAsync(requireEditable: true, Args.HasFlag("-v"));
            if (target is null)
                return;

            if (!IsEditable(target.Version))
            {
                Console.WriteLine($"[ERROR] version {target.VersionString} can not be edited any more, so it takes no new header.");
                return;
            }

            var locales = await PickLocalesAsync(target);
            if (locales.Count == 0)
            {
                Console.WriteLine("[ERROR] nothing was sent, fix --locales.");
                return;
            }

            var libraryId = await GetLibraryIdAsync();
            var assets = await GetAssetsAsync(libraryId, rules);
            var placements = await GetPlacementsAsync(locales.Select(l => target.FindVersionLocalization(l)!).ToList());

            var same = assets
                .Where(a => a.IsVideo == header.IsVideo && a.FileSize == header.Bytes.Length
                    && (a.FileName == header.FileName || a.Name == (header.ReferenceName ?? header.FileName)))
                .ToList();

            var existing = same
                .Where(a => !BlockedStates.Contains(a.State))
                .OrderByDescending(a => placements.Any(p => p.Asset?.Id == a.Id))
                .ThenByDescending(a => a.IsProcessed)
                .ThenByDescending(a => a.State == "UPLOAD_COMPLETE")
                .FirstOrDefault();

            if (existing is null && same.FirstOrDefault() is { } blocked)
            {
                Console.WriteLine($"[ERROR] this very file is already in the asset library as {blocked.State} ({blocked.Id}): {blocked.Problems}.");
                Console.WriteLine("        fix the file, or delete it from the asset library in App Store Connect to upload it once more.");
                return;
            }

            var changesPoster = existing is not null && NeedsPoster(existing, header);
            if (changesPoster && !PosterEditableStates.Contains(existing!.State))
            {
                Console.WriteLine($"[ERROR] this video is already {existing.State} with the poster {existing.TimeCode}, and a poster is shared by every page that shows the video.");
                Console.WriteLine("        run without --poster to keep it, or upload a file with another name.");
                return;
            }

            var jobs = BuildJobs(target, locales, rules, placements, existing);
            var todo = PrintPlan(header, existing, changesPoster, jobs);

            if (todo.Count == 0 && !changesPoster)
            {
                Console.WriteLine();
                Console.WriteLine("nothing to do, nothing was sent.");
                return;
            }

            if (existing is null)
                header = await WithFreeNameAsync(header, libraryId);

            if (dryRun)
            {
                PrintRequests(header, libraryId, rules, existing, changesPoster, todo);
                Console.WriteLine();
                Console.WriteLine("dry run, nothing was written. Re-run without -n to apply.");
                return;
            }

            _isWriting = true;
            await ApplyAsync(header, libraryId, rules, existing, changesPoster, todo);
        }
        catch (Exception ex)
        {
            PrintHeaderError("failed to import the header", ex);
            if (_isWriting && ex is not InvalidOperationException)
                Console.WriteLine("        once the reason is gone run the same command again, it continues where it stopped.");
        }
    }

    private async Task<List<string>> PickLocalesAsync(MetadataTarget target)
    {
        var requested = ParseList("--locales").Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (requested is ["all"])
            return target.VersionLocalizations.Select(l => (string?)l["attributes"]?["locale"] ?? "").Where(l => l.Length > 0).Order().ToList();

        if (requested.Count > 0)
        {
            var found = FilterLocales(target);
            return found.Count == requested.Count ? found.ToList() : [];
        }

        var primary = await GetPrimaryLocaleAsync();
        if (target.FindVersionLocalization(primary) is null)
        {
            Console.WriteLine($"[ERROR] version {target.VersionString} has no page in the primary language {primary}.");
            return [];
        }

        Console.WriteLine($"   -> only {primary}, the primary language: the others show its header");
        return [primary];
    }

    private async Task<LocalHeader?> CheckFileAsync(string path, HeaderRules rules)
    {
        var fileName = Path.GetFileName(path);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var poster = Args.TryGetOption("--poster", "");
        var errors = new List<string>();

        var specs = rules.Specs.Where(s => s.Extensions.Contains(extension)).ToList();
        if (specs.Count == 0)
        {
            Console.WriteLine($"[ERROR] {fileName}: a header can not be a '{extension}' file.");
            return null;
        }

        var size = new FileInfo(path).Length;
        var largest = specs.Max(s => s.MaxFileSize);
        if (size == 0 || size > largest)
        {
            Console.WriteLine($"[ERROR] {fileName}: the file is {Megabytes(size)}, allowed is up to {Megabytes(largest)}.");
            return null;
        }

        var isVideo = specs[0].IsVideo;
        var bytes = await File.ReadAllBytesAsync(path);
        string? timeCode = null;

        if (isVideo)
        {
            VideoFile.VideoInfo? info;
            try
            {
                info = await VideoFile.ProbeAsync(path);
            }
            catch (InvalidOperationException ex)
            {
                Console.WriteLine($"[ERROR] {fileName}: {ex.Message}");
                return null;
            }

            if (info is null)
            {
                Console.WriteLine("[WARN] ffprobe is not installed: the size, length, frame rate and tracks of the video were NOT checked, apple will do it after the upload.");
                if (!VideoFile.LooksLikeMovie(bytes))
                    errors.Add("the content is not an mp4 / mov video.");
            }
            else
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"   -> {fileName}: {info.Width}x{info.Height}, {info.Fps:0.###} fps, {VideoFile.Seconds(info.Duration)} s, {info.Codec}, {(info.HasAudio ? "with audio" : "no audio")}, {Megabytes(size)}"));
                errors.AddRange(Closest(specs.Select(s => VideoProblems(s, info))));
                WarnAboutVideo(info);
            }

            if (poster.Length > 0 && errors.Count == 0)
            {
                timeCode = VideoFile.ReadTimeCode(poster, info, out var error);
                if (error is not null)
                    errors.Add(error);
            }
            else if (Args.HasFlag("--poster") && poster.Length == 0)
                errors.Add("--poster needs a value.");
        }
        else
        {
            var info = ImageFile.Inspect(bytes);

            if (info is null)
                errors.Add("the content is neither a png nor a jpeg image.");
            else
            {
                Console.WriteLine($"   -> {fileName}: {info.Width}x{info.Height}, {(info.HasAlpha ? "with" : "no")} transparency, {Megabytes(size)}");

                if (ImageFile.IsPng(bytes) != (extension == ".png"))
                    errors.Add($"the content is not what the extension '{extension}' says.");

                errors.AddRange(Closest(specs.Select(s => ImageProblems(s, info))));
            }

            if (Args.HasFlag("--poster"))
                errors.Add("--poster is only for a video.");
        }

        foreach (var error in errors)
            Console.WriteLine($"[ERROR] {fileName}: {error}");

        var name = Args.TryGetOption("--name", "");

        return errors.Count > 0
            ? null
            : new LocalHeader(fileName, bytes, isVideo, timeCode, string.IsNullOrWhiteSpace(name) ? null : name);
    }

    private static List<string> Closest(IEnumerable<List<string>> problemsBySpec)
        => problemsBySpec.MinBy(p => p.Count) ?? new();

    private static List<string> VideoProblems(HeaderSpec spec, VideoFile.VideoInfo info)
    {
        var problems = new List<string>();

        if (!spec.AcceptsSize(info.Width, info.Height))
            problems.Add($"the video is {info.Width}x{info.Height}, allowed is {spec.Size}.");

        if (!spec.FrameRates.Any(r => info.Fps >= r.Min - 0.005m && info.Fps <= r.Max + 0.005m))
            problems.Add(FormattableString.Invariant($"the video has {info.Fps:0.###} frames per second, allowed is {spec.Rates}."));

        if (info.Duration < spec.Duration.Min || info.Duration > spec.Duration.Max)
            problems.Add($"the video is {VideoFile.Seconds(info.Duration)} s long, allowed is {VideoFile.Seconds(spec.Duration.Min)}-{VideoFile.Seconds(spec.Duration.Max)} s.");

        if (spec.AudioRequired && !info.HasAudio)
            problems.Add("the video has no audio track, and one is required.");

        if (info.VideoTracks > 1)
            problems.Add($"the file has {info.VideoTracks} video tracks, expected one.");

        if (info.IsRotated)
            problems.Add("the video carries a rotation flag, render it upright.");

        if (!info.HasSquarePixels)
            problems.Add("the pixels of the video are not square.");

        return problems;
    }

    private static List<string> ImageProblems(HeaderSpec spec, ImageFile.ImageInfo info)
    {
        var problems = new List<string>();

        if (!spec.AcceptsSize(info.Width, info.Height))
            problems.Add($"the image is {info.Width}x{info.Height}, allowed is {spec.Size}.");

        if (info.HasAlpha && !spec.AlphaAllowed)
            problems.Add("the image has transparency (an alpha channel), and a header must not.");

        return problems;
    }

    private static void WarnAboutVideo(VideoFile.VideoInfo info)
    {
        if (info.Codec is not ("h264" or "hevc" or "prores"))
            Console.WriteLine($"[WARN] the codec is {info.Codec}; h264 is the safe choice.");

        if (!info.IsConstantRate)
            Console.WriteLine("[WARN] the frame rate does not look constant, apple may refuse the video.");
    }

    private static bool NeedsPoster(LibraryAsset asset, LocalHeader header)
        => header.TimeCode is not null && (asset.TimeCode != header.TimeCode || asset.PosterState == "FAILED");

    private static List<Job> BuildJobs(MetadataTarget target, List<string> locales, HeaderRules rules, List<HeaderPlacement> placements, LibraryAsset? existing)
    {
        var groups = existing?.SpecId is { } specId
            ? rules.Groups.Where(g => g.SpecIds.Contains(specId))
            : rules.Groups;

        return groups
            .SelectMany(group => locales.Select(locale => new Job(
                locale,
                (string?)target.FindVersionLocalization(locale)?["id"] ?? "",
                group.Id,
                placements.Where(p => p.Locale == locale && p.Group == group.Id).ToList()
            )))
            .ToList();
    }

    private List<Job> PrintPlan(LocalHeader header, LibraryAsset? existing, bool changesPoster, List<Job> jobs)
    {
        var replace = Args.HasFlag("--replace");
        var todo = new List<Job>();

        Console.WriteLine();
        Console.WriteLine("plan:");
        Console.WriteLine();

        Console.WriteLine(existing is null
            ? $"   [UPLOAD] {header.FileName}, {Megabytes(header.Bytes.Length)}"
            : $"   [REUSE]  {existing.Name}: this name and size is in the library since {existing.CreatedDate?[..10]}, {existing.State} ({existing.Id})");

        if (header.IsVideo && existing is null)
            Console.WriteLine($"   [POSTER] {header.TimeCode ?? "the frame apple picks"}");
        else if (changesPoster)
            Console.WriteLine($"   [POSTER] {existing!.TimeCode ?? "-"} -> {header.TimeCode}, on every page that shows this video");

        foreach (var job in jobs)
        {
            if (job.Old.Any(p => existing is not null && p.Asset?.Id == existing.Id))
                Console.WriteLine($"   [SAME]   {job.Locale,-12} shows it already, {job.Old[0].State}");
            else if (job.Old.Count == 0)
            {
                Console.WriteLine($"   [PLACE]  {job.Locale,-12} {job.Group}");
                todo.Add(job);
            }
            else if (replace)
            {
                Console.WriteLine($"   [SWAP]   {job.Locale,-12} instead of {OldNames(job)}");
                todo.Add(job);
            }
            else
                Console.WriteLine($"   [KEEP]   {job.Locale,-12} shows {OldNames(job)}, pass --replace to swap it");
        }

        return todo;
    }

    private static string OldNames(Job job)
        => string.Join(", ", job.Old.Select(p => p.Asset?.Name ?? p.Id));

    private async Task<LocalHeader> WithFreeNameAsync(LocalHeader header, string libraryId)
    {
        var name = header.ReferenceName ?? header.FileName;

        for (var number = 1; ; number++)
        {
            var candidate = number == 1 ? name : $"{name} ({number})";
            var query = $"?filter[referenceName]={Uri.EscapeDataString(candidate)}&limit=1";

            var videos = await Http.GetAsync($"/v1/appAssetLibraries/{libraryId}/videos{query}");
            var images = await Http.GetAsync($"/v1/appAssetLibraries/{libraryId}/images{query}");

            if (!Items(videos["data"]).Any() && !Items(images["data"]).Any())
                return header with { ReferenceName = candidate };
        }
    }

    private static JsonObject ReserveBody(LocalHeader header, string libraryId, string category)
    {
        var attributes = new JsonObject
        {
            ["fileName"] = header.FileName,
            ["fileSize"] = header.Bytes.Length,
            ["category"] = category,
            ["referenceName"] = header.ReferenceName,
        };

        if (header.TimeCode is not null)
            attributes["previewFrameTimeCode"] = header.TimeCode;

        return AscHttp.Body(
            AssetType(header.IsVideo),
            new JsonObject { ["assetLibrary"] = AscHttp.Link("appAssetLibraries", libraryId) },
            attributes
        );
    }

    private static JsonObject CommitBody(bool isVideo, string assetId)
        => AscHttp.BodyWithAttributes(AssetType(isVideo), assetId, new JsonObject { ["uploaded"] = true });

    private static JsonObject PosterBody(string assetId, string timeCode)
        => AscHttp.BodyWithAttributes(AssetType(true), assetId, new JsonObject { ["previewFrameTimeCode"] = timeCode });

    private static JsonObject PlacementBody(bool isVideo, string assetId, string localizationId, string group)
        => AscHttp.Body(
            "appAssetLibraryPlacements",
            new JsonObject
            {
                [isVideo ? "video" : "image"] = AscHttp.Link(AssetType(isVideo), assetId),
                ["appStoreVersionLocalization"] = AscHttp.Link("appStoreVersionLocalizations", localizationId),
            },
            new JsonObject { ["placementType"] = PlacementType, ["placementGroup"] = group }
        );

    private static void PrintRequests(LocalHeader header, string libraryId, HeaderRules rules, LibraryAsset? existing, bool changesPoster, List<Job> todo)
    {
        var path = $"/v1/{AssetType(header.IsVideo)}";
        var id = existing?.Id ?? "<new id>";

        Console.WriteLine();
        Console.WriteLine("requests a real run would send, in this order:");
        Console.WriteLine();

        if (existing is null)
            PrintRequest("POST", path, ReserveBody(header, libraryId, rules.Category));

        if (existing is null or { State: "AWAITING_UPLOAD" })
        {
            Console.WriteLine($"   PUT    the {header.Bytes.Length} bytes of the file, to the urls apple answers with");
            PrintRequest("PATCH", $"{path}/{id}", CommitBody(header.IsVideo, id));
        }

        if (existing is not { IsProcessed: true })
            Console.WriteLine($"   GET    {path}/{id} until apple has processed it; if that fails, nothing below is sent");

        if (changesPoster)
            PrintRequest("PATCH", $"{path}/{id}", PosterBody(id, header.TimeCode!));

        foreach (var job in todo)
        {
            foreach (var old in job.Old)
                PrintRequest("DELETE", $"/v1/appAssetLibraryPlacements/{old.Id}", null);

            PrintRequest("POST", "/v1/appAssetLibraryPlacements", PlacementBody(header.IsVideo, id, job.LocalizationId, job.Group));
        }
    }

    private static void PrintRequest(string method, string path, JsonObject? body)
        => Console.WriteLine($"   {method,-6} {path} {body?.ToJsonString(Readable)}".TrimEnd());

    private static readonly System.Text.Json.JsonSerializerOptions Readable = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private async Task ApplyAsync(LocalHeader header, string libraryId, HeaderRules rules, LibraryAsset? existing, bool changesPoster, List<Job> todo)
    {
        Console.WriteLine();

        var asset = existing switch
        {
            null => await UploadNewAsync(header, libraryId, rules),
            { State: "AWAITING_UPLOAD" } => await ResumeAsync(existing, header, libraryId, rules),
            _ => existing,
        };

        asset = await WaitUntilProcessedAsync(asset, needsPoster: !changesPoster);

        if (changesPoster)
        {
            await Http.PatchAsync($"/v1/{asset.Type}/{asset.Id}", PosterBody(asset.Id, header.TimeCode!));
            Console.WriteLine($"   -> poster {header.TimeCode} requested");
            await Task.Delay(PollInterval);
            asset = await WaitUntilProcessedAsync(asset, needsPoster: true);
        }

        if (header.TimeCode is not null && asset.TimeCode != header.TimeCode)
            Console.WriteLine($"[WARN] asked for the poster {header.TimeCode}, apple kept {asset.TimeCode}.");

        if (asset.PictureUrl is { } url)
            Console.WriteLine($"   -> {(asset.IsVideo ? "the poster apple made" : "the image")}: {url}");

        if (!rules.Groups.Any(g => asset.SpecId is not null && g.SpecIds.Contains(asset.SpecId)))
            throw new InvalidOperationException($"apple took the file ({asset.Id}) but not as a product page header, it matched the specification '{asset.SpecId}'.");

        var placed = 0;
        foreach (var job in todo)
        {
            await PlaceAsync(asset, job);
            placed++;
        }

        Console.WriteLine();
        Console.WriteLine("summary:");
        Console.WriteLine($"   asset:     {asset.Name} ({asset.Id}), {asset.State}");
        Console.WriteLine($"   placed in: {placed} languages");
        Console.WriteLine();
        Console.WriteLine("   not submitted: the header goes to review together with its version. 'list-headers' shows the state.");
    }

    private async Task<LibraryAsset> UploadNewAsync(LocalHeader header, string libraryId, HeaderRules rules)
    {
        var created = await Http.PostAsync($"/v1/{AssetType(header.IsVideo)}", ReserveBody(header, libraryId, rules.Category));

        var asset = new LibraryAsset(created["data"] ?? new JsonObject(), header.IsVideo);
        if (asset.Id.Length == 0)
            throw new InvalidOperationException("App Store Connect did not return an id for the new asset.");

        Console.WriteLine($"   -> reserved {asset.Id}");

        return await SendFileAsync(asset, header);
    }

    private async Task<LibraryAsset> ResumeAsync(LibraryAsset asset, LocalHeader header, string libraryId, HeaderRules rules)
    {
        try
        {
            Console.WriteLine($"   -> finishing the interrupted upload {asset.Id}");
            return await SendFileAsync(await ReadAssetAsync(asset), header);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            Console.WriteLine($"[WARN] the interrupted upload {asset.Id} can not be finished ({ex.Message}), starting a new one.");
            Console.WriteLine("       the unfinished one stays in the asset library, delete it there.");
            return await UploadNewAsync(await WithFreeNameAsync(header, libraryId), libraryId, rules);
        }
    }

    private async Task<LibraryAsset> SendFileAsync(LibraryAsset asset, LocalHeader header)
    {
        var chunks = await AscUpload.SendAllChunksAsync(asset.Node["attributes"]?["uploadOperations"], header.Bytes);

        await Http.PatchAsync($"/v1/{asset.Type}/{asset.Id}", CommitBody(asset.IsVideo, asset.Id));
        Console.WriteLine($"   -> uploaded {Megabytes(header.Bytes.Length)} in {chunks} parts");

        return asset;
    }

    private async Task<LibraryAsset> ReadAssetAsync(LibraryAsset asset)
    {
        var response = await Http.GetAsync($"/v1/{asset.Type}/{asset.Id}");
        return asset with { Node = response["data"] ?? throw new InvalidOperationException($"App Store Connect returned nothing for the asset {asset.Id}.") };
    }

    private async Task<LibraryAsset> WaitUntilProcessedAsync(LibraryAsset asset, bool needsPoster)
    {
        needsPoster = needsPoster && asset.IsVideo;

        var deadline = DateTimeOffset.UtcNow + ProcessingLimit;
        var shown = "";

        while (true)
        {
            asset = await ReadAssetAsync(asset);

            var status = asset.IsVideo ? $"{asset.State}, poster {asset.PosterState ?? "not made yet"}" : asset.State;
            if (status != shown)
                Console.WriteLine($"   -> {status}");
            shown = status;

            if (asset.State == "FAILED")
                throw new InvalidOperationException($"apple could not process {asset.FileName} ({asset.Id}): {asset.Problems}. No language was changed.");

            if (needsPoster && asset.PosterState == "FAILED")
                throw new InvalidOperationException($"apple could not make the poster {asset.TimeCode} of {asset.FileName} ({asset.Id}): {asset.PosterProblems}. No language was changed, try another --poster.");

            if (asset.IsProcessed && (!needsPoster || asset.PosterState == "COMPLETE"))
                return asset;

            if (DateTimeOffset.UtcNow > deadline)
                throw new InvalidOperationException($"apple is still processing {asset.FileName} ({asset.Id}) after {ProcessingLimit.TotalMinutes:0} minutes. No language was changed, run the same command again to go on waiting.");

            await Task.Delay(PollInterval);
        }
    }

    private async Task PlaceAsync(LibraryAsset asset, Job job)
    {
        foreach (var old in job.Old)
            await Http.DeleteAsync($"/v1/appAssetLibraryPlacements/{old.Id}");

        try
        {
            var created = await Http.PostAsync("/v1/appAssetLibraryPlacements", PlacementBody(asset.IsVideo, asset.Id, job.LocalizationId, job.Group));
            Console.WriteLine($"   -> {job.Locale,-12} placed, {(string?)created["data"]?["attributes"]?["state"]}");
        }
        catch when (job.Old.Count > 0)
        {
            await RestoreAsync(job);
            throw;
        }
    }

    private async Task RestoreAsync(Job job)
    {
        foreach (var old in job.Old.Where(o => o.Asset is not null))
        {
            try
            {
                await Http.PostAsync("/v1/appAssetLibraryPlacements", PlacementBody(old.Asset!.IsVideo, old.Asset.Id, job.LocalizationId, job.Group));
                Console.WriteLine($"[WARN] {job.Locale}: the new header was refused, the old one ({old.Asset.Name}) is back.");
            }
            catch (Exception ex)
            {
                PrintHeaderError($"{job.Locale} is left WITHOUT a header, the old one ({old.Asset!.Name}, {old.Asset.Id}) could not be put back", ex);
            }
        }
    }
}
