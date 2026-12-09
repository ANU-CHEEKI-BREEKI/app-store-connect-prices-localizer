using System.Text.Json.Nodes;

public abstract class AppEventLocalesCommandBase : LocalesCommandBase
{
    public const string NameField = "name";
    public const string ShortDescriptionField = "short_description";
    public const string LongDescriptionField = "long_description";

    public const string EventOptionName = "--event <id|reference name[,...]>";
    public const string EventOptionDescription =
        "Only these In-App Events, by the id from the event url or by the reference name. Default is every event of the app.";

    public static readonly TextField[] EventFields =
    {
        new(NameField, "Event Name", 30),
        new(ShortDescriptionField, "Short Description", 50),
        new(LongDescriptionField, "Long Description", 120),
    };

    protected override TextField[] Fields => EventFields;

    public class EventTexts
    {
        public JsonNode Event { get; set; } = null!;
        public List<JsonNode?> Localizations { get; set; } = new();
        public Dictionary<string, JsonNode?> Screenshots { get; set; } = new(StringComparer.Ordinal);

        public string Id => (string?)Event?["id"] ?? "";
        public string ReferenceName => (string?)Event?["attributes"]?["referenceName"] ?? "";
        public string State => (string?)Event?["attributes"]?["eventState"] ?? "";
        public string PrimaryLocale => (string?)Event?["attributes"]?["primaryLocale"] ?? "";

        public List<string> Locales => Localizations
            .Select(l => (string?)l?["attributes"]?["locale"] ?? "")
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        public JsonNode? Find(string locale)
            => Localizations.FirstOrDefault(l => string.Equals((string?)l?["attributes"]?["locale"], locale, StringComparison.OrdinalIgnoreCase));

        public List<JsonNode> ScreenshotsOf(JsonNode? localization)
            => (localization?["relationships"]?["appEventScreenshots"]?["data"] as JsonArray ?? new JsonArray())
                .Select(link => (string?)link?["id"] ?? "")
                .Where(id => Screenshots.TryGetValue(id, out var shot) && shot is not null)
                .Select(id => Screenshots[id]!)
                .ToList();

        public int VideoClipCountOf(JsonNode? localization)
            => (localization?["relationships"]?["appEventVideoClips"]?["data"] as JsonArray)?.Count ?? 0;
    }

    protected async Task<List<EventTexts>> GetEventsAsync(bool verbose)
    {
        Console.WriteLine("   -> Receiving In-App Events...");

        var page = await Http.GetPagedAsync($"/v1/apps/{Config.AppId}/appEvents?limit=200");

        var result = page.Data
            .Where(e => e is not null)
            .OrderBy(e => (string?)e?["attributes"]?["referenceName"], StringComparer.Ordinal)
            .Select(e => new EventTexts { Event = e! })
            .ToList();

        Console.WriteLine($"   -> {result.Count} event(s), receiving their languages...");

        foreach (var appEvent in result)
            await LoadLocalizationsAsync(appEvent, verbose);

        return result;
    }

    protected async Task LoadLocalizationsAsync(EventTexts appEvent, bool verbose)
    {
        try
        {
            var page = await Http.GetPagedAsync(
                $"/v1/appEvents/{appEvent.Id}/localizations?limit=50&include=appEventScreenshots,appEventVideoClips"
            );

            appEvent.Localizations = page.Data.ToList();
            appEvent.Screenshots = page.Included
                .Where(i => (string?)i?["type"] == "appEventScreenshots")
                .ToDictionary(i => (string?)i?["id"] ?? "", i => i, StringComparer.Ordinal);

            if (verbose)
                Console.WriteLine($"      {appEvent.ReferenceName,-40} {appEvent.State,-20} {appEvent.Localizations.Count} language(s)");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Warning: could not read the languages of the event '{appEvent.ReferenceName}': {ex.Message}");
            appEvent.Localizations = new();
        }
    }

    protected List<EventTexts> FilterByEvent(List<EventTexts> events)
    {
        var wanted = ParseList("--event");
        if (wanted.Count == 0)
            return events;

        var kept = events
            .Where(e => wanted.Any(w => string.Equals(w, e.Id, StringComparison.Ordinal)
                || string.Equals(w, e.ReferenceName, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var name in wanted.Where(w => kept.All(e => e.Id != w && !string.Equals(e.ReferenceName, w, StringComparison.OrdinalIgnoreCase))))
            Console.WriteLine($"Warning: --event '{name}' matched no In-App Event.");

        return kept;
    }

    public static string? ValueOf(JsonNode? localization, string field)
        => field switch
        {
            NameField => (string?)localization?["attributes"]?["name"],
            ShortDescriptionField => (string?)localization?["attributes"]?["shortDescription"],
            LongDescriptionField => (string?)localization?["attributes"]?["longDescription"],
            _ => null,
        };

    public static string AttributeOf(string field)
        => field switch
        {
            NameField => "name",
            ShortDescriptionField => "shortDescription",
            LongDescriptionField => "longDescription",
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
        };

    protected async Task UploadScreenshotAsync(string localizationId, string assetType, string fileName, byte[] bytes)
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
