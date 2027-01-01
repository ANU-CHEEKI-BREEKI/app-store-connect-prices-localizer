public class Command_RemoveHeaders : HeadersCommandBase
{
    public override string Name => "remove-headers";
    public override string Description => "Takes the product page header off the languages that do not need one of their own, so that they show the header of the primary language.";

    public override void PrintHelp()
    {
        Console.WriteLine("remove-headers [--locales <a,b,c>] [--version <x.y.z>] [-n] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("Without '--locales' the primary language keeps its header and every other language loses its own. This is refused when the primary language has no header: the page would be left without one.");
        CommandLinesUtils.PrintDescription("Only the place on the page goes away, the file stays in the asset library. Works on the editable version, nothing is submitted.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("--locales <a,b,c>", "Take it off exactly these languages, comma separated. Default is every language but the primary one.");
        CommandLinesUtils.PrintOption("--version <x.y.z>", "Use this exact app store version instead of the editable one.");
        CommandLinesUtils.PrintOption("-n", "Dry run: print what would be taken off, without writing.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    protected override async Task InternalExecuteAsync()
    {
        try
        {
            if (!HasAppId())
                return;

            Console.WriteLine("   -> Removing product page headers...");

            var target = await ResolveTargetAsync(requireEditable: true, Args.HasFlag("-v"));
            if (target is null)
                return;

            if (!IsEditable(target.Version))
            {
                Console.WriteLine($"[ERROR] version {target.VersionString} can not be edited any more.");
                return;
            }

            var requested = ParseList("--locales").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var locales = FilterLocales(target);
            if (requested.Count > 0 && requested.Count != locales.Count)
            {
                Console.WriteLine("[ERROR] nothing was removed, fix --locales.");
                return;
            }

            var placements = await GetPlacementsAsync(locales.Select(l => target.FindVersionLocalization(l)!).ToList());

            if (requested.Count == 0)
            {
                var primary = await GetPrimaryLocaleAsync();
                if (placements.FirstOrDefault(p => p.Locale == primary) is not { } kept)
                {
                    Console.WriteLine($"[ERROR] the primary language {primary} has no header, so the other languages would be left without one. Nothing was removed.");
                    return;
                }

                Console.WriteLine($"   [KEEP]   {primary,-12} {kept.Asset?.Name ?? kept.Id}");
                placements = placements.Where(p => p.Locale != primary).ToList();
            }

            foreach (var placement in placements)
                Console.WriteLine($"   [REMOVE] {placement.Locale,-12} {placement.Asset?.Name ?? placement.Id}");

            Console.WriteLine();

            if (placements.Count == 0)
            {
                Console.WriteLine("nothing to remove.");
                return;
            }

            if (Args.HasFlag("-n") || Args.HasFlag("--dry-run"))
            {
                Console.WriteLine("dry run, nothing was written. Re-run without -n to apply.");
                return;
            }

            var removed = 0;
            try
            {
                foreach (var placement in placements)
                {
                    await Http.DeleteAsync($"/v1/appAssetLibraryPlacements/{placement.Id}");
                    removed++;
                }
            }
            finally
            {
                Console.WriteLine($"removed from {removed} of {placements.Count} languages, the file stays in the asset library.");
            }
        }
        catch (Exception ex)
        {
            PrintHeaderError("failed to remove the headers", ex);
        }
    }
}
