# QuickEncode

Small Windows app that shrinks and converts videos with FFmpeg and NVIDIA NVENC, from the Explorer right-click menu or by drag and drop.

## Features

- Two presets: **Small (H.265)** and **Compatible (H.264)**, encoded on the GPU.
- Cut and crop one part of a video, with optional mpv playback and an instant, keyframe-aligned cut.
- Right-click videos in Explorer (one **QuickEncode** submenu with the presets), drop them on the window or add them with **+**; they queue up and encode one at a time.
- A compact queue window: a thumbnail, sizes before and after, progress and time left for every file; retry, remove, show in folder from the row.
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

`ffmpeg.exe` and `ffprobe.exe` are looked for when needed: on PATH, then in the winget folders. No restart is needed after installing FFmpeg.

To remove it: in Settings, click **Remove** next to **Right-click menu** and turn off **Start with Windows**, choose **Exit**, then delete the exe, `%AppData%\QuickEncode` and `%LocalAppData%\QuickEncode`.

## Updates

QuickEncode asks GitHub for a newer release once a day while it stays in the tray, or when its window is opened. A stealth encode that shows no window never checks. When there is one, it asks before installing, or installs without asking if **Install updates automatically** is on. It never installs while something is encoding.

**Check for updates** (tray menu) and **Check now** (Settings) check right away. **Check automatically** turns the daily check off.

The download is verified against the release's SHA-256 file, then the exe is replaced and QuickEncode restarts. Update checks and downloads contact GitHub without a token or account. Installing or updating components uses winget and its configured source.

## Use

Drop videos on the window or add them with **+** (the preset chip in the bottom bar applies and is remembered), or right-click videos in Explorer and choose **QuickEncode** and a preset. Encoding starts by itself, one file at a time. Only one QuickEncode runs; later launches of the same exe hand their files to it.

Each row shows a thumbnail (one frame, made when the window is open), the size before and after, and its state. Point at a row (or select it) for its buttons: cancel or remove, show in folder, try again, and **…** for the same menu as a right-click (also **Open output**). **Delete** cancels or removes the selected row. The bottom bar has **+**, **Clear finished**, the time left for the whole queue, the preset chip, **Stop all** (stops the current file and clears the queue) and Settings.

If FFmpeg is missing the window says so, with a button to **Components**.

## Cut & encode

To keep only part of one video, click the scissors in the bottom bar (or on a waiting row), right-click a video in Explorer and choose **QuickEncode**, **Cut & encode…**, or drop a single video and pick **Cut & encode…**. A window opens with the video, a film strip, and format, resolution and size choices.

- **Trim:** drag the two handles on the film strip, or set the start and end with **I** and **O** at the playhead. Without mpv you type the times instead.
- **Crop:** the **Crop** chip (or **C**) shows a still frame to drag the corners on, with presets for 16:9, 9:16, 1:1, 4:5 and 4:3. **Done** returns to the preview, which shows the crop.
- **Format:** H.265 or H.264, a resolution cap, and a size limit (8 to 500 MB) that the encode is aimed at. **Instant cut** copies the video without re-encoding: it is done in seconds, but it starts at the nearest keyframe before your start, and crop and size are off.
- The line by the **Encode** button shows the rough size, length and dimensions of the result. **Encode** adds the file to the queue; the row shows the cut and crop. The output is named like any other (`name_small.mp4`, or `name_cut.mp4` for an instant cut).

Playback needs mpv (**Install mpv for preview** in the window, or Settings > Components). Without it you can enter start and end times and crop using a still frame. For rotated videos, the playback preview does not show the crop.

Keys: **Space** play and pause, **Left** and **Right** 5 seconds (with **Shift** one frame), **I** and **O** start and end, **Home** and **End** jump to them, **M** mute, **C** crop, **Ctrl+Enter** encode, **Esc** closes (or leaves crop mode).

## Window and tray icon

Closing the window leaves QuickEncode by the clock, still encoding. The tray icon shows the queue's progress as a pie (a red dot means a file failed or was skipped); hover it for the current file. Double-click it to open the window, or right-click for **Open**, **Settings…**, **Check for updates** and **Exit**. Exit during an encode asks first, then deletes the partial file.

