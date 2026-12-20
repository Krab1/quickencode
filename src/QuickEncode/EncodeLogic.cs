// All pure logic: no Process, registry or UI.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuickEncode;

public enum Preset { Small, Compatible }

/// <summary>One way to encode, as offered by the preset picker, the command line and the Explorer menu.</summary>
/// <param name="Argument">The value of --preset.</param>
/// <param name="Cut">Not a preset: opens the cut window (--cut). Only in <see cref="Verbs.Menu"/>.</param>
public sealed record Verb(Preset Preset, string Argument, string Name, string Codec, bool Cut = false);

public static class Verbs
{
    public static readonly IReadOnlyList<Verb> All =
    [
        new(Preset.Small, "small", "Small", "H.265"),
        new(Preset.Compatible, "compatible", "Compatible", "H.264"),
    ];

    public static readonly Verb Cut = new(Preset.Small, "cut", "Cut & encode…", "", Cut: true);

    /// <summary>What the Explorer menu offers. <see cref="All"/> stays presets only: the preset picker iterates it.</summary>
    public static readonly IReadOnlyList<Verb> Menu = [.. All, Cut];
}

public enum OutputMode
{
    /// <summary>Re-encoded with the preset, into an mp4.</summary>
    Encode,
    /// <summary>Stream copy into the source's container; the cut starts on the keyframe at or before Start.</summary>
    InstantCut,
}

/// <summary>In pixels of the picture as shown (after rotation). Sizes are rounded down to even.</summary>
public sealed record CropRect(int X, int Y, int Width, int Height);

/// <summary>One job for the queue. Null means "leave as in the source".</summary>
public sealed record EncodeRequest(
    string Input, Preset Preset, TimeSpan? Start = null, TimeSpan? End = null, CropRect? Crop = null,
    int? MaxHeight = null, long? TargetBytes = null, OutputMode Mode = OutputMode.Encode);

/// <param name="BitRate">Bits per second, 0 when the file doesn't say.</param>
public record AudioStream(int Index, string Codec, int Channels, long BitRate = 0);

