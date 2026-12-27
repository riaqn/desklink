# DeskLink 1.5 for Windows 11

DeskLink is a Windows tray app that gives authenticated clients access to the current desktop and shell over HTTP. Any client that implements the [HTTP API](Api/openapi.json) can use it.

[中文使用说明](使用说明.md) · [Build from source](#verification-and-source-builds)

## Start here

This guide describes the current source. **Using v1.5.0?** See the [v1.5.0 guide](https://github.com/riaqn/desklink/blob/v1.5.0/README.md) for its English tray menu, Chinese interruption dialog, additional shell endpoints and 20-second GUI request deadline.

1. Download [win-x64](https://github.com/riaqn/desklink/releases/latest/download/DeskLink-win-x64.zip) for Intel or AMD, or [win-arm64](https://github.com/riaqn/desklink/releases/latest/download/DeskLink-win-arm64.zip) for Windows on Arm. Extract the ZIP and run **DeskLink.exe** as your usual Windows user. The runtime is included. This build is unsigned, so Windows may show a publisher warning.
2. Find the blue monitor icon near the clock. It may be under **Show hidden icons**. Right-click for controls, or double-click for **Settings**.
3. Choose **Copy token**. Paste it into your client's secret field.
4. Connect over plain HTTP to the configured address (default `http://127.0.0.1:47831`, or your trusted LAN/VPN IP) with `Authorization: Bearer <token>` on every request.

**Use DeskLink only on a trusted private LAN or VPN.** Anyone with network access and the token can control this PC with your Windows user privileges. Use **Pause access** to suspend the API and release any foreground lease, or **Exit** to stop it. Settings and token are stored under `%LOCALAPPDATA%\DeskLink\settings.bin`, protected with Windows DPAPI for the current user.

## Display language

When built from this source, DeskLink follows the current user's Windows display language. Chinese display languages use Simplified Chinese. Other languages use English. The task description comes from the client.

To add a language, copy `Localization/Strings.resx` to a culture-specific file such as `Localization/Strings.fr.resx`. Translate the values, preserving the resource names and numbered placeholders. Rebuild to include the translation. Missing entries fall back to English.

## Foreground leases

One client at a time can control the desktop. **Clients must request a duration and pass the returned lease ID on every `user32`, `uia` and `wgc` call**, including reads and screenshots. Keep the Bearer token on every request. Shell commands and file transfers work independently of the lease.

1. Send `POST /v1/foreground/acquire` with `Content-Type: application/json` and `{"intent":"Check printer settings","seconds":60}`. Omit the lease header for a new lease. The intent must be one nonblank line of up to 120 characters. Every monitor shows the task followed by the remaining lease time in a click-through banner, so keep private details out of the intent. For example, a 330-second lease shows `5m 30s left` in English or `还需 5分30秒` in Chinese. Windows Graphics Capture excludes the overlay.
2. On success, expect a response such as `{"held":true,"leaseId":"<id>","grantedSeconds":60,"remainingSeconds":60}`. Save the opaque ID and send `X-DeskLink-Lease: <id>` on each GUI call. Run operations one at a time. Every GUI response reports `X-DeskLink-Remaining-Seconds`, including PNG files and errors. JSON results also include `remainingSeconds` at the top level.
3. To add time, send `POST /v1/foreground/extend` with the lease header and `{"seconds":30}`. The response reports the new balance, for example `{"held":true,"remainingSeconds":75}`. The intent and event stream stay unchanged. To change the intent and **reset** the duration, repeat `acquire` with the lease header and both fields. The lease ID stays the same and any previous event stream ends.
4. Send `POST /v1/foreground/release` with the lease header and no body as soon as the task finishes. This returns `{"held":false,"remainingSeconds":0}`, dismisses any pending dialog and discards queued GUI calls. Retrying with the old ID while idle returns the same result and preserves any takeover status. Release before slow background work when possible.

For both acquisition and extension, `seconds` must be a positive 32-bit integer (1–2,147,483,647). An extension can bring the remaining time up to that same limit. The lease uses a monotonic clock and counts down even during the user dialog. DeskLink rounds remaining time up to whole seconds. Expiry returns control to the user. A release, takeover, pause, exit or detected disconnect of the active event stream also ends control.

### Contention and recovery

If another client holds the lease, `acquire` waits for release or expiry. Set your HTTP client's timeout or cancel the pending request to limit the wait. **The lease timer starts when control is granted.** If the user takes over, pending acquisitions fail. A key or mouse button already held down can also prevent acquisition with HTTP 409.

For an immediate answer, send the same body to `POST /v1/foreground/try_acquire`. When busy, DeskLink returns HTTP 200 with JSON such as `{"held":false,"remainingSeconds":42}`, even if the client requested an event stream. Check `held` before acting. A busy response can also occur during an owner refresh while the user is deciding. Neither operation displaces another owner.

`GET /v1/foreground` passively reports global `held`, `remainingSeconds`, `preempted` and `reason`. The `owned` flag is true only if the optional lease header matches the active lease. Status never returns the ID.

On HTTP 409, check `code` for `foreground_not_held`, `invalid_lease`, `lease_expired` or `foreground_preempted`. GUI errors report zero if the lease is missing or invalid, or if DeskLink rejects the request before checking the lease. A stale ID cannot start a fresh lease. After losing control, stop GUI work and respect any takeover. To resume, explicitly acquire without a lease header and verify the current window and target before acting. GUI calls never acquire implicitly.

### Request cancellation

DeskLink has no fixed server-side time limit for an operation. GUI work can wait for the local user's decision while the lease is active. A screenshot waits for the first frame and returns HTTP 409 if the target closes first. Ending the lease cancels pending GUI work. Authenticated transfers have no minimum data rate. DeskLink still limits request headers to 10 seconds, idle keep-alive connections to 30 seconds, and JSON bodies to 64 KiB.

Canceling a GUI request leaves the lease, dialog and event stream intact. DeskLink discards a canceled request that was waiting to start. An operation already sent to Windows may still take effect. Check the desktop before retrying. If the provider is still running, new GUI calls return HTTP 409 until it finishes.

### Event streams

Send `Accept: text/event-stream` on either acquisition endpoint to follow a successful lease on the same connection. The first event, `acquired`, contains the same JSON as a successful acquisition. Keep the connection open. The stream ends with `released`, `expired`, `preempted` or `replaced`. A `preempted` event includes `reason` (mouse or keyboard) and an optional user `comment`. Refreshing the lease sends `replaced` to the old subscriber. Closing the old connection cannot release the replacement. Continue sends no event.

The `acquired` event has an SSE `id` of the form `<server-instance>:<generation>`. When events arrive out of order across connections, compare numeric generations only within the same server instance. Each fresh lease increases the generation. Refreshing the same lease preserves it. The event ID grants no access and cannot resume a stream.

### Local user control

When DeskLink detects local mouse or keyboard input, it intercepts the triggering event and holds GUI requests. Before opening the dialog, DeskLink allows up to four seconds for an in-flight operation and its submitted input to finish. If either is still pending, control returns to the user. Otherwise, DeskLink holds the result until the decision and never repeats the operation.

The dialog shows the current intent. The top banners disappear on all monitors and a red-tinted full-screen shade appears on each monitor to absorb ordinary clicks outside the dialog. If Windows keeps the previous app focused, the dialog stays visible. Click a button or the reason field to activate it. Until then, DeskLink blocks typing into the app underneath and permits Alt+Tab. The blue fill on Continue shows the 10-second auto-continue countdown. Any new mouse or keyboard event after the dialog opens cancels that countdown, even outside the dialog. The button becomes solid blue and DeskLink waits for a choice while the lease remains active.

| Choice | Result |
|---|---|
| Let AI continue · 让 AI 继续操作 | Let held keys and buttons finish, restore the cursor and let Windows choose the foreground window. After a manual choice, the banner shows `Resuming in 1 second` for one second while ordinary input is ignored, then returns to the task and countdown. Pending requests resume on the same lease and event stream. |
| Esc while the dialog is open | Take over immediately, even while editing the reason. The draft stays private. If Esc opened the dialog, release it and press it again to take over. Holding it down cannot confirm takeover. |
| No further input for 10 seconds | Continue automatically once the cursor is restored. There is no cooldown. An unsubmitted reason stays private. |
| Stop AI and take over · 停止 AI 操作并接管电脑 | Leave the pointer where it is, release control and notify the agent. The user can include a short reason. Pending GUI requests return HTTP 409 with `foreground_preempted`. |

The borderless dialog stays on top and ignores ordinary close requests. Switching apps with Alt+Tab works. If the foreground switches to another app, the dialog loses focus after activation, Windows switches desktops or DeskLink cannot restore the cursor, control returns to the user. A window above a shade can receive a click without taking focus. DeskLink does not track those clicks or check the previous app’s state before continuing.

To suspend all API access, use **Pause access** in the tray.

## HTTP API (grouped by upstream control port)

The app embeds [the OpenAPI 3.1 definition](Api/openapi.json) and serves it at `GET /v1/openapi.json`. For the v1.5.0 downloads, see the [v1.5.0 API](https://github.com/riaqn/desklink/blob/v1.5.0/Api/openapi.json).

| Port | Method and path | Lease header | Description |
|---|---|:---:|---|
| `openapi` | `GET /v1/openapi.json` | No | Embedded OpenAPI 3.1 schema |
| `foreground` | `GET /v1/foreground` | Optional | Check availability, global lease state and ownership |
| `foreground` | `POST /v1/foreground/acquire` | Refresh only | Wait for control or reset the current lease |
| `foreground` | `POST /v1/foreground/try_acquire` | Refresh only | Attempt acquisition immediately |
| `foreground` | `POST /v1/foreground/extend` | Yes | Add time to the current lease |
| `foreground` | `POST /v1/foreground/release` | Yes | Release control, uninstall hooks and hide the overlay |
| `user32` | `GET /v1/user32/windows` | Yes | Visible top-level windows, handles, PIDs, titles, focus/min/max, bounds |
| `user32` | `POST /v1/user32/windows/action` | Yes | `focus`, `restore`, `maximize`, `minimize`, `move` (`x`,`y`,`width`,`height`) |
| `user32` | `GET /v1/user32/displays` | Yes | Monitor indices, physical pixel bounds, cursor position |
| `user32` | `POST /v1/user32/input/text` | Yes | Type Unicode text into current focus via `SendInput` (1–4096 UTF-16 units) |
| `user32` | `POST /v1/user32/input/keys` | Yes | Press and release a key or simultaneous chord via `SendInput` (1–8 keys) |
| `user32` | `POST /v1/user32/input/mouse` | Yes | `move`, `click`, `doubleClick`, `drag`, `scroll` via `SendInput` |
| `uia` | `GET /v1/uia/tree` | Yes | UI Automation tree (foreground window by default, or `?window=` / `?element=`, `depth` 0–15, `limit` 1–1000) |
| `uia` | `GET /v1/uia/focused` | Yes | UI Automation element with keyboard focus |
| `uia` | `GET /v1/uia/point?x=&y=` | Yes | UI Automation element at desktop pixel `(x, y)` |
| `uia` | `POST /v1/uia/action` | Yes | `focus`, `invoke`, `read`, `setValue`, `select`, `toggle`, `expand`, `collapse`, `scroll`, `scrollIntoView` |
| `wgc` | `GET /v1/wgc/screenshot` | Yes | PNG of the primary display by default, or `?display=`, `?window=`, `?foreground=true`. Optional `?cursor=true\|false` |
| `powershell` | `POST /v1/powershell` | No | Run arbitrary Windows PowerShell 5.1 (`powershell.exe`) command |
| `fs` | `GET /v1/fs?path=` | No | Stream raw bytes of a local file (no size limit) |
| `fs` | `PUT /v1/fs?path=` | No | Stream raw bytes to a local file (no size limit) |

### Shell and file endpoints

The tray setting **Enable PowerShell and file transfer** is on by default. `POST /v1/powershell` accepts `{"command":"...","workingDirectory":"..."}` (`command` 1–8192 chars, default working directory `%USERPROFILE%`) and returns `{"shell","exitCode","stdout","stderr","truncated"}` (UTF-8, 16384 chars per stream). DeskLink waits for PowerShell to exit and both output streams to close. A child process can keep a stream open after PowerShell exits. Disconnecting the HTTP client or pausing DeskLink cancels the wait. If PowerShell is still running, DeskLink attempts to terminate its process tree.

## Verification and source builds

To verify a download, run `Get-FileHash .\DeskLink-win-x64.zip -Algorithm SHA256` in PowerShell, substituting your ZIP's name. Compare the result with `SHA256SUMS.txt` from the [same release](https://github.com/riaqn/desklink/releases).

Run these commands from the repository root with the .NET 10 SDK. The automated tests use a simulated desktop and run on Linux or Windows. The tray app requires Windows 11.

```sh
dotnet build DeskLink.slnx -c Release
dotnet run --project Tests -c Release
dotnet publish DeskLink/DeskLink.csproj -r win-x64 -c Release -o artifacts/win-x64
dotnet publish DeskLink/DeskLink.csproj -r win-arm64 -c Release -o artifacts/win-arm64
```

For a live Windows smoke test, start DeskLink on localhost and run `.\Tests\Test-DeskLink.ps1` in Windows PowerShell. Paste the tray token at the prompt. You can supply `-TimeoutSeconds` to limit each request. The script checks lease ownership, contention and timing, then opens a temporary window to test capture and UI Automation. It releases the lease and closes the window when finished.
