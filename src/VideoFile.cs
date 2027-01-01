using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

public static class VideoFile
{
    public record VideoInfo(
        int Width,
        int Height,
        int RateNumerator,
        int RateDenominator,
        decimal Duration,
        string Codec,
        bool HasAudio,
        int VideoTracks,
        bool IsRotated,
        bool HasSquarePixels,
        bool IsConstantRate
    )
    {
        public decimal Fps => (decimal)RateNumerator / RateDenominator;
        public int NominalRate => (int)Math.Round(Fps);
        public long Frames => (long)Math.Round(Duration * RateNumerator / RateDenominator);
    }

    public static bool LooksLikeMovie(byte[] bytes)
        => bytes.Length > 12 && System.Text.Encoding.ASCII.GetString(bytes, 4, 4) is "ftyp" or "moov" or "wide" or "mdat" or "free";

    public static async Task<VideoInfo?> ProbeAsync(string path)
    {
        var start = new ProcessStartInfo("ffprobe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in new[] { "-v", "error", "-print_format", "json", "-show_streams", "-show_format", Path.GetFullPath(path) })
            start.ArgumentList.Add(argument);

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Win32Exception)
        {
            return null;
        }

        using (process)
        {
            var output = process!.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (process.ExitCode != 0)
                throw new InvalidOperationException($"ffprobe can not read the video: {(await errors).Trim()}");

            return Parse(JsonNode.Parse(await output));
        }
    }

    private static VideoInfo Parse(JsonNode? root)
    {
        var streams = (root?["streams"] as JsonArray ?? new JsonArray()).OfType<JsonNode>().ToList();

        var videos = streams
            .Where(s => (string?)s["codec_type"] == "video" && (int?)s["disposition"]?["attached_pic"] != 1)
            .ToList();

        var video = videos.FirstOrDefault()
            ?? throw new InvalidOperationException("the file has no video track.");

        var average = Rate(video["avg_frame_rate"]);
        var real = Rate(video["r_frame_rate"]);
        var (numerator, denominator) = average ?? real
            ?? throw new InvalidOperationException("the video does not say its frame rate.");

        var duration = Number(video["duration"]) ?? Number(root?["format"]?["duration"])
            ?? throw new InvalidOperationException("the video does not say its duration.");

        var isRotated = (video["side_data_list"] as JsonArray ?? new JsonArray())
            .Any(d => (d?["rotation"]?.GetValue<double>() ?? 0) != 0);

        return new VideoInfo(
            (int?)video["width"] ?? 0,
            (int?)video["height"] ?? 0,
            numerator,
            denominator,
            duration,
            (string?)video["codec_name"] ?? "unknown",
            streams.Any(s => (string?)s["codec_type"] == "audio"),
            videos.Count,
            isRotated,
            (string?)video["sample_aspect_ratio"] is null or "1:1" or "0:1" or "N/A",
            average is null || real is null || average == real
        );
    }

    private static (int Numerator, int Denominator)? Rate(JsonNode? value)
    {
        var parts = ((string?)value ?? "").Split('/');

        return parts.Length == 2
            && int.TryParse(parts[0], out var numerator) && numerator > 0
            && int.TryParse(parts[1], out var denominator) && denominator > 0
                ? (numerator, denominator)
                : null;
    }

    private static decimal? Number(JsonNode? value)
        => decimal.TryParse((string?)value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static readonly Regex TimeCode = new(@"^(\d\d):([0-5]\d):([0-5]\d):(\d\d)$");

    public static string? ReadTimeCode(string poster, VideoInfo? info, out string? error)
    {
        error = null;

        if (TimeCode.Match(poster) is { Success: true } match)
        {
            if (info is null)
                return poster;

            var parts = match.Groups.Values.Skip(1).Select(g => int.Parse(g.Value)).ToArray();
            var frame = ((parts[0] * 60L + parts[1]) * 60 + parts[2]) * info.NominalRate + parts[3];

            if (parts[3] >= info.NominalRate)
                error = $"--poster {poster}: the last part counts frames, and the video has {info.NominalRate} per second, so it goes up to {info.NominalRate - 1}.";
            else if (frame >= info.Frames)
                error = $"--poster {poster} is after the end of the video ({Seconds(info.Duration)} s).";

            return error is null ? poster : null;
        }

        if (!decimal.TryParse(poster, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds))
        {
            error = $"--poster '{poster}' is neither seconds like 6.72 nor a timecode like 00:00:06:43.";
            return null;
        }

        if (info is null)
        {
            error = "--poster in seconds needs the frame rate of the video, and ffprobe is not installed. Install ffmpeg, or pass a timecode HH:MM:SS:FF.";
            return null;
        }

        if (seconds >= info.Duration)
        {
            error = $"--poster {poster} is after the end of the video ({Seconds(info.Duration)} s).";
            return null;
        }

        var nearest = (long)Math.Round(seconds * info.RateNumerator / info.RateDenominator, MidpointRounding.AwayFromZero);
        nearest = Math.Min(nearest, info.Frames - 1);

        var whole = nearest / info.NominalRate;
        return $"{whole / 3600:00}:{whole / 60 % 60:00}:{whole % 60:00}:{nearest % info.NominalRate:00}";
    }

    public static string Seconds(decimal value)
        => value.ToString("0.###", CultureInfo.InvariantCulture);
}
