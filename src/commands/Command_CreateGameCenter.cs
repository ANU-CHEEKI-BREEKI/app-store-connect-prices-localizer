using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

public class Command_CreateGameCenter : GameCenterCommandBase
{
    private const string AchievementKind = "achievement";
    private const string LeaderboardKind = "leaderboard";
    private const int MaxPoints = 100;
    private const int MaxPointsInAll = 1000;
    private const int MaxDescriptionLength = 255;

    private static readonly Regex VendorIdPattern = new("^[A-Za-z0-9_.]{1,100}$", RegexOptions.Compiled);
    private static readonly string[] Formatters = { "INTEGER", "DECIMAL_POINT_1_PLACE", "DECIMAL_POINT_2_PLACE", "DECIMAL_POINT_3_PLACE", "ELAPSED_TIME_CENTISECOND", "ELAPSED_TIME_MINUTE", "ELAPSED_TIME_SECOND", "MONEY_POUND_DECIMAL", "MONEY_POUND", "MONEY_DOLLAR_DECIMAL", "MONEY_DOLLAR", "MONEY_EURO_DECIMAL", "MONEY_EURO", "MONEY_FRANC_DECIMAL", "MONEY_FRANC", "MONEY_KRONER_DECIMAL", "MONEY_KRONER", "MONEY_YEN" };

    protected override TextField[] Fields => Command_LocalesExportAchievements.AchievementFields;

    public override string Name => "create-game-center";

    public override string Description
        => "Creates Game Center achievements and leaderboards with their languages from a definitions csv and a texts csv. Everything stays 'Prepare for Submission'; nothing is submitted.";

