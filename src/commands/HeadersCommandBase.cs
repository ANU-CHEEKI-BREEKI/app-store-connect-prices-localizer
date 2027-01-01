using System.Text.Json.Nodes;
using System.Xml;

public abstract class HeadersCommandBase : AppScreenshotsCommandBase
{
    protected const string PlacementType = "PRODUCT_PAGE_HEADER_ASSET";
    private const string Feature = "APP_STORE_VERSIONS";

    protected record HeaderSpec(JsonNode Node, bool IsVideo)
    {
        public string Id => (string?)Node["specId"] ?? "";
        public long MaxFileSize => (long?)Node["maxFileSize"] ?? long.MaxValue;
        public bool AlphaAllowed => (bool?)Node["alphaAllowed"] ?? true;
        public bool AudioRequired => (bool?)Node["audioRequired"] ?? false;

        public List<string> Extensions => Items(Node["fileExtensions"]).Select(e => (string?)e ?? "").ToList();

        public List<(int Min, int Max)> FrameRates => Items(Node["frameRates"])
            .Select(r => ((int?)r["minFps"] ?? 0, (int?)r["maxFps"] ?? int.MaxValue))
            .ToList();

        public (decimal Min, decimal Max) Duration => (
            Seconds(Node["duration"]?["min"], 0),
            Seconds(Node["duration"]?["max"], decimal.MaxValue)
        );

        public bool AcceptsSize(int width, int height)
            => width >= Dimension("minWidth") && width <= Dimension("maxWidth")
                && height >= Dimension("minHeight") && height <= Dimension("maxHeight");

        public string Size => Dimension("minWidth") == Dimension("maxWidth") && Dimension("minHeight") == Dimension("maxHeight")
            ? $"{Dimension("minWidth")}x{Dimension("minHeight")}"
            : $"{Dimension("minWidth")}x{Dimension("minHeight")} to {Dimension("maxWidth")}x{Dimension("maxHeight")}";

        public string Rates => string.Join(" or ", FrameRates.Select(r => r.Min == r.Max ? $"{r.Min}" : $"{r.Min}-{r.Max}"));

        public string Describe()
        {
            var parts = new List<string>
            {
                $"{Size} ({(string?)Node["aspectRatio"]})",
                string.Join(" ", Extensions),
                $"up to {Megabytes(MaxFileSize)}",
            };

            if (IsVideo)
            {
                parts.Add($"{Rates} fps");
                parts.Add($"{VideoFile.Seconds(Duration.Min)}-{VideoFile.Seconds(Duration.Max)} s");
                parts.Add(AudioRequired ? "audio required" : "audio not required");
            }
            else if (!AlphaAllowed)
                parts.Add("no transparency");

            return string.Join(", ", parts);
        }

        private int Dimension(string name)
            => (int?)Node["dimensions"]?[name] ?? 0;

        private static decimal Seconds(JsonNode? iso, decimal missing)
            => (string?)iso is { } text ? (decimal)XmlConvert.ToTimeSpan(text).TotalSeconds : missing;
    }

    protected record HeaderGroup(string Id, int MaxCount, HashSet<string> SpecIds);

    protected record HeaderRules(List<HeaderSpec> Specs, List<HeaderGroup> Groups, string Category);

    protected record LibraryAsset(JsonNode Node, bool IsVideo)
    {
        public string Id => (string?)Node["id"] ?? "";
        public string FileName => Attribute("fileName") ?? "";
        public long FileSize => (long?)Node["attributes"]?["fileSize"] ?? 0;
        public string Name => Attribute("referenceName") ?? FileName;
        public string State => Attribute("state") ?? "UNKNOWN";
        public string? SpecId => Attribute("specId");
        public string? TimeCode => Attribute("previewFrameTimeCode");
        public string? CreatedDate => Attribute("createdDate");
        public string? PosterState => (string?)Node["attributes"]?["previewFrameImage"]?["state"]?["state"];

        public string Type => AssetType(IsVideo);

        public bool IsProcessed => State is not ("AWAITING_UPLOAD" or "UPLOAD_COMPLETE" or "FAILED");

        public string? PictureUrl => AscUpload.DownloadUrl(
            IsVideo ? Node["attributes"]?["previewFrameImage"]?["image"] : Node["attributes"]?["imageAsset"]
        );

        public string Problems => string.Join("; ", Items(Node["attributes"]?["stateDetails"])
            .Select(d => $"{(string?)d["code"]} {(string?)d["description"]}".Trim())
            .DefaultIfEmpty("apple gave no details"));

        public string PosterProblems => Node["attributes"]?["previewFrameImage"]?["state"]?["errors"]?.ToJsonString() ?? "apple gave no details";

        private string? Attribute(string name)
            => (string?)Node["attributes"]?[name];
    }

    protected record HeaderPlacement(string Id, string Locale, string Group, string State, LibraryAsset? Asset);

    protected static string AssetType(bool isVideo)
        => isVideo ? "appAssetLibraryVideos" : "appAssetLibraryImages";

    protected static IEnumerable<JsonNode> Items(JsonNode? array)
        => (array as JsonArray ?? new JsonArray()).OfType<JsonNode>();

    protected static string Megabytes(long bytes)
        => FormattableString.Invariant($"{bytes / 1024m / 1024m:0.#} MB");