- Started without files (by hand, or at sign-in): runs until **Exit**.
- Started with files (right-click in Explorer): exits by itself a few seconds after the queue ends and its windows are closed (about 20 seconds when it showed a notification). A sign-in launch while it runs makes it stay.

While the window is not visible, a notification reports each failed file and the end of the queue.

## Settings

Open with the gear button or from the tray icon; pages on the left: General, Appearance, Explorer, Components, Updates, About. Changes apply at once and are stored in `%AppData%\QuickEncode\settings.json`.

| Setting | Effect |
|---|---|
| Start with Windows | Runs at sign-in (per-user `Run` registry entry). Turn it off before deleting the app. |
| Start hidden in tray | At sign-in, no window: only the tray icon. |
| Stealth mode | Encodes started from Explorer open no window and no taskbar button; progress is on the tray icon. Starting QuickEncode by hand still shows the window. |
| Theme | System, Light or Dark. |
| When one video is dropped | Ask (a small menu: **Encode now**, **Cut & encode…**, **Always do this for single files**), always encode, or always open the cut window. Several files, or a folder, are always queued. |
| Right-click menu | Add or remove the Explorer submenu. |
| Components | FFmpeg and mpv: the installed version, **Install** or **Update** (winget, in a console window; not while encoding), and **Use my own copies** to point to your own `ffmpeg.exe` (with `ffprobe.exe` beside it) and `mpv.exe`. |
| Check automatically | Looks for a new release once a day (on by default). |
| Install updates automatically | Installs a found update without asking, once nothing is encoding and no QuickEncode window is on screen. |

## Right-click menu

Click **Add** / **Remove** next to **Right-click menu** in Settings. One **QuickEncode** submenu with **Small (H.265)**, **Compatible (H.264)** and **Cut & encode…** appears on: mp4 mkv mov avi webm m4v wmv m2ts mts flv mpg mpeg. The entries are per user (`HKCU`), no admin needed. At startup QuickEncode refreshes an installed menu when needed, including replacing the two flat entries of version 1.0. `.ts` is left out so TypeScript files stay uncluttered; drag `.ts` videos onto the window instead. On Windows 11 they are under **Show more options** (Shift+F10).

The entries point to the exe that added them: if you move it, click Remove, then Add. Remove them before deleting the app.

## Presets

Output goes next to the source as `name_small.mp4` or `name_compat.mp4`, then `name_small (2).mp4` and so on. Existing files are never overwritten and the source is only read.

| | Small (H.265) | Compatible (H.264) |
|---|---|---|
| Video | HEVC NVENC, CQ 28; 10-bit stays 10-bit, HDR stays HDR | H.264 NVENC, CQ 23, 8-bit, at most 3840 on the long side; HDR is tone-mapped to SDR |
| Audio | every track; AAC, MP3, AC-3, E-AC-3, Opus, ALAC are copied, others become AAC | every track, AAC 192k stereo |

Both keep metadata and chapters, and crop odd dimensions by one pixel. The GPU decodes too when it can.

An encode is written to a temporary `qe-….tmp.mp4` next to the source and gets its name when it is complete.

Only local video files are read (MP4/MOV, MKV/WebM, AVI, WMV, TS, FLV, MPEG); playlists are refused, whatever their extension.

## What gets dropped

- Subtitles, data streams and attachments (fonts, cover art).
- Every video stream except the first real one.
- Compatible only: surround channels (downmixed to stereo), HDR, resolution above 4K.

Files with no video, and dropped folders, show as **Skipped**. Failed files show the ffmpeg error on the row (hover for all of it); the partial output is deleted.

Ending the app from Task Manager also stops ffmpeg, but leaves the temporary file behind.

Problems that are not shown on screen are noted in `%LocalAppData%\QuickEncode\log.txt` (at most about 512 KB with its one older copy).

## Build

Needs the .NET 10 SDK.

```powershell
dotnet test -c Release
.\installer\release.ps1 -Version 1.1.0
```

To try a build without touching your own copy, set `QUICKENCODE_PROFILE=<name>`: it gets its own settings, log and single-instance names, and writes nothing to the registry and checks for no updates.

The script writes `dist\QuickEncode.exe` and its SHA-256 file, or uses `dist-new` if the existing executable is in use. Add `-Publish` to create the GitHub release (needs the GitHub CLI and a clean, pushed checkout).

## License

[MIT](LICENSE)