    public override void PrintHelp()
    {
        Console.WriteLine("create-game-center [--csv <definitions.csv>] [--texts <texts.csv>] [--slug <slug[,slug...]>] [--update-texts] [-n] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("Definitions csv columns: slug (your own key; the reference name), kind (achievement | leaderboard), vendor_id (the id the game reports, e.g. the Play Games id), and");
        CommandLinesUtils.PrintDescription("   for an achievement: points (1..100, at most 1000 in all), hidden (true | false, default false); repeatable is always false;");
        CommandLinesUtils.PrintDescription("   for a leaderboard: score_sort (DESC | ASC, default DESC), score_format (INTEGER, DECIMAL_POINT_1_PLACE, ELAPSED_TIME_SECOND, MONEY_DOLLAR, ...; default INTEGER), submission_type (BEST_SCORE | MOST_RECENT_SCORE, default BEST_SCORE), score_min / score_max (optional, both or neither). A classic leaderboard, no recurrence.");
        CommandLinesUtils.PrintDescription("Texts csv: the 'locales export' shape, a 'Key' column and one column per language named 'English (United States)(en-US)'. Keys '<vendor_id>.name', '.before_earned_description', '.after_earned_description' for an achievement, '<vendor_id>.name' (and optionally '.formatter_suffix', '.formatter_suffix_singular') for a leaderboard. The default language must be filled for every row.");
        CommandLinesUtils.PrintDescription("Everything is checked before the first write. An item whose vendor id already exists keeps its settings; only its missing languages are added, and with --update-texts the languages it has get the csv's texts where they differ. So a run that stopped half way is simply run again.");
        CommandLinesUtils.PrintDescription("No images: an achievement needs one per language only before it is submitted ('locales import achievement-images', 'locales sync achievement-images'). Submit with 'locales submit --achievements' when ANU says so.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("--csv <path>", "The definitions csv. Default './game-center-definitions.csv' next to config.json ('GameCenterDefinitionsFilePath').");
        CommandLinesUtils.PrintOption("--texts <path>", "The texts csv. Default './game-center-translations.csv' next to config.json ('GameCenterTranslationsFilePath').");
        CommandLinesUtils.PrintOption("--slug <slug[,slug...]>", "Only these rows.");
        CommandLinesUtils.PrintOption("--update-texts", "Also rewrite the texts of languages an existing item already has, where they differ from the texts csv (only the changed fields are sent). On a live achievement or leaderboard the change is live at once, no review.");
        CommandLinesUtils.PrintOption("-n|--dry-run", "Check both csvs against App Store Connect and print the plan, without a single write request.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    private record Definition(
        int Line,
        string Slug,
        string Kind,
        string VendorId,
        int Points,
        bool Hidden,
        string ScoreSort,
        string ScoreFormat,
        string SubmissionType,
        string? ScoreMin,
        string? ScoreMax)
    {
        public bool IsAchievement => Kind == AchievementKind;
    }

    private record Existing(string Kind, string Id, string VendorId, int Points, Dictionary<string, JsonNode> Localizations)
    {
        public bool Has(string locale) => Localizations.ContainsKey(locale);
    }

    private record TextChange(string Locale, string LocalizationId, JsonObject Attributes);

    private static readonly Dictionary<string, string> AttributeOf = new()
    {
        ["name"] = "name",
        ["before_earned_description"] = "beforeEarnedDescription",
        ["after_earned_description"] = "afterEarnedDescription",
        ["formatter_suffix"] = "formatterSuffix",
        ["formatter_suffix_singular"] = "formatterSuffixSingular",
    };

    private static readonly string[] AchievementFields = { "name", "before_earned_description", "after_earned_description" };
    private static readonly string[] LeaderboardFields = { "name", "formatter_suffix", "formatter_suffix_singular" };

    protected override async Task InternalExecuteAsync()
    {
        try
        {
            var verbose = Args.HasFlag("-v");
            var updateTexts = Args.HasFlag("--update-texts");
            var definitionsPath = Config.GameCenterDefinitionsFilePath;
            var textsPath = Config.GameCenterTranslationsFilePath;

            foreach (var path in new[] { definitionsPath, textsPath })
            {
                if (!File.Exists(path))
                {
                    Console.WriteLine($"[ERROR] no csv at {Path.GetFullPath(path)}");
                    return;
                }
            }

            var definitions = ParseDefinitions(await CommandLinesUtils.LoadCsvTable(definitionsPath, definitionsPath, verbose), out var errors);
            var texts = await Translations.LoadAsync(textsPath, verbose);
            var textById = texts.ById.ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var primary = string.IsNullOrWhiteSpace(Config.DefaultLocale) ? "en-US" : Config.DefaultLocale;

            var only = CommandLinesUtils.ParseIapFilter(Args.TryGetOption("--slug", ""));
            if (only.Count > 0)
                definitions = definitions.Where(d => only.Contains(d.Slug)).ToList();

            foreach (var d in definitions)
            {
                var rows = textById.TryGetValue(d.VendorId, out var r) ? r : new List<TranslationRow>();
                var allowed = d.IsAchievement ? AchievementFields : LeaderboardFields;
                var required = d.IsAchievement ? AchievementFields : new[] { "name" };

                foreach (var row in rows.Where(x => !allowed.Contains(x.Field)))
                    errors.Add($"texts: '{row.Key}' is not a field of a Game Center {d.Kind}");

                foreach (var field in required)
                {
                    if (!rows.Any(x => x.Field == field && x.Values.ContainsKey(primary)))
                        errors.Add($"texts: '{d.VendorId}.{field}' has no {primary} text ({d.Slug})");
                }

                foreach (var row in rows.Where(x => x.Field.EndsWith("_description")))
                {
                    foreach (var (locale, value) in row.Values.Where(v => v.Value.Length > MaxDescriptionLength))
                        errors.Add($"texts: '{row.Key}' [{locale}] is {value.Length} characters, at most {MaxDescriptionLength}");
                }
            }

            foreach (var kind in new[] { AchievementKind, LeaderboardKind })
            {
                foreach (var locale in texts.Locales)
                {
                    var clashes = definitions.Where(d => d.Kind == kind)
                        .Select(d => (d.VendorId, Name: textById.TryGetValue(d.VendorId, out var rows) ? rows.FirstOrDefault(x => x.Field == "name")?.Values.GetValueOrDefault(locale) : null))
                        .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                        .GroupBy(x => x.Name!.Trim(), StringComparer.OrdinalIgnoreCase)
                        .Where(g => g.Count() > 1);

                    foreach (var clash in clashes)
                        errors.Add($"texts: {kind} name \"{clash.Key}\" [{locale}] is used by {string.Join(" and ", clash.Select(x => x.VendorId))}");
                }
            }

            if (errors.Count > 0)
            {
                Console.WriteLine($"[ERROR] {errors.Count} problem(s), nothing was sent:");
                foreach (var error in errors)
                    Console.WriteLine($"        {error}");
                return;
            }

            Console.WriteLine($"read {definitions.Count} definition(s) and {texts.Rows.Count} text key(s) in {texts.Locales.Count} language(s): {string.Join(", ", texts.Locales)}");

            var achievements = await GetAchievementsAsync(verbose);
            if (achievements is null || GameCenterDetailId is null)
                return;

            var existing = achievements
                .Select(a => new Existing(AchievementKind, a.Id, a.VendorIdentifier, (int?)a.Data["attributes"]?["points"] ?? 0, ByLocale(a.Localizations.Select(l => l.Node))))
                .ToList();

            existing.AddRange(await GetLeaderboardsAsync(verbose));

            var pointsNow = existing.Where(e => e.Kind == AchievementKind).Sum(e => e.Points);
            var pointsNew = definitions.Where(d => d.IsAchievement && !existing.Any(e => e.Kind == AchievementKind && e.VendorId == d.VendorId)).Sum(d => d.Points);

            if (pointsNow + pointsNew > MaxPointsInAll)
            {
                Console.WriteLine($"[ERROR] the achievements would hold {pointsNow + pointsNew} points, Game Center allows {MaxPointsInAll} ({pointsNow} already used). Nothing was sent.");
                return;
            }

            var clashesWithOther = definitions
                .Where(d => existing.Any(e => e.VendorId == d.VendorId && e.Kind != d.Kind))
                .Select(d => $"{d.VendorId} ({d.Slug}) already exists as a {(d.IsAchievement ? LeaderboardKind : AchievementKind)}")
                .ToList();

            if (clashesWithOther.Count > 0)
            {
                Console.WriteLine("[ERROR] nothing was sent:");
                foreach (var clash in clashesWithOther)
                    Console.WriteLine($"        {clash}");
                return;
            }

            var plan = definitions.Select(d =>
            {
                var match = existing.FirstOrDefault(e => e.Kind == d.Kind && e.VendorId == d.VendorId);
                var wanted = WantedLocales(d, textById);
                var missing = wanted.Where(l => match is null || !match.Has(l)).ToList();
                var changed = updateTexts && match is not null
                    ? ChangedTexts(match, textById.GetValueOrDefault(d.VendorId) ?? new List<TranslationRow>())
                    : new List<TextChange>();
                return (Definition: d, Match: match, MissingLocales: missing, Changed: changed);
            }).ToList();

            Console.WriteLine();
            foreach (var (d, match, missing, changed) in plan)
            {
                var action = match is null ? "create" : "exists";
                var settings = d.IsAchievement
                    ? $"{d.Points,3} pt  {(d.Hidden ? "hidden" : "shown before earned")}"
                    : $"{d.ScoreFormat} {d.ScoreSort} {d.SubmissionType}{(d.ScoreMin is null ? "" : $" {d.ScoreMin}..{d.ScoreMax}")}";
                var languages = missing.Count == 0 ? "all languages there" : $"+ {string.Join(", ", missing)}";
                Console.WriteLine($"   {action} {d.Kind,-11} {d.VendorId,-22} {d.Slug,-18} {settings}  [{languages}]");

                foreach (var change in changed)
                {
                    foreach (var (attribute, value) in change.Attributes)
                        Console.WriteLine($"          [{change.Locale}] {attribute}: {value}");
                }

                if (verbose)
                {
                    foreach (var row in textById.GetValueOrDefault(d.VendorId) ?? new List<TranslationRow>())
                        Console.WriteLine($"          {row.Field}: {row.Values.GetValueOrDefault(primary)}");
                }
            }

            var toCreate = plan.Count(p => p.Match is null);
            var localizations = plan.Sum(p => p.MissingLocales.Count);
            var textChanges = plan.Sum(p => p.Changed.Count);

            Console.WriteLine();
            Console.WriteLine($"{toCreate} to create, {plan.Count - toCreate} already there, {localizations} language(s) to add{(updateTexts ? $", {textChanges} language(s) with changed texts" : "")}.");
            Console.WriteLine($"achievement points: {pointsNow} now + {pointsNew} new = {pointsNow + pointsNew} of {MaxPointsInAll}.");

            if (DryRun)
            {
                Console.WriteLine();
                Console.WriteLine("dry run, nothing was sent.");
                return;
            }

            Console.WriteLine();

            var created = new List<string>();
            var addedLocales = 0;
            var updatedLocales = 0;

            foreach (var (d, match, missing, changed) in plan)
            {
                var id = match?.Id;

                try
                {
                    if (id is null)
                    {
                        id = d.IsAchievement ? await CreateAchievementAsync(d) : await CreateLeaderboardAsync(d);
                        created.Add(d.VendorId);
                        Console.WriteLine($"   created {d.Kind,-11} {d.VendorId,-22} {d.Slug}");
                    }

                    foreach (var locale in missing)
                    {
                        await CreateLocalizationAsync(d, id, locale, textById[d.VendorId]);
                        addedLocales++;
                        if (verbose)
                            Console.WriteLine($"      + {locale}");
                    }

                    foreach (var change in changed)
                    {
                        var type = d.IsAchievement ? "gameCenterAchievementLocalizations" : "gameCenterLeaderboardLocalizations";
                        await Http.PatchAsync($"/v1/{type}/{change.LocalizationId}", AscHttp.BodyWithAttributes(type, change.LocalizationId, change.Attributes));
                        updatedLocales++;
                        Console.WriteLine($"   updated {d.Kind,-11} {d.VendorId,-22} [{change.Locale}] {string.Join(", ", change.Attributes.Select(a => a.Key))}");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine();
                    PrintApiError($"stopped at {d.Kind} {d.VendorId} ({d.Slug})", ex);
                    Console.WriteLine($"        before it: {created.Count} item(s) created ({string.Join(", ", created)}), {addedLocales} language(s) added.");
                    Console.WriteLine(id is null
                        ? $"        {d.VendorId} itself was not created."
                        : $"        {d.VendorId} exists (id {id}); its missing languages are added on the next run.");
                    Console.WriteLine("        nothing after it was sent. Fix the cause and run again: what exists is skipped.");
                    return;
                }
            }

            Console.WriteLine();
            Console.WriteLine($"created {created.Count} item(s), added {addedLocales} language(s), updated the texts of {updatedLocales}. Everything is 'Prepare for Submission', nothing was submitted.");
        }
        catch (Exception ex)
        {
            PrintApiError("create-game-center failed", ex);
        }
    }

    private static List<string> WantedLocales(Definition d, Dictionary<string, List<TranslationRow>> textById)
    {
        var rows = textById.GetValueOrDefault(d.VendorId) ?? new List<TranslationRow>();
        var name = rows.FirstOrDefault(r => r.Field == "name");
        if (name is null)
            return new List<string>();

        return name.Values.Keys
            .Where(locale => !d.IsAchievement || AchievementFields.All(f => rows.Any(r => r.Field == f && r.Values.ContainsKey(locale))))
            .ToList();
    }

    private static Dictionary<string, JsonNode> ByLocale(IEnumerable<JsonNode> localizations)
        => localizations
            .Where(l => !string.IsNullOrEmpty((string?)l["attributes"]?["locale"]))
            .GroupBy(l => (string)l["attributes"]!["locale"]!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    private static List<TextChange> ChangedTexts(Existing match, List<TranslationRow> rows)
    {
        var changes = new List<TextChange>();

        foreach (var (locale, node) in match.Localizations)
        {
            var attributes = new JsonObject();

            foreach (var row in rows)
            {
                if (!AttributeOf.TryGetValue(row.Field, out var attribute) || !row.Values.TryGetValue(locale, out var value))
                    continue;

                if (!string.Equals((string?)node["attributes"]?[attribute], value, StringComparison.Ordinal))
                    attributes[attribute] = value;
            }

            if (attributes.Count > 0)
                changes.Add(new TextChange(locale, (string?)node["id"] ?? "", attributes));
        }

        return changes;
    }

    private async Task<List<Existing>> GetLeaderboardsAsync(bool verbose)
    {
        var detail = await Http.GetAsync($"/v1/gameCenterDetails/{GameCenterDetailId}");
        var groupId = (string?)detail["data"]?["relationships"]?["gameCenterGroup"]?["data"]?["id"];

        var page = string.IsNullOrWhiteSpace(groupId)
            ? await Http.GetPagedAsync($"/v1/gameCenterDetails/{GameCenterDetailId}/gameCenterLeaderboards?limit=200")
            : await Http.GetPagedAsync($"/v1/gameCenterGroups/{groupId}/gameCenterLeaderboards?limit=200");

        var result = new List<Existing>();

        foreach (var node in page.Data.OfType<JsonNode>())
        {
            var id = (string?)node["id"] ?? "";
            var localizations = await Http.GetPagedAsync($"/v1/gameCenterLeaderboards/{id}/localizations?limit=200");
            result.Add(new Existing(LeaderboardKind, id, (string?)node["attributes"]?["vendorIdentifier"] ?? "", 0, ByLocale(localizations.Data.OfType<JsonNode>())));
        }

        Console.WriteLine($"   -> {result.Count} leaderboard(s)");
        return result;
    }

    private async Task<string> CreateAchievementAsync(Definition d)
    {
        var response = await Http.PostAsync(
            "/v1/gameCenterAchievements",
            AscHttp.Body(
                "gameCenterAchievements",
                new JsonObject { ["gameCenterDetail"] = AscHttp.Link("gameCenterDetails", GameCenterDetailId!) },
                new JsonObject
                {
                    ["referenceName"] = d.Slug,
                    ["vendorIdentifier"] = d.VendorId,
                    ["points"] = d.Points,
                    ["showBeforeEarned"] = !d.Hidden,
                    ["repeatable"] = false,
                }
            )
        );

        return (string?)response["data"]?["id"] ?? throw new InvalidOperationException("App Store Connect answered without an id");
    }

    private async Task<string> CreateLeaderboardAsync(Definition d)
    {
        var attributes = new JsonObject
        {
            ["referenceName"] = d.Slug,
            ["vendorIdentifier"] = d.VendorId,
            ["defaultFormatter"] = d.ScoreFormat,
            ["submissionType"] = d.SubmissionType,
            ["scoreSortType"] = d.ScoreSort,
        };

        if (d.ScoreMin is not null)
        {
            attributes["scoreRangeStart"] = d.ScoreMin;
            attributes["scoreRangeEnd"] = d.ScoreMax;
        }

        var response = await Http.PostAsync(
            "/v1/gameCenterLeaderboards",
            AscHttp.Body(
                "gameCenterLeaderboards",
                new JsonObject { ["gameCenterDetail"] = AscHttp.Link("gameCenterDetails", GameCenterDetailId!) },
                attributes
            )
        );

        return (string?)response["data"]?["id"] ?? throw new InvalidOperationException("App Store Connect answered without an id");
    }

    private async Task CreateLocalizationAsync(Definition d, string id, string locale, List<TranslationRow> rows)
    {
        string? Text(string field) => rows.FirstOrDefault(r => r.Field == field)?.Values.GetValueOrDefault(locale);

        if (d.IsAchievement)
        {
            await Http.PostAsync(
                "/v1/gameCenterAchievementLocalizations",
                AscHttp.Body(
                    "gameCenterAchievementLocalizations",
                    new JsonObject { ["gameCenterAchievement"] = AscHttp.Link("gameCenterAchievements", id) },
                    new JsonObject
                    {
                        ["locale"] = locale,
                        ["name"] = Text("name"),
                        ["beforeEarnedDescription"] = Text("before_earned_description"),
                        ["afterEarnedDescription"] = Text("after_earned_description"),
                    }
                )
            );
            return;
        }

        var attributes = new JsonObject { ["locale"] = locale, ["name"] = Text("name") };
        if (Text("formatter_suffix") is { } suffix)
            attributes["formatterSuffix"] = suffix;
        if (Text("formatter_suffix_singular") is { } singular)
            attributes["formatterSuffixSingular"] = singular;

        await Http.PostAsync(
            "/v1/gameCenterLeaderboardLocalizations",
            AscHttp.Body(
                "gameCenterLeaderboardLocalizations",
                new JsonObject { ["gameCenterLeaderboard"] = AscHttp.Link("gameCenterLeaderboards", id) },
                attributes
            )
        );
    }

    private static List<Definition> ParseDefinitions(CommandLinesUtils.CsvTable table, out List<string> errors)
    {
        errors = new List<string>();
        var result = new List<Definition>();

        foreach (var header in new[] { "slug", "kind", "vendor_id" })
        {
            if (!table.Headers.Contains(header, StringComparer.OrdinalIgnoreCase))
                errors.Add($"definitions: no '{header}' column");
        }

        if (errors.Count > 0)
            return result;

        for (int i = 0; i < table.Rows.Count; i++)
        {
            var row = table.Rows[i];
            var line = i + 2;
            string Cell(string name) => row.TryGetValue(name, out var v) ? v.Trim() : "";

            var slug = Cell("slug");
            var kind = Cell("kind").ToLowerInvariant();
            var vendorId = Cell("vendor_id");
            var where = $"definitions line {line} '{slug}'";

            if (slug == "")
                errors.Add($"definitions line {line}: empty slug");
            if (!VendorIdPattern.IsMatch(vendorId))
                errors.Add($"{where}: vendor_id '{vendorId}' must be 1..100 letters, digits, '_' or '.'");

            if (kind == AchievementKind)
            {
                if (!int.TryParse(Cell("points"), out var points) || points < 1 || points > MaxPoints)
                    errors.Add($"{where}: points must be 1..{MaxPoints}, not '{Cell("points")}'");

                var hidden = Cell("hidden").ToLowerInvariant();
                if (hidden is not ("" or "true" or "false"))
                    errors.Add($"{where}: hidden must be true or false, not '{hidden}'");

                result.Add(new Definition(line, slug, kind, vendorId, points, hidden == "true", "", "", "", null, null));
            }
            else if (kind == LeaderboardKind)
            {
                var sort = Cell("score_sort").ToUpperInvariant();
                if (sort == "")
                    sort = "DESC";
                if (sort is not ("DESC" or "ASC"))
                    errors.Add($"{where}: score_sort must be DESC or ASC, not '{sort}'");

                var format = Cell("score_format").ToUpperInvariant();
                if (format == "")
                    format = "INTEGER";
                if (!Formatters.Contains(format))
                    errors.Add($"{where}: score_format '{format}' is not one of {string.Join(", ", Formatters)}");

                var submission = Cell("submission_type").ToUpperInvariant();
                if (submission == "")
                    submission = "BEST_SCORE";
                if (submission is not ("BEST_SCORE" or "MOST_RECENT_SCORE"))
                    errors.Add($"{where}: submission_type must be BEST_SCORE or MOST_RECENT_SCORE, not '{submission}'");

                var min = Cell("score_min");
                var max = Cell("score_max");
                if ((min == "") != (max == ""))
                    errors.Add($"{where}: give both score_min and score_max, or neither");
                else if (min != "" && (!long.TryParse(min, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lo)
                                       || !long.TryParse(max, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hi) || lo > hi))
                    errors.Add($"{where}: score_min '{min}' and score_max '{max}' must be whole numbers, min not above max");

                result.Add(new Definition(line, slug, kind, vendorId, 0, false, sort, format, submission, min == "" ? null : min, max == "" ? null : max));
            }
            else
            {
                errors.Add($"{where}: kind must be '{AchievementKind}' or '{LeaderboardKind}', not '{kind}'");
            }
        }

        foreach (var group in result.GroupBy(d => d.VendorId, StringComparer.Ordinal).Where(g => g.Count() > 1))
            errors.Add($"definitions: vendor_id '{group.Key}' is used {group.Count()} times");
        foreach (var group in result.GroupBy(d => d.Slug, StringComparer.Ordinal).Where(g => g.Count() > 1))
            errors.Add($"definitions: slug '{group.Key}' is used {group.Count()} times");

        return result;
    }
}
