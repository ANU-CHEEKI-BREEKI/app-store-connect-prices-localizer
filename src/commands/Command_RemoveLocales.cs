using System.Text.Json.Nodes;

public class Command_RemoveLocales : AppMetadataCommandBase
{
    public override string Name => "remove-locales";

    public override string Description
        => "Deletes whole languages from the store page: the editable version's localization and the App Info's (name, subtitle), and with --events from every In-App Event. Prints the plan and deletes nothing without --confirm.";

    public override void PrintHelp()
    {
        Console.WriteLine("remove-locales --locales <code[,code...]> [--events] [--version <x.y.z>] [--confirm] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("Only the editable version and the editable App Info are touched, so a removed language disappears from the store when that version is released. The app's primary language is never deleted.");
        CommandLinesUtils.PrintDescription("In-App Purchase and achievement languages are 'locales prune'. Nothing is sent to review.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("--locales <code[,code...]>", "The languages to delete, e.g. 'bn-BD,hi'. Required.");
        CommandLinesUtils.PrintOption("--events", "Also delete these languages from every In-App Event of the app.");
        CommandLinesUtils.PrintOption("--version <x.y.z>", "Delete from this exact app store version instead of the editable one.");
        CommandLinesUtils.PrintOption("--confirm", "Actually delete. Without it the command only prints what it would delete.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    protected override async Task InternalExecuteAsync()
    {
        var verbose = Args.HasFlag("-v");
        var confirm = Args.HasFlag("--confirm");

        var locales = Args.TryGetOption("--locales", "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (locales.Count == 0)
        {
            Console.WriteLine("[ERROR] name the languages to delete: --locales <code[,code...]>");
            return;
        }

        try
        {
            var app = await Http.GetAsync($"/v1/apps/{Config.AppId}");
            var primary = (string?)app["data"]?["attributes"]?["primaryLocale"] ?? "";

            if (locales.Contains(primary))
            {
                Console.WriteLine($"[ERROR] '{primary}' is the app's primary language and cannot be deleted.");
                return;
            }

            if (!confirm)
                Console.WriteLine("   -> PLAN ONLY, nothing will be deleted. Pass --confirm to delete.");

            var target = await ResolveTargetAsync(requireEditable: true, verbose);
            if (target is null)
                return;

            var plan = new List<(string Label, string Path)>();

            foreach (var localization in target.VersionLocalizations.Where(l => locales.Contains(LocaleOf(l))))
                plan.Add(($"version {target.VersionString} [{LocaleOf(localization)}]", $"/v1/appStoreVersionLocalizations/{(string?)localization["id"]}"));

            var withVersion = target.VersionLocalizations.Select(LocaleOf).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // App Store Connect deletes the App Info localization together with the version's one: a second delete is a 404
            foreach (var localization in target.AppInfoLocalizations.Where(l => locales.Contains(LocaleOf(l)) && !withVersion.Contains(LocaleOf(l))))
                plan.Add(($"app info (name, subtitle) [{LocaleOf(localization)}]", $"/v1/appInfoLocalizations/{(string?)localization["id"]}"));

            if (Args.HasFlag("--events"))
            {
                var events = await Http.GetPagedAsync($"/v1/apps/{Config.AppId}/appEvents?limit=200");
                foreach (var appEvent in events.Data.OfType<JsonNode>())
                {
                    var name = (string?)appEvent["attributes"]?["referenceName"] ?? "";
                    var page = await Http.GetPagedAsync($"/v1/appEvents/{(string?)appEvent["id"]}/localizations?limit=50");
                    foreach (var localization in page.Data.OfType<JsonNode>().Where(l => locales.Contains(LocaleOf(l))))
                        plan.Add(($"event '{name}' [{LocaleOf(localization)}]", $"/v1/appEventLocalizations/{(string?)localization["id"]}"));
                }
            }

            foreach (var missing in locales.Where(code => plan.All(p => !p.Label.EndsWith($"[{code}]", StringComparison.OrdinalIgnoreCase))))
                Console.WriteLine($"Warning: '{missing}' was found nowhere.");

            var deleted = 0;
            var failed = new List<string>();

            foreach (var (label, path) in plan)
            {
                if (!confirm)
                {
                    Console.WriteLine($"      would delete {label}");
                    continue;
                }

                try
                {
                    await Http.DeleteAsync(path);
                    deleted++;
                    Console.WriteLine($"      deleted {label}");
                }
                catch (Exception ex)
                {
                    PrintApiError($"failed to delete {label}", ex);
                    failed.Add(label);
                }
            }

            Console.WriteLine();
            Console.WriteLine(confirm
                ? $"summary: {deleted} deleted, {failed.Count} failed."
                : $"summary: {plan.Count} localization(s) would be deleted.");
        }
        catch (Exception ex)
        {
            PrintApiError("failed to delete languages", ex);
        }
    }

    private static string LocaleOf(JsonNode localization)
        => (string?)localization["attributes"]?["locale"] ?? "";
}
