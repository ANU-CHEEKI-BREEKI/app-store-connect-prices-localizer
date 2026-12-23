using System.Text.Json.Nodes;

/// <summary>
/// Fills in what is the same for every game of a developer (the urls, the copyright, the App Review
/// contact) from another app of the account, so a new game does not have to be typed in by hand.
///
/// Only the default language gets the urls here: 'copy-urls' carries them to the others.
/// </summary>
public class Command_CopyAppDetails : AppMetadataCommandBase
{
    private const string Urls = "urls";
    private const string Copyright = "copyright";
    private const string Contact = "contact";

    private static readonly string[] AllParts = { Urls, Copyright, Contact };

    public override string Name => "copy-app-details";

    public override string Description
        => "Copies the Privacy Policy, Support and Marketing url, the copyright and the App Review contact of another app of the account into this one, filling in only what is empty.";

    public override void PrintHelp()
    {
        Console.WriteLine("copy-app-details --from-app <app id> [--parts urls,copyright,contact] [--overwrite] [--version <x.y.z>] [-n] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("The urls go to the default language only, run 'copy-urls' afterwards to give them to the others.");
        CommandLinesUtils.PrintDescription("The contact is the name, phone and email App Review uses. The values are never printed. The notes and the demo account are left alone, they belong to one game.");
        CommandLinesUtils.PrintDescription("Read the plan of a dry run first: a url with the name of the other game in it must not be copied.");

        Console.WriteLine();
        Console.WriteLine("options:");
        CommandLinesUtils.PrintOption("--from-app <app id>", "The app to copy from, 'list-apps' prints the ids.");
        CommandLinesUtils.PrintOption("--parts <a,b,c>", "Copy only these: urls, copyright, contact. Default is all three.");
        CommandLinesUtils.PrintOption("--overwrite", "Replace what this app already has, instead of leaving it alone.");
        CommandLinesUtils.PrintOption("--version <x.y.z>", "Write to this exact app store version instead of the editable one.");
        CommandLinesUtils.PrintOption("-n|--dry-run", "Print everything that would be copied, without sending a single write request.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    protected override async Task InternalExecuteAsync()
    {
        var verbose = Args.HasFlag("-v");
        var dryRun = Args.HasFlag("-n") || Args.HasFlag("--dry-run");
        var overwrite = Args.HasFlag("--overwrite");
        var fromApp = Args.TryGetOption("--from-app", "");

        var parts = Args.TryGetOption("--parts", string.Join(",", AllParts))
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant())
            .ToList();

        var unknown = parts.Except(AllParts).ToList();
        if (unknown.Count > 0 || string.IsNullOrWhiteSpace(fromApp) || fromApp == Config.AppId)
        {
            Console.WriteLine(unknown.Count > 0
                ? $"[ERROR] unknown part(s): {string.Join(", ", unknown)}. Use {string.Join(", ", AllParts)}."
                : "[ERROR] pass --from-app <app id> of another app, 'list-apps' prints the ids.");
            return;
        }

        try
        {
            if (dryRun)
                Console.WriteLine("   -> DRY RUN, nothing will be written.");

            var target = await ResolveTargetAsync(requireEditable: true, verbose);
            if (target is null)
                return;

            var locale = string.IsNullOrWhiteSpace(Config.DefaultLocale) ? "en-US" : Config.DefaultLocale;
            var source = await ReadSourceAsync(fromApp, locale);

            if (parts.Contains(Urls))
                await CopyUrlsAsync(target, source, locale, overwrite, dryRun);

            if (parts.Contains(Copyright))
                await CopyCopyrightAsync(target, source, overwrite, dryRun);

            if (parts.Contains(Contact))
                await CopyContactAsync(target, source, overwrite, dryRun);
        }
        catch (Exception ex)
        {
            PrintApiError("failed to copy the app details", ex);
        }
    }

    private record Source(string VersionId, JsonNode Version, JsonNode? VersionTexts, JsonNode? InfoTexts);

    private async Task<Source> ReadSourceAsync(string appId, string locale)
    {
        var versions = await Http.GetAsync($"/v1/apps/{appId}/appStoreVersions?filter[platform]=IOS&fields[appStoreVersions]=versionString,copyright,createdDate&limit=50");
        var version = (versions["data"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>()
            .OrderByDescending(v => (DateTimeOffset?)v["attributes"]?["createdDate"] ?? DateTimeOffset.MinValue)
            .FirstOrDefault() ?? throw new InvalidOperationException($"app '{appId}' has no app store versions to copy from");

        var versionId = (string?)version["id"] ?? "";
        var versionTexts = await GetVersionLocalizationsAsync(versionId, false);

        var infos = await Http.GetAsync($"/v1/apps/{appId}/appInfos?limit=50");
        var infoId = (string?)(infos["data"] as JsonArray)?.FirstOrDefault()?["id"];
        var infoTexts = infoId is null ? new List<JsonNode>() : await GetAppInfoLocalizationsAsync(infoId, false);

        Console.WriteLine($"   -> source app {appId}, version {(string?)version["attributes"]?["versionString"]}, language {locale}.");

        return new Source(versionId, version, Find(versionTexts), Find(infoTexts));

        JsonNode? Find(List<JsonNode> texts)
            => texts.FirstOrDefault(t => string.Equals((string?)t["attributes"]?["locale"], locale, StringComparison.OrdinalIgnoreCase));
    }

    private async Task CopyUrlsAsync(MetadataTarget target, Source source, string locale, bool overwrite, bool dryRun)
    {
        var version = target.FindVersionLocalization(locale);
        var info = target.FindAppInfoLocalization(locale);

        var support = Decide("support_url", version, source.VersionTexts, "supportUrl", overwrite);
        var marketing = Decide("marketing_url", version, source.VersionTexts, "marketingUrl", overwrite);
        var privacy = Decide("privacy_policy_url", info, source.InfoTexts, "privacyPolicyUrl", overwrite);

        if (dryRun)
            return;

        if (version is not null && (support ?? marketing) is not null)
        {
            var id = (string?)version["id"] ?? "";
            await Http.PatchAsync($"/v1/appStoreVersionLocalizations/{id}", AscHttp.BodyWithAttributes(
                "appStoreVersionLocalizations", id, BuildVersionAttributes(version, marketingUrl: marketing, supportUrl: support)));
        }

        if (info is not null && privacy is not null)
        {
            var id = (string?)info["id"] ?? "";
            var attributes = BuildAppInfoAttributes(info);
            attributes["privacyPolicyUrl"] = privacy;
            await Http.PatchAsync($"/v1/appInfoLocalizations/{id}", AscHttp.BodyWithAttributes("appInfoLocalizations", id, attributes));
        }
    }

    private async Task CopyCopyrightAsync(MetadataTarget target, Source source, bool overwrite, bool dryRun)
    {
        var id = (string?)target.Version["id"] ?? "";
        var current = (await Http.GetAsync($"/v1/appStoreVersions/{id}?fields[appStoreVersions]=copyright"))["data"];
        var copyright = Decide("copyright", current, source.Version, "copyright", overwrite);

        if (copyright is null || dryRun)
            return;

        await Http.PatchAsync($"/v1/appStoreVersions/{id}", AscHttp.BodyWithAttributes(
            "appStoreVersions", id, new JsonObject { ["copyright"] = copyright }));
    }

    private async Task CopyContactAsync(MetadataTarget target, Source source, bool overwrite, bool dryRun)
    {
        var id = (string?)target.Version["id"] ?? "";
        var from = await GetReviewDetailAsync(source.VersionId);
        var to = await GetReviewDetailAsync(id);

        var attributes = new JsonObject();
        foreach (var field in new[] { "contactFirstName", "contactLastName", "contactPhone", "contactEmail" })
        {
            var value = Decide(field, to, from, field, overwrite, secret: true);
            if (value is not null)
                attributes[field] = value;
        }

        if (attributes.Count == 0 || dryRun)
            return;

        if (to is null)
        {
            var body = AscHttp.Body("appStoreReviewDetails", new JsonObject { ["appStoreVersion"] = AscHttp.Link("appStoreVersions", id) }, attributes);
            await Http.PostAsync("/v1/appStoreReviewDetails", body);
            return;
        }

        var detailId = (string?)to["id"] ?? "";
        await Http.PatchAsync($"/v1/appStoreReviewDetails/{detailId}", AscHttp.BodyWithAttributes("appStoreReviewDetails", detailId, attributes));
    }

    /// <summary>a version nobody has opened the review section of has no detail at all: 404, or a null 'data'</summary>
    private async Task<JsonNode?> GetReviewDetailAsync(string versionId)
    {
        try
        {
            return (await Http.GetAsync($"/v1/appStoreVersions/{versionId}/appStoreReviewDetail"))["data"];
        }
        catch (AscApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>the value to write, or null when there is nothing to do; says which of the two it is</summary>
    private static string? Decide(string title, JsonNode? target, JsonNode? source, string attribute, bool overwrite, bool secret = false)
    {
        var wanted = (string?)source?["attributes"]?[attribute];
        var current = (string?)target?["attributes"]?[attribute];

        var (mark, result) = string.IsNullOrWhiteSpace(wanted) ? ("[EMPTY]", null)
            : wanted == current ? ("[SAME]", null)
            : !string.IsNullOrWhiteSpace(current) && !overwrite ? ("[KEEP]", null)
            : ("[SET]", wanted);

        var shown = secret ? "(not printed)" : mark == "[KEEP]" ? $"{current} (the source has {wanted})" : wanted;
        Console.WriteLine($"      {mark,-8} {title,-20} {shown}");
        return result;
    }
}
