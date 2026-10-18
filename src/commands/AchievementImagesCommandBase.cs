using System.Security.Cryptography;

public abstract class AchievementImagesCommandBase : GameCenterCommandBase
{
    protected const string DefaultFolderName = "achievement-images";
    protected const string ManifestFileName = "images.csv";

    protected const int RequiredSize = 1024;
    protected const double MinPpi = 72;

    protected static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg" };

    protected override TextField[] Fields => Array.Empty<TextField>();

    protected string ResolveImagesDir()
    {
        var explicitPath = Args.TryGetOption("--dir", "");
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return explicitPath;

        if (!string.IsNullOrWhiteSpace(Config.ConfigDirectory) && Directory.Exists(Config.ConfigDirectory))
            return Path.Combine(Config.ConfigDirectory, DefaultFolderName);

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), DefaultFolderName);
    }

    protected HashSet<string> AchievementFilter => new(ParseList("--achievement"), StringComparer.Ordinal);

    protected List<Achievement> FilterAchievements(List<Achievement> achievements)
    {
        var wanted = AchievementFilter;
        if (wanted.Count == 0)
            return achievements;

        foreach (var id in wanted.Where(w => achievements.All(a => a.VendorIdentifier != w)))
            Console.WriteLine($"Warning: --achievement '{id}' matched no achievement.");

        return achievements.Where(a => wanted.Contains(a.VendorIdentifier)).ToList();
    }

    protected static string Sha256Of(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    protected static bool IsPng(byte[] bytes)
        => bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

    protected static bool IsJpeg(byte[] bytes)
        => bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    protected record ImageInfo(int Width, int Height, bool HasAlpha, bool IsRgb, double? Ppi);

    protected static ImageInfo? Inspect(byte[] bytes)
    {
        if (IsPng(bytes))
            return InspectPng(bytes);

        if (IsJpeg(bytes))
            return InspectJpeg(bytes);

        return null;
    }

    private static ImageInfo? InspectPng(byte[] bytes)
    {
        if (bytes.Length < 33)
            return null;

        var width = BigEndian32(bytes, 16);
        var height = BigEndian32(bytes, 20);
        var colorType = bytes[25];

        double? ppi = null;
        var hasTransparencyChunk = false;
        var offset = 8;

        while (offset + 8 <= bytes.Length)
        {
            var length = BigEndian32(bytes, offset);
            var type = System.Text.Encoding.ASCII.GetString(bytes, offset + 4, 4);

            if (type == "pHYs" && length >= 9 && offset + 17 <= bytes.Length && bytes[offset + 16] == 1)
                ppi = BigEndian32(bytes, offset + 8) * 0.0254;

            if (type == "tRNS")
                hasTransparencyChunk = true;

            if (type == "IDAT" || length < 0)
                break;

            offset += 12 + length;
        }

        var hasAlpha = colorType is 4 or 6 || hasTransparencyChunk;
        var isRgb = colorType is 2 or 6;

        return new ImageInfo(width, height, hasAlpha, isRgb, ppi);
    }

    private static ImageInfo? InspectJpeg(byte[] bytes)
    {
        double? ppi = null;
        var i = 2;

        while (i + 9 < bytes.Length)
        {
            if (bytes[i] != 0xFF)
            {
                i++;
                continue;
            }

            var marker = bytes[i + 1];

            if (marker == 0xFF)
            {
                i++;
                continue;
            }

            if (marker is 0xD8 or 0x01 or >= 0xD0 and <= 0xD7)
            {
                i += 2;
                continue;
            }

            var length = (bytes[i + 2] << 8) | bytes[i + 3];

            if (marker == 0xE0 && i + 16 < bytes.Length && bytes[i + 4] == 'J' && bytes[i + 5] == 'F')
            {
                var units = bytes[i + 11];
                var density = (bytes[i + 12] << 8) | bytes[i + 13];
                ppi = units switch { 1 => density, 2 => density * 2.54, _ => ppi };
            }

            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                var height = (bytes[i + 5] << 8) | bytes[i + 6];
                var width = (bytes[i + 7] << 8) | bytes[i + 8];
                var components = bytes[i + 9];
                return new ImageInfo(width, height, false, components == 3, ppi);
            }

            i += 2 + length;
        }

        return null;
    }

    private static int BigEndian32(byte[] bytes, int offset)
        => (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
}
