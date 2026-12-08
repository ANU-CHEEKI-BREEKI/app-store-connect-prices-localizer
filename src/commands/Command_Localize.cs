using System.Globalization;
using System.Text.Json.Nodes;

public class Command_Localize : CommandBase
{
    protected override async Task InternalExecuteAsync()
    {
        try
        {
            var v = Args.HasFlag("-v");
            var dryRun = Args.HasFlag("-n") || Args.HasFlag("--dry-run");

            var appId = Config.AppId;
            var baseTerritory = Config.DefaultRegion;
            var basePrices = await CommandLinesUtils.LoadBasePrices(Config.ProductDefinitionsFilePath, Args.HasFlag("-v"));
            if (basePrices is null)
                return;
            var localPercentages = await CommandLinesUtils.LoadJson<LocalizedPricesPercentagesConfigs>(Config.LocalizedPricesTemplateFilePath, "./configs/localized-prices-template.json", Args.HasFlag("-v")) ?? new();

            // no restore pre-step: the base price comes straight from the json config, so
            // there is nothing to write before the one real write at the end
            var restorer = new Command_Restore();
            restorer.Initialize(Auth, Config, Args);

            Console.WriteLine("   -> Localizing IAPs...");
            Console.WriteLine("   -> Receiving IAP list...");

            var page = await Http.GetPagedAsync($"/v1/apps/{appId}/inAppPurchasesV2?limit=200");

            var iaps = FilterByIap(page.Data, p => (string?)p?["attributes"]?["productId"]);

            var pricesSetup = new List<IapPriceSetup>();
            var failed = new List<string>();

            var parallelism = ResolveParallelism(iaps.Count, v);
            var gate = new SemaphoreSlim(parallelism);

            // products are independent, so a few of them go at once; how many is decided
            // above from the quota the api reports. The lists are shared, hence the locks
            await Task.WhenAll(iaps.Select(async item =>
            {
                await gate.WaitAsync();

                try
                {
                    await LocalizePrises(item!, basePrices, pricesSetup, localPercentages, baseTerritory, v);
                }
                catch (Exception ex)
                {
                    lock (failed)
                    {
                        Console.WriteLine($"[FAILED] {(string?)item?["attributes"]?["productId"]}: {ex.Message}");
                        failed.Add((string?)item?["attributes"]?["productId"] ?? "?");
                    }
                }
                finally
                {
                    gate.Release();
                }
            }));

            var lister = new Command_List();
            lister.Initialize(Auth, Config, Args);
            var planPath = Args.TryGetOption("--plan", DefaultPlanPath());
            await WritePlan(pricesSetup, lister, localPercentages, planPath, gate);

            if (dryRun)
            {
                Console.WriteLine();
                Console.WriteLine($"[DRY RUN] nothing was sent to App Store Connect. {pricesSetup.Count} product(s) would be written, every new price is in {planPath}");
                return;
            }

            await Task.WhenAll(pricesSetup.Select(async setup =>
            {
                await gate.WaitAsync();

                try
                {
                    await restorer.SetPrices(setup, v);
                }
                catch (Exception ex)
                {
                    lock (failed)
                    {
                        Console.WriteLine($"[FAILED] {(string?)setup.Iap["attributes"]?["productId"]}: {ex.Message}");
                        failed.Add((string?)setup.Iap["attributes"]?["productId"] ?? "?");
                    }
                }
                finally
                {
                    gate.Release();
                }
            }));

            if (failed.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine($"[RETRY] {failed.Count} product(s) failed. Nothing was half-written: a product either got its whole new price schedule or kept the old one. Run again for just them:");
                Console.WriteLine($"        dotnet run -- localize --iap {string.Join(",", failed.Distinct())}");
            }

            // print what we set at the end
            var listCommand = new Command_List();
            listCommand.Initialize(Auth, Config, Args);
            await listCommand.ExecuteAsync();

            Console.WriteLine($"   -> {AscHttp.RequestCount} request(s) to App Store Connect this run.");
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
        }
    }

