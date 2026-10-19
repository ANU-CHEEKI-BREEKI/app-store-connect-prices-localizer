using System.Text.Json.Nodes;
using static ImageFile;

public class Command_ImportIapScreenshots : LocalesCommandBase
{
    public const string DefaultFolderName = "iap-screenshots";

    private const string ScreenshotType = "inAppPurchaseAppStoreReviewScreenshots";

    private const int VerdictChecks = 20;
    private static readonly TimeSpan VerdictPause = TimeSpan.FromSeconds(3);

    private static readonly string[] LockedStates = { "WAITING_FOR_REVIEW", "IN_REVIEW" };

    private class Product
    {
        public required JsonNode Data { get; init; }
        public JsonNode? Screenshot { get; set; }

        public string Id => (string?)Data["id"] ?? "";
        public string ProductId => (string?)Data["attributes"]?["productId"] ?? "";
        public string State => (string?)Data["attributes"]?["state"] ?? "";

        public string ScreenshotName => (string?)Screenshot?["attributes"]?["fileName"] ?? "(none)";
        public string? ScreenshotState => (string?)Screenshot?["attributes"]?["assetDeliveryState"]?["state"];

        public string ScreenshotSize => Screenshot?["attributes"]?["imageAsset"] is { } asset
            ? $"{(int?)asset["width"]}x{(int?)asset["height"]}"
            : "?";

        public bool HasUsableScreenshot => Screenshot is not null && ScreenshotState is not ("AWAITING_UPLOAD" or "FAILED");
        public bool IsLocked => LockedStates.Contains(State);
    }

    private class LocalImage
    {
        public required string Key { get; init; }
        public required string Path { get; init; }
        public required byte[] Bytes { get; init; }
        public required string Checksum { get; init; }
        public ImageInfo? Info { get; set; }

        public string FileName => System.IO.Path.GetFileName(Path);
        public string Size => Info is null ? "?" : $"{Info.Width}x{Info.Height}";

        public string UploadNameFor(Product product)
            => $"{product.ProductId}{System.IO.Path.GetExtension(Path).ToLowerInvariant()}";
    }

    private enum Step { Upload, Replace, Keep, Same, Locked }

    private record Planned(Product Product, LocalImage Image, Step Step);

    private record Sent(Planned Item, string ScreenshotId);

    protected override TextField[] Fields => Array.Empty<TextField>();

    public override string Name => "import-iap-screenshots";

    public override string Description
        => "Uploads '<product_id>.png' from a folder as the App Review screenshot of each In-App Purchase.";

