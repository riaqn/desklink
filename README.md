# DeskLink for Windows 11

Run DeskLink on the PC you want to control. Configure a compatible agent or script with the app's URL and token to let it operate your desktop over HTTP. A banner shows the agent's name, its current task and the time left. You can take back control or pause access at any time.

[中文使用说明](使用说明.md) · [Take back control](#take-back-control) · [Write a client](#write-a-client) · [HTTP API](#http-api) · [Build from source](#build-from-source)

**Using the [v2.0.0 download](https://github.com/riaqn/desklink/blob/v2.0.0/README.md)?** Follow the guide and schema in that ZIP. The current source requires an agent name on both acquisition endpoints. Version 2.0.0 rejects that field.

## Set up this PC

**Use DeskLink only on this PC, a trusted private network or a VPN.** HTTP carries the token and data in plain text. Anyone who can connect with the token can act with your Windows privileges. PowerShell and file transfers are enabled by default.

1. Download **[Windows x64](https://github.com/riaqn/desklink/releases/download/v2.0.0/DeskLink-win-x64.zip)** for Intel or AMD, or **[Windows ARM64](https://github.com/riaqn/desklink/releases/download/v2.0.0/DeskLink-win-arm64.zip)** for Windows on Arm. The .NET runtime is included.
2. Open PowerShell in the download folder. Run `Get-FileHash .\DeskLink-win-x64.zip -Algorithm SHA256`, substituting your ZIP's name. Compare the hash with the matching entry in [SHA256SUMS.txt](https://github.com/riaqn/desklink/releases/download/v2.0.0/SHA256SUMS.txt). Ignore letter case. If the hashes differ, stop. The executable is unsigned, so Windows may show a publisher warning.
3. Extract the ZIP and run **DeskLink.exe** as your usual Windows user. Right-click the monitor icon near the clock, under **Show hidden icons** if needed. The first menu item shows **Listening** and the URL.
4. For a client on this PC, keep `http://127.0.0.1:47831`. For another device, open **Settings…**, choose **this PC's** trusted LAN or VPN address under **Listening IP address**, and select **Save**. Use the URL shown in the tray menu on the other device.
5. If the client only needs the desktop, clear **Enable PowerShell and file transfer** in **Settings…** and save. Choose **Copy token** in the tray menu and paste it into the client's secret field. Keep it out of chats and logs.

DeskLink follows your Windows display language. Chinese locales use Simplified Chinese and all other locales use English. The client supplies the task description in its own language.

**Upgrading from [v1.5.0](https://github.com/riaqn/desklink/blob/v1.5.0/README.md)?** Exit the old tray app before replacing it. Version 2 removes `/v1/cmd` and `/v1/pwsh`. Update clients to use Windows PowerShell 5.1 at `/v1/powershell` and configure any deadlines in the client. The remaining routes keep their `/v1` paths.

## Take back control

While a client controls the desktop, each monitor shows a banner such as `Atlas is using this PC · Check printer settings · 5m 30s left`. The client supplies the name and task. DeskLink does not verify the name. The countdown continues while you decide.

Move the mouse, click, scroll or press a key. DeskLink intercepts that input and pauses new desktop operations. It allows up to four seconds for an operation and its submitted input to finish. If they are still pending, you regain control directly. Otherwise a dialog shows the current task.

| Your choice | What happens |
|---|---|
| **Stop AI and take over** | The desktop lease ends. The pointer stays where it is. You can include a reason for the client. |
| **Esc** while the dialog is open | Take over without sending your draft reason. If Esc opened the dialog, release it and press it again. |
| **Let AI continue** | Release any held keys or buttons. DeskLink restores the cursor, ignores ordinary input for one second and resumes the same task. |
| No further input for **10 seconds** | The task resumes automatically without the extra second. Any new keyboard or mouse input cancels the countdown. |

Taking over returns desktop control to you. The client can request control again, and PowerShell and file transfers can continue. To stop all API access, choose **Pause access** in the tray menu. Choose **Resume access** to allow requests again, or **Exit** to stop DeskLink.

The dialog replaces the banners with a red tint on each monitor. If the dialog lacks focus, click a button or the reason field. DeskLink blocks typing into the previous app and permits Alt+Tab. Switching to a different app, losing dialog focus after activation, switching desktops or failing to restore the cursor returns control to you. A window above the tint can still receive a click without taking focus. Check the desktop before continuing.

Opening **Settings…** returns desktop control to you and pauses access. Closing Settings restores the previous access state, even if you cancel. Restarting DeskLink clears **Pause access** and uses the saved settings.

If a token leaks, open Settings, choose **Generate new token**, save, and update your clients. Windows protects the settings and token in `%LOCALAPPDATA%\DeskLink\settings.bin` using DPAPI for your user account.

## Check the connection

Run this in Windows PowerShell, using the URL from the tray menu. It prompts for the token and checks status without taking control.

```powershell
$url = 'http://127.0.0.1:47831'
$token = Read-Host 'DeskLink token' -AsSecureString
$headers = @{ Authorization = 'Bearer ' + [Net.NetworkCredential]::new('', $token).Password }
try {
    Invoke-RestMethod -Uri "$url/v1/foreground" -Headers $headers -UseBasicParsing
} finally {
    $headers.Clear()
    $token.Dispose()
}
```

An idle PC reports `held: false` and `remainingSeconds: 0`. A busy PC reports `held: true`.

If you cannot connect, check **Listening** and the address. HTTP 401 means the token is missing or invalid. HTTP 503 can mean access is paused or Settings is open. Use a non-browser client. DeskLink rejects requests with `Origin` or `Sec-Fetch-Site` headers with HTTP 403.

For a live desktop test, bind to `127.0.0.1` and run `.\Tests\Test-DeskLink.ps1` in Windows PowerShell. It prompts for the token, tests PowerShell if enabled, acquires a lease and uses a temporary window to test capture and UI Automation. The script releases the lease and closes the window. Use `-Port` for a custom port and `-TimeoutSeconds` for an optional per-request deadline.

## Write a client

Send `Authorization: Bearer <token>` on **every** request. For JSON bodies, use `Content-Type: application/json`. One client at a time can hold a foreground lease. Every `user32`, `uia` and `wgc` request requires `X-DeskLink-Lease: <leaseId>`, including reads and screenshots.

Use `GET /v1/foreground` without a lease to read `language` before writing the banner text. This is the Windows user's display language at DeskLink startup. For example, a French PC reports `"language":"fr-FR"` even when DeskLink displays English. The tag preserves region and script subtags, ignores the client's `Accept-Language`, and is `und` if unknown. The v2.0.0 release omits this field.

### Acquire, use and release

1. Send `POST /v1/foreground/try_acquire` with `{"name":"Atlas","intent":"Check printer settings","seconds":60}` and no lease header. Both `name` and `intent` are required on every acquisition and refresh. Each must be one nonblank line of at most 120 Unicode code points. Both appear on every monitor, so omit private details.
2. Check `held` even on HTTP 200. A busy response such as `{"held":false,"remainingSeconds":42}` gives the current balance. Stop or decide when to retry. A grant looks like `{"held":true,"leaseId":"<id>","grantedSeconds":60,"remainingSeconds":60}`.
3. Add the lease header with the returned ID. Start with `GET /v1/user32/displays`. Run desktop operations one at a time. Read `X-DeskLink-Remaining-Seconds` on GUI responses, including PNGs and errors. JSON responses also include `remainingSeconds`.
4. Release promptly in a `finally` block. Send `POST /v1/foreground/release` with the lease header and no body. It returns `{"held":false,"remainingSeconds":0}`, dismisses any dialog and cancels pending GUI work. Retrying release while idle preserves any takeover status.

### Waiting and extending

- **Wait for control** with `POST /v1/foreground/acquire` and the same JSON. It waits for release or expiry. A local takeover fails waiting acquisitions. A held key or mouse button can block either acquisition method with HTTP 409.
- **Skip the wait** with `try_acquire`. Network latency and setup still take time. The server can report busy during a transition or if you try to refresh while the user is deciding.
- **Add time** with `POST /v1/foreground/extend`, the lease header and `{"seconds":30}`. The reply gives the new balance, for example `{"held":true,"remainingSeconds":75}`. The task and event stream stay unchanged.
- **Change the banner or reset the timer** by acquiring again with the current lease header and all three fields (`name`, `intent`, `seconds`). Success keeps the ID and replaces any previous stream. A stale ID cannot start a new lease.

The clock starts at grant, uses monotonic time and runs through the dialog. DeskLink rounds remaining time up to whole seconds. Supply `seconds` as a positive integer up to 2,147,483,647. Extensions cap the total balance at that limit.

### Cancellation and recovery

Set deadlines in your HTTP client, including any limit on waiting for a lease. DeskLink has no fixed operation deadline. A screenshot waits for a frame and returns HTTP 409 if the target closes first. Authenticated transfers have no minimum data rate. Request headers have a 10-second deadline, idle keep-alive connections close after 30 seconds and JSON bodies are limited to 64 KiB.

While the user decides, new GUI calls wait and DeskLink holds back results from operations already underway. A delayed reply can mean the action has already happened.

Canceling one GUI request leaves the lease, dialog and event stream intact. DeskLink discards requests canceled before they start. An operation already sent to Windows may still take effect. Check the current window and target before retrying. If the previous operation is still running, a new GUI call can return HTTP 409.

On HTTP 409, inspect `error` and any `code`. Lease errors include `foreground_not_held`, `invalid_lease`, `lease_expired` and `foreground_preempted`. GUI errors can report zero remaining seconds before ownership is checked. Use `GET /v1/foreground` with your lease header to check `owned`. Status also reports `held`, `remainingSeconds`, `preempted` and `reason`, and never discloses the ID.

If you lose the JSON reply after a successful acquisition, the lease can stay active until expiry. Status cannot recover the ID. A short initial lease with extensions limits that risk.

Stop GUI work if you lose control. Respect a local takeover. When it's appropriate to resume, acquire without a lease header and recheck the desktop.

### Follow a lease with server-sent events

Send `Accept: text/event-stream` on either acquisition request. A busy `try_acquire` still returns JSON. On success, read the grant from the `acquired` event and keep that connection open while issuing commands on other connections. If DeskLink detects a disconnect of the active stream, it releases the lease.

The terminal event is `released`, `expired`, `preempted` or `replaced`. The `preempted` event includes `reason` (`mouse` or `keyboard`) and an optional `comment`. Continuing sends no event. Refreshing a lease ends the old stream with `replaced`. Closing that old connection cannot release the replacement.

The `acquired` event ID has the form `<server-instance>:<generation>`. Compare generations numerically only within the same server instance. A fresh lease increments the generation. Refreshing preserves it. The event ID grants no access or stream resumption.

## HTTP API

All routes share one listener. See the [OpenAPI 3.1 schema](Api/openapi.json) for request and response fields, or fetch `GET /v1/openapi.json` from the running app with your token.

| Method and path | Lease header | Purpose |
|---|---|---|
| `GET /v1/openapi.json` | No | Get the embedded schema |
| `GET /v1/foreground` | Optional | Read the PC's display language and check availability and ownership |
| `POST /v1/foreground/acquire` | Refresh only | Wait for control or reset the lease |
| `POST /v1/foreground/try_acquire` | Refresh only | Acquire or report contention |
| `POST /v1/foreground/extend` | Yes | Add time |
| `POST /v1/foreground/release` | Yes | Return control |
| `GET /v1/user32/windows` | Yes | List visible windows, handles, process IDs, titles, states and bounds |
| `POST /v1/user32/windows/action` | Yes | Focus, restore, maximize, minimize or move a window |
| `GET /v1/user32/displays` | Yes | Get monitor indices, physical pixel bounds and cursor position |
| `POST /v1/user32/input/text` | Yes | Type Unicode text into the focused control |
| `POST /v1/user32/input/keys` | Yes | Press and release a key or chord of up to eight keys |
| `POST /v1/user32/input/mouse` | Yes | Move, click, double-click, drag or scroll |
| `GET /v1/uia/tree` | Yes | Read the UI Automation tree for the foreground window, a window or an element |
| `GET /v1/uia/focused` | Yes | Get the focused element |
| `GET /v1/uia/point?x=&y=` | Yes | Get the element at a desktop pixel |
| `POST /v1/uia/action` | Yes | Read, invoke, edit, select, toggle, expand, collapse, scroll or focus an element |
| `GET /v1/wgc/screenshot` | Yes | Capture a PNG of the primary monitor by default, another display, a window or the foreground window |
| `POST /v1/powershell` | No | Run a Windows PowerShell 5.1 command |
| `GET /v1/fs?path=` | No | Download a file as raw bytes |
| `PUT /v1/fs?path=` | No | Create or overwrite a file with raw bytes |

### PowerShell and files

Both features use the signed-in account's privileges and return HTTP 403 when disabled. Neither requires a desktop lease.

`POST /v1/powershell` accepts a command up to 8,192 UTF-16 units and an optional `workingDirectory`. The default is the user profile folder when available. For example, `{"command":"Write-Output 'OK'"}` returns `{"shell":"powershell","exitCode":0,"stdout":"OK","stderr":"","truncated":false}`.

DeskLink captures up to 16,384 UTF-16 units per output stream. It waits for PowerShell to exit and both streams to close. A child process can keep an inherited stream open. Disconnecting or pausing cancels the wait. If PowerShell is still running, DeskLink attempts to terminate its process tree.

For `/v1/fs`, URL-encode an absolute drive path, for example `/v1/fs?path=C%3A%5Cwork%5Ctest.txt`. Paths may contain up to 1,024 UTF-16 units. UNC and device paths are rejected. Send raw bytes on upload. **PUT creates missing folders and replaces the destination, even with an empty body.** Uploading three bytes returns `{"path":"C:\\work\\test.txt","size":3}`.

## Build from source

Run these commands from the repository root with the .NET 10 SDK. The automated tests simulate a desktop on Linux or Windows. Running the tray app requires Windows 11.

```sh
dotnet build DeskLink.slnx -c Release
dotnet run --project Tests -c Release
dotnet publish DeskLink/DeskLink.csproj -r win-x64 -c Release -o artifacts/win-x64
dotnet publish DeskLink/DeskLink.csproj -r win-arm64 -c Release -o artifacts/win-arm64
```

To add a language, copy `Localization/Strings.resx` to a culture-specific file such as `Localization/Strings.fr.resx`. Translate the values, preserve names and numbered placeholders, and rebuild. Missing translations fall back to English.
