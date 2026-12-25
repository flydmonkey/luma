# Luma `/api/v1` verbs

Open this file before sending any JSON body. The browser uses the same routes. Default `{base}`: `http://127.0.0.1:12345`.

Every JSON response is `{ "ok": true, "data": {}, "error": null }`. Failure sets `ok` to false, `data` to null, and `error` to a string. Unknown API routes under Manage, missing files on `/media` and `/poster`, and missing jobs are HTTP 404. The API returns 400 for invalid requests, 401 for failed authentication, 403 for restricted operations, 409 for a file in use and 429 for a full job queue or too many event streams.

| Method | Path | Body / result |
|--------|------|----------------|
| GET | `/` | LAN shell. A stored access key shows the unlock form first. |
| POST | `/unlock` | Form field `access_key`. Only when the request is still locked. With per-browser approval enabled, key headers alone are disabled. Wait for local approval of the browser code. Success is HTTP 302 and a `luma_lan` cookie. |
| GET | `/api/v1` | `{name:"luma", control, access, preview, theme, resolvedLanguage}` |
| GET | `/api/v1/preview` | One no-store JPEG of the entire primary screen. Requires Manage, desktop opt-in and a key. Maximum two frames per second. |
| GET | `/api/v1/events` | Live session events over SSE. |
| GET | `/api/v1/session` | `data` is `{session, target}` |
| POST | `/api/v1/session/start` | Optional `{"mode":"..."}` guard only. `data` is the session snapshot. |
| POST | `/api/v1/session/pause` | Toggles pause when recording or paused. Idle stays idle. `data` is the session snapshot. |
| POST | `/api/v1/session/stop` | Send the optional `{"recordingId":"..."}` guard. Returns the session snapshot immediately. |
| GET | `/api/v1/targets` | Query `kind`. Same list as the path below. |
| GET | `/api/v1/targets/{kind}` | `{id, title, detail, preview, previewMissing}`. `kind` is `displays`, `windows`, `games`, `cameras`, `microphones`, or `mics`. |
| GET | `/api/v1/screenshot` | Host still. Optional `windowIndex` selects one window by list index. |
| POST | `/api/v1/screenshot/ocr` | `{"png":"<base64>"}`. `data` is `{text}`. |
| PUT | `/api/v1/target` | See below. `data` is the target summary. |
| GET | `/api/v1/settings` | Full settings. `lan.accessKey` is `""` or `***`. |
| PATCH | `/api/v1/settings` | Partial settings. `POST` is the same. |
| POST | `/api/v1/settings/reset` | Factory settings, keeping the current LAN object and save folder. |
| GET | `/api/v1/library` | `{id, name, length, duration, date, isAudio, missing}` |
| GET | `/api/v1/library?page=1&pageSize=40` | `{items, total, page, pageSize}` |
| GET | `/api/v1/library/{id}` | One recording. Use `lastSaved.id` from the matching session. |
| PATCH | `/api/v1/library/{id}` | `{"name":"..."}` |
| DELETE | `/api/v1/library/{id}?confirm=true` | Moves the file to the Windows Recycle Bin or forgets a missing entry. `data` is `{deleted}`. |
| POST | `/api/v1/library/{id}/compress` | `{jobId}` |
| POST | `/api/v1/library/{id}/trim` | `startSeconds`, `endSeconds`. `{jobId}` |
| POST | `/api/v1/library/{id}/repair` | `{jobId}` |
| GET | `/api/v1/jobs` | Active jobs and up to 100 recent results. Each entry includes `id, kind, status, fileName, progress, remainingSeconds, canRetry`. |
| GET | `/api/v1/jobs/{jobId}` | `{id, kind, status, result, error, progress, remainingSeconds, canRetry}` |
| POST | `/api/v1/jobs/{jobId}/retry` | Resubmit an eligible LAN job with its original parameters. Returns a new `{jobId}`. |
| GET | `/api/v1/activity` | Up to 100 recent LAN operations, newest first, with `at, client, action, status`. |
| DELETE | `/api/v1/jobs/{jobId}` | Requests cancellation and returns the current job. |
| GET | `/media/{id}` | File bytes. Also HEAD. One `Range: bytes=a-b` header returns 206 with `Content-Range`; out of range is 416. |
| GET | `/poster/{id}` | Poster JPEG when one exists. |
| GET | `/openapi.json` | This API. Query `lang` selects the overlay. Also at `/skill/openapi.json`. |
| GET | `/api/docs` | RapiDoc page. |
| GET | `/skill` | This skill, as HTML. |
| GET | `/skill/reference.md` | This file. |