    protected async Task<HeaderRules> GetRulesAsync()
    {
        Console.WriteLine("   -> Receiving the header requirements...");

        var response = await Http.GetAsync("/v1/appAssetLibraryRefData");
        var data = Items(response["data"]).FirstOrDefault()?["attributes"];

        var type = Items(data?["placementTypes"]).FirstOrDefault(t => (string?)t["placementTypeId"] == PlacementType);

        var policy = Items(data?["features"])
            .Where(f => (string?)f["featureId"] == Feature)
            .SelectMany(f => Items(f["placementPolicies"]))
            .FirstOrDefault(p => (string?)p["placementType"] == PlacementType);

        var specsByGroup = Items(type?["specMappings"]).ToDictionary(
            m => (string?)m["placementGroupId"] ?? "",
            m => Items(m["specs"]).Select(s => (string?)s ?? "").ToHashSet()
        );

        var groups = Items(policy?["groupLimits"])
            .SelectMany(l => Items(l["groupIds"]).Select(g => (Id: (string?)g ?? "", Max: (int?)l["maxCount"] ?? 1)))
            .Where(g => specsByGroup.ContainsKey(g.Id))
            .Select(g => new HeaderGroup(g.Id, g.Max, specsByGroup[g.Id]))
            .ToList();

        var used = groups.SelectMany(g => g.SpecIds).ToHashSet();

        var specs = Items(data?["videoSpecs"]).Select(s => new HeaderSpec(s, true))
            .Concat(Items(data?["imageSpecs"]).Select(s => new HeaderSpec(s, false)))
            .Where(s => used.Contains(s.Id))
            .ToList();

        var category = Items(type?["acceptsAssetCategories"]).Select(c => (string?)c).FirstOrDefault();

        if (groups.Count == 0 || specs.Count == 0 || category is null)
            throw new InvalidOperationException($"apple's reference data has no {PlacementType} for app store versions, so nothing says what a header must be.");

        return new HeaderRules(specs, groups, category);
    }

    protected static void PrintRules(HeaderRules rules)
    {
        Console.WriteLine();
        Console.WriteLine("what a header must be (apple's reference data):");
        Console.WriteLine();

        foreach (var spec in rules.Specs)
            Console.WriteLine($"   {(spec.IsVideo ? "video" : "image")}  {spec.Describe()}");

        foreach (var group in rules.Groups)
            Console.WriteLine($"   at most {group.MaxCount} per language in {group.Id}");
    }

    protected async Task<string> GetLibraryIdAsync()
    {
        var library = await Http.GetAsync($"/v1/apps/{Config.AppId}/assetLibrary");

        return (string?)library["data"]?["id"]
            ?? throw new InvalidOperationException("the app has no asset library.");
    }

    protected async Task<List<LibraryAsset>> GetAssetsAsync(string libraryId, HeaderRules rules)
    {
        Console.WriteLine("   -> Receiving the asset library...");

        var query = $"?filter[category]={rules.Category}&limit=200";
        var videos = await Http.GetPagedAsync($"/v1/appAssetLibraries/{libraryId}/videos{query}");
        var images = await Http.GetPagedAsync($"/v1/appAssetLibraries/{libraryId}/images{query}");

        var headerSpecs = rules.Specs.Select(s => s.Id).ToHashSet();

        return videos.Data.OfType<JsonNode>().Select(v => new LibraryAsset(v, true))
            .Concat(images.Data.OfType<JsonNode>().Select(i => new LibraryAsset(i, false)))
            .Where(a => a.SpecId is null || headerSpecs.Contains(a.SpecId))
            .OrderByDescending(a => a.CreatedDate, StringComparer.Ordinal)
            .ToList();
    }

    protected async Task<List<HeaderPlacement>> GetPlacementsAsync(IReadOnlyCollection<JsonNode> localizations)
    {
        using var throttle = new SemaphoreSlim(6);

        var perLocale = await Task.WhenAll(localizations.Select(async localization =>
        {
            await throttle.WaitAsync();
            try
            {
                var page = await Http.GetPagedAsync(
                    $"/v1/appStoreVersionLocalizations/{(string?)localization["id"]}/placements"
                    + $"?filter[placementType]={PlacementType}&include=image,video&limit=200"
                );

                var included = page.Included.OfType<JsonNode>().ToList();

                return page.Data.OfType<JsonNode>().Select(placement =>
                {
                    var video = (string?)placement["relationships"]?["video"]?["data"]?["id"];
                    var assetId = video ?? (string?)placement["relationships"]?["image"]?["data"]?["id"];
                    var asset = included.FirstOrDefault(i => (string?)i["id"] == assetId);

                    return new HeaderPlacement(
                        (string?)placement["id"] ?? "",
                        (string?)localization["attributes"]?["locale"] ?? "",
                        (string?)placement["attributes"]?["placementGroup"] ?? "",
                        (string?)placement["attributes"]?["state"] ?? "UNKNOWN",
                        asset is null ? null : new LibraryAsset(asset, video is not null)
                    );
                }).ToList();
            }
            finally
            {
                throttle.Release();
            }
        }));

        return perLocale.SelectMany(p => p).ToList();
    }

    protected async Task<string> GetPrimaryLocaleAsync()
    {
        var app = await Http.GetAsync($"/v1/apps/{Config.AppId}?fields[apps]=primaryLocale");

        return (string?)app["data"]?["attributes"]?["primaryLocale"]
            ?? throw new InvalidOperationException("App Store Connect did not say which language of the app is the primary one.");
    }

    protected bool HasAppId()
    {
        if (!string.IsNullOrWhiteSpace(Config.AppId))
            return true;

        Console.WriteLine("[ERROR] no app id. specify it in config.json or with --app-id");
        return false;
    }

    protected static void PrintHeaderError(string what, Exception ex)
    {
        if (ex is AscApiException { StatusCode: 403 } forbidden)
        {
            Console.WriteLine($"[ERROR] {what}: apple refused the api key (403): {forbidden.FirstErrorDetail}");
            Console.WriteLine("        the App Asset Library takes only keys with the role Admin or App Manager, see Users and Access > Integrations in App Store Connect.");
            return;
        }

        PrintApiError(what, ex);
    }
}