/// <param name="Width">Of the picture as shown (after rotation), 0 when unknown.</param>
/// <param name="Sideways">Rotated by 90 or 270 degrees: Width and Height are already swapped.</param>
public record ProbeInfo(
    TimeSpan Duration, int VideoIndex, bool HighBitDepth, bool IsHdr, IReadOnlyList<AudioStream> Audio,
    int Width = 0, int Height = 0, double Fps = 0, string FormatName = "", bool Sideways = false);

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
                    audio.Add(new AudioStream(Number(s, "index"), Text(s, "codec_name"), Number(s, "channels"), BitRate(s)));
            }
            if (video is not { } v) return null;

            var duration = TimeSpan.Zero;
            if (root.TryGetProperty("format", out var format) &&
                double.TryParse(Text(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                seconds > 0)
                duration = TimeSpan.FromSeconds(seconds);

            var (width, height) = (Number(v, "width"), Number(v, "height"));
            var sideways = IsSideways(v);
            if (sideways) (width, height) = (height, width); // ffmpeg rotates before the filters
            var fps = Rate(Text(v, "avg_frame_rate"));

            return new ProbeInfo(
                duration,
                Number(v, "index"),
                Regex.IsMatch(Text(v, "pix_fmt"), "p010|p016|1[0246](le|be)"),
                Text(v, "color_transfer") is "smpte2084" or "arib-std-b67",
                audio,
                width,
                height,
                fps > 0 ? fps : Rate(Text(v, "r_frame_rate")),
                root.TryGetProperty("format", out var f) ? Text(f, "format_name") : "",
                sideways);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            Log.Write("probe", e);
            return null;
        }
    }

    private static bool IsAttachedPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var d) && Number(d, "attached_pic") != 0;

    // Matroska writers put the rate in a BPS tag instead of the stream's own field.
    private static long BitRate(JsonElement stream)
    {
        if (long.TryParse(Text(stream, "bit_rate"), out var rate) && rate > 0) return rate;
        if (stream.TryGetProperty("tags", out var tags))
            foreach (var tag in tags.EnumerateObject())
                if (tag.Name.StartsWith("BPS", StringComparison.OrdinalIgnoreCase) && tag.Value.ValueKind == JsonValueKind.String
                    && long.TryParse(tag.Value.GetString(), out rate) && rate > 0)
                    return rate;
        return 0;
    }

    private static bool IsSideways(JsonElement video)
    {
        var rotation = 0.0;
        if (video.TryGetProperty("side_data_list", out var list))
            foreach (var data in list.EnumerateArray())
                if (data.TryGetProperty("rotation", out var r) && r.TryGetDouble(out var degrees))
                    rotation = degrees;
        return Math.Abs(Math.Round(rotation) % 180) == 90;
    }

    // "30000/1001"
    private static double Rate(string text)
    {
        var parts = text.Split('/');
        return parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            && d > 0 ? n / d : 0;
    }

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

    /// <summary>The containers an instant cut may keep (the Explorer menu's extensions and .ts), each with its muxer.</summary>
    public static readonly IReadOnlyDictionary<string, string> Muxers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "mp4", [".m4v"] = "mp4", [".mov"] = "mov", [".mkv"] = "matroska", [".webm"] = "webm", [".avi"] = "avi",
        [".wmv"] = "asf", [".flv"] = "flv", [".mpg"] = "mpeg", [".mpeg"] = "mpeg",
        [".ts"] = "mpegts", [".m2ts"] = "mpegts", [".mts"] = "mpegts",
    };

    /// <summary>The demuxers the tools may use (ffprobe's format names, first token each).</summary>
    public const string FormatWhitelist = "mov,matroska,avi,asf,mpegts,flv,mpeg,mpegvideo";

    // Local files in real containers only: a playlist named .mp4 can't make the tools open the network or other files.
    private static IEnumerable<string> Input(string path) =>
    [
        "-protocol_whitelist", "file", "-format_whitelist", FormatWhitelist,
        "-i", path,
    ];

    public static IReadOnlyList<string> Probe(string input) =>
        ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", .. Input(input)];

    /// <summary>One small picture from the video, for its row in the queue.</summary>
    public static IReadOnlyList<string> Thumbnail(string input, string output, int atSecond) =>
    [
        "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-ss", $"{atSecond}", .. Input(input),
        "-map", "0:V:0", "-frames:v", "1", "-vf", "scale=160:90:force_original_aspect_ratio=increase,crop=160:90", output,
    ];

    /// <summary>One full-size-or-scaled still at a time, for the film strip and the crop editor.</summary>
    public static IReadOnlyList<string> Frame(string input, string output, TimeSpan at, int width) =>
    [
        "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-ss", Seconds(at < TimeSpan.Zero ? TimeSpan.Zero : at),
        .. Input(input), "-map", "0:V:0", "-frames:v", "1", "-vf", $"scale={Math.Max(width, 2) & ~1}:-2", output,
    ];

    /// <summary>ffprobe packets (pts and flags, one csv line each) from 10 s before to 2 s after a time.</summary>
    public static IReadOnlyList<string> Keyframes(string input, TimeSpan around)
    {
        var from = around.TotalSeconds > 10 ? around - TimeSpan.FromSeconds(10) : TimeSpan.Zero;
        return
        [
            "-v", "error", "-select_streams", "v:0", "-read_intervals", $"{Seconds(from)}%+12",
            "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", .. Input(input),
        ];
    }

    /// <summary>How long the output will be; zero when unknown.</summary>
    public static TimeSpan Duration(EncodeRequest r, ProbeInfo info)
    {
        var start = r.Start ?? TimeSpan.Zero;
        var end = r.End is { } e && (info.Duration <= TimeSpan.Zero || e < info.Duration) ? e : info.Duration;
        return end > start ? end - start : TimeSpan.Zero;
    }

    /// <summary>Throws ArgumentException, with a message for the user, on a request that can't be done.</summary>
    /// <param name="videoScale">Lowers the video bitrate of a target-size encode that came out too big.</param>
    public static IReadOnlyList<string> Build(EncodeRequest r, ProbeInfo info, string output, double videoScale = 1)
    {
        var copy = r.Mode == OutputMode.InstantCut;
        Check(r, info, copy);
        var trimmed = r.Start > TimeSpan.Zero || r.End is not null;

        List<string> args = ["-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-nostats", "-progress", "pipe:1"];
        if (!copy) args.AddRange(["-hwaccel", "cuda"]); // decode on the GPU; the filters still get normal frames
        if (r.Start > TimeSpan.Zero) args.AddRange(["-ss", Seconds(r.Start.Value)]);
        if (r.End is not null) args.AddRange(["-t", Seconds(r.End.Value - (r.Start ?? TimeSpan.Zero))]);
        args.AddRange(Input(r.Input));
        args.AddRange(["-map", $"0:{info.VideoIndex}"]);
        foreach (var a in info.Audio) args.AddRange(["-map", $"0:{a.Index}"]);
        args.AddRange(["-map_metadata", "0", "-map_chapters", trimmed ? "-1" : "0"]);

        if (copy)
        {
            args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero"]);
            // Named, not guessed from the extension: .m4v would pick the ipod muxer, which refuses HEVC.
            if (Muxers.TryGetValue(Path.GetExtension(output), out var muxer)) args.AddRange(["-f", muxer]);
            if (Path.GetExtension(output).ToLowerInvariant() is ".mp4" or ".mov" or ".m4v")
                args.AddRange(["-movflags", "+faststart"]);
        }
        else
        {
            var small = r.Preset == Preset.Small;
            var audioBits = small ? SmallAudio(args, r, info) : CompatibleAudio(args, r, info);

            var filters = new List<string> { r.Crop is { } c ? Crop(c, info) : EvenCrop };
            if (r.MaxHeight is { } max) filters.Add($"scale=-2:'min({max & ~1},ih)'");
            if (small) filters.Add($"format={(info.HighBitDepth ? "p010le" : "yuv420p")}");
            else
            {
                filters.Add(Limit4K);
                if (info.IsHdr) filters.Add(ToneMap);
                filters.Add("format=yuv420p");
            }
            args.AddRange(["-vf", string.Join(',', filters)]);
            if (!small && info.IsHdr)
                args.AddRange(["-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709"]);

            args.AddRange(["-c:v", small ? "hevc_nvenc" : "h264_nvenc", "-preset", "p6", "-tune", "hq", "-rc", "vbr"]);
            if (r.TargetBytes is { } target)
            {
                var video = (long)(VideoBitRate(target, Duration(r, info), audioBits) * videoScale);
                args.AddRange(["-b:v", $"{video}", "-maxrate", $"{video * 3 / 2}", "-bufsize", $"{video * 2}",
                    "-multipass", "fullres"]);
            }
            else args.AddRange(["-cq", small ? "28" : "23", "-b:v", "0"]);
            args.AddRange(["-spatial-aq", "1"]);
            if (small) args.AddRange(["-profile:v", info.HighBitDepth ? "main10" : "main", "-tag:v", "hvc1"]);
            else args.AddRange(["-profile:v", "high", "-movflags", "+faststart"]);
        }

        args.Add(output);
        return args;
    }

    private static void Check(EncodeRequest r, ProbeInfo info, bool copy)
    {
        if (r.Start < TimeSpan.Zero || r.End <= (r.Start ?? TimeSpan.Zero)
            || (info.Duration > TimeSpan.Zero && r.Start >= info.Duration))
            throw new ArgumentException("the trim range is empty or outside the video");
        if (copy && (r.Crop is not null || r.MaxHeight is not null || r.TargetBytes is not null))
            throw new ArgumentException("an instant cut can't crop, resize or target a size");
        if (r.MaxHeight < 16) throw new ArgumentException("the maximum height is too small");
    }

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Crop(CropRect c, ProbeInfo info)
    {
        var (x, y) = (Math.Max(c.X, 0), Math.Max(c.Y, 0));
        var width = (info.Width > 0 ? Math.Min(c.Width, info.Width - x) : c.Width) & ~1;
        var height = (info.Height > 0 ? Math.Min(c.Height, info.Height - y) : c.Height) & ~1;
        if (width < 2 || height < 2) throw new ArgumentException("the crop is outside the picture");
        return $"crop={width}:{height}:{x}:{y}";
    }

    // Returns the audio's bits per second, which only a target size needs.
    private static long SmallAudio(List<string> args, EncodeRequest r, ProbeInfo info)
    {
        long total = 0;
        for (var i = 0; i < info.Audio.Count; i++)
        {
            var a = info.Audio[i];
            var cap = AudioCap(r, info, a.Channels <= 2 ? 128_000 : 256_000);
            // For a target size the rate of every track must be known and modest.
            var keep = a.Codec is "aac" or "mp3" or "ac3" or "eac3" or "opus" or "alac"
                && (r.TargetBytes is null || (a.BitRate > 0 && a.BitRate <= cap));
            var rate = r.TargetBytes is not null ? cap : a.Channels <= 2 ? 192_000 : 384_000;
            if (keep) args.AddRange([$"-c:a:{i}", "copy"]);
            else args.AddRange([$"-c:a:{i}", "aac", $"-b:a:{i}", $"{rate / 1000}k"]);
            total += keep ? a.BitRate : rate;
        }
        return total;
    }

    private static long CompatibleAudio(List<string> args, EncodeRequest r, ProbeInfo info)
    {
        var rate = r.TargetBytes is null ? 192_000 : AudioCap(r, info, 128_000);
        args.AddRange(["-c:a", "aac", "-b:a", $"{rate / 1000}k", "-ac", "2"]);
        return rate * info.Audio.Count;
    }

    // With a target size, the audio tracks together take at most a quarter of it (but each at least 48k).
    private static long AudioCap(EncodeRequest r, ProbeInfo info, long normal)
    {
        var seconds = Duration(r, info).TotalSeconds;
        if (r.TargetBytes is not { } target || seconds <= 0 || info.Audio.Count == 0) return normal;
        return Math.Clamp((long)(target * 8 / seconds / 4 / info.Audio.Count), 48_000, normal) / 1000 * 1000;
    }

    private static long VideoBitRate(long targetBytes, TimeSpan duration, long audioBits)
    {
        if (duration <= TimeSpan.Zero) throw new ArgumentException("can't target a size: the video's length is unknown");
        // 3% off for the container and the encoder's overshoot.
        var video = (long)(targetBytes * 8 * 0.97 / duration.TotalSeconds) - audioBits;
        return video >= 50_000 ? video : throw new ArgumentException("the target size is too small for this length");
    }

    /// <summary>The reason shown for a failed run.</summary>
    public static string Reason(string errors, int exitCode, ProbeInfo info) =>
        errors.Contains("Cannot load nvcuda") || errors.Contains("No capable devices") || errors.Contains("Unknown encoder")
            ? "NVIDIA encoder not available"
            : errors.Contains("No such filter") && info.IsHdr ? "HDR source: use Small"
            : errors.Length > 0 ? errors : $"ffmpeg exit code {exitCode}";
}

