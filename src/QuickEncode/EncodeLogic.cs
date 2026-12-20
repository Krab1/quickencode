// All pure logic: no Process, registry or UI.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuickEncode;

public enum Preset { Small, Compatible }

public record AudioStream(int Index, string Codec, int Channels);

public record ProbeInfo(TimeSpan Duration, int VideoIndex, bool HighBitDepth, bool IsHdr, IReadOnlyList<AudioStream> Audio);

public static class Probe
{
    /// <summary>Returns null if the JSON is unreadable or has no real video stream.</summary>
    public static ProbeInfo? Parse(string ffprobeJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(ffprobeJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("streams", out var streams)) return null;

            JsonElement? video = null;
            var audio = new List<AudioStream>();
            foreach (var s in streams.EnumerateArray())
            {
                var type = Text(s, "codec_type");
                if (type == "video" && video is null && !IsAttachedPicture(s))
                    video = s;
                else if (type == "audio")
                    audio.Add(new AudioStream(Number(s, "index"), Text(s, "codec_name"), Number(s, "channels")));
            }
            if (video is not { } v) return null;

            var duration = TimeSpan.Zero;
            if (root.TryGetProperty("format", out var format) &&
                double.TryParse(Text(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                seconds > 0)
                duration = TimeSpan.FromSeconds(seconds);

            return new ProbeInfo(
                duration,
                Number(v, "index"),
                Regex.IsMatch(Text(v, "pix_fmt"), "p010|p016|1[0246](le|be)"),
                Text(v, "color_transfer") is "smpte2084" or "arib-std-b67",
                audio);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsAttachedPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var d) && Number(d, "attached_pic") != 0;

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";

    private static int Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
}

public static class FfmpegArgs
{
    private const string EvenCrop = "crop=trunc(iw/2)*2:trunc(ih/2)*2";

    // The single quotes are for ffmpeg's filter parser: they protect the comma inside min().
    private const string Limit4K =
        "scale=w='min(3840,iw)':h='min(3840,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2";

    private const string ToneMap =
        "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv";

    public static IReadOnlyList<string> Build(Preset p, ProbeInfo info, string input, string output)
    {
        List<string> args =
        [
            "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-nostats", "-progress", "pipe:1",
            "-i", input,
            "-map", $"0:{info.VideoIndex}",
        ];
        foreach (var a in info.Audio) args.AddRange(["-map", $"0:{a.Index}"]);
        args.AddRange(["-map_metadata", "0", "-map_chapters", "0"]);

        if (p == Preset.Small)
        {
            for (var i = 0; i < info.Audio.Count; i++)
            {
                var a = info.Audio[i];
                if (a.Codec is "aac" or "mp3" or "ac3" or "eac3" or "opus" or "alac")
                    args.AddRange([$"-c:a:{i}", "copy"]);
                else
                    args.AddRange([$"-c:a:{i}", "aac", $"-b:a:{i}", a.Channels <= 2 ? "192k" : "384k"]);
            }
            var (format, profile) = info.HighBitDepth ? ("p010le", "main10") : ("yuv420p", "main");
            args.AddRange(
            [
                "-vf", $"{EvenCrop},format={format}",
                "-c:v", "hevc_nvenc", "-preset", "p6", "-tune", "hq", "-rc", "vbr", "-cq", "28", "-b:v", "0",
                "-spatial-aq", "1", "-profile:v", profile, "-tag:v", "hvc1",
            ]);
        }
        else
        {
            args.AddRange(["-c:a", "aac", "-b:a", "192k", "-ac", "2"]);
            var toneMap = info.IsHdr ? ToneMap + "," : "";
            args.AddRange(["-vf", $"{EvenCrop},{Limit4K},{toneMap}format=yuv420p"]);
            if (info.IsHdr)
                args.AddRange(["-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709"]);
            args.AddRange(
            [
                "-c:v", "h264_nvenc", "-preset", "p6", "-tune", "hq", "-rc", "vbr", "-cq", "23", "-b:v", "0",
                "-spatial-aq", "1", "-profile:v", "high", "-movflags", "+faststart",
            ]);
        }

        args.Add(output);
        return args;
    }
}

public static class OutputNaming
{
    /// <summary>Endless list of output names. All are longer than the source name, so none can be the source.</summary>
    public static IEnumerable<string> Candidates(string source, Preset p)
    {
        var dir = Path.GetDirectoryName(source) ?? "";
        var name = Path.GetFileNameWithoutExtension(source) + (p == Preset.Small ? "_small" : "_compat");
        yield return Path.Combine(dir, name + ".mp4");
        for (var n = 2; ; n++)
            yield return Path.Combine(dir, $"{name} ({n}).mp4");
    }
}

public static class Progress
{
    public static double? Percent(string line, TimeSpan duration)
    {
        if (line == "progress=end") return 100;
        const string key = "out_time_us=";
        if (duration <= TimeSpan.Zero || !line.StartsWith(key, StringComparison.Ordinal)) return null;
        if (!long.TryParse(line.AsSpan(key.Length), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var us))
            return null;
        return Math.Clamp(us * 100.0 / duration.TotalMicroseconds, 0, 100);
    }
}

public static class Cli
{
    public static (Preset? Preset, List<string> Files) Parse(string[] args)
    {
        Preset? preset = null;
        var files = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] != "--preset")
                files.Add(args[i]);
            else if (++i < args.Length)
                preset = args[i].ToLowerInvariant() switch
                {
                    "small" => QuickEncode.Preset.Small,
                    "compatible" => QuickEncode.Preset.Compatible,
                    _ => null,
                };
        }
        return (preset, files);
    }
}
