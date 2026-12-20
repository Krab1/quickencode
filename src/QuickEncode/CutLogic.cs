// All pure logic for the cut window: no Process, registry or UI.
using System.Globalization;

namespace QuickEncode;

/// <summary>What the cut window has on screen. Mode Instant ignores crop and size.</summary>
/// <param name="MaxHeight">Null: original.</param>
/// <param name="MaxMB">Null: no size target.</param>
public sealed record CutChoice(
    TimeSpan Start, TimeSpan End, CropRect? Crop, OutputMode Mode, Preset Preset, int? MaxHeight, int? MaxMB);

public enum CropHandle { TopLeft, Top, TopRight, Right, BottomRight, Bottom, BottomLeft, Left, Move }

public static class CutLogic
{
    /// <summary>The smallest crop, in pixels, on either side.</summary>
    public const int MinCrop = 16;

    // ---- timecodes -------------------------------------------------------------------------------------------

    /// <summary>"1:05", "1:05.5", "1:02:03.25": milliseconds, trailing zeros dropped. Negative shows as zero.</summary>
    public static string Format(TimeSpan t)
    {
        var ms = (long)Math.Round(Math.Max(t.TotalMilliseconds, 0));
        var (s, fraction) = (ms / 1000, ms % 1000);
        var (h, m) = (s / 3600, s / 60 % 60);
        var text = h > 0 ? $"{h}:{m:00}:{s % 60:00}" : $"{m}:{s % 60:00}";
        return fraction == 0 ? text : $"{text}.{fraction:000}".TrimEnd('0');
    }

    /// <summary>"ss[.f]", "m:ss[.f]" or "h:mm:ss[.f]", the point a dot or a comma. Strict: no signs, no spaces inside.</summary>
    public static bool TryParse(string? text, out TimeSpan t)
    {
        t = default;
        text = text?.Trim().Replace(',', '.');
        if (string.IsNullOrEmpty(text) || text.Length > 24) return false;
        var parts = text.Split(':');
        if (parts.Length > 3) return false;

        var fields = new decimal[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var dot = part.IndexOf('.');
            if (dot >= 0 && i < parts.Length - 1) return false; // only the seconds have a fraction
            var whole = dot >= 0 ? part[..dot] : part;
            if (whole.Length is 0 or > 7 || !whole.All(char.IsAsciiDigit)) return false;
            if (dot >= 0 && (dot == part.Length - 1 || !part[(dot + 1)..].All(char.IsAsciiDigit))) return false;
            fields[i] = decimal.Parse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            if (i > 0 && fields[i] >= 60) return false; // below the first field, minutes and seconds are below 60
        }
        var seconds = fields.Aggregate(0m, (total, f) => total * 60 + f);
        if (seconds > 360_000) return false; // 100 hours
        t = TimeSpan.FromMilliseconds((double)Math.Round(seconds * 1000));
        return true;
    }

    // ---- request ---------------------------------------------------------------------------------------------

    /// <summary>The queue's request for what is chosen. Anything that means "as in the source" becomes null.</summary>
    public static EncodeRequest Request(string input, CutChoice c, ProbeInfo info)
    {
        var known = info.Duration > TimeSpan.Zero;
        TimeSpan? start = c.Start > TimeSpan.Zero ? c.Start : null;
        TimeSpan? end = known ? (c.End >= info.Duration ? null : c.End) : (c.End > TimeSpan.Zero ? c.End : null);
        if (c.Mode == OutputMode.InstantCut)
            return new EncodeRequest(input, c.Preset, start, end, Mode: OutputMode.InstantCut);

        CropRect? crop = c.Crop is { } r && !CoversFrame(r, info) ? r : null;
        int? height = c.MaxHeight is { } h && h > 0 && (info.Height <= 0 || h < info.Height) ? h : null;
        long? target = c.MaxMB is { } mb && mb > 0 ? (long)mb * 1024 * 1024 : null;
        return new EncodeRequest(input, c.Preset, start, end, crop, height, target);
    }

