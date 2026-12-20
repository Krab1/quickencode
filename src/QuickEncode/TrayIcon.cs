using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace QuickEncode;

/// <summary>Notification area icon: menu, progress pie, balloons.</summary>
internal sealed class TrayIcon : IDisposable
{
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private readonly Dispatcher _dispatcher;
    private readonly WinForms.NotifyIcon _notify = new();
    private readonly WinForms.ContextMenuStrip _menu = new() { ShowImageMargin = false };
    private int? _percent; // null: idle
    private bool _failed;
    private (int?, bool, Size, int) _drawn;

    public TrayIcon(Dispatcher dispatcher, Func<bool> isDark, Action open, Action settings, Action checkUpdates, Action exit,
        Action balloonClicked)
    {
        _dispatcher = dispatcher;

        // Posted, so the menu is closed (and can be disposed) before the action runs.
        WinForms.ToolStripItem Item(string text, Action? click)
        {
            var item = _menu.Items.Add(text);
            item.Padding = new WinForms.Padding(0, 4, 0, 4);
            if (click is null) item.Enabled = false;
            else item.Click += (_, _) => _dispatcher.BeginInvoke(click);
            return item;
        }

        var openItem = Item("Open", open);
        openItem.Font = new Font(openItem.Font, System.Drawing.FontStyle.Bold);
        Item("Settings…", settings);
        Item($"QuickEncode {Version}", null);
        Item("Check for updates", checkUpdates);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        Item("Exit", exit);

        _menu.Opening += (_, _) =>
        {
            var dark = isDark();
            _menu.Renderer = dark ? new DarkRenderer() : new WinForms.ToolStripProfessionalRenderer();
            foreach (WinForms.ToolStripItem item in _menu.Items) item.ForeColor = dark ? Color.White : Color.Black;
        };

        _notify.ContextMenuStrip = _menu;
        _notify.DoubleClick += (_, _) => _dispatcher.BeginInvoke(open);
        _notify.BalloonTipClicked += (_, _) => _dispatcher.BeginInvoke(balloonClicked);
        _notify.Text = "QuickEncode";
        Redraw();
        _notify.Visible = true;

        SystemEvents.DisplaySettingsChanged += OnSystemChanged;
        SystemEvents.UserPreferenceChanged += OnSystemChanged;
    }

    public static string Version => typeof(TrayIcon).Assembly.GetName().Version!.ToString(3);

    public void Show(int finished, int total, double fraction, string? name, bool failed)
    {
        _percent = name is null ? null : (int)(fraction * 100);
        _failed = failed;
        _notify.Text = TrayText.Tooltip(finished, total, fraction * 100, name);
        Redraw();
    }

    public void Notify(string text, bool warning) => _notify.ShowBalloonTip(
        5000, "QuickEncode", text.Length > 255 ? text[..254] + "…" : text,
        warning ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);

    public static BitmapSource WindowIcon()
    {
        using var bitmap = Draw(64, null, false, Accent);
        var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        png.Position = 0;
        return BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
    }

    private static Color Accent
    {
        get
        {
            var c = System.Windows.SystemColors.AccentColor;
            return Color.FromArgb(c.R, c.G, c.B);
        }
    }

    private void OnSystemChanged(object? sender, EventArgs e) => _dispatcher.BeginInvoke(Redraw);

    private void Redraw()
    {
        var size = WinForms.SystemInformation.SmallIconSize;
        var key = (_percent, _failed, size, Accent.ToArgb());
        if (_notify.Icon is not null && key == _drawn) return; // only when the whole percent changes
        _drawn = key;

        using var bitmap = Draw(size.Width, _percent, _failed, Accent);
        var handle = bitmap.GetHicon();
        var old = _notify.Icon;
        using (var borrowed = Icon.FromHandle(handle)) _notify.Icon = (Icon)borrowed.Clone();
        DestroyIcon(handle);
        old?.Dispose();
    }

    private static Bitmap Draw(int size, int? percent, bool failed, Color accent)
    {
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var disk = new RectangleF(0.5f, 0.5f, size - 1, size - 1);
        using var fill = new SolidBrush(accent);

        if (percent is { } done)
        {
            using var track = new SolidBrush(Color.FromArgb(128, 128, 128)); // opaque: GetHicon darkens half-transparent pixels
            g.FillEllipse(track, disk);
            g.FillPie(fill, disk.X, disk.Y, disk.Width, disk.Height, -90, done * 3.6f);
        }
        else
        {
            g.FillEllipse(fill, disk);
            g.FillPolygon(Brushes.White,
                [new PointF(size * .36f, size * .26f), new PointF(size * .78f, size * .5f), new PointF(size * .36f, size * .74f)]);
        }

        if (failed)
        {
            var dot = size * .5f;
            g.FillEllipse(Brushes.White, size - dot, size - dot, dot, dot);
            g.FillEllipse(Brushes.Red, size - dot + 1, size - dot + 1, dot - 1.5f, dot - 1.5f);
        }
        return bitmap;
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnSystemChanged;
        SystemEvents.UserPreferenceChanged -= OnSystemChanged;
        var icon = _notify.Icon;
        _notify.Visible = false;
        _notify.Dispose();
        _menu.Dispose();
        icon?.Dispose();
    }

    private sealed class DarkRenderer() : WinForms.ToolStripProfessionalRenderer(new DarkColors());

    private sealed class DarkColors : WinForms.ProfessionalColorTable
    {
        private static readonly Color Back = Color.FromArgb(44, 44, 44);
        private static readonly Color Hover = Color.FromArgb(62, 62, 62);
        private static readonly Color Line = Color.FromArgb(75, 75, 75);

        public override Color ToolStripDropDownBackground => Back;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemBorder => Hover;
        public override Color MenuBorder => Line;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Back;
    }
}