    private async Task LocalizePrises(JsonNode iap, ProductConfigs basePrices, List<IapPriceSetup> pricesSetup, LocalizedPricesPercentagesConfigs localPercentages, string baseTerritory, bool v)
    {
        var productId = (string?)iap["attributes"]?["productId"] ?? "";

        if (!basePrices.TryGetValue(productId, out var configuredPrice))
        {
            Console.WriteLine($"[SKIP] {productId}: no default_price in the product definitions csv, nothing to localize from.");
            return;
        }

        // the marketing tweak restore always applied: 5.00 becomes 4.99
        if (configuredPrice == Math.Truncate(configuredPrice))
            configuredPrice -= 0.01m;

        // the base territory's grid, the only grid this command ever pages through
        var gridPage = await Http.GetPagedAsync(
            $"/v2/inAppPurchases/{(string?)iap["id"]}/pricePoints?filter[territory]={baseTerritory}&limit=200"
        );
        var grid = gridPage.Data.Where(g => g is not null).Select(g => g!).ToList();

        var baseAnchor = Command_Restore.FindClosestInGrid(grid, (double)configuredPrice);

        if (baseAnchor is null)
        {
            Console.WriteLine($"[SKIP] {productId}: no price point near {configuredPrice} in {baseTerritory}.");
            return;
        }

        Console.WriteLine($"   -> Localizing iap: {productId}.");

        // one equalizations call per distinct multiplier: apple answers with its matching
        // point of every territory at once, already in that territory's own currency
        var multipliers = localPercentages.Values.Append(1m).Distinct().ToList();
        var byMultiplier = new Dictionary<decimal, Dictionary<string, JsonNode>>();
        var anchorByMultiplier = new Dictionary<decimal, JsonNode>();

        foreach (var multiplier in multipliers)
        {
            var target = configuredPrice * multiplier;
            if (target == Math.Truncate(target))
                target -= 0.01m;

            var anchor = multiplier == 1m ? baseAnchor : Command_Restore.FindClosestInGrid(grid, (double)target);
            if (anchor is null)
                continue;

            var perTerritory = await EqualizeAsync(anchor, baseTerritory);

            byMultiplier[multiplier] = perTerritory;
            anchorByMultiplier[multiplier] = anchor;

            if (v)
                Console.WriteLine($"Anchor x{multiplier}: {(string?)anchor["attributes"]?["customerPrice"]} {baseTerritory}, equalized into {perTerritory.Count} territories.");
        }

        var priceSetup = new IapPriceSetup()
        {
            Iap = iap,
            BasePrice = (double)configuredPrice,
            BaseTerritoryCode = baseTerritory,
            LocalPrices = new()
        };

        // territories whose equalized price came out with no cents at all, grouped by the
        // multiplier that produced it, so one step down the ladder answers for all of them at once
        var wholePriced = new Dictionary<decimal, List<string>>();

        // every territory the base equalizes into gets the point of its own multiplier
        foreach (var (territory, basePoint) in byMultiplier[1m])
        {
            var multiplier = localPercentages.TryGetValue(territory, out var percentage) ? percentage : 1m;

            if (!byMultiplier.TryGetValue(multiplier, out var perTerritory)
                || !perTerritory.TryGetValue(territory, out var point))
                continue;

            priceSetup.CandidatePoints[territory] = point;
            priceSetup.LocalPrices[territory] = double.Parse((string)point["attributes"]!["customerPrice"]!, CultureInfo.InvariantCulture);

            // apple equalizes into whatever its own ladder holds, and for some territories that is
            // a bare '6' next to a page full of .99 prices. The base territory is left out: it
            // already carries the exact price the csv asked for
            if (territory != baseTerritory
                && Command_Restore.PriceOf(point) is decimal price
                && price == Math.Truncate(price))
            {
                if (!wholePriced.TryGetValue(multiplier, out var list))
                    wholePriced[multiplier] = list = new List<string>();

                list.Add(territory);
            }

            if (v)
                Console.WriteLine($"Calculating price for {territory}: {(string?)basePoint["attributes"]?["customerPrice"],10} * {multiplier,3} = {priceSetup.LocalPrices[territory],10:##.00}");
        }

        await UnroundPrices(priceSetup, grid, anchorByMultiplier, wholePriced, baseTerritory, v);

        foreach (var (territory, basePoint) in byMultiplier[1m])
        {
            var multiplier = localPercentages.TryGetValue(territory, out var percentage) ? percentage : 1m;

            if (territory != baseTerritory
                && multiplier == 1m
                && priceSetup.CandidatePoints.TryGetValue(territory, out var chosen)
                && (string?)chosen["id"] == (string?)basePoint["id"])
                priceSetup.AutoTerritories.Add(territory);
        }

        lock (pricesSetup)
            pricesSetup.Add(priceSetup);
    }