    private static bool CoversFrame(CropRect r, ProbeInfo info) =>
        info.Width > 0 && info.Height > 0 && r.X <= 0 && r.Y <= 0 && r.Width >= info.Width && r.Height >= info.Height;

    /// <summary>Null when the request can be run, else the reason. The encoder's own rules are the only rules.</summary>
    public static string? Validate(EncodeRequest r, ProbeInfo info)
    {
        try
        {
            FfmpegArgs.Build(r, info, "x.mp4");
            return null;
        }
        catch (ArgumentException e)
        {
            return e.Message;
        }
    }

    // ---- crop ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The largest rectangle of this shape that fits the picture, around the middle of <paramref name="current"/>
    /// (moved to stay inside). Even sizes and corners. Null aspect (free): the current one, kept inside.
    /// </summary>
    public static CropRect FitAspect(CropRect current, double? aspect, int w, int h)
    {
        int fw = w & ~1, fh = h & ~1;
        if (fw < 2 || fh < 2) return new CropRect(0, 0, Math.Max(fw, 2), Math.Max(fh, 2));
        if (aspect is not { } a || a <= 0 || double.IsNaN(a) || double.IsInfinity(a))
        {
            var cw = Math.Clamp(current.Width & ~1, Math.Min(MinCrop, fw), fw);
            var ch = Math.Clamp(current.Height & ~1, Math.Min(MinCrop, fh), fh);
            return new CropRect(Math.Clamp(current.X, 0, fw - cw) & ~1, Math.Clamp(current.Y, 0, fh - ch) & ~1, cw, ch);
        }
        var (width, height) = EvenShape(Math.Min(fw, fh * a), a, fw, fh);
        return new CropRect(Center(current.X + current.Width / 2, width, fw), Center(current.Y + current.Height / 2, height, fh), width, height);
    }

    // Even width and height of the shape `a` for about `wanted` pixels of width; the side that runs into the room fills it.
    private static (int W, int H) EvenShape(double wanted, double a, int maxW, int maxH)
    {
        int w, h;
        if (wanted >= maxH * a - 1e-6) (h, w) = (maxH & ~1, (int)(((maxH & ~1) * a) + 1e-6) & ~1);
        else
        {
            w = (int)wanted & ~1;
            h = (int)Math.Round(w / a) & ~1;
            if (h > maxH) (h, w) = (maxH & ~1, (int)(((maxH & ~1) * a) + 1e-6) & ~1);
        }
        return (Math.Max(w, 2), Math.Max(h, 2));
    }

    private static int UpEven(double v) => ((int)Math.Ceiling(v - 1e-6) + 1) & ~1;

    private static int Center(int middle, int size, int frame) => Math.Clamp(middle - size / 2, 0, frame - size) & ~1;

