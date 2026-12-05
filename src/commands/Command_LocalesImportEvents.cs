using System.Text.Json.Nodes;

public class Command_LocalesImportEvents : AppEventLocalesCommandBase
{
    private static readonly HttpClient Downloads = new() { Timeout = TimeSpan.FromMinutes(5) };

    private readonly ProgressLine _progress = new();
    private int _sentCount;

    private readonly HashSet<string> _invalid = new(StringComparer.OrdinalIgnoreCase);

    public override string Name => "locales import events";

    public override string Description
        => "Writes a translated In-App Events csv back into the event localizations, and gives every language the images of the primary one. Nothing is sent to review.";

    public override void PrintHelp()
    {
        Console.WriteLine("locales import events [--csv <path>] [--event <id|reference name[,...]>] [--locales <code[,code...]>] [--force] [--no-create] [--no-media] [-n] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription($"Reads the csv 'locales export events' writes: every key a '<event_id>.{NameField}', '<event_id>.{ShortDescriptionField}' or '<event_id>.{LongDescriptionField}', languages read from the locale code in the trailing parentheses of the column header.");
        CommandLinesUtils.PrintDescription("An empty cell means 'not translated yet' and is left alone. A value identical to what is already there is not sent, so re-running an unchanged csv writes nothing.");
        CommandLinesUtils.PrintDescription("The whole table is validated against the App Store Connect limits first, and nothing at all is sent when something would be rejected. Pass --force to send everything that is valid and skip only the offending values.");
        CommandLinesUtils.PrintDescription("Every language that has no event card or details page image gets the one of the event's primary language. Videos are not copied. Pass --no-media to leave the images alone.");
        CommandLinesUtils.PrintDescription("Nothing goes to review: add the event for review in App Store Connect when the text is final.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("--csv <path>", $"The table with translations. A directory is also accepted, then '{Command_LocalesExportEvents.DefaultFileName}' is read from it. Default is '{Command_LocalesExportEvents.DefaultFileName}' next to config.json.");
        CommandLinesUtils.PrintOption(EventOptionName, EventOptionDescription);
        CommandLinesUtils.PrintOption("--locales <code[,code...]>", "Import only these languages, a comma separated list of locale codes, e.g. 'uk,de-DE'. Default is every language the csv has a column for.");
        CommandLinesUtils.PrintOption("--force", "Run even though validation found problems: every value that would be rejected is skipped, everything else is sent.");
        CommandLinesUtils.PrintOption("--no-create", "Do not create localizations for locales an event does not have yet, skip them instead.");
        CommandLinesUtils.PrintOption("--no-media", "Do not copy the primary language's images to the other languages.");
        CommandLinesUtils.PrintOption("-n|--dry-run", "Print everything that would be changed, without sending a single write request.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    protected override async Task InternalExecuteAsync()
    {
        var canCreate = !Args.HasFlag("--no-create");
        var copyMedia = !Args.HasFlag("--no-media");
        var force = Args.HasFlag("--force");
        var onlyLocales = new HashSet<string>(ParseList("--locales"), StringComparer.OrdinalIgnoreCase);

        _invalid.Clear();

        try
        {
            if (string.IsNullOrWhiteSpace(Config.AppId))
            {
                Console.WriteLine("[ERROR] no app id. specify it in config.json or with --app-id");
                return;
            }

            Console.WriteLine("   -> Importing In-App Event texts...");

            if (DryRun)
                Console.WriteLine("   -> DRY RUN, nothing will be written.");

            var path = ResolveCsvPath("", Command_LocalesExportEvents.DefaultFileName);

            if (!File.Exists(path))
            {
                Console.WriteLine($"[ERROR] translations csv not found: '{Path.GetFullPath(path)}'");
                Console.WriteLine("        run 'locales export events' first, or pass --csv <path>");
                return;
            }

            var csv = await Translations.LoadAsync(path, Verbose);

            if (csv.Rows.Count == 0)
            {
                Console.WriteLine($"[ERROR] '{path}' has no data rows.");
                return;
            }

            Console.WriteLine($"   -> read {csv.Rows.Count} key(s) in {csv.Locales.Count} language(s) from {Path.GetFullPath(path)}");

            var events = FilterByEvent(await GetEventsAsync(Verbose));
            var byId = events.ToDictionary(e => e.Id, StringComparer.Ordinal);

            var updated = new List<string>();
            var created = new List<string>();
            var skipped = new List<string>();
            var failed = new List<string>();

            if (onlyLocales.Count > 0)
            {
                foreach (var code in onlyLocales.Where(c => !csv.Locales.Contains(c, StringComparer.OrdinalIgnoreCase)))
                    Console.WriteLine($"Warning: --locales '{code}' has no column in the csv.");

                Console.WriteLine($"   -> only {onlyLocales.Count} language(s): {string.Join(", ", onlyLocales)}");
            }

            var groups = ResolveGroups(csv, byId, onlyLocales, skipped);

            if (!Validate(groups, force, skipped))
                return;

            var mediaCopied = new List<string>();

            foreach (var group in groups)
            {
                await ImportEventAsync(group, canCreate, updated, created, skipped, failed);

                if (copyMedia)
                    await CopyMediaAsync(group.Event, mediaCopied, failed);
            }

            _progress.Clear();
            PrintSummary(updated, created, skipped, failed);

            if (copyMedia)
            {
                Console.WriteLine($"   images : {mediaCopied.Count}");
                foreach (var item in mediaCopied.Take(Verbose ? int.MaxValue : 15))
                    Console.WriteLine($"      -> {item}");
            }

            if (updated.Count + created.Count + mediaCopied.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("nothing was sent to review. Add the event for review in App Store Connect when the text is final.");
            }
        }
        catch (Exception ex)
        {
            PrintApiError("failed to import In-App Event texts", ex);
        }
    }

    private class EventValues
    {
        public EventTexts Event = null!;
        public Dictionary<string, Dictionary<string, string>> ByLocale = new(StringComparer.OrdinalIgnoreCase);
        public string Label => Event.ReferenceName;
    }

    private List<EventValues> ResolveGroups(TranslationsCsv csv, Dictionary<string, EventTexts> byId, HashSet<string> onlyLocales, List<string> skipped)
    {
        var result = new List<EventValues>();

        foreach (var group in csv.ById)
        {
            if (!byId.TryGetValue(group.Key, out var appEvent))
            {
                Console.WriteLine($"Warning: no In-App Event '{group.Key}' in this app, skipped.");
                continue;
            }

            var values = new EventValues { Event = appEvent };

            foreach (var row in group)
            {
                if (Fields.All(f => !string.Equals(f.Key, row.Field, StringComparison.OrdinalIgnoreCase)))
                {
                    Console.WriteLine($"Warning: '{row.Key}' is not an event {NameField}, {ShortDescriptionField} or {LongDescriptionField}, skipped.");
                    continue;
                }

                foreach (var (sourceLocale, value) in row.Values)
                {
                    if (onlyLocales.Count > 0 && !onlyLocales.Contains(sourceLocale))
                        continue;

                    if (!AppStoreLocales.TryResolve(sourceLocale, appEvent.Locales, out var locale, out _))
                    {
                        var reason = $"{sourceLocale} (language the App Store does not support)";
                        if (!skipped.Contains(reason))
                            skipped.Add(reason);
                        continue;
                    }

                    if (!values.ByLocale.TryGetValue(locale, out var fields))
                        values.ByLocale[locale] = fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    fields[row.Field] = value;
                }
            }

            if (values.ByLocale.Count > 0)
                result.Add(values);
        }

        return result;
    }

    private bool Validate(List<EventValues> groups, bool force, List<string> skipped)
    {
        var errors = new List<string>();

        foreach (var group in groups)
        {
            foreach (var (locale, fields) in group.ByLocale)
            {
                foreach (var (key, value) in fields)
                {
                    var field = Fields.First(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase));
                    if (value.Length <= field.MaxLength)
                        continue;

                    errors.Add($"   {key,-18} {group.Label} [{locale}] is {value.Length} characters, the limit is {field.MaxLength}");
                    _invalid.Add($"{group.Event.Id}|{locale}|{key}");
                    skipped.Add($"{group.Label} [{locale}] {key} (too long)");
                }
            }
        }

        if (errors.Count == 0)
        {
            Console.WriteLine("   -> validation passed.");
            return true;
        }

        Console.WriteLine();
        Console.WriteLine($"[VALIDATION] {errors.Count} values would be rejected by App Store Connect:");
        Console.WriteLine();

        foreach (var error in errors)
            Console.WriteLine(error);

        Console.WriteLine();

        if (force || DryRun)
        {
            Console.WriteLine(force
                ? "   -> --force: those values are skipped, everything else is sent."
                : "   -> dry run, continuing anyway to show the rest. A real run would stop here.");
            Console.WriteLine();
            return true;
        }

        Console.WriteLine("nothing was sent. Fix the table and run again,");
        Console.WriteLine("or pass --force to send everything that is valid and skip the values listed above.");
        Console.WriteLine();

        return false;
    }

    private async Task ImportEventAsync(
        EventValues group, bool canCreate,
        List<string> updated, List<string> created, List<string> skipped, List<string> failed)
    {
        foreach (var (locale, fields) in group.ByLocale.OrderBy(v => v.Key, StringComparer.Ordinal))
        {
            var values = Fields
                .Select(f => (f.Key, Value: Take(group, locale, f.Key, fields)))
                .Where(v => v.Value is not null)
                .ToDictionary(v => v.Key, v => v.Value!, StringComparer.OrdinalIgnoreCase);

            if (values.Count == 0)
                continue;

            var existing = group.Event.Find(locale);

            if (existing is null)
            {
                if (!canCreate)
                {
                    Console.WriteLine($"      [SKIP] {group.Label} [{locale}] does not exist, and --no-create is set.");
                    skipped.Add($"{group.Label} [{locale}]");
                    continue;
                }

                Report("NEW ", group, locale, values.GetValueOrDefault(NameField) ?? "");

                if (DryRun)
                {
                    created.Add($"{group.Label} [{locale}]");
                    group.Event.Localizations.Add(new JsonObject { ["attributes"] = new JsonObject { ["locale"] = locale } });
                    continue;
                }

                await CreateAsync(group, locale, values, created, failed);
                continue;
            }

            var changed = values
                .Where(v => IsChanged(v.Value, ValueOf(existing, v.Key)))
                .Select(v => v.Key)
                .ToList();

            if (changed.Count == 0)
            {
                if (Verbose)
                    Console.WriteLine($"      [SAME] {group.Label} [{locale}] already up to date.");
                continue;
            }

            Report("SET ", group, locale, string.Join(", ", changed));

            if (DryRun)
            {
                updated.Add($"{group.Label} [{locale}] {string.Join("/", changed)}");
                continue;
            }

            await UpdateAsync(group, locale, existing, values, changed, updated, failed);
        }
    }

    private void Report(string tag, EventValues group, string locale, string detail)
    {
        if (Verbose)
            Console.WriteLine($"      [{tag}] {group.Label} [{locale}] {Preview(detail)}");
        else
            _progress.Update($"      sending... {++_sentCount} change(s), last: {group.Label} [{locale}]");
    }

    private async Task CreateAsync(
        EventValues group, string locale, Dictionary<string, string> values,
        List<string> created, List<string> failed)
    {
        try
        {
            var attributes = new JsonObject { ["locale"] = locale };
            foreach (var (key, value) in values)
                attributes[AttributeOf(key)] = value;

            var response = await Http.PostAsync(
                "/v1/appEventLocalizations",
                AscHttp.Body(
                    "appEventLocalizations",
                    new JsonObject { ["appEvent"] = AscHttp.Link("appEvents", group.Event.Id) },
                    attributes
                )
            );

            if (response["data"] is not null)
                group.Event.Localizations.Add(response["data"]);

            created.Add($"{group.Label} [{locale}]");
        }
        catch (Exception ex)
        {
            PrintApiError($"failed to create the {locale} localization of {group.Label}", ex);
            failed.Add($"{group.Label} [{locale}]");
        }
    }

    private async Task UpdateAsync(
        EventValues group, string locale, JsonNode existing, Dictionary<string, string> values, List<string> changed,
        List<string> updated, List<string> failed)
    {
        try
        {
            var id = (string?)existing["id"] ?? "";

            var attributes = new JsonObject();
            foreach (var key in changed)
                attributes[AttributeOf(key)] = values[key];

            var response = await Http.PatchAsync(
                $"/v1/appEventLocalizations/{id}",
                AscHttp.BodyWithAttributes("appEventLocalizations", id, attributes)
            );

            if (response["data"]?["attributes"] is JsonObject fresh)
                existing["attributes"] = fresh.DeepClone();

            updated.Add($"{group.Label} [{locale}] {string.Join("/", changed)}");
        }
        catch (Exception ex)
        {
            PrintApiError($"failed to update the {locale} localization of {group.Label}", ex);
            failed.Add($"{group.Label} [{locale}]");
        }
    }

    private string? Take(EventValues group, string locale, string field, Dictionary<string, string> fields)
    {
        if (!fields.TryGetValue(field, out var value))
            return null;

        return _invalid.Contains($"{group.Event.Id}|{locale}|{field}") ? null : value;
    }

    private async Task CopyMediaAsync(EventTexts appEvent, List<string> copied, List<string> failed)
    {
        var primary = appEvent.Find(appEvent.PrimaryLocale);
        if (primary is null)
            return;

        var sources = appEvent.ScreenshotsOf(primary)
            .Where(s => (string?)s["attributes"]?["assetDeliveryState"]?["state"] == "COMPLETE")
            .GroupBy(s => (string?)s["attributes"]?["appEventAssetType"] ?? "")
            .Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.First());

        if (sources.Count == 0)
            return;

        if (appEvent.VideoClipCountOf(primary) > 0)
            Console.WriteLine($"Warning: '{appEvent.ReferenceName}' has a video in {appEvent.PrimaryLocale}. Videos are not copied, only images.");

        var bytesByType = new Dictionary<string, byte[]>();

        foreach (var localization in appEvent.Localizations.ToList())
        {
            if (localization is null || ReferenceEquals(localization, primary))
                continue;

            var locale = (string?)localization["attributes"]?["locale"] ?? "";
            var has = appEvent.ScreenshotsOf(localization)
                .Select(s => (string?)s["attributes"]?["appEventAssetType"] ?? "")
                .ToHashSet();

            foreach (var (assetType, source) in sources)
            {
                if (has.Contains(assetType))
                    continue;

                var label = $"{appEvent.ReferenceName} [{locale}] {assetType}";
                var fileName = (string?)source["attributes"]?["fileName"] ?? $"{assetType.ToLowerInvariant()}.png";

                if (DryRun)
                {
                    copied.Add(label);
                    continue;
                }

                try
                {
                    if (!bytesByType.TryGetValue(assetType, out var bytes))
                    {
                        var url = AscUpload.DownloadUrl(source["attributes"]?["imageAsset"])
                            ?? throw new InvalidOperationException("the source image has no download url yet.");
                        bytesByType[assetType] = bytes = await Downloads.GetByteArrayAsync(url);
                    }

                    _progress.Update($"      uploading images... {copied.Count + 1}, last: {label}");
                    await UploadScreenshotAsync((string?)localization["id"] ?? "", assetType, fileName, bytes);
                    copied.Add(label);
                }
                catch (Exception ex)
                {
                    _progress.Clear();
                    PrintApiError($"failed to copy the {assetType} image to {locale} of {appEvent.ReferenceName}", ex);
                    failed.Add(label);
                }
            }
        }
    }

    private async Task UploadScreenshotAsync(string localizationId, string assetType, string fileName, byte[] bytes)
    {
        var created = await Http.PostAsync(
            "/v1/appEventScreenshots",
            AscHttp.Body(
                "appEventScreenshots",
                new JsonObject { ["appEventLocalization"] = AscHttp.Link("appEventLocalizations", localizationId) },
                new JsonObject
                {
                    ["fileName"] = fileName,
                    ["fileSize"] = bytes.Length,
                    ["appEventAssetType"] = assetType,
                }
            )
        );

        var id = (string?)created["data"]?["id"]
            ?? throw new InvalidOperationException("App Store Connect did not return a screenshot id.");

        await AscUpload.SendAllChunksAsync(created["data"]?["attributes"]?["uploadOperations"], bytes);

        await Http.PatchAsync(
            $"/v1/appEventScreenshots/{id}",
            AscHttp.BodyWithAttributes("appEventScreenshots", id, new JsonObject { ["uploaded"] = true })
        );
    }
}