    public override void PrintHelp()
    {
        Console.WriteLine("import-iap-screenshots [<path-to-folder>] [--dir <path>] [--replace] [--iap <id[,id...]>] [-n] [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("A file is matched to a product by its name without the extension: the full product id ('com.example.game.gems_1.png'), or the part after its last dot ('gems_1.png') when exactly one product ends with it. A file that fits no product is skipped with a warning, a file that fits several refuses the run.");
        CommandLinesUtils.PrintDescription("Checked before anything is sent, and the whole run refused on any failure: png or jpeg with the matching extension, one file per product. The same picture under several names is fine, review screenshots may repeat.");
        CommandLinesUtils.PrintDescription("A product with no screenshot gets one. A product that already has a screenshot keeps it, unless '--replace' is given: a product holds one review screenshot, so the old one is deleted right before the new one goes up. Products waiting for or in review take no changes and are skipped.");
        CommandLinesUtils.PrintDescription("A product whose screenshot has the md5 checksum and size of its file is skipped, App Store Connect keeps both: re-running after a partial failure sends only what is missing.");
        CommandLinesUtils.PrintDescription($"Apple checks every image after the upload. The command waits for that verdict (up to {VerdictChecks * VerdictPause.TotalSeconds:0}s) and prints Apple's reason for every image it refused.");
        CommandLinesUtils.PrintDescription("The screenshot is for App Review only, players never see it. Nothing here submits a product for review.");
        CommandLinesUtils.PrintDescription("Every run ends with the products that still have no review screenshot. With an empty or missing folder that list is all the command prints.");

        Console.WriteLine();
        Console.WriteLine("options:");

        CommandLinesUtils.PrintOption("<path-to-folder>", $"Folder to read from. Default is '{DefaultFolderName}' next to config.json, then the Desktop.");
        CommandLinesUtils.PrintOption("--dir <path>", "Same as the positional path argument.");
        CommandLinesUtils.PrintOption("--replace", "Also swap the screenshot of products that already have one. Default is to fill in only the missing ones.");
        CommandLinesUtils.PrintOption(CommandLinesUtils.IapOptionName, CommandLinesUtils.IapOptionDescription);
        CommandLinesUtils.PrintOption("-n|--dry-run", "Check the files and print what each product would get, without sending a single write request.");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    protected override async Task InternalExecuteAsync()
    {
        var dir = ResolveFolder();
        var replace = Args.HasFlag("--replace");

        try
        {
            var images = Directory.Exists(dir) ? await CollectAsync(dir) : new List<LocalImage>();
            if (images is null)
                return;

            if (images.Count == 0)
            {
                Console.WriteLine(Directory.Exists(dir)
                    ? $"no images in {Path.GetFullPath(dir)}."
                    : $"no folder at {Path.GetFullPath(dir)}.");
                Console.WriteLine("expected one '<product_id>.png' per product, or pass the folder. Only listing the products without a review screenshot.");

                PrintMissing(await GetProductsAsync());
                return;
            }

            Console.WriteLine($"   -> {images.Count} local image(s), checking: png or jpeg, one per product...");

            if (!Validate(images))
            {
                Console.WriteLine();
                Console.WriteLine("nothing was sent. Fix the files above and run again.");
                return;
            }

            if (DryRun)
                Console.WriteLine("   -> DRY RUN, nothing will be written.");

            var products = await GetProductsAsync();

            var matched = Match(images, products);
            if (matched is null)
            {
                Console.WriteLine();
                Console.WriteLine("nothing was sent. Fix the files above and run again.");
                return;
            }

            var plan = FilterByIapOption(matched)
                .OrderBy(m => m.Product.ProductId, StringComparer.Ordinal)
                .Select(m => new Planned(m.Product, m.Image, StepFor(m.Product, m.Image, replace)))
                .ToList();

            PrintPlan(plan, products.Count - plan.Count);

            var work = plan.Where(p => p.Step is Step.Upload or Step.Replace).ToList();

            if (work.Count == 0)
            {
                Console.WriteLine();
                Console.WriteLine("nothing to send.");
                PrintMissing(products);
                return;
            }

            if (DryRun)
            {
                Console.WriteLine();
                Console.WriteLine("dry run, nothing was sent.");
                PrintMissing(products);
                return;
            }

            var sent = new List<Sent>();
            var failed = new List<string>();

            foreach (var item in work)
            {
                Console.WriteLine($"      {item.Product.ProductId}: {item.Image.FileName}, {item.Image.Bytes.Length / 1024} KB{(AscHttp.HourRemaining is { } left ? $", hourly quota left {left}" : "")}");

                try
                {
                    sent.Add(new Sent(item, await UploadAsync(item.Product, item.Image)));
                }
                catch (Exception ex)
                {
                    PrintApiError($"failed to upload the review screenshot of {item.Product.ProductId}", ex);
                    failed.Add(item.Product.ProductId);
                }
            }

            var (accepted, refused, checking) = await AwaitVerdictAsync(sent);

            PrintResult(accepted, refused, checking, failed);
            PrintMissing(products);
        }
        catch (Exception ex)
        {
            PrintApiError("failed to import the review screenshots", ex);
        }
    }

    private string ResolveFolder()
    {
        var positional = Args.Length > 1 && !Args[1].StartsWith("-") ? Args[1] : "";

        var explicitPath = Args.TryGetOption("--dir", positional);
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return explicitPath;

        if (!string.IsNullOrWhiteSpace(Config.ConfigDirectory) && Directory.Exists(Config.ConfigDirectory))
            return Path.Combine(Config.ConfigDirectory, DefaultFolderName);

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), DefaultFolderName);
    }