## Auth

Read `data.access` from the probe before choosing commands. The desktop controls one level for all clients. HTTP 403 means the selected level does not allow that operation.

- `View` can inspect the current session, subscribe to events and play saved media. The probe reports `control: false`.
- `Control` adds start, pause and stop for the current desktop selection. Skip target selection in this mode.
- `Manage` adds targets, screenshots, settings, media changes, job management and the activity log. This is the compatibility default.

The desktop QR code contains the address only. Enter the access key separately. Rotating the key invalidates existing browser cookies. The in-memory activity log omits credentials, file names and request bodies.

`GET /events` uses `text/event-stream`. Each `session` event contains the full `GET /session` JSON response. An `access` event closes the stream after an authorization change. Probe again before reconnecting. Poll `GET /session` if streaming is unavailable.

If `lan.accessKey` is set: `X-Record-Key`, `Authorization: Bearer`, or the `luma_lan` cookie from `POST /unlock`. A missing or wrong key is HTTP 401 and `需要访问密钥。` Docs, `/openapi.json`, and `/skill` are served before that check. Never print the key.

## `GET /session`

`data.session`:

- `state`: `idle`, `recording`, `paused`, or `stopping`. Countdown is reported as `recording`.
- `elapsed`: `hh:mm:ss`
- `recordingId` identifies the current recording across file rotations. A new recording clears the previous result.
- `saveState` is null until completion, then `verified`, `unverified`, `movFallback` or `failed`.
- `lastSaved` is null before completion and after failure. A retained file has `{id, name, verified, warning}`. Check `verified` even for `movFallback`, which means at least one MKV segment was kept after MOV export failed.
- `encoderName`, `actualWidth`, `actualHeight`, `stopForced`
- `usedHardware` indicates whether the video encoder uses hardware. `effectiveFps` is the effective frame rate and `skippedFrames` counts skipped frames.
- `sizeBytes` is the size of the current output file in bytes.
- `blackScreen`, `sustainedFrameDrops`, and `audioSilent` are boolean warnings for a persistently black image, frame loss and silence.

`data.target` contains only `mode` for View and Control. Manage also receives the selection details.

- `mode`: `fullscreen`, `region`, `window`, or `audio`
- `monitorIndex`
- `region`: `{x, y, width, height}` or null
- `windowId`, `windowTitle`

`POST /session/start`, `/pause`, and `/stop` put that session object directly in `data`. They do not wrap `target`.

Send the latest active `recordingId` with stop. A mismatch returns HTTP 400 and leaves the new recording untouched. Check the returned snapshot first, then use `GET /events` or `GET /session` for the same id until `saveState` is set. A changed id means a different recording. Use `GET /library/{id}` or `/media/{id}` with `lastSaved.id` to open the actual file. Avoid polling the full library.

## `PUT /target`

```json
{"mode":"fullscreen","displayId":"0"}
{"mode":"audio"}
{"mode":"window","windowId":"<id>","windowTitle":"Notes"}
{"mode":"region","displayId":"0","region":{"x":0,"y":0,"width":800,"height":600}}
```

`mode`: `fullscreen`, `region`, `window`, or `audio`. `game` and `3` return `游戏录制已关闭。` Region width and height must both be greater than 0. A window target needs `windowId` from `GET /targets/windows`. Otherwise start returns `请先选择录制目标。`

`displayId` sets `monitorIndex`.

## Targets

`preview` is a `data:image/jpeg;base64,...` string or null; `previewMissing` is true when it is null. A library item with `missing: true` was moved or deleted outside Luma: `length` is 0, `duration` is empty, `date` is null, and `/media` is 404. Games are always an empty array. Any other `kind` lists displays. `windowIndex` on the still is the index in that windows array, not `id`.

## Screenshot