    /// <summary>
    /// apple's answer for one price point in every other territory, in that territory's own
    /// currency. The anchor itself is not echoed back, so the base territory is added by hand
    /// </summary>
    private async Task<Dictionary<string, JsonNode>> EqualizeAsync(JsonNode anchor, string baseTerritory)
    {
        var perTerritory = new Dictionary<string, JsonNode>(StringComparer.Ordinal);

        var equalizations = await Http.GetPagedAsync(
            $"/v1/inAppPurchasePricePoints/{Uri.EscapeDataString((string)anchor["id"]!)}/equalizations?include=territory&limit=200"
        );

        foreach (var point in equalizations.Data)
        {
            var territoryId = (string?)point?["relationships"]?["territory"]?["data"]?["id"];
            if (territoryId is not null)
                perTerritory[territoryId] = point!;
        }

        // the anchor itself is the base territory's answer; equalizations do not echo it back
        perTerritory[baseTerritory] = anchor;

        return perTerritory;
    }

    /// <summary>
    /// One try at turning a round equalized price into a marketable one. For every multiplier that
    /// landed on a whole number somewhere, the point one step down the base grid is equalized too,
    /// and a territory takes that lower price only when it ends in .99. Anything else - the next
    /// point is round as well, the currency has no cents at all, the ladder has no step left -
    /// leaves the round price exactly where it was.
    /// </summary>
    private async Task UnroundPrices(
        IapPriceSetup priceSetup,
        IReadOnlyList<JsonNode> grid,
        Dictionary<decimal, JsonNode> anchorByMultiplier,
        Dictionary<decimal, List<string>> wholePriced,
        string baseTerritory,
        bool v)
    {
        foreach (var (multiplier, territories) in wholePriced)
        {
            var below = Command_Restore.FindBelowInGrid(grid, anchorByMultiplier[multiplier]);
            if (below is null)
                continue;

            var perTerritory = await EqualizeAsync(below, baseTerritory);

            foreach (var territory in territories)
            {
                if (!perTerritory.TryGetValue(territory, out var point)
                    || Command_Restore.PriceOf(point) is not decimal price
                    || price - Math.Truncate(price) != 0.99m)
                    continue;

                if (v)
                    Console.WriteLine($"Unrounding {territory}: {priceSetup.LocalPrices[territory]:##.00} -> {price}");

                priceSetup.CandidatePoints[territory] = point;
                priceSetup.LocalPrices[territory] = (double)price;
            }
        }
    }

