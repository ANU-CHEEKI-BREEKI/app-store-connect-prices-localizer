using System.Text.Json.Nodes;

public class Command_ListHeaders : HeadersCommandBase
{
    public override string Name => "list-headers";
    public override string Description => "Lists the product page headers (the wide video or image on top of the page, iOS 27): what the asset library holds, which languages show one, and what Apple accepts as a header.";

    public override void PrintHelp()
    {
        Console.WriteLine("list-headers [--version <x.y.z>] [--locales <a,b,c>] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("Looks at the editable version and at the live one. Read only.");
        CommandLinesUtils.PrintDescription("A header that is uploaded but placed in no language is in the library and shown nowhere: 'import-header' places it.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("--version <x.y.z>", "Look at this exact app store version only.");
        CommandLinesUtils.PrintOption("--locales <a,b,c>", "Only look at these locales, comma separated. Default is every locale of the version.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    protected override async Task InternalExecuteAsync()
    {
        var verbose = Args.HasFlag("-v");

        try
        {
            if (!HasAppId())
                return;

            Console.WriteLine("   -> Listing product page headers...");

            var rules = await GetRulesAsync();
            var assets = await GetAssetsAsync(await GetLibraryIdAsync(), rules);
            var versions = await GetVersionsAsync(verbose);

            PrintRules(rules);
            PrintAssets(assets);

            foreach (var version in VersionsToShow(versions, verbose))
                await PrintVersionAsync(version, verbose);
        }
        catch (Exception ex)
        {
            PrintHeaderError("failed to list the headers", ex);
        }
    }

    private List<JsonNode> VersionsToShow(List<JsonNode> versions, bool verbose)
    {
        if (versions.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine($"[WARN] app '{Config.AppId}' has no app store versions.");
            return versions;
        }

        if (!string.IsNullOrWhiteSpace(Args.TryGetOption("--version", "")))
            return PickVersion(versions, requireEditable: false, verbose) is { } requested ? [requested] : [];

        var live = versions.FirstOrDefault(v => (string?)v["attributes"]?["appVersionState"] == "READY_FOR_DISTRIBUTION");

        return new[] { versions.FirstOrDefault(IsEditable), live }.OfType<JsonNode>().ToList();
    }

    private static void PrintAssets(List<LibraryAsset> assets)
    {
        Console.WriteLine();
        Console.WriteLine($"headers in the asset library ({assets.Count}):");

        foreach (var asset in assets)
        {
            Console.WriteLine();
            Console.WriteLine($"   {asset.Name}");
            Console.WriteLine($"      {(asset.IsVideo ? "video" : "image")} {asset.Id}, {asset.FileName}, {Megabytes(asset.FileSize)}, created {asset.CreatedDate?[..10]}");
            Console.WriteLine($"      state  {asset.State}{(asset.State == "FAILED" ? $": {asset.Problems}" : "")}");

            if (asset.IsVideo)
                Console.WriteLine($"      poster {asset.TimeCode ?? "-"} {asset.PosterState ?? "not made yet"}");

            if (asset.PictureUrl is { } url)
                Console.WriteLine($"      {url}");
        }
    }

    private async Task PrintVersionAsync(JsonNode version, bool verbose)
    {
        var localizations = await GetVersionLocalizationsAsync((string?)version["id"] ?? "", verbose);

        var target = new MetadataTarget { Version = version, VersionLocalizations = localizations };
        var locales = FilterLocales(target, announce: false);
        var placements = await GetPlacementsAsync(locales.Select(l => target.FindVersionLocalization(l)!).ToList());

        var covered = locales.Where(l => placements.Any(p => p.Locale == l)).ToList();

        Console.WriteLine();
        Console.WriteLine($"version {target.VersionString} ({(string?)version["attributes"]?["appVersionState"]}): a header in {covered.Count} of {locales.Count} languages");

        foreach (var placement in placements)
            Console.WriteLine($"   {placement.Locale,-12} {placement.State,-30} {placement.Asset?.Name ?? "?"}");

        var missing = locales.Except(covered).ToList();
        if (missing.Count > 0)
        {
            var primary = await GetPrimaryLocaleAsync();
            var shown = covered.Contains(primary) ? $"shown from {primary}:" : "no header:  ";
            Console.WriteLine($"   {shown} {string.Join(", ", missing)}");
        }
    }
}
