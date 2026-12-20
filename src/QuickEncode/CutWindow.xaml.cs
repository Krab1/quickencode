using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace QuickEncode;

/// <summary>
/// Picks the part, the shape and the size of one video, then queues it. The picture is mpv (when there is one) or still
/// frames from ffmpeg; every number the encoder needs comes from <see cref="CutLogic"/>.
/// </summary>
internal partial class CutWindow : Window
{
    private const double MinGap = 0.1; // seconds between the two ends

    private static readonly int[] Heights = [2160, 1440, 1080, 720, 480, 360];
    private static readonly int[] Megabytes = [8, 10, 25, 50, 100, 200, 500];
    private static readonly string[] Aspects = ["Free", "Original", "16:9", "9:16", "1:1", "4:5", "4:3"];

    private readonly ProbeInfo _info;
    private readonly long _sourceBytes;
    private readonly string _ffmpeg, _ffprobe;
    private readonly Func<IVideoPlayer?> _makePlayer;
    private readonly Func<EncodeRequest, bool> _submit;
    private readonly CancellationTokenSource _closed = new();
    private readonly DispatcherTimer _stripTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _snapTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _stillTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Dictionary<CropHandle, Thumb> _handles = [];

    private IVideoPlayer? _player;
    private CancellationTokenSource? _stripCts, _snapCts, _stillCts;
    private int _stripCount;
    private TimeSpan _start, _end, _pos;
    private TimeSpan? _snap; // where an instant cut really starts: the keyframe at or before _start
    private OutputMode _mode = OutputMode.Encode;
    private Preset _preset = Preset.Small;
    private int? _height, _megabytes;
    private CropRect? _crop;
    private bool _cropMode, _paused = true, _muted, _scrubbing;
    private double? _aspect;
    private string _aspectName = "Free";
    private CropRect _edit = new(0, 0, 2, 2), _dragFrom = new(0, 0, 2, 2);
    private Point _dragOrigin;
    private double _grab;
    private TimeSpan _stillAt = TimeSpan.MinValue;
    private BitmapSource? _stillImage;

    /// <summary>The video this window is for.</summary>
    public string FilePath { get; }

