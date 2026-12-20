# QuickEncode

Small Windows app that shrinks and converts videos with FFmpeg and NVIDIA NVENC, from the Explorer right-click menu or by drag and drop.

## Features

- Two presets: **Small (H.265)** and **Compatible (H.264)**, encoded on the GPU.
- Right-click videos in Explorer, or drop them on the window; they queue up and encode one at a time.
- Tray icon with queue progress; stealth mode, so Explorer encodes open no window at all.
- Start with Windows, optionally hidden in the tray.
- Light, dark or system theme.
- Updates itself from this repository's releases.
- Sources are never modified and existing files are never overwritten.

## Requirements

- Windows 10 or 11, 64-bit.
- An **NVIDIA GPU with NVENC**, with a current driver. There is no CPU fallback.
- The [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0): `winget install Microsoft.DotNet.DesktopRuntime.10`
- FFmpeg: `winget install Gyan.FFmpeg.Essentials`

## Install

1. Download `QuickEncode.exe` from the [latest release](https://github.com/Krab1/quickencode/releases/latest).
2. Put it in a folder you can write to (so it can update itself), for example `%LOCALAPPDATA%\Programs\QuickEncode`.
3. Run it. The exe is not code-signed, so Windows SmartScreen may warn: **More info**, then **Run anyway**. To check the download first, compare `Get-FileHash QuickEncode.exe` with `QuickEncode.exe.sha256` from the same release.
4. Optional: in Settings, add the right-click menu and turn on **Start with Windows**.

`ffmpeg.exe` and `ffprobe.exe` are looked for once, at startup: on PATH, then in the winget folders. Restart QuickEncode after installing FFmpeg.

To remove it: in Settings, click **Remove** next to **Right-click menu** and turn off **Start with Windows**, choose **Exit**, then delete the exe and `%AppData%\QuickEncode`.

## Updates

QuickEncode asks GitHub for a newer release once a day while it stays in the tray, or when its window is opened. A stealth encode that shows no window never checks. When there is one, it asks before installing, or installs without asking if **Install updates automatically** is on. It never installs while something is encoding.

**Check for updates** (tray menu) and **Check now** (Settings) check right away. **Check automatically** turns the daily check off.

The download is verified against the release's SHA-256 file, then the exe is replaced and QuickEncode restarts. The only network traffic is to GitHub for this; no token or account is used.

## Use

Drop videos on the window (the preset picker applies), or right-click videos in Explorer and choose an encode entry. Encoding starts by itself, one file at a time. Only one QuickEncode runs; later launches hand their files to it.

**Cancel** stops the current file and clears the queue.

## Window and tray icon

Closing the window only hides it: QuickEncode stays by the clock and keeps encoding. The tray icon shows the queue's progress as a pie (a red dot means a file failed or was skipped); hover it for the current file. Double-click it to open the window, or right-click for **Open**, **Settings…**, **Check for updates** and **Exit**. Exit during an encode asks first, then deletes the partial file.

- Started without files (by hand, or at sign-in): runs until **Exit**.
- Started with files (right-click in Explorer): exits by itself a few seconds after the queue ends and its windows are closed (about 20 seconds when it showed a notification). A sign-in launch while it runs makes it stay.

While the window is not visible, a notification reports each failed file and the end of the queue.

## Settings

Open with the gear button or from the tray icon. Changes apply at once and are stored in `%AppData%\QuickEncode\settings.json`.

| Setting | Effect |
|---|---|
| Start with Windows | Runs at sign-in (per-user `Run` registry entry). Turn it off before deleting the app. |
| Start hidden in tray | At sign-in, no window: only the tray icon. |
| Stealth mode | Encodes started from Explorer open no window and no taskbar button; progress is on the tray icon. Starting QuickEncode by hand still shows the window. |
| Theme | System, Light or Dark. |
| Right-click menu | Add or remove the Explorer entries. |
| Check automatically | Looks for a new release once a day (on by default). |
| Install updates automatically | Installs a found update without asking, once nothing is encoding and no QuickEncode window is on screen. |

## Right-click menu

Click **Add** / **Remove** next to **Right-click menu** in Settings. The entries are per user (`HKCU`), no admin needed, for: mp4 mkv mov avi webm m4v wmv m2ts mts flv mpg mpeg. `.ts` is left out so TypeScript files stay uncluttered; drag `.ts` videos onto the window instead. On Windows 11 they are under **Show more options** (Shift+F10).

The entries point to the exe that added them: if you move it, click Remove, then Add. Remove them before deleting the app.

## Presets

Output goes next to the source as `name_small.mp4` or `name_compat.mp4`, then `name_small (2).mp4` and so on. Existing files are never overwritten and the source is only read.

| | Small (H.265) | Compatible (H.264) |
|---|---|---|
| Video | HEVC NVENC, CQ 28; 10-bit stays 10-bit, HDR stays HDR | H.264 NVENC, CQ 23, 8-bit, at most 3840 on the long side; HDR is tone-mapped to SDR |
| Audio | every track; AAC, MP3, AC-3, E-AC-3, Opus, ALAC are copied, others become AAC | every track, AAC 192k stereo |

Both keep metadata and chapters, and crop odd dimensions by one pixel.

## What gets dropped

- Subtitles, data streams and attachments (fonts, cover art).
- Every video stream except the first real one.
- Compatible only: surround channels (downmixed to stereo), HDR, resolution above 4K.

Files with no video, and dropped folders, show as **Skipped**. Failed files show the ffmpeg error on the row (hover for all of it); the partial output is deleted.

Ending the app from Task Manager also stops ffmpeg, but leaves the partial file behind.

## Build

Needs the .NET 10 SDK.

```powershell
dotnet test -c Release
.\installer\release.ps1 -Version 1.0.0
```

The app is `dist\QuickEncode.exe`. Add `-Publish` to create the GitHub release (needs the GitHub CLI).

## License

[MIT](LICENSE)