    private string DefaultPlanPath()
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(Config.ProductDefinitionsFilePath)) ?? ".";
        return Path.Combine(directory, "localize-plan.csv");
    }

    private static async Task WritePlan(List<IapPriceSetup> setups, Command_List lister, LocalizedPricesPercentagesConfigs percentages, string path, SemaphoreSlim gate)
    {
        var rows = new List<List<string>>();

        await Task.WhenAll(setups.Select(async setup =>
        {
            await gate.WaitAsync();
            try
            {
                var current = await lister.GetAllLocalPricesAsync(setup.Iap);
                var productId = (string?)setup.Iap["attributes"]?["productId"] ?? "";

                var productRows = setup.CandidatePoints.Select(pair =>
                {
                    var (territory, point) = pair;
                    var now = current.TryGetValue(territory, out var data) ? PriceOf(data.PricePoint) : null;
                    var next = PriceOf(point);

                    return new List<string>
                    {
                        productId,
                        setup.BasePrice.ToString("0.00", CultureInfo.InvariantCulture),
                        territory,
                        data?.Currency ?? "",
                        now?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
                        next?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
                        now is > 0 && next is not null ? ((next.Value / now.Value - 1) * 100).ToString("0.0", CultureInfo.InvariantCulture) : "",
                        (percentages.TryGetValue(territory, out var multiplier) ? multiplier : 1m).ToString("0.##", CultureInfo.InvariantCulture),
                        territory == setup.BaseTerritoryCode ? "base" : setup.AutoTerritories.Contains(territory) ? "auto" : "manual",
                    };
                }).ToList();

                lock (rows)
                    rows.AddRange(productRows);
            }
            finally
            {
                gate.Release();
            }
        }));

        rows.Sort((a, b) => string.CompareOrdinal(a[0] + a[2], b[0] + b[2]));

        await CommandLinesUtils.SaveCsv(path,
            ["product_id", "base_price", "territory", "currency", "current", "new", "change_percent", "multiplier", "mode"],
            rows);

        var changed = rows.Count(r => r[4] != r[5]);
        Console.WriteLine();
        Console.WriteLine("plan:");
        Console.WriteLine($"   prices:          {rows.Count} (product x territory)");
        Console.WriteLine($"   changed:         {changed}");
        Console.WriteLine($"   left to apple:   {rows.Count(r => r[8] == "auto")} (multiplier 1.0, apple keeps them in line with currency and tax changes)");
        Console.WriteLine($"   plan file:       {path}");
    }

    private static decimal? PriceOf(JsonNode? point)
        => point is null ? null : Command_Restore.PriceOf(point);

    public override string Name => "localize";
    public override string Description => "Recalculates prices for all regions based on the default_price column of the product definitions csv and the localized prices template.";

    public override void PrintHelp()
    {
        Console.WriteLine("localize [--products <path-to-product-definitions.csv>] [--localized-template <path-to-localized-template.json>] [--iap <id[,id...]>] [--parallel <n>] [--plan <path>] [-n|--dry-run] [-v] [-l]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("Territories whose multiplier is 1.0 are left out of the manual prices: Apple equalizes them from the base price and keeps doing so after every currency or tax change. Only territories with their own multiplier get a manual price.");
        CommandLinesUtils.PrintDescription("Every run writes the plan (product, territory, current, new, manual or auto) to a csv next to the product definitions csv.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption(
            "-n, --dry-run",
            "Calculate and write the plan csv, send nothing."
        );
        CommandLinesUtils.PrintOption(
            "--plan <path>",
            "Where the plan csv goes. Default: localize-plan.csv next to the product definitions csv."
        );

        CommandLinesUtils.PrintOption(
            "--products <path>",
            "Specifies path to the product definitions csv the base prices are read from. If not specified, used path from global config json ('ProductDefinitionsFilePath')."
        );
        CommandLinesUtils.PrintOption(
            "--localized-template <path>",
            "Specifies path to json with percentages for each region that needs to be localized. Default path is: ./configs/localized-prices-template.json"
        );

        CommandLinesUtils.PrintOption(
            CommandLinesUtils.IapOptionName,
            CommandLinesUtils.IapOptionDescription
        );
        CommandLinesUtils.PrintOption(
            "--parallel <n>",
            "How many products to localize at once, 1 to 8. Without it the tool decides from the quota the api reports, normally 4."
        );
        CommandLinesUtils.PrintOption(
            "-v",
            "Include additional verbose output"
        );
        CommandLinesUtils.PrintOption(
            "-l",
            "Include local pricing for all regions"
        );
    }

    public record StoreTerritory(string Code, string Currency);

    //TODO: move to separate command Command_ListTerritories
    public async Task<List<StoreTerritory>> GetAllTerritoriesAsync()
    {
        var allCodes = new List<StoreTerritory>();

        Console.WriteLine("loading supported territories ids...");

        //FIXME: what if more that 200?
        var response = await Http.GetAsync("/v1/territories?limit=200");

        foreach (var territory in response["data"] as JsonArray ?? new JsonArray())
        {
            // territory["id"] - territory code (for example "USA", "UKR", "JPN")
            // territory["attributes"]["currency"] - currency code (for example "USD", "UAH", "JPY")

            allCodes.Add(new StoreTerritory
            (
                (string)territory!["id"]!,
                (string)territory["attributes"]!["currency"]!
            ));
        }

        return allCodes;
    }
}
