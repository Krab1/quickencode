namespace QuickEncode;

/// <summary>The cut window's picture and sound. The events come on the UI thread.</summary>
internal interface IVideoPlayer : IDisposable
{
    event Action<TimeSpan>? PositionChanged;
    event Action<bool>? PausedChanged;
    /// <summary>The player is gone (crashed or closed): carries a short text for the user.</summary>
    event Action<string>? Failed;

    /// <summary>Plays into the window <paramref name="wid"/>, paused. Throws when it can't; the player is then unusable.</summary>
    Task OpenAsync(nint wid, string file, string lavfFormat, CancellationToken cancel);

    void SetPaused(bool paused);
    void Seek(TimeSpan t, bool exact);
    void Step(bool back);
    void SetVolume(int percent0to100);
    /// <summary>Null: the whole picture.</summary>
    void SetCrop(CropRect? crop);
}
