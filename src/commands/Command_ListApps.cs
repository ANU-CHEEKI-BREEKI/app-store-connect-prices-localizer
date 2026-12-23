using System.Text.Json.Nodes;

/// <summary>
/// Prints every app the api key can see with its id, the one number a new game's config.json needs
/// and the only one nobody remembers. Works with the config of any other game of the same account
/// </summary>
public class Command_ListApps : CommandBase
{
    public override string Name => "list-apps";

    public override string Description
        => "Lists every app of the account with its app id, bundle id and name. Read only.";

    public override void PrintHelp()
    {
        Console.WriteLine("list-apps [-v]");
        Console.WriteLine();
        Console.WriteLine();

        Console.WriteLine("description:");
        CommandLinesUtils.PrintDescription(Description);
        CommandLinesUtils.PrintDescription("The app id is what 'AppId' of config.json and '--app-id' expect. Any profile of the account works, the answer is the same.");

        Console.WriteLine();
        Console.WriteLine("options:");
        CommandLinesUtils.PrintOption("-v", "Include additional verbose output");
    }

    protected override async Task InternalExecuteAsync()
    {
        try
        {
            var page = await Http.GetPagedAsync("/v1/apps?fields[apps]=name,bundleId&limit=200");

            foreach (var app in page.Data.OfType<JsonNode>().OrderBy(a => (string?)a["attributes"]?["name"], StringComparer.OrdinalIgnoreCase))
                Console.WriteLine($"   {(string?)app["id"],-12} {(string?)app["attributes"]?["bundleId"],-32} {(string?)app["attributes"]?["name"]}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ERROR] failed to list the apps: {(ex as AscApiException)?.FirstErrorDetail ?? ex.Message}");
        }
    }
}