    /// <summary>
    /// The rectangle after a handle is dragged by (dx, dy) pixels. Never smaller than <see cref="MinCrop"/>, never
    /// outside the picture, always even. With an aspect the opposite corner (or side) stays put.
    /// </summary>
    public static CropRect Drag(CropRect r, CropHandle handle, int dx, int dy, double? aspect, int w, int h)
    {
        int fw = w & ~1, fh = h & ~1;
        if (fw < 2 || fh < 2) return new CropRect(0, 0, Math.Max(fw, 2), Math.Max(fh, 2));
        int minW = Math.Min(MinCrop, fw), minH = Math.Min(MinCrop, fh);

        // The starting edges, brought inside the picture and onto even numbers.
        var width = Math.Clamp(r.Width & ~1, minW, fw);
        var height = Math.Clamp(r.Height & ~1, minH, fh);
        var l = Math.Clamp(r.X, 0, fw - width) & ~1;
        var t = Math.Clamp(r.Y, 0, fh - height) & ~1;
        int rt = l + width, b = t + height;

        if (handle == CropHandle.Move)
            return new CropRect(Math.Clamp(l + dx, 0, fw - width) & ~1, Math.Clamp(t + dy, 0, fh - height) & ~1, width, height);

        bool left = handle is CropHandle.TopLeft or CropHandle.Left or CropHandle.BottomLeft;
        bool right = handle is CropHandle.TopRight or CropHandle.Right or CropHandle.BottomRight;
        bool top = handle is CropHandle.TopLeft or CropHandle.Top or CropHandle.TopRight;
        bool bottom = handle is CropHandle.BottomLeft or CropHandle.Bottom or CropHandle.BottomRight;

        if (aspect is not { } a || a <= 0 || double.IsNaN(a) || double.IsInfinity(a))
        {
            if (left) l = Math.Clamp(l + dx, 0, rt - minW) & ~1;
            if (right) rt = Math.Clamp(rt + dx, l + minW, fw) & ~1;
            if (top) t = Math.Clamp(t + dy, 0, b - minH) & ~1;
            if (bottom) b = Math.Clamp(b + dy, t + minH, fh) & ~1;
            return new CropRect(l, t, rt - l, b - t);
        }

        // Locked shape: the width the pointer asks for, limited by the room (and the picture on the free side).
        var corner = (left || right) && (top || bottom);
        var dragW = left ? rt - (l + dx) : rt - l + dx; // size if only the dragged edge moved
        var dragH = top ? b - (t + dy) : b - t + dy;
        var maxW = corner || left || right ? (left ? rt : fw - l) : fw;
        var maxH = corner || top || bottom ? (top ? b : fh - t) : fh;
        var wanted = corner ? Math.Min(dragW, dragH * a) : left || right ? dragW : dragH * a;
        wanted = Math.Max(Math.Min(wanted, Math.Min(maxW, maxH * a)), Math.Max(minW, minH * a));
        var (iw, ih) = EvenShape(wanted, a, maxW, maxH);
        // Evenness may have taken it under the minimum: round up, unless there is no room for that.
        if (ih < minH) (ih, iw) = (minH, UpEven(minH * a));
        if (iw < minW) (iw, ih) = (minW, UpEven(minW / a));
        if (ih > maxH || iw > maxW) (iw, ih) = EvenShape(Math.Min(maxW, maxH * a), a, maxW, maxH);

        var x = left ? rt - iw : l;
        var y = top ? b - ih : t;
        if (!corner && (left || right)) y = Center((t + b) / 2, ih, fh); // the other side follows around the middle
        if (!corner && (top || bottom)) x = Center((l + rt) / 2, iw, fw);
        return new CropRect(Math.Clamp(x, 0, fw - iw) & ~1, Math.Clamp(y, 0, fh - ih) & ~1, iw, ih);
    }

    // ---- estimate --------------------------------------------------------------------------------------------

    /// <summary>
    /// What the output will roughly be. Bytes is 0 when it can't be told. Only a target size, or an instant cut
    /// of a known length, is exact enough to trust; the rest is a rule of thumb.
    /// </summary>
    public static (long Bytes, TimeSpan Length, int Width, int Height) Estimate(EncodeRequest r, ProbeInfo info, long sourceBytes)
    {
        var length = FfmpegArgs.Duration(r, info);
        if (r.Mode == OutputMode.InstantCut)
        {
            var bytes = info.Duration > TimeSpan.Zero
                ? (long)(sourceBytes * (length.TotalSeconds / info.Duration.TotalSeconds))
                : sourceBytes;
            return (bytes, length, info.Width, info.Height);
        }

        var (width, height) = (info.Width, info.Height);
        if (r.Crop is { } c && width > 0 && height > 0)
        {
            var x = Math.Max(c.X, 0);
            var y = Math.Max(c.Y, 0);
            (width, height) = (Math.Min(c.Width, width - x) & ~1, Math.Min(c.Height, height - y) & ~1);
        }
        else (width, height) = (width & ~1, height & ~1);
        if (r.MaxHeight is { } max && height > 0 && (max & ~1) < height)
        {
            width = (int)Math.Round((double)width * (max & ~1) / height / 2) * 2; // scale=-2:H keeps the shape, even
            height = max & ~1;
        }

        if (r.TargetBytes is { } target) return (target, length, width, height);
        if (width <= 0 || height <= 0 || length <= TimeSpan.Zero) return (0, length, width, height);
        // ponytail: a rule of thumb (bits per pixel of a CQ encode, a flat audio rate); the real size varies a lot with the picture.
        var small = r.Preset == Preset.Small;
        var video = (double)width * height * (info.Fps > 0 ? info.Fps : 30) * (small ? 0.05 : 0.10);
        var audio = (small ? 128_000d : 192_000d) * info.Audio.Count;
        return ((long)((video + audio) * length.TotalSeconds / 8), length, width, height);
    }