    /// <param name="makePlayer">A new player, or null when there is no mpv.</param>
    /// <param name="submit">Queues the request; false: not taken.</param>
    /// <param name="installMpv">Starts the install of mpv.</param>
    public CutWindow(string path, ProbeInfo info, long sourceBytes, string ffmpeg, Func<IVideoPlayer?> makePlayer,
        Func<EncodeRequest, bool> submit, Action installMpv)
    {
        (FilePath, _info, _sourceBytes, _ffmpeg, _makePlayer, _submit) = (path, info, sourceBytes, ffmpeg, makePlayer, submit);
        _ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        _end = info.Duration;
        InitializeComponent();
        Title = "Cut & Encode — " + Path.GetFileName(path);

        InstallMpv.Click += (_, _) => installMpv();
        PlayButton.Click += (_, _) => TogglePlay();
        MuteButton.Click += (_, _) => ToggleMute();
        Volume.ValueChanged += (_, _) =>
        {
            if (_muted) return;
            _player?.SetVolume((int)Volume.Value);
        };
        EncodeButton.Click += (_, _) => Encode();
        CropReset.Click += (_, _) => ResetCrop();
        CropDone.Click += (_, _) => ExitCrop();
        FormatChip.Click += (_, _) => ShowMenu(FormatChip, FormatMenu());
        SizeChip.Click += (_, _) => ShowMenu(SizeChip, SizeMenu());
        MaxChip.Click += (_, _) => ShowMenu(MaxChip, MaxMenu());
        CropChip.Click += (_, _) => ShowMenu(CropChip, CropMenu());

        Stage.MouseLeftButtonUp += (_, _) =>
        {
            if (!_cropMode && _player is not null) TogglePlay();
        };
        Stage.SizeChanged += (_, _) => SizeStill();
        Strip.SizeChanged += (_, _) =>
        {
            FramesHost.Clip = new RectangleGeometry(new Rect(0, 0, Strip.ActualWidth, Strip.ActualHeight), 6, 6);
            LayoutTimeline();
            BuildTicks();
            _stripTimer.Stop(); // frames are made again only once the size has settled
            _stripTimer.Start();
        };
        _stripTimer.Tick += (_, _) =>
        {
            _stripTimer.Stop();
            LoadStrip();
        };
        _snapTimer.Tick += (_, _) => Snap();
        _stillTimer.Tick += (_, _) =>
        {
            _stillTimer.Stop();
            _ = ShowStart();
        };

        Strip.MouseLeftButtonDown += (_, e) =>
        {
            _scrubbing = true;
            Strip.CaptureMouse();
            Scrub(e.GetPosition(Strip).X, exact: false);
        };
        Strip.MouseMove += (_, e) =>
        {
            if (_scrubbing) Scrub(e.GetPosition(Strip).X, exact: false);
        };
        Strip.MouseLeftButtonUp += (_, e) =>
        {
            if (!_scrubbing) return;
            _scrubbing = false;
            Strip.ReleaseMouseCapture();
            Scrub(e.GetPosition(Strip).X, exact: true);
        };

        WireHandle(StartHandle, isStart: true);
        WireHandle(EndHandle, isStart: false);
        StartBox.LostFocus += (_, _) => CommitTime(StartBox, isStart: true);
        EndBox.LostFocus += (_, _) => CommitTime(EndBox, isStart: false);
        foreach (var box in new[] { StartBox, EndBox, CropX, CropY, CropW, CropH })
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) Keyboard.ClearFocus();
            };
        foreach (var box in new[] { CropX, CropY, CropW, CropH }) box.LostFocus += (_, _) => CommitCrop();

        BuildCropHandles();
        PreviewKeyDown += OnKey;
        Loaded += (_, _) => Begin();
        Closed += (_, _) => Release();
        Refresh();
    }

    // ---- start and stop -----------------------------------------------------------------------------------------

    private async void Begin()
    {
        LoadStrip();
        if (_makePlayer() is not { } player)
        {
            NoPreview("Preview needs mpv. Without it you can still type the start and end, and crop on a still frame.", true);
            return;
        }
        _player = player;
        player.PositionChanged += OnPosition;
        player.PausedChanged += OnPaused;
        player.Failed += OnFailed;
        try
        {
            for (var tries = 0; Host.Hwnd == 0 && tries < 50; tries++) await Dispatcher.Yield(DispatcherPriority.Background);
            _closed.Token.ThrowIfCancellationRequested();
            await player.OpenAsync(Host.Hwnd, FilePath, CutLogic.LavfFormat(_info.FormatName) ?? "", _closed.Token);
            player.SetVolume((int)Volume.Value);
            UpdateTransport();
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception e) when (!_closed.IsCancellationRequested)
        {
            Log.Write("preview", e);
            NoPreview("The preview could not start. You can still type the start and end, and crop on a still frame.", false);
        }
    }

    private void OnFailed(string text) => NoPreview(text + ". You can still type the start and end, and crop on a still frame.", false);

    // The picture becomes a still frame at the start; everything else keeps working.
    private void NoPreview(string text, bool canInstall)
    {
        if (_player is { } player)
        {
            player.PositionChanged -= OnPosition;
            player.PausedChanged -= OnPaused;
            player.Failed -= OnFailed;
            player.Dispose();
            _player = null;
        }
        BannerText.Text = text;
        InstallMpv.Visibility = canInstall ? Visibility.Visible : Visibility.Collapsed;
        Banner.Visibility = Visibility.Visible;
        Host.Visibility = Visibility.Collapsed;
        StillBox.Visibility = Visibility.Visible;
        PlayButton.Visibility = TimeText.Visibility = MuteButton.Visibility = Volume.Visibility = Visibility.Collapsed;
        Playhead.Visibility = PlayKnob.Visibility = Visibility.Collapsed;
        ManualTimes.Visibility = Visibility.Visible;
        SizeStill();
        UpdateTransport();
        if (!_cropMode) _ = ShowStart();
    }

    private void Release()
    {
        _closed.Cancel();
        foreach (var timer in new[] { _stripTimer, _snapTimer, _stillTimer }) timer.Stop();
        _stripCts?.Cancel();
        _snapCts?.Cancel();
        _stillCts?.Cancel();
        if (_player is { } player)
        {
            player.PositionChanged -= OnPosition;
            player.PausedChanged -= OnPaused;
            player.Failed -= OnFailed;
            player.Dispose(); // kills mpv
            _player = null;
        }
        Frames.Children.Clear();
        Still.Source = null;
        _stillImage = null;
    }

    // ---- frames -------------------------------------------------------------------------------------------------

    private async Task<BitmapSource?> Frame(TimeSpan at, int width, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel); // a stuck ffmpeg must not hang on
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var png = Thumbnails.TempPng();
        return await Thumbnails.GrabAsync(_ffmpeg, FfmpegArgs.Frame(FilePath, png, at, width), png, limit.Token);
    }

    private int StillWidth => Math.Max(Math.Min(_info.Width > 0 ? _info.Width : 1920, 1920), 2);

    // Without mpv the picture is the frame at the start.
    private async Task ShowStart()
    {
        if (_player is not null || _cropMode) return;
        _stillCts?.Cancel();
        _stillCts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        var at = _start;
        var picture = await Frame(at, StillWidth, _stillCts.Token);
        if (picture is null || _player is not null || _cropMode || _closed.IsCancellationRequested) return;
        (_stillImage, _stillAt) = (picture, at);
        Still.Source = picture;
    }

    private void LoadStrip()
    {
        var width = Strip.ActualWidth;
        if (width < 50 || _closed.IsCancellationRequested) return;
        var count = Math.Max(8, (int)(width / 96));
        if (count == _stripCount) return;
        _stripCts?.Cancel();
        _stripCts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        _stripCount = count;
        Frames.Children.Clear();
        Frames.Columns = count;
        var slots = new List<Image>();
        for (var i = 0; i < count; i++)
        {
            var slot = new Image { Stretch = Stretch.UniformToFill };
            slots.Add(slot);
            Frames.Children.Add(slot);
        }
        _ = FillStrip(slots, _stripCts.Token);
    }

    private async Task FillStrip(List<Image> slots, CancellationToken cancel)
    {
        using var two = new SemaphoreSlim(2); // not a dozen ffmpegs at once
        var length = _info.Duration;
        async Task One(int i)
        {
            await two.WaitAsync(cancel);
            try
            {
                var picture = await Frame(length * ((i + 0.5) / slots.Count), 160, cancel);
                if (!cancel.IsCancellationRequested) slots[i].Source = picture;
            }
            finally
            {
                two.Release();
            }
        }
        try { await Task.WhenAll(slots.Select((_, i) => One(i))); }
        catch (OperationCanceledException) { }
    }

    // ---- timeline -----------------------------------------------------------------------------------------------

    private double Seconds => _info.Duration.TotalSeconds;

    private TimeSpan StartShown => _mode == OutputMode.InstantCut && _snap is { } snap ? snap : _start;

    private double X(TimeSpan t) => Math.Clamp(t.TotalSeconds / Seconds, 0, 1) * Strip.ActualWidth;

    private TimeSpan TimeAt(double x) =>
        TimeSpan.FromSeconds(Math.Clamp(x / Math.Max(Strip.ActualWidth, 1), 0, 1) * Seconds);

    private void LayoutTimeline()
    {
        var width = Strip.ActualWidth;
        if (width < 1) return;
        var (s, e) = (X(StartShown), X(_end));
        ShadeLeft.Width = s;
        Canvas.SetLeft(ShadeRight, e);
        ShadeRight.Width = Math.Max(width - e, 0);
        Canvas.SetLeft(Selection, s);
        Selection.Width = Math.Max(e - s, 0);
        Canvas.SetLeft(StartHandle, s - StartHandle.Width);
        Canvas.SetLeft(EndHandle, e);
        var p = X(_pos);
        Canvas.SetLeft(Playhead, p - 1);
        Canvas.SetLeft(PlayKnob, p - 6);
        Keep();
    }

    private void Keep()
    {
        KeepText.Inlines.Clear();
        KeepText.Inlines.Add("Keep ");
        KeepText.Inlines.Add(new System.Windows.Documents.Run($"{CutLogic.Format(StartShown)} → {CutLogic.Format(_end)}")
        {
            FontWeight = FontWeights.SemiBold,
        });
        var duration = new System.Windows.Documents.Run($"  ({CutLogic.Format(_end - StartShown)})");
        duration.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
        KeepText.Inlines.Add(duration);
    }

    private void BuildTicks()
    {
        Ticks.Children.Clear();
        var width = Strip.ActualWidth;
        if (width < 1 || Seconds <= 0) return;
        var step = new[] { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600 }
            .FirstOrDefault(s => width * s / Seconds >= 72, 7200);
        for (var t = 0; t <= Seconds; t += step)
        {
            var x = width * t / Seconds;
            var tick = new Border { Width = 1, Height = 4 };
            tick.SetResourceReference(Border.BackgroundProperty, "TextFillColorSecondaryBrush");
            Canvas.SetLeft(tick, x);
            var label = new TextBlock { Text = CutLogic.Format(TimeSpan.FromSeconds(t)), FontSize = 11 };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            Canvas.SetLeft(label, x + 3);
            Canvas.SetTop(label, 1);
            Ticks.Children.Add(tick);
            Ticks.Children.Add(label);
        }
    }

    private void Scrub(double x, bool exact)
    {
        if (_player is null) return;
        _pos = TimeAt(x);
        _player.Seek(_pos, exact);
        UpdateTransport();
    }

    private void WireHandle(Thumb handle, bool isStart)
    {
        // The pointer comes from the event, not from the cursor: the same position the input really had.
        handle.PreviewMouseLeftButtonDown += (_, e) => _grab = X(isStart ? StartShown : _end) - e.GetPosition(Strip).X;
        handle.PreviewMouseMove += (_, e) =>
        {
            if (handle.IsDragging) MoveEnd(isStart, TimeAt(e.GetPosition(Strip).X + _grab), exact: false);
        };
        handle.DragCompleted += (_, _) => MoveEnd(isStart, isStart ? _start : _end, exact: true);
        handle.KeyDown += (_, e) =>
        {
            var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 1.0 : 0.1;
            var delta = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
            if (delta == 0) return;
            var at = isStart ? StartShown : _end;
            MoveEnd(isStart, at + TimeSpan.FromSeconds(delta), exact: true);
            e.Handled = true;
        };
    }

    // One end of the kept part moves; the picture follows it.
    private void MoveEnd(bool isStart, TimeSpan t, bool exact)
    {
        if (isStart) SetStart(t); else SetEnd(t);
        _pos = isStart ? _start : _end;
        _player?.Seek(_pos, exact);
        UpdateTransport();
    }

    private void SetStart(TimeSpan t)
    {
        t = TimeSpan.FromSeconds(Math.Clamp(t.TotalSeconds, 0, Math.Max(_end.TotalSeconds - MinGap, 0)));
        if (t == _start) return;
        (_start, _snap) = (t, null);
        if (_mode == OutputMode.InstantCut)
        {
            KeyNote.Text = "Cuts at keyframes: the start moves back to the one before it.";
            _snapTimer.Stop();
            _snapTimer.Start();
        }
        else if (_player is null)
        {
            _stillTimer.Stop();
            _stillTimer.Start();
        }
        Refresh();
    }

    private void SetEnd(TimeSpan t)
    {
        t = TimeSpan.FromSeconds(Math.Clamp(t.TotalSeconds, Math.Min(_start.TotalSeconds + MinGap, Seconds), Seconds));
        if (t == _end) return;
        _end = t;
        Refresh();
    }

    // Instant cut: where the cut will really begin, asked of ffprobe a moment after the start stops moving.
    private async void Snap()
    {
        _snapTimer.Stop();
        _snapCts?.Cancel();
        var cancel = (_snapCts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token)).Token;
        var start = _start;
        List<string> lines = [];
        try
        {
            var (exitCode, errors) = await ChildProcess.RunAsync(_ffprobe, FfmpegArgs.Keyframes(FilePath, start),
                line => { lock (lines) lines.Add(line); }, cancel, TimeSpan.FromSeconds(5));
            if (cancel.IsCancellationRequested || _mode != OutputMode.InstantCut || start != _start) return;
            if (exitCode != 0 || errors == "timed out")
            {
                KeyNote.Text = "Cuts at the keyframe before the start.";
                return;
            }
            string[] seen;
            lock (lines) seen = [.. lines];
            _snap = CutLogic.FindKeyframe(seen, start);
            if (_snap is null)
            {
                KeyNote.Text = "Cuts at the keyframe before the start.";
                return;
            }
            KeyNote.Text = $"Starts at {CutLogic.Format(_snap.Value)} (keyframe)";
            Refresh(); // the length and the size are from the keyframe on
        }
        catch (Exception e) when (e is OperationCanceledException or System.ComponentModel.Win32Exception or IOException)
        {
            if (e is not OperationCanceledException) Log.Write("keyframes", e);
        }
    }

    // For a window without mpv: m:ss in a box.
    private void CommitTime(TextBox box, bool isStart)
    {
        var same = box.Text == CutLogic.Format(isStart ? _start : _end); // not parsed back: it would round the end
        var ok = same || CutLogic.TryParse(box.Text, out _);
        if (!same && ok)
        {
            CutLogic.TryParse(box.Text, out var t);
            if (isStart) SetStart(t); else SetEnd(t);
        }
        UpdateTransport();
        Refresh();
        if (!ok) Say("Use m:ss or h:mm:ss, for example 1:05.");
    }

    // ---- transport ----------------------------------------------------------------------------------------------

    private void OnPosition(TimeSpan t)
    {
        _pos = t;
        if (!_paused && _end < _info.Duration && t >= _end + TimeSpan.FromMilliseconds(30)) _player?.SetPaused(true); // the kept part ended
        UpdateTransport();
    }

    private void OnPaused(bool paused)
    {
        _paused = paused;
        UpdateTransport();
    }

    private void UpdateTransport()
    {
        TimeText.Text = $"{CutLogic.Format(_pos)} / {CutLogic.Format(_info.Duration)}";
        PlayButton.Content = _paused ? "\uE768" : "\uE769";
        PlayButton.ToolTip = _paused ? "Play (Space)" : "Pause (Space)";
        System.Windows.Automation.AutomationProperties.SetName(PlayButton, _paused ? "Play" : "Pause");
        MuteButton.Content = _muted ? "\uE74F" : "\uE767";
        if (!StartBox.IsKeyboardFocused) StartBox.Text = CutLogic.Format(_start);
        if (!EndBox.IsKeyboardFocused) EndBox.Text = CutLogic.Format(_end);
        LayoutTimeline();
    }

    private void TogglePlay()
    {
        if (_player is null) return;
        if (_paused && _end < _info.Duration && _pos >= _end - TimeSpan.FromMilliseconds(50)) _player.Seek(_start, true);
        _player.SetPaused(!_paused);
    }

    private void ToggleMute()
    {
        _muted = !_muted;
        _player?.SetVolume(_muted ? 0 : (int)Volume.Value);
        UpdateTransport();
    }

    private void SeekTo(TimeSpan t)
    {
        if (_player is null) return;
        _pos = TimeSpan.FromSeconds(Math.Clamp(t.TotalSeconds, 0, Seconds));
        _player.Seek(_pos, true);
        UpdateTransport();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        var focus = Keyboard.FocusedElement;
        if (focus is TextBox) return;
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var handled = true;
        switch (e.Key)
        {
            case Key.Space when focus is not ButtonBase:
                TogglePlay();
                break;
            case Key.Left or Key.Right when focus is not (Thumb or Slider or ComboBox):
                if (_player is null) { handled = false; break; }
                if (shift) _player.Step(e.Key == Key.Left);
                else SeekTo(_pos + TimeSpan.FromSeconds(e.Key == Key.Left ? -5 : 5));
                break;
            case Key.I when _player is not null:
                SetStart(_pos);
                UpdateTransport();
                break;
            case Key.O when _player is not null:
                SetEnd(_pos);
                UpdateTransport();
                break;
            case Key.Home when focus is not Slider:
                SeekTo(_start);
                break;
            case Key.End when focus is not Slider:
                SeekTo(_end);
                break;
            case Key.C when _mode == OutputMode.Encode:
                EnterCrop(focus: true);
                break;
            case Key.M:
                ToggleMute();
                break;
            case Key.Enter when Keyboard.Modifiers.HasFlag(ModifierKeys.Control):
                Encode();
                break;
            case Key.Escape:
                if (_cropMode) ExitCrop(); else Close();
                break;
            default:
                handled = false;
                break;
        }
        e.Handled = handled;
    }

    // ---- chips --------------------------------------------------------------------------------------------------

    private bool Instant => _mode == OutputMode.InstantCut;

    private bool CropActive => _crop is { } c && !(c.X <= 0 && c.Y <= 0 && c.Width >= _info.Width && c.Height >= _info.Height);

    private int[] HeightChoices => [.. Heights.Where(h => _info.Height <= 0 || h < _info.Height)];

    private void ShowMenu(Button chip, ContextMenu menu)
    {
        menu.PlacementTarget = chip;
        menu.Placement = PlacementMode.Top;
        menu.Resources[SystemParameters.MenuPopupAnimationKey] = PopupAnimation.Fade;
        menu.Opened += (_, _) => { chip.Tag = "active"; };
        menu.Closed += (_, _) => UpdateChips();
        menu.IsOpen = true;
    }

    private MenuItem Option(string title, string? hint, bool selected, Action pick)
    {
        var text = new StackPanel { MaxWidth = 320 };
        text.Children.Add(new TextBlock { Text = title, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal });
        if (hint is not null)
        {
            var hintText = new TextBlock
            {
                Text = hint,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            };
            hintText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            text.Children.Add(hintText);
        }
        var check = new TextBlock
        {
            Text = selected ? "\uE73E" : "",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 14,
            Width = 24,
            VerticalAlignment = VerticalAlignment.Center,
        };
        check.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(check);
        row.Children.Add(text);
        var item = new MenuItem { Header = row };
        System.Windows.Automation.AutomationProperties.SetName(item, title);
        item.Click += (_, _) => pick();
        return item;
    }

    private ContextMenu FormatMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(Option("H.265 MP4", "Smallest file · plays on most devices from 2016 on", !Instant && _preset == Preset.Small,
            () => ChooseFormat(OutputMode.Encode, Preset.Small)));
        menu.Items.Add(Option("H.264 MP4", "Plays everywhere · about 40% larger", !Instant && _preset == Preset.Compatible,
            () => ChooseFormat(OutputMode.Encode, Preset.Compatible)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Option("Instant cut", "No re-encode, done in seconds · cuts at keyframes · crop and size turn off", Instant,
            () => ChooseFormat(OutputMode.InstantCut, _preset)));
        return menu;
    }

    private void ChooseFormat(OutputMode mode, Preset preset)
    {
        (_mode, _preset) = (mode, preset);
        if (Instant)
        {
            if (_cropMode) ExitCrop();
            _player?.SetCrop(null); // an instant cut doesn't crop: don't show it cropped
            KeyNote.Text = "Cuts at keyframes: the start moves back to the one before it.";
            _snapTimer.Stop();
            _snapTimer.Start();
        }
        else
        {
            _snap = null;
            _snapTimer.Stop();
            _snapCts?.Cancel();
            ApplyPreviewCrop();
        }
        KeyNote.Visibility = Instant ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
        LayoutTimeline();
    }

    private ContextMenu SizeMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(Option("Original", null, _height is null, () => { _height = null; Refresh(); }));
        foreach (var height in HeightChoices)
            menu.Items.Add(Option($"{height}p", null, _height == height, () => { _height = height; Refresh(); }));
        return menu;
    }

    private ContextMenu MaxMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(Option("No size limit", "Quality stays the same for the whole video", _megabytes is null, () => { _megabytes = null; Refresh(); }));
        foreach (var mb in Megabytes)
            menu.Items.Add(Option($"Max {mb} MB", null, _megabytes == mb, () => { _megabytes = mb; Refresh(); }));
        return menu;
    }

    private ContextMenu CropMenu()
    {
        var menu = new ContextMenu();
        foreach (var name in Aspects)
            menu.Items.Add(Option(name, name == "Free" ? "Drag the corners any way you like" : null, name == _aspectName && (_cropMode || CropActive),
                () => ChooseAspect(name)));
        if (CropActive)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Option("Remove crop", null, false, () =>
            {
                ResetCrop();
                if (_cropMode) ExitCrop();
            }));
        }
        return menu;
    }

    private void UpdateChips()
    {
        FormatText.Text = Instant ? "Instant cut" : _preset == Preset.Small ? "H.265 MP4" : "H.264 MP4";
        ResolutionText.Text = _height is { } h ? $"{h}p" : "Original";
        MaxText.Text = _megabytes is { } mb ? $"Max {mb} MB" : "No size limit";
        CropText.Text = CropActive ? "Crop " + CutLogic.CropName(_crop!) : "Crop";
        SizeChip.IsEnabled = !Instant && HeightChoices.Length > 0;
        MaxChip.IsEnabled = CropChip.IsEnabled = !Instant;
        FormatChip.Tag = SizeChip.Tag = MaxChip.Tag = null;
        CropChip.Tag = _cropMode || CropActive ? "active" : null;
        void Name(Button chip, string text) => System.Windows.Automation.AutomationProperties.SetName(chip, text);
        Name(FormatChip, "Format: " + FormatText.Text);
        Name(SizeChip, "Resolution: " + ResolutionText.Text);
        Name(MaxChip, "Size limit: " + MaxText.Text);
        Name(CropChip, CropText.Text);
    }

    // ---- estimate and encode ------------------------------------------------------------------------------------

    private EncodeRequest Request() => CutLogic.Request(FilePath,
        new CutChoice(_start, _end, _crop, _mode, _preset, _height, _megabytes), _info);

    private void Refresh()
    {
        var request = Request();
        var why = CutLogic.Validate(request, _info);
        EncodeButton.IsEnabled = why is null;
        Estimate.Inlines.Clear();
        if (why is not null)
        {
            var error = new System.Windows.Documents.Run(char.ToUpperInvariant(why[0]) + why[1..] + ".");
            error.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "SystemFillColorCriticalBrush");
            Estimate.Inlines.Add(error);
            Estimate.ToolTip = null;
        }
        else
        {
            // An instant cut really starts at the keyframe before the start.
            var (bytes, length, width, height) = CutLogic.Estimate(
                Instant ? request with { Start = StartShown > TimeSpan.Zero ? StartShown : null } : request, _info, _sourceBytes);
            Estimate.Inlines.Add(new System.Windows.Documents.Run(bytes > 0 ? "≈ " + SizeText.Of(bytes) : "—")
            {
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
            });
            var rest = (length > TimeSpan.Zero ? " · " + CutLogic.Format(length) : "") + (width > 0 && height > 0 ? $" · {width}×{height}" : "");
            var detail = new System.Windows.Documents.Run(rest);
            detail.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
            Estimate.Inlines.Add(detail);
            Estimate.ToolTip = "A rough size; a target size is exact, the rest depends on the picture.";
        }
        UpdateChips();
        LayoutTimeline(); // the handles and the keep text
    }

    private void Say(string text)
    {
        Estimate.Inlines.Clear();
        var error = new System.Windows.Documents.Run(text);
        error.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "SystemFillColorCriticalBrush");
        Estimate.Inlines.Add(error);
    }

    private void Encode()
    {
        var request = Request();
        if (CutLogic.Validate(request, _info) is { } why)
        {
            Say(char.ToUpperInvariant(why[0]) + why[1..] + ".");
            return;
        }
        if (_submit(request)) Close();
        else Say("QuickEncode is busy closing. Try again in a moment.");
    }

    // ---- crop ---------------------------------------------------------------------------------------------------

    private CropRect Full => new(0, 0, _info.Width & ~1, _info.Height & ~1);

    private double? AspectOf(string name) => name switch
    {
        "Original" => (double)_info.Width / _info.Height,
        "16:9" => 16 / 9.0,
        "9:16" => 9 / 16.0,
        "1:1" => 1,
        "4:5" => 4 / 5.0,
        "4:3" => 4 / 3.0,
        _ => null,
    };

    private void ChooseAspect(string name)
    {
        (_aspectName, _aspect) = (name, AspectOf(name));
        if (_cropMode)
        {
            _edit = CutLogic.FitAspect(_edit, _aspect, _info.Width, _info.Height);
            LayoutCrop();
        }
        else EnterCrop();
    }

    private async void EnterCrop(bool focus = false)
    {
        if (_cropMode || Instant || _info.Width < 2 || _info.Height < 2) return;
        _cropMode = true;
        _player?.SetPaused(true);
        _edit = _crop ?? Full;
        Host.Visibility = Visibility.Collapsed;
        foreach (UIElement part in new UIElement[] { StillBox, CropLayer, CropPill, CropButtons, CropBoxes }) part.Visibility = Visibility.Visible;
        CropPillText.Text = $"Crop · still frame at {CutLogic.Format(_player is null ? _start : _pos)} · drag the corners";
        SizeStill();
        UpdateChips();

        var at = _player is null ? _start : _pos;
        if (_stillImage is null || _stillAt != at)
        {
            Still.Source = null;
            _stillCts?.Cancel();
            _stillCts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            var picture = await Frame(at, StillWidth, _stillCts.Token);
            if (_closed.IsCancellationRequested || !_cropMode) return;
            if (picture is null)
            {
                ExitCrop();
                Say("Couldn't read a frame to crop on.");
                return;
            }
            (_stillImage, _stillAt) = (picture, at);
        }
        Still.Source = _stillImage;
        _edit = CutLogic.FitAspect(_edit, _aspect, _info.Width, _info.Height);
        LayoutCrop();
        if (focus) _handles[CropHandle.BottomRight].Focus(); // for the keyboard: arrows then move the corner
    }

    private void ExitCrop()
    {
        if (!_cropMode) return;
        _cropMode = false;
        _crop = _edit;
        foreach (UIElement part in new UIElement[] { CropLayer, CropPill, CropButtons, CropBoxes }) part.Visibility = Visibility.Collapsed;
        if (_player is not null)
        {
            StillBox.Visibility = Visibility.Collapsed;
            Host.Visibility = Visibility.Visible;
            ApplyPreviewCrop();
        }
        else _ = ShowStart();
        SizeStill();
        Refresh();
    }

    private void ResetCrop()
    {
        _crop = null;
        (_aspect, _aspectName) = (null, "Free");
        _edit = Full;
        if (_cropMode) LayoutCrop();
        else ApplyPreviewCrop();
        Refresh();
    }

    // mpv crops before it rotates, so a sideways picture would be cropped the wrong way in the preview.
    private void ApplyPreviewCrop() =>
        _player?.SetCrop(CropActive && !Instant && !_info.Sideways ? _crop : null);

    // The still frame fills the stage, as large as it goes, with room around it for the buttons while cropping.
    private void SizeStill()
    {
        double room = _cropMode ? 48 : 0;
        StillBox.Margin = new Thickness(0, room, 0, room);
        var (w, h) = (_info.Width, _info.Height);
        var (aw, ah) = (Stage.ActualWidth, Stage.ActualHeight - 2 * room);
        if (w <= 0 || h <= 0 || aw < 1 || ah < 1) return;
        var scale = Math.Min(aw / w, ah / h);
        StillBox.Width = Math.Floor(w * scale);
        StillBox.Height = Math.Floor(h * scale);
        LayoutCrop();
    }

    private void BuildCropHandles()
    {
        foreach (var handle in Enum.GetValues<CropHandle>())
        {
            var thumb = handle == CropHandle.Move ? CropBody : new Thumb { Style = (Style)FindResource("CropHandle") };
            thumb.Tag = handle;
            if (handle != CropHandle.Move)
            {
                thumb.Cursor = handle is CropHandle.Top or CropHandle.Bottom ? Cursors.SizeNS
                    : handle is CropHandle.Left or CropHandle.Right ? Cursors.SizeWE
                    : handle is CropHandle.TopLeft or CropHandle.BottomRight ? Cursors.SizeNWSE : Cursors.SizeNESW;
                System.Windows.Automation.AutomationProperties.SetName(thumb, "Crop " + Words(handle));
                System.Windows.Automation.AutomationProperties.SetHelpText(thumb, "Arrow keys move it, Shift for bigger steps");
                CropLayer.Children.Add(thumb);
            }
            _handles[handle] = thumb;
            thumb.PreviewMouseLeftButtonDown += (_, e) => (_dragFrom, _dragOrigin) = (_edit, e.GetPosition(StillBox));
            thumb.PreviewMouseMove += (_, e) =>
            {
                if (thumb.IsDragging) DragCrop(handle, e.GetPosition(StillBox));
            };
            thumb.KeyDown += (_, e) =>
            {
                var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 20 : 2;
                var (dx, dy) = e.Key switch
                {
                    Key.Left => (-step, 0), Key.Right => (step, 0), Key.Up => (0, -step), Key.Down => (0, step), _ => (0, 0),
                };
                if (dx == 0 && dy == 0) return;
                _edit = CutLogic.Drag(_edit, handle, dx, dy, _aspect, _info.Width, _info.Height);
                LayoutCrop();
                e.Handled = true;
            };
        }
    }

    private static string Words(CropHandle handle) => handle switch
    {
        CropHandle.TopLeft => "top left corner", CropHandle.TopRight => "top right corner",
        CropHandle.BottomLeft => "bottom left corner", CropHandle.BottomRight => "bottom right corner",
        CropHandle.Top => "top edge", CropHandle.Bottom => "bottom edge", CropHandle.Left => "left edge",
        _ => "right edge",
    };

    // From where the drag began, so the even-number rounding never eats a slow drag.
    private void DragCrop(CropHandle handle, Point now)
    {
        var dx = (int)Math.Round((now.X - _dragOrigin.X) * _info.Width / StillBox.Width);
        var dy = (int)Math.Round((now.Y - _dragOrigin.Y) * _info.Height / StillBox.Height);
        _edit = CutLogic.Drag(_dragFrom, handle, dx, dy, _aspect, _info.Width, _info.Height);
        LayoutCrop();
    }

    private void LayoutCrop()
    {
        if (!_cropMode || StillBox.Width < 1 || _info.Width <= 0) return;
        double sx = StillBox.Width / _info.Width, sy = StillBox.Height / _info.Height;
        var r = new Rect(_edit.X * sx, _edit.Y * sy, _edit.Width * sx, _edit.Height * sy);
        Dim.Data = new CombinedGeometry(GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(0, 0, StillBox.Width, StillBox.Height)), new RectangleGeometry(r));
        Canvas.SetLeft(CropBody, r.X);
        Canvas.SetTop(CropBody, r.Y);
        (CropBody.Width, CropBody.Height) = (r.Width, r.Height);
        void Line(System.Windows.Shapes.Line line, double x1, double y1, double x2, double y2) =>
            (line.X1, line.Y1, line.X2, line.Y2) = (x1, y1, x2, y2);
        Line(GridV1, r.X + r.Width / 3, r.Y, r.X + r.Width / 3, r.Bottom);
        Line(GridV2, r.X + r.Width * 2 / 3, r.Y, r.X + r.Width * 2 / 3, r.Bottom);
        Line(GridH1, r.X, r.Y + r.Height / 3, r.Right, r.Y + r.Height / 3);
        Line(GridH2, r.X, r.Y + r.Height * 2 / 3, r.Right, r.Y + r.Height * 2 / 3);
        foreach (var (handle, thumb) in _handles)
        {
            if (handle == CropHandle.Move) continue;
            var x = handle is CropHandle.TopLeft or CropHandle.Left or CropHandle.BottomLeft ? r.X
                : handle is CropHandle.TopRight or CropHandle.Right or CropHandle.BottomRight ? r.Right : r.X + r.Width / 2;
            var y = handle is CropHandle.TopLeft or CropHandle.Top or CropHandle.TopRight ? r.Y
                : handle is CropHandle.BottomLeft or CropHandle.Bottom or CropHandle.BottomRight ? r.Bottom : r.Y + r.Height / 2;
            Canvas.SetLeft(thumb, x - thumb.Width / 2);
            Canvas.SetTop(thumb, y - thumb.Height / 2);
        }
        foreach (var (box, value) in new[] { (CropX, _edit.X), (CropY, _edit.Y), (CropW, _edit.Width), (CropH, _edit.Height) })
            if (!box.IsKeyboardFocused) box.Text = value.ToString();
        _crop = _edit;
        UpdateChips();
        Refresh();
    }

    private void CommitCrop()
    {
        if (!_cropMode) return;
        if (int.TryParse(CropX.Text, out var x) && int.TryParse(CropY.Text, out var y)
            && int.TryParse(CropW.Text, out var w) && int.TryParse(CropH.Text, out var h))
        {
            (_aspect, _aspectName) = (null, "Free"); // typed numbers have no shape to keep
            _edit = CutLogic.FitAspect(new CropRect(x, y, w, h), null, _info.Width, _info.Height);
        }
        LayoutCrop();
    }
}