    private static async Task<List<LocalImage>?> CollectAsync(string dir)
    {
        var files = Directory.EnumerateFiles(dir)
            .Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        var twice = files
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();

        foreach (var group in twice)
            Console.WriteLine($"[ERROR] {string.Join(" and ", group.Select(Path.GetFileName))} are two images for one product. Keep one.");

        if (twice.Count > 0)
            return null;

        var images = new List<LocalImage>();

        foreach (var file in files)
        {
            var bytes = await File.ReadAllBytesAsync(file);
            images.Add(new LocalImage
            {
                Key = Path.GetFileNameWithoutExtension(file),
                Path = file,
                Bytes = bytes,
                Checksum = AscUpload.Checksum(bytes),
            });
        }

        return images;
    }

    private static bool Validate(List<LocalImage> images)
    {
        var valid = true;
        var transparent = new List<string>();

        foreach (var image in images)
        {
            var extension = Path.GetExtension(image.Path).ToLowerInvariant();
            image.Info = Inspect(image.Bytes);

            if (image.Info is null)
            {
                Console.WriteLine($"[ERROR] {image.FileName} is neither a png nor a jpeg App Store Connect can read.");
                valid = false;
                continue;
            }

            if (IsPng(image.Bytes) != (extension == ".png"))
            {
                Console.WriteLine($"[ERROR] {image.FileName} is a {(IsPng(image.Bytes) ? "png" : "jpeg")} with the wrong extension.");
                valid = false;
            }

            if (image.Info.HasAlpha)
                transparent.Add(image.FileName);
        }

        if (transparent.Count > 0)
            Console.WriteLine($"Warning: {transparent.Count} file(s) have transparency. Flatten them if Apple refuses the upload.");

        return valid;
    }

    private async Task<List<Product>> GetProductsAsync()
    {
        Console.WriteLine("   -> Receiving IAP list with the review screenshots...");

        var page = await Http.GetPagedAsync($"/v1/apps/{Config.AppId}/inAppPurchasesV2?limit=200&include=appStoreReviewScreenshot");

        var screenshots = new Dictionary<string, JsonNode>(StringComparer.Ordinal);

        foreach (var node in page.Included.OfType<JsonNode>().Where(i => (string?)i["type"] == ScreenshotType))
        {
            var id = (string?)node["id"];
            if (!string.IsNullOrWhiteSpace(id))
                screenshots[id] = node;
        }

        var products = page.Data
            .OfType<JsonNode>()
            .Where(p => !string.IsNullOrWhiteSpace((string?)p["attributes"]?["productId"]))
            .OrderBy(p => (string?)p["attributes"]?["productId"], StringComparer.Ordinal)
            .Select(p =>
            {
                var screenshotId = (string?)p["relationships"]?["appStoreReviewScreenshot"]?["data"]?["id"];
                var screenshot = screenshotId is not null && screenshots.TryGetValue(screenshotId, out var found) ? found : null;
                return new Product { Data = p, Screenshot = screenshot };
            })
            .ToList();

        Console.WriteLine($"   -> {products.Count} product(s), {products.Count(p => p.HasUsableScreenshot)} with a review screenshot.");

        return products;
    }

