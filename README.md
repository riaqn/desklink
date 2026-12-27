# DeskLink for Windows 11

[中文使用说明](使用说明.md)

DeskLink lets an AI assistant use your PC. A banner shows the task and time left. You can [take back control](#take-back-control) at any time.

**Use DeskLink only on this PC, a trusted private network or a VPN.** DeskLink sends your token and data in plain text. Anyone who can connect with the token can act as you. By default, they can also run PowerShell commands and read or change files.

## Install DeskLink

1. Download v2.0.0 for [Intel or AMD (x64)](https://github.com/riaqn/desklink/releases/download/v2.0.0/DeskLink-win-x64.zip) or [Windows on Arm (ARM64)](https://github.com/riaqn/desklink/releases/download/v2.0.0/DeskLink-win-arm64.zip).
2. In the download folder, open PowerShell and run `Get-FileHash .\DeskLink-win-x64.zip` using your ZIP's filename. Compare the result with [SHA256SUMS.txt](https://github.com/riaqn/desklink/releases/download/v2.0.0/SHA256SUMS.txt). Stop if they differ.
3. Extract the ZIP and run **DeskLink.exe** as your usual Windows user. Windows may warn that the app is unsigned.
4. Right-click the monitor icon near the clock. If you don't see it, expand the hidden icons.

## Connect your assistant

- **If the assistant runs on this PC**, keep the default address `http://127.0.0.1:47831`.
- **If it runs on another device**, open **Settings…** on the PC running DeskLink. Under **Listening IP address**, choose this PC's LAN or VPN address and select **Save**.

If the assistant only needs desktop control, clear **Enable PowerShell and file transfer** in **Settings…** and save.

In your assistant's connection settings, enter the address shown beside **Listening** in the tray menu. Choose **Copy token** from that menu and paste it into the token field.

**Keep the token out of chats and logs.** If it leaks, open **Settings…**, choose **Generate new token**, save and update your assistant.

## Take back control

Move the mouse, click, scroll or press a key. DeskLink pauses desktop actions and opens a dialog. If an action is still pending after four seconds, you regain control directly.

- Choose **Stop AI and take over** to use the PC yourself. You can include a reason.
- Press **Esc** while the dialog is open to take over without sending a reason. If Esc opened the dialog, release it and press it again.
- Choose **Let AI continue** and release any keys or mouse buttons. The task resumes after one second.

**After 10 seconds without further input, the assistant resumes automatically.** Any new mouse or keyboard input cancels that countdown. The assistant's time keeps running while you decide.

## Pause all access

After you take over, the assistant can request control again. Background commands and file transfers can continue.

Choose **Pause access** from the tray menu to block all requests. To allow access again, choose **Resume access** or restart DeskLink. Choose **Exit** to close the app.