`GET /screenshot` returns `data` with `originX`, `originY`, `width`, `height`, `png`, `monitors`, and `windows`. `png` is raw base64, not a data URL. `windowIndex` returns that window's pixels in the same shape. A bad index is HTTP 400 and `没有可截取的窗口。`

`POST /screenshot/ocr` reads `png`. An empty image is HTTP 400 and `空图片。` Success is `{text}`, and `text` may be null.

## Settings

Readable fields: `saveFolder`, `lastMode`, `monitorIndex`, `quality`, `recordingFormat`, `displayCapture`, `audio`, `overlay`, `hotkeys`, `automation`, `closeToTray`, `launchToTray`, `hideTrayIcon`, `showRecordingBar`, `silentMode`, `theme`, `uiLanguage`, `lan`, `resolvedLanguage`.

`theme` is `Light` or `Dark`. `lastMode` is `Display`, `Region`, `Window`, `Game`, or `AudioOnly`. `quality.level` is `Sd`, `Hd`, `ExtraHd`, or `FourK`. `recordingFormat` is `mp4`, `mkv`, `mov`, or `flv`. `displayCapture` is `Auto`, `Dxgi`, `Wgc`, or `Gdi`; `Gdi` records fullscreen and region without a GPU, before Windows 10 1903, and over Remote Desktop.

Writable fields: `theme`, `saveFolder`, `showRecordingBar`, `silentMode`, `closeToTray`, `launchToTray`, `hideTrayIcon`, `monitorIndex`, `lastMode`, `quality`, `audio`, `overlay`, `hotkeys`, `automation`, `uiLanguage`, `recordingFormat`, `displayCapture`.

`lan`, `lanPort`, `port`, and `lanPlayback` return `不能从网页修改局域网端口或开关。` Any other name returns `不能修改字段 {name}。` An empty `saveFolder` is rejected. On write, `theme` may be `Light`, `Dark`, `1`, or `2`. A successful patch forces `automation.startAtLogon` to false and `automation.schedules` to `[]`. A partial `hotkeys` object changes only the supplied fields. For example, `{"hotkeys":{"start":"Ctrl+F8"}}` keeps the enable switch and all other shortcuts unchanged.

`POST /settings/reset` keeps `lan` and `saveFolder` and restores the other fields.

The desktop validates hotkeys before applying an update or reset. If the desktop rejects a shortcut, the request returns HTTP 400 and leaves the current settings unchanged.

## Library jobs

`{id}` matches `GET /library` → `id` or the file name, case-insensitive. `length` is bytes. `duration` is a time-span string such as `00:00:11.8000000`.

The original `GET /library` returns an array. Any of `page`, `pageSize`, `search`, `since` and `sort` selects a paged response. Pages start at 1 and default to 40 entries, with a maximum of 100. Search matches part of a file name, ignoring case. The inclusive `since=YYYY-MM-DD` date uses the desktop's time zone. Sort by `newest`, `name` or `largest`. Paged requests reuse the catalog for up to five seconds. Set `refresh=true` to request a fresh listing. A single-item GET returns HTTP 404 for an unknown id.

Delete without `confirm=true` returns `删除需要 confirm=true。` A missing id returns `未找到这个文件。` That is HTTP 400, not 404.

Compress, trim, and repair share the desktop job queue. A recording in progress cannot be used as input. Renaming or deleting a file used by an active job or recording returns HTTP 409. If the queue is full (HTTP 429), wait for a job to finish before retrying. Merge, captions, and music stay on the desktop.

Poll `GET /jobs/{jobId}` while `status` is `queued` or `running`. `progress` is a fraction from 0 to 1. `remainingSeconds` is the estimated time left. Either field may be null. A terminal status of `done` includes the output path in `result`. Check `error` when the status is `error`.

To cancel a queued or running job, send `DELETE /jobs/{jobId}`. Continue polling if the response still shows `running`. The terminal status is `cancelled` when the cancellation succeeds. A job that has already finished keeps its result. Older job records may expire.

Job history survives restarts. Interrupted jobs appear as errors and wait for an explicit retry. Manage clients can send `POST /jobs/{jobId}/retry` when `canRetry` is true. Only failed or cancelled LAN jobs in the current save folder are eligible. The source must still be present and outside an active recording. Retrying preserves the original entry and creates a new job with the same parameters.