    // ---- formats and keyframes -------------------------------------------------------------------------------

    private static readonly HashSet<string> Whitelist =
        new(FfmpegArgs.FormatWhitelist.Split(','), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The demuxer to force on the player: the first name in ffprobe's list ("mov,mp4,m4a,…") that the tools
    /// may use. Null when none is, and then the file is not opened at all.
    /// </summary>
    public static string? LavfFormat(string? formatName) => formatName?.Split(',')
        .Select(name => name.Trim().ToLowerInvariant()).FirstOrDefault(Whitelist.Contains);

    /// <summary>
    /// The start of the video the cut really begins at: the last keyframe at or before it. The lines are ffprobe's
    /// "pts,flags" csv ("12.345000,K__"); anything unreadable is skipped, and without a match the start stays.
    /// </summary>
    public static TimeSpan SnapToKeyframe(IEnumerable<string> csvLines, TimeSpan start) => FindKeyframe(csvLines, start) ?? start;

    public static TimeSpan? FindKeyframe(IEnumerable<string> csvLines, TimeSpan start)
    {
        double? best = null;
        foreach (var line in csvLines)
        {
            var parts = line.Split(',');
            if (parts.Length < 2 || !parts[1].Contains('K')
                || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)
                || double.IsNaN(pts) || double.IsInfinity(pts) || pts < 0)
                continue;
            // Packets come in decoding order: the greatest, not the last, is the nearest.
            if (pts <= start.TotalSeconds + 0.0005 && (best is null || pts > best)) best = pts;
        }
        return best is { } s ? TimeSpan.FromSeconds(s) : null;
    }

    // ---- text ------------------------------------------------------------------------------------------------

    private static readonly (string Name, double Ratio)[] Shapes =
        [("16:9", 16 / 9.0), ("9:16", 9 / 16.0), ("1:1", 1), ("4:5", 4 / 5.0), ("4:3", 4 / 3.0)];

    /// <summary>"16:9" when the crop has a common shape, else "1280×720".</summary>
    public static string CropName(CropRect c)
    {
        var ratio = c.Height > 0 ? (double)c.Width / c.Height : 0;
        var shape = Shapes.FirstOrDefault(s => Math.Abs(s.Ratio / ratio - 1) < 0.01).Name;
        return shape ?? $"{c.Width}×{c.Height}";
    }

    /// <summary>One line for the queue row: "0:12 – 1:54 · crop 16:9 · 1080p · max 200 MB". The path when nothing is cut.</summary>
    public static string Describe(EncodeRequest r)
    {
        List<string> parts = [];
        if (r.Start is not null || r.End is not null)
            parts.Add($"{Format(r.Start ?? TimeSpan.Zero)} – {(r.End is { } e ? Format(e) : "end")}");
        if (r.Mode == OutputMode.InstantCut) parts.Add("instant cut");
        if (r.Crop is { } c) parts.Add("crop " + CropName(c));
        if (r.MaxHeight is { } h) parts.Add($"{h}p");
        if (r.TargetBytes is { } bytes) parts.Add($"max {bytes / (1024 * 1024)} MB");
        return parts.Count == 0 ? r.Input : string.Join(" · ", parts);
    }
}