public static class OutputNaming
{
    /// <summary>Endless list of output names. All are longer than the source name, so none can be the source.</summary>
    public static IEnumerable<string> Candidates(string source, Preset p, OutputMode mode = OutputMode.Encode)
    {
        var dir = Path.GetDirectoryName(source) ?? "";
        var copy = mode == OutputMode.InstantCut;
        var name = Path.GetFileNameWithoutExtension(source)
            + (copy ? "_cut" : p == Preset.Small ? "_small" : "_compat");
        var extension = Extension(source, mode);
        yield return Path.Combine(dir, name + extension);
        for (var n = 2; ; n++)
            yield return Path.Combine(dir, $"{name} ({n}){extension}");
    }

    /// <summary>
    /// An instant cut keeps the source's container if it is a known one; any other extension (.m3u8, .mpd, none)
    /// must not pick a muxer, so it becomes .mkv, which takes any codec.
    /// </summary>
    public static string Extension(string source, OutputMode mode) =>
        mode != OutputMode.InstantCut ? ".mp4"
        : FfmpegArgs.Muxers.ContainsKey(Path.GetExtension(source)) ? Path.GetExtension(source) : ".mkv";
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
    public static (Preset? Preset, bool Cut, List<string> Files) Parse(string[] args)
    {
        Preset? preset = null;
        var cut = false;
        var files = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--cut")
                cut = true;
            else if (args[i] != "--preset")
                files.Add(args[i]);
            else if (++i < args.Length)
                preset = Verbs.All.FirstOrDefault(v => v.Argument.Equals(args[i], StringComparison.OrdinalIgnoreCase))?.Preset;
        }
        return (preset, cut, files);
    }
}
