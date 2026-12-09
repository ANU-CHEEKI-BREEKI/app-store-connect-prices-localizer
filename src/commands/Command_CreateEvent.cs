using System.Text.Json;
using System.Text.Json.Nodes;

public class Command_CreateEvent : AppEventLocalesCommandBase
{
    public const string CardType = "EVENT_CARD";
    public const string DetailsType = "EVENT_DETAILS_PAGE";

    private static readonly string[] Badges = { "LIVE_EVENT", "PREMIERE", "CHALLENGE", "COMPETITION", "NEW_SEASON", "MAJOR_UPDATE", "SPECIAL_EVENT" };
    private static readonly string[] Purposes = { "APPROPRIATE_FOR_ALL_USERS", "ATTRACT_NEW_USERS", "KEEP_ACTIVE_USERS_INFORMED", "BRING_BACK_LAPSED_USERS" };
    private static readonly string[] Priorities = { "HIGH", "NORMAL" };

    public override string Name => "create-event";

    public override string Description
        => "Creates an In-App Event from a json spec, or updates the one with the same reference name: badge, deep link, purpose, priority, schedule, the primary language's texts, and its event card and details page images. Nothing is sent to review.";

    public override void PrintHelp()
    {
        Console.WriteLine("create-event --spec <path> [--replace-media] [-n] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("The spec is a json object: referenceName, badge, deepLink, purpose, priority, purchaseRequirement (default NO_COST_ASSOCIATED), primaryLocale, publishStart, eventStart, eventEnd (ISO 8601 with an offset), territories (\"all\" or a list of territory ids, default all), name, short_description, long_description, card, details (image paths, relative to the spec file).");
        CommandLinesUtils.PrintDescription("The card is a 16:9 image of at least 1920x1080, the details page a 9:16 image of at least 1080x1920. An event may be published at most 14 days before it starts and may last at most 31 days.");
        CommandLinesUtils.PrintDescription("The whole spec is validated before the first write. Translations go in afterwards with 'locales import events', which also copies these images into every other language.");
        CommandLinesUtils.PrintDescription("Nothing goes to review: add the event for review in App Store Connect when it is final.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("--spec <path>", "The json spec of the event.");
        CommandLinesUtils.PrintOption("--replace-media", "Replace the primary language's card and details images when it already has them. By default existing images are kept.");
        CommandLinesUtils.PrintOption("-n|--dry-run", "Validate the spec and print what would be done, without sending a single write request.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    private class Spec
    {
        public string ReferenceName = "";
        public string Badge = "";
        public string DeepLink = "";
        public string Purpose = "";
        public string Priority = "";
        public string PurchaseRequirement = "";
        public string PrimaryLocale = "";
        public DateTimeOffset PublishStart;
        public DateTimeOffset EventStart;
        public DateTimeOffset EventEnd;
        public List<string>? Territories;
        public Dictionary<string, string> Texts = new();
        public Dictionary<string, string> Images = new();
    }

    protected override async Task InternalExecuteAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(Config.AppId))
            {
                Console.WriteLine("[ERROR] no app id. specify it in config.json or with --app-id");
                return;
            }

            var specPath = Args.TryGetOption("--spec", "");
            if (string.IsNullOrWhiteSpace(specPath) || !File.Exists(specPath))
            {
                Console.WriteLine($"[ERROR] spec not found: '{specPath}'. pass --spec <path>");
                return;
            }

            var errors = new List<string>();
            var spec = ReadSpec(specPath, errors);
            var images = LoadImages(spec, errors);

            if (errors.Count > 0)
            {
                Console.WriteLine("[ERROR] the spec has problems, nothing was sent:");
                foreach (var error in errors)
                    Console.WriteLine($"      {error}");
                return;
            }

            if (DryRun)
                Console.WriteLine("   -> DRY RUN, nothing will be written.");

            var territories = spec.Territories ?? await GetAllTerritoriesAsync();
            Console.WriteLine($"   -> {territories.Count} territories, published {spec.PublishStart:u}, runs {spec.EventStart:u} .. {spec.EventEnd:u}");

            var existing = (await GetEventsAsync(Verbose))
                .FirstOrDefault(e => string.Equals(e.ReferenceName, spec.ReferenceName, StringComparison.OrdinalIgnoreCase));

            var attributes = EventAttributes(spec, territories);

            EventTexts appEvent;

            if (existing is null)
            {
                Console.WriteLine($"   -> creating the event '{spec.ReferenceName}'");
                if (DryRun)
                {
                    PrintPlan(spec, images, null);
                    return;
                }

                attributes["referenceName"] = spec.ReferenceName;
                var response = await Http.PostAsync(
                    "/v1/appEvents",
                    AscHttp.Body("appEvents", new JsonObject { ["app"] = AscHttp.Link("apps", Config.AppId) }, attributes)
                );

                appEvent = new EventTexts { Event = response["data"] ?? throw new InvalidOperationException("App Store Connect returned no event.") };
            }
            else
            {
                Console.WriteLine($"   -> updating the event '{existing.ReferenceName}' ({existing.Id}, {existing.State})");
                if (DryRun)
                {
                    PrintPlan(spec, images, existing);
                    return;
                }

                var response = await Http.PatchAsync(
                    $"/v1/appEvents/{existing.Id}",
                    AscHttp.BodyWithAttributes("appEvents", existing.Id, attributes)
                );

                appEvent = new EventTexts { Event = response["data"] ?? existing.Event };
            }

            Console.WriteLine($"   -> event id {appEvent.Id}");

            await LoadLocalizationsAsync(appEvent, Verbose);
            var localization = await WritePrimaryTextsAsync(appEvent, spec);
            await WriteImagesAsync(appEvent, localization, images);

            Console.WriteLine();
            Console.WriteLine($"done. event id {appEvent.Id}. Next: 'locales import events --event {appEvent.Id}' for the other languages.");
            Console.WriteLine("nothing was sent to review. Add the event for review in App Store Connect when it is final.");
        }
        catch (Exception ex)
        {
            PrintApiError("failed to create the In-App Event", ex);
        }
    }

    private Spec ReadSpec(string path, List<string> errors)
    {
        var spec = new Spec();
        JsonNode? json;

        try
        {
            json = JsonNode.Parse(File.ReadAllText(path));
        }
        catch (JsonException ex)
        {
            errors.Add($"not valid json: {ex.Message}");
            return spec;
        }

        string Text(string key) => (string?)json?[key] ?? "";

        spec.ReferenceName = Text("referenceName");
        spec.Badge = Text("badge");
        spec.DeepLink = Text("deepLink");
        spec.Purpose = Text("purpose");
        spec.Priority = Text("priority");
        spec.PurchaseRequirement = string.IsNullOrWhiteSpace(Text("purchaseRequirement")) ? "NO_COST_ASSOCIATED" : Text("purchaseRequirement");
        spec.PrimaryLocale = Text("primaryLocale");

        if (spec.ReferenceName.Length == 0 || spec.ReferenceName.Length > 64)
            errors.Add("referenceName: 1..64 characters");

        Check(spec.Badge, Badges, "badge", errors);
        Check(spec.Purpose, Purposes, "purpose", errors);
        Check(spec.Priority, Priorities, "priority", errors);

        if (spec.PrimaryLocale.Length == 0)
            errors.Add("primaryLocale is empty");

        if (!Uri.TryCreate(spec.DeepLink, UriKind.Absolute, out _))
            errors.Add($"deepLink '{spec.DeepLink}' is not an absolute url");

        spec.PublishStart = Date(Text("publishStart"), "publishStart", errors);
        spec.EventStart = Date(Text("eventStart"), "eventStart", errors);
        spec.EventEnd = Date(Text("eventEnd"), "eventEnd", errors);

        if (spec.PublishStart > spec.EventStart)
            errors.Add("publishStart is after eventStart");
        if (spec.EventStart - spec.PublishStart > TimeSpan.FromDays(14))
            errors.Add("publishStart is more than 14 days before eventStart");
        if (spec.EventEnd <= spec.EventStart)
            errors.Add("eventEnd is not after eventStart");
        if (spec.EventEnd - spec.EventStart > TimeSpan.FromDays(31))
            errors.Add("the event lasts more than 31 days");

        if (json?["territories"] is JsonArray list)
            spec.Territories = list.Select(t => (string?)t ?? "").Where(t => t.Length > 0).ToList();
        else if (!string.IsNullOrWhiteSpace(Text("territories")) && !string.Equals(Text("territories"), "all", StringComparison.OrdinalIgnoreCase))
            errors.Add("territories: \"all\" or a list of territory ids");

        foreach (var field in EventFields)
        {
            var value = Text(field.Key);
            if (value.Length == 0)
                errors.Add($"{field.Key} is empty");
            else if (value.Length > field.MaxLength)
                errors.Add($"{field.Key} is {value.Length} characters, the limit is {field.MaxLength}");
            spec.Texts[field.Key] = value;
        }

        var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        foreach (var (key, type) in new[] { ("card", CardType), ("details", DetailsType) })
        {
            var file = Text(key);
            if (file.Length > 0)
                spec.Images[type] = Path.IsPathRooted(file) ? file : Path.Combine(folder, file);
        }

        return spec;
    }

    private static void Check(string value, string[] allowed, string key, List<string> errors)
    {
        if (!allowed.Contains(value))
            errors.Add($"{key} '{value}' is not one of {string.Join(", ", allowed)}");
    }

    private static DateTimeOffset Date(string value, string key, List<string> errors)
    {
        if (DateTimeOffset.TryParse(value, out var date))
            return date;

        errors.Add($"{key} '{value}' is not an ISO 8601 date");
        return default;
    }

    private static Dictionary<string, byte[]> LoadImages(Spec spec, List<string> errors)
    {
        var result = new Dictionary<string, byte[]>();

        foreach (var (type, path) in spec.Images)
        {
            if (!File.Exists(path))
            {
                errors.Add($"{type}: file not found '{path}'");
                continue;
            }

            var bytes = File.ReadAllBytes(path);
            var info = ImageFile.Inspect(bytes);

            if (info is null)
            {
                errors.Add($"{type}: '{path}' is not a png or jpeg");
                continue;
            }

            var (w, h) = type == CardType ? (1920, 1080) : (1080, 1920);
            if (info.Width < w || info.Height < h || info.Width * h != info.Height * w)
                errors.Add($"{type}: '{Path.GetFileName(path)}' is {info.Width}x{info.Height}, needs {w}x{h} or larger in the same ratio");
            if (info.HasAlpha)
                errors.Add($"{type}: '{Path.GetFileName(path)}' has an alpha channel");

            result[type] = bytes;
        }

        return result;
    }

    private JsonObject EventAttributes(Spec spec, List<string> territories)
        => new()
        {
            ["badge"] = spec.Badge,
            ["deepLink"] = spec.DeepLink,
            ["purpose"] = spec.Purpose,
            ["priority"] = spec.Priority,
            ["purchaseRequirement"] = spec.PurchaseRequirement,
            ["primaryLocale"] = spec.PrimaryLocale,
            ["territorySchedules"] = new JsonArray(new JsonObject
            {
                ["territories"] = new JsonArray(territories.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
                ["publishStart"] = spec.PublishStart.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                ["eventStart"] = spec.EventStart.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                ["eventEnd"] = spec.EventEnd.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            }),
        };

    private async Task<List<string>> GetAllTerritoriesAsync()
    {
        var page = await Http.GetPagedAsync("/v1/territories?limit=200");
        return page.Data.Select(t => (string?)t?["id"] ?? "").Where(t => t.Length > 0).ToList();
    }

    private void PrintPlan(Spec spec, Dictionary<string, byte[]> images, EventTexts? existing)
    {
        Console.WriteLine($"      badge {spec.Badge}, purpose {spec.Purpose}, priority {spec.Priority}, deep link {spec.DeepLink}");
        foreach (var (key, value) in spec.Texts)
            Console.WriteLine($"      [{spec.PrimaryLocale}] {key}: {value}");

        foreach (var (type, bytes) in images)
        {
            var has = existing is not null && existing.ScreenshotsOf(existing.Find(spec.PrimaryLocale))
                .Any(s => (string?)s["attributes"]?["appEventAssetType"] == type);
            var action = !has ? "upload" : Args.HasFlag("--replace-media") ? "replace" : "keep the existing one";
            Console.WriteLine($"      {type}: {action} ({bytes.Length / 1024} KB)");
        }
    }

    private async Task<JsonNode> WritePrimaryTextsAsync(EventTexts appEvent, Spec spec)
    {
        var attributes = new JsonObject();
        foreach (var (key, value) in spec.Texts)
            attributes[AttributeOf(key)] = value;

        var localization = appEvent.Find(spec.PrimaryLocale);

        if (localization is null)
        {
            attributes["locale"] = spec.PrimaryLocale;
            var created = await Http.PostAsync(
                "/v1/appEventLocalizations",
                AscHttp.Body("appEventLocalizations", new JsonObject { ["appEvent"] = AscHttp.Link("appEvents", appEvent.Id) }, attributes)
            );
            Console.WriteLine($"   -> [{spec.PrimaryLocale}] texts created");
            return created["data"] ?? throw new InvalidOperationException("App Store Connect returned no localization.");
        }

        var id = (string?)localization["id"] ?? "";
        await Http.PatchAsync($"/v1/appEventLocalizations/{id}", AscHttp.BodyWithAttributes("appEventLocalizations", id, attributes));
        Console.WriteLine($"   -> [{spec.PrimaryLocale}] texts updated");
        return localization;
    }

    private async Task WriteImagesAsync(EventTexts appEvent, JsonNode localization, Dictionary<string, byte[]> images)
    {
        var localizationId = (string?)localization["id"] ?? "";
        var replace = Args.HasFlag("--replace-media");

        foreach (var (type, bytes) in images)
        {
            var old = appEvent.ScreenshotsOf(localization)
                .Where(s => (string?)s["attributes"]?["appEventAssetType"] == type)
                .ToList();

            if (old.Count > 0 && !replace)
            {
                Console.WriteLine($"   -> {type}: kept the existing image (--replace-media to swap it)");
                continue;
            }

            foreach (var shot in old)
                await Http.DeleteAsync($"/v1/appEventScreenshots/{(string?)shot["id"]}");

            var fileName = type == CardType ? "event-card.png" : "event-details.png";
            if (ImageFile.IsJpeg(bytes))
                fileName = Path.ChangeExtension(fileName, ".jpg");

            await UploadScreenshotAsync(localizationId, type, fileName, bytes);
            Console.WriteLine($"   -> {type}: uploaded ({bytes.Length / 1024} KB)");
        }
    }
}