    private static List<(Product Product, LocalImage Image)>? Match(List<LocalImage> images, List<Product> products)
    {
        var matched = new List<(Product Product, LocalImage Image)>();
        var valid = true;

        foreach (var image in images)
        {
            var candidates = products
                .Where(p => string.Equals(p.ProductId, image.Key, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (candidates.Count == 0)
                candidates = products
                    .Where(p => p.ProductId.EndsWith("." + image.Key, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            if (candidates.Count == 0)
            {
                Console.WriteLine($"Warning: no product '{image.Key}', {image.FileName} skipped.");
                continue;
            }

            if (candidates.Count > 1)
            {
                Console.WriteLine($"[ERROR] {image.FileName} fits {candidates.Count} products: {string.Join(", ", candidates.Select(c => c.ProductId))}. Name it after the full product id.");
                valid = false;
                continue;
            }

            matched.Add((candidates[0], image));
        }

        foreach (var group in matched.GroupBy(m => m.Product.Id).Where(g => g.Count() > 1))
        {
            Console.WriteLine($"[ERROR] {string.Join(" and ", group.Select(m => m.Image.FileName))} are two images for {group.First().Product.ProductId}. Keep one.");
            valid = false;
        }

        return valid ? matched : null;
    }

    private List<(Product Product, LocalImage Image)> FilterByIapOption(List<(Product Product, LocalImage Image)> matched)
    {
        var wanted = IapFilter;
        if (wanted.Count == 0)
            return matched;

        foreach (var id in wanted.Where(w => matched.All(m => m.Product.ProductId != w)))
            Console.WriteLine($"Warning: --iap '{id}' has no image in the folder.");

        return matched.Where(m => wanted.Contains(m.Product.ProductId)).ToList();
    }

    private static Step StepFor(Product product, LocalImage image, bool replace)
    {
        if (HasImage(product, image))
            return Step.Same;

        if (product.IsLocked)
            return Step.Locked;

        if (!product.HasUsableScreenshot)
            return Step.Upload;

        return replace ? Step.Replace : Step.Keep;
    }

    private static bool HasImage(Product product, LocalImage image)
        => product.HasUsableScreenshot
            && string.Equals((string?)product.Screenshot?["attributes"]?["sourceFileChecksum"], image.Checksum, StringComparison.OrdinalIgnoreCase)
            && (long?)product.Screenshot?["attributes"]?["fileSize"] == image.Bytes.Length;

    private void PrintPlan(List<Planned> plan, int withoutImage)
    {
        Console.WriteLine();
        Console.WriteLine("plan:");

        foreach (var item in plan)
        {
            var note = item.Step switch
            {
                Step.Upload => "upload, has none",
                Step.Replace => $"replace {item.Product.ScreenshotName} ({item.Product.ScreenshotSize})",
                Step.Keep => $"keep {item.Product.ScreenshotName} ({item.Product.ScreenshotSize}), pass --replace to swap it",
                Step.Same => "already this image",
                _ => $"skip, {item.Product.State} takes no changes",
            };

            Console.WriteLine($"        {item.Product.ProductId,-52} {item.Image.Size,10} {item.Image.Bytes.Length / 1024,6} KB  {item.Product.State,-24} {note}");

            if (Verbose && item.Step is Step.Upload or Step.Replace)
                Console.WriteLine($"           {item.Image.FileName} -> {item.Image.UploadNameFor(item.Product)}");
        }

        Console.WriteLine();
        Console.WriteLine($"{Count(Step.Upload)} to upload, {Count(Step.Replace)} to replace, {Count(Step.Keep)} kept, {Count(Step.Same)} already up to date, {Count(Step.Locked)} in review.");

        if (withoutImage > 0)
            Console.WriteLine($"{withoutImage} product(s) have no local image and are left as they are.");

        int Count(Step step) => plan.Count(p => p.Step == step);
    }

    private async Task<string> UploadAsync(Product product, LocalImage image)
    {
        var existingId = (string?)product.Screenshot?["id"];

        if (existingId is not null)
        {
            await Http.DeleteAsync($"/v1/{ScreenshotType}/{existingId}");
            product.Screenshot = null;
        }

        var uploadName = image.UploadNameFor(product);

        var created = await Http.PostAsync(
            $"/v1/{ScreenshotType}",
            AscHttp.Body(
                ScreenshotType,
                new JsonObject
                {
                    ["inAppPurchaseV2"] = AscHttp.Link("inAppPurchases", product.Id),
                },
                new JsonObject
                {
                    ["fileSize"] = image.Bytes.Length,
                    ["fileName"] = uploadName,
                }
            )
        );

        var screenshotId = (string?)created["data"]?["id"];
        if (string.IsNullOrEmpty(screenshotId))
            throw new InvalidOperationException("App Store Connect did not return a screenshot id.");

        product.Screenshot = created["data"];

        var chunks = await AscUpload.SendAllChunksAsync(created["data"]?["attributes"]?["uploadOperations"], image.Bytes);

        await Http.PatchAsync(
            $"/v1/{ScreenshotType}/{screenshotId}",
            AscHttp.BodyWithAttributes(ScreenshotType, screenshotId, new JsonObject
            {
                ["sourceFileChecksum"] = AscUpload.Checksum(image.Bytes),
                ["uploaded"] = true,
            })
        );

        if (Verbose)
            Console.WriteLine($"         {uploadName} {image.Bytes.Length / 1024} KB in {chunks} chunk(s)");

        return screenshotId;
    }

    private async Task<(List<string> Accepted, List<string> Refused, List<string> Checking)> AwaitVerdictAsync(List<Sent> sent)
    {
        var accepted = new List<string>();
        var refused = new List<string>();

        if (sent.Count == 0)
            return (accepted, refused, new List<string>());

        Console.WriteLine();
        Console.WriteLine("   -> Waiting for Apple to check the uploaded images...");

        var pending = sent.ToList();

        for (var check = 0; pending.Count > 0 && check < VerdictChecks; check++)
        {
            if (check > 0)
                await Task.Delay(VerdictPause);

            foreach (var entry in pending.ToList())
            {
                JsonNode? data;

                try
                {
                    data = (await Http.GetAsync($"/v1/{ScreenshotType}/{entry.ScreenshotId}"))["data"];
                }
                catch (Exception ex)
                {
                    if (Verbose)
                        Console.WriteLine($"         could not read {entry.Item.Product.ProductId} back: {ex.Message}");
                    continue;
                }

                var delivery = data?["attributes"]?["assetDeliveryState"];
                var state = (string?)delivery?["state"];

                if (state is not ("COMPLETE" or "FAILED"))
                    continue;

                pending.Remove(entry);
                entry.Item.Product.Screenshot = data;

                if (state == "COMPLETE")
                    accepted.Add(entry.Item.Product.ProductId);
                else
                    refused.Add($"{entry.Item.Product.ProductId} ({entry.Item.Image.FileName}, {entry.Item.Image.Size}): {ReasonOf(delivery)}");
            }
        }

        return (accepted, refused, pending.Select(p => p.Item.Product.ProductId).ToList());
    }

    private static string ReasonOf(JsonNode? delivery)
    {
        var reasons = (delivery?["errors"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>()
            .Select(e => string.Join(" ", new[] { (string?)e["code"], (string?)e["description"] }.Where(s => !string.IsNullOrWhiteSpace(s))))
            .Where(s => s.Length > 0)
            .ToList();

        return reasons.Count > 0 ? string.Join("; ", reasons) : "no reason given";
    }

    private void PrintResult(List<string> accepted, List<string> refused, List<string> checking, List<string> failed)
    {
        var limit = Verbose ? int.MaxValue : 15;

        Console.WriteLine();
        Console.WriteLine("summary:");

        Print("accepted", accepted, limit);
        Print("refused ", refused, int.MaxValue);
        Print("checking", checking, int.MaxValue);
        Print("failed  ", failed, int.MaxValue);

        if (checking.Count > 0)
            Console.WriteLine("   Apple was still checking some images. Run the same command with -n in a minute: an accepted one shows as 'already this image'.");

        static void Print(string label, List<string> items, int limit)
        {
            Console.WriteLine($"   {label}: {items.Count}");

            foreach (var item in items.Take(limit))
                Console.WriteLine($"      -> {item}");

            if (items.Count > limit)
                Console.WriteLine($"      ... and {items.Count - limit} more (run with -v to see them all)");
        }
    }

    private static void PrintMissing(List<Product> products)
    {
        var missing = products.Where(p => !p.HasUsableScreenshot).ToList();

        Console.WriteLine();

        if (missing.Count == 0)
        {
            Console.WriteLine($"every one of the {products.Count} product(s) has a review screenshot.");
            return;
        }

        Console.WriteLine($"{missing.Count} of {products.Count} product(s) have no review screenshot in App Store Connect:");

        foreach (var product in missing)
            Console.WriteLine($"        {product.ProductId,-52} {product.State,-24} {(product.Screenshot is null ? "" : product.ScreenshotState)}");
    }
}
