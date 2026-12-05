public class Command_LocalesExportEvents : AppEventLocalesCommandBase
{
    public const string DefaultFileName = "EventTranslations.csv";

    public override string Name => "locales export events";

    public override string Description
        => "Exports the name, short description and long description of every In-App Event into a csv, one row per key and one column per language, ready to be fed to a translation service.";

    public override void PrintHelp()
    {
        Console.WriteLine("locales export events [--csv <path>] [--all-locales] [--locales <code[,code...]>] [--event <id|reference name[,...]>] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription($"Every event contributes three rows: '<event_id>.{NameField}', '<event_id>.{ShortDescriptionField}' and '<event_id>.{LongDescriptionField}'. The event id is the 'eventid' of the event url in App Store Connect.");
        CommandLinesUtils.PrintDescription($"Columns: {string.Join(", ", LeadingColumns)}, then one column per language named like 'English (United States)(en-US)'. Every language an event already has gets a column, and the source locales lead.");
        CommandLinesUtils.PrintDescription($"Pass {AllLocalesOption} to get a column for every one of the {AppStoreLocales.Supported.Length} languages the App Store supports.");
        CommandLinesUtils.PrintDescription($"A name over {EventFields[0].MaxLength} characters, a short description over {EventFields[1].MaxLength} or a long description over {EventFields[2].MaxLength} is reported at the end, because App Store Connect rejects those.");
        CommandLinesUtils.PrintDescription($"If no path is given, the table is written next to your config.json as '{DefaultFileName}', or to the Desktop when there is no config directory. An existing csv is overwritten.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("--csv <path>", $"Where to write the table. A directory is also accepted, then '{DefaultFileName}' is created inside it.");
        CommandLinesUtils.PrintOption(AllLocalesOption, AllLocalesDescription);
        CommandLinesUtils.PrintOption("--locales <code[,code...]>", "Produce columns for exactly these locales, for this run only. Default is the source locales first, then every language already translated.");
        CommandLinesUtils.PrintOption(EventOptionName, EventOptionDescription);
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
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

            Console.WriteLine("   -> Exporting In-App Event texts...");

            var path = ResolveCsvPath("", DefaultFileName);

            var events = FilterByEvent(await GetEventsAsync(Verbose));

            if (events.Count == 0)
            {
                Console.WriteLine("   -> nothing to export, no In-App Events matched.");
                return;
            }

            var locales = ResolveLocales(events.SelectMany(e => e.Locales));

            if (locales.Count == 0)
            {
                Console.WriteLine("   -> no languages at all, and none configured. Nothing to put in the columns.");
                Console.WriteLine("      set 'SourceLocales' in your config.json, or pass --locales <code[,code...]>");
                return;
            }

            Console.WriteLine($"   -> {locales.Count} language(s): {string.Join(", ", locales)}");

            var rows = new List<List<string>>();

            foreach (var appEvent in events)
            {
                foreach (var field in Fields)
                    rows.Add(BuildRow(appEvent, field, locales));
            }

            await CommandLinesUtils.SaveCsv(path, BuildHeaders(locales), rows);

            Console.WriteLine();
            Console.WriteLine($"written: {Path.GetFullPath(path)}");
            Console.WriteLine($"{rows.Count} key(s) from {events.Count} event(s), {locales.Count} language(s).");

            PrintCoverage(rows, locales);
            PrintLimits(rows, locales);
        }
        catch (Exception ex)
        {
            PrintApiError("failed to export In-App Event texts", ex);
        }
    }

    private static List<string> BuildRow(EventTexts appEvent, TextField field, List<string> locales)
    {
        var key = $"{appEvent.Id}.{field.Key}";
        var comment = $"In-App Event '{appEvent.ReferenceName}' > {field.Title}. Max {field.MaxLength} characters.";

        var row = new List<string> { key, key, comment };

        foreach (var locale in locales)
            row.Add(ValueOf(appEvent.Find(locale), field.Key) ?? "");

        return row;
    }
}
