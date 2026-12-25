<div align="center">

<img src="docs/readme/icon.png" alt="Luma" width="72">

# Luma

**A local-first screen recorder for Windows, with capture through libobs.**

[English](README.md) · [简体中文](README.zh-CN.md)

![Windows](https://img.shields.io/badge/Windows-10%201809%2B-0078D6?style=flat-square)
[![Version](https://img.shields.io/github/v/release/flydmonkey/luma?style=flat-square)](https://github.com/flydmonkey/luma/releases)
![Architecture](https://img.shields.io/badge/x64-unpackaged-555?style=flat-square)
![.NET](https://img.shields.io/badge/.NET-8-512BD4?style=flat-square)

[Repository](https://github.com/flydmonkey/luma) · [AI Skill](.cursor/skills/luma-control/SKILL.md) · [OpenAPI](docs/openapi/openapi.json)

<img src="docs/readme/record-display-en.png" alt="Luma recording a display" width="504">

</div>

Luma records a display, a region, a window, or audio only, and it can take an annotated screenshot. There is no account. System audio and the microphone are controlled separately. Files stay in a folder you choose. Finishing work in the library runs on this PC.

Use Luma on the Windows desktop, open the same three pages from another device on your LAN, or let a compatible AI client call the published local API through the bundled `luma-control` skill.

Live capture and hardware encoding go through open-source [libobs](https://github.com/obsproject/obs-studio). Library tools such as trim and compress use FFmpeg when `ffmpeg.exe` is beside the app or on `PATH`.

## Why Luma

- **Local first** — no sign-in, and no upload of finished media during normal use.
- **Capture that matches the desktop** — display, region, window, audio only, plus a still screenshot with local text recognition.
- **A recording desk** — system audio, microphone, camera overlay, text / image / timestamp watermarks, pause, and segmentation.
- **A local library** — preview, rename, delete, repair, compress, trim, merge, burn captions, and mix background music.
- **LAN remote control** — start, pause, or stop the session already armed on the desktop, change a few settings, and list recordings.
- **An inspectable control surface** — the skill and OpenAPI describe only the routes this build actually serves.
- **Five interface languages** — English, Simplified Chinese, Traditional Chinese, Japanese, and Korean, or follow Windows.

## What you can capture

| Mode | What it records | Good for |
| --- | --- | --- |
| Display | One monitor | Presentations, classes, and full-desktop work |
| Region | A rectangle you select | One part of an application |
| Window | One selected window | Tutorials and focused app demos |
| Audio | System audio, microphone, or both, saved as `.m4a` | Meetings, narration, and audio notes |
| Screenshot | A still PNG, with optional local OCR | A frame you want to keep or copy |

<div align="center">
<img src="docs/readme/record-region-en.png" alt="Luma region capture mode" width="32%">
<img src="docs/readme/record-window-en.png" alt="Luma window capture mode" width="32%">
</div>

Quality presets run from 720p to 4K. The default frame rate is 30 fps, and hardware encoding is preferred. Video containers are `.mp4`, `.mkv`, `.mov`, and `.flv`. This build does not start game capture.

## Test recordings and device preview

- **5s test** captures a short sample with the current settings. It stops automatically after five seconds of recording time. Review it, then save it to the library or discard it. Luma stages samples in `.luma/trials` under the recording folder. An unexpected exit may leave a sample there.
- Use the camera button to open **Device preview**. Start the microphone meter, headphone monitoring, or camera preview individually. Monitoring starts off and uses the default Windows output. Connect headphones first. The preview saves no media and releases the devices when you close it or start recording.
- The home screen and recording toolbar estimate time left using available space, a safety reserve, temporary remux storage, and the observed bitrate. The estimate can change with the scene.
- Add a bookmark from the toolbar during recording or while paused. In playback, open **Bookmarks** to jump, label, add, or remove markers. Each segment has its own time offsets.

## AI skill and open API

The repository includes a [`luma-control`](.cursor/skills/luma-control/SKILL.md) skill. It talks to a running Luma instance through the LAN API. It does not click the WinUI window or invent routes from older Luma builds.

A remote recording uses the same API as the page:

1. Probe `GET /api/v1`. The factory address is `http://127.0.0.1:12345`.
2. If the port refuses the connection, LAN access is off. Stop and ask for it to be enabled.
3. Read `GET /api/v1/session`. List displays, windows, cameras, or microphones when a choice is needed.
4. `PUT /api/v1/target`, then `POST /api/v1/session/start`. Region and window need a chosen target. Game capture is rejected.
5. Pause or stop, then read the session again.

The API can also patch settings, list and rename recordings, delete one item after `confirm=true`, and queue compress, trim, or repair jobs. Merge, captions, and music stay on the desktop.

- [Skill](.cursor/skills/luma-control/SKILL.md)
- [Control reference](.cursor/skills/luma-control/reference.md)
- [OpenAPI](docs/openapi/openapi.json)

## Library

Use **My Videos** to search by filename, filter by date, and sort by date, name, or size. Preview a recording to copy its path, show it in Explorer, trim it, or compress it. If Luma flags an interrupted recording, select **More** and then **Repair** to save a separate copy.

The desktop library shows 50 files per page and keeps selections across pages. Search and sorting cover the whole folder. The web panel shows 40 files per page and opens a new recording by its file ID.

- **Organize** favorites, categories, and tags for one or several recordings. Search looks at names, categories, and tags. Luma keeps this information and bookmarks under `.luma` in the recording folder.
- **Batch** creates compressed copies, copies original files to a folder you choose, or renames them using a prefix and numbering. Review the proposed names before confirming. Conflicts are skipped or resolved with a unique name.
- **Library storage** breaks down file sizes by format and shows free space. While idle, the library checks same-size candidates for identical content. Use **Duplicates** to review groups. Luma never automatically deletes copies.
- **Trim** provides draggable handles, millisecond inputs, looping playback, and bookmark navigation. Video timelines show thumbnails. FFmpeg re-encodes the selected range into a new file, preserving multiple audio tracks and adjusting bookmarks in the clip to the new start time.

Use the job center to view progress, cancel a job, locate its file, or retry a failed job. Luma keeps the last 100 finished jobs in `settings.jobs.json` beside the settings file. This includes local paths, subtitle text, and other parameters needed for retries. Jobs interrupted by an exit require a manual retry. A LAN manager can retry jobs submitted over LAN if the source is still in the current folder.

File details include resolution, frame rate, codecs, and audio tracks. Deleting a regular file on a local fixed drive sends it to the Windows Recycle Bin. The operation fails if recycling is unavailable. Removing a missing file clears its library entry.

Desktop and LAN edits share a queue with one worker and space for 32 unfinished jobs. The web panel supports compression, trimming, and repair. Only the desktop compression dialog offers explicit replacement of the original. Luma stops the job if the original changes or another file takes its place while the job is queued.

Settings shows whether FFmpeg is available. Without it, Luma uses Windows to check tracks and duration. Files that cannot be verified remain available for review. If FFmpeg is missing or MOV conversion fails, Luma keeps the `.mov.partial.mkv` file. Select **More** and then **Retry MOV export** in the library to create a MOV copy while keeping the source.

## Settings and LAN

<div align="center">
<img src="docs/readme/settings-lan-en.png" alt="Luma settings and LAN access" width="584">
</div>

Settings cover theme, language, save folder, quality, container, audio devices, camera and watermark overlays, hotkeys, segmentation, tray behavior, and LAN access. Named presets save quality, frame rate, encoding, format, volume, noise suppression, and cursor preferences. Applying one preserves the capture target and device switches.

Turn on **LAN access** to open Luma from a browser on the same network. The browser is a remote panel. Capture and encoding still run on the Windows PC. Set an access key when the network is not fully trusted. The web page cannot turn LAN off or change the listen port.

The factory address is `http://127.0.0.1:12345`. The settings page shows the address other devices should use. The key header is `X-Record-Key` or `Authorization: Bearer`.

Choose the maximum access level for LAN clients on the PC. View allows status and playback. Control adds recording controls for the selected target. Manage, the compatibility default, adds target selection, screenshots, and job management. The QR code is generated locally and contains only the server address. The web panel receives status and alerts through server-sent events. Luma keeps the last 100 activity entries in memory until exit.

### Browser approval and primary display preview

Use a trusted network. LAN uses HTTP. Set a key and enable **Approve each browser** to require local approval. Match the six-digit code in **Device manager** and grant a role. Pending sessions expire in five minutes and signed-in sessions expire after twelve idle hours. Revoke individual browser sessions or change the key to invalidate all of them. Restarting LAN or changing approval mode also signs everyone out. Key headers work only with approval disabled. In that mode, anyone holding the key can sign in again. Anonymous clients have no individual session.

Preview requires a key, Manage access, desktop opt-in and a click on the phone. It shows the entire primary display, including notifications, regardless of the capture target. The limit is 800 × 450 and two frames per second across clients. Leaving the page stops preview. Manage retains its separate screenshot feature.

**Settings → About** offers manual GitHub release checks. Automatic checks are off by default and run at most once per day when enabled. Downloads remain manual. See [release validation](docs/RELEASE-CHECKS.md).

## Quick start

1. Build or unpack the x64 app and run `Luma.exe`.
2. Choose a capture mode, confirm system audio and the microphone, then select **Start**.
3. Screenshots use `Ctrl+Shift+S` by default.

The default folder is `Videos\Recordings`.

**Preflight** checks folder access, disk space, target availability, device permissions and encoder initialization without starting capture. The same checks run before recording. A device can still fail to open later. Luma warns once per take for about eight seconds of black video, six seconds of sustained frame drops, or twenty seconds without audio on enabled inputs. Large overlays can mask a black source in the final image.

### System requirements

- 64-bit Windows 10 version 1809 or later
- x64
- Windows permission for screen, microphone, or camera capture when you use those features
- Recording works offline. LAN control and optional release checks use the network.

## Hotkeys, tray, and automation

| Action | Default |
| --- | --- |
| Start recording | `Ctrl+Alt+R` |
| Pause or resume | `Ctrl+Alt+Shift+P` |
| Stop recording | `Ctrl+Alt+S` |
| Screenshot | `Ctrl+Shift+S` |

Closing the main window sends Luma to the tray by default. It can launch to the tray at sign-in. Silent mode keeps a LAN-started session from pulling the window forward.

Exiting from the tray saves the recording and waits for accepted jobs. If the host is stuck for more than 120 seconds during startup or stop, the desktop offers to keep waiting or end the host after confirmation. Forced termination leaves the original file in place, but it may be unplayable. Exit Luma before upgrading.

Audio-only recordings write AAC directly to M4A. With segmentation enabled, MP4, MKV, FLV, MOV, and M4A recordings can switch files while encoding continues. Video segments switch at keyframes and can run slightly past their time or size threshold. Luma writes each MOV segment to MKV first and remuxes it in the background. Paused time is excluded. Microphone mute lasts across segments and resets for the next recording.

If a new global shortcut is already in use or duplicates another command, Luma reports the conflict and keeps the previous bindings.

## Build from source

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), then run:

```powershell
dotnet build src/Luma.App/Luma.App.csproj -c Debug -p:Platform=x64
dotnet test Luma.sln -c Debug -p:Platform=x64
```

The unpackaged executable is:

`src\Luma.App\bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64\Luma.exe`

### GitHub release

Pushes to the main branch and pull requests run a Windows build, native health checks and managed tests without real capture. With OBS dependencies in place, run `./tools/build-obs-host.ps1 -RunTests` followed by `./tools/test-headless.ps1 -Synthetic` locally. The latter needs FFmpeg and uses synthetic video and silence to test preflight, segmentation in all five formats, MOV remux, and interrupted-file recovery.

Set `<Version>` in `Directory.Build.props` to the version you want to publish, then push a matching `vX.Y.Z` tag. The release workflow attaches both the zip and the exe installer to a draft GitHub Release.

## Documentation

- [Privacy policy](docs/legal/en/privacy.html)
- [Terms of use](docs/legal/en/terms.html)
- [OpenAPI](docs/openapi/openapi.json)
- [Repository](https://github.com/flydmonkey/luma)

Luma is developed by [flydmonkey](https://github.com/flydmonkey). The license is GPL-2.0-or-later because the app links libobs. See `LICENSE`.
