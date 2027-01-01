# DeskLink for Windows 11

[中文使用说明](使用说明.md)

DeskLink lets an AI assistant use your PC. The assistant can take control once you release all keys and mouse buttons. A banner shows the task and time left. You can [take back control](#take-back-control) at any time.

**Use DeskLink only on this PC, a trusted private network or a VPN.** DeskLink sends your token and data in plain text. Anyone who can connect with the token can act as you. By default, they can also run PowerShell commands and read or change files.

## Install DeskLink

1. Download v2.0.0 for [Intel or AMD (x64)](https://github.com/riaqn/desklink/releases/download/v2.0.0/DeskLink-win-x64.zip) or [Windows on Arm (ARM64)](https://github.com/riaqn/desklink/releases/download/v2.0.0/DeskLink-win-arm64.zip).
2. In the download folder, open PowerShell and run `Get-FileHash .\DeskLink-win-x64.zip` using your ZIP's filename. Compare the hash with the entry for your ZIP in [SHA256SUMS.txt](https://github.com/riaqn/desklink/releases/download/v2.0.0/SHA256SUMS.txt), ignoring letter case. Stop if the hashes differ.
3. Extract the ZIP and run **DeskLink.exe** as your usual Windows user. Windows may warn that the app is unsigned.
4. Right-click the monitor icon near the clock to see **Settings…** and **Exit**. If you don't see the icon, expand the hidden icons.

## Connect your assistant

On the PC running DeskLink, right-click the monitor icon and open **Settings…**.

- **If the assistant runs on this PC**, keep the default address `http://127.0.0.1:47831`.
- **If it runs on another device**, choose this PC's LAN or VPN address under **Listening IP address**. If you select `0.0.0.0` or `::`, use the PC's actual LAN or VPN address in the assistant's URL.
- **For desktop control only**, clear **Enable PowerShell and file transfer**.

**Keep the token out of chats and logs.** If it leaks, block untrusted clients from reaching this PC before copying a replacement. Clients with PowerShell access can read the clipboard.

### If you see “Restart to apply changes”

Existing connections stay active while you edit. **Cancel** discards all changes and keeps the old token valid.

To start DeskLink automatically for your Windows account, check **Start DeskLink when I sign in**. It’s off by default. If this is your only change, choose **Apply**. Clients stay connected.

1. **For initial setup or to replace the token**, choose **Regenerate and copy** next to **Bearer token**. DeskLink copies a new token to the clipboard without displaying it. Skip this step for other changes.
2. Choose **Restart to apply changes**. The button is available only after a change. Restarting disconnects all clients, ends desktop control and activates any new token.
3. If you regenerated the token, paste it into each trusted client's connection settings. Otherwise, existing clients keep their token.
4. Hover over the monitor icon to see the full URL next to **Listening**. Enter it in your assistant's connection settings.

### If you see “Save” (v2.0.0 ZIP)

To replace a leaked token, choose **Generate new token** before saving. Click **Save** to apply changes. Right-click the monitor icon to see the URL and choose **Copy token**. Enter the URL and current token in your assistant's connection settings.

## Take back control

Move the mouse, click, scroll or press a key. DeskLink pauses desktop actions and shows the assistant’s name and full task description in a dialog. If an action is still pending after four seconds, you regain control directly.

- Choose **Take over** to use the PC yourself. You can include a reason.
- Press **Esc** while the dialog is open to take over without sending a reason. If Esc opened the dialog, release it and press it again.
- Choose **Resume task** and release any keys or mouse buttons. The task resumes after one second.

The v2.0.0 ZIP calls the assistant “AI” and labels the buttons **Stop AI and take over** and **Let AI continue**.

**If you leave the dialog untouched for 10 seconds, the assistant resumes automatically.** Any new mouse or keyboard input cancels that countdown. The assistant’s time keeps running while you decide.

DeskLink asks Windows to keep the dialog in front. **If the dialog loses focus, you take over immediately.** Returning to the dialog cannot undo a takeover.

You also take over if a click reaches another app, you press a Windows, browser or media key, or the assistant’s time runs out. If the dialog hasn’t gained focus yet, pressing Alt gives you control so you can use Alt+Tab.

After you resume, Windows chooses which window comes to the front. DeskLink restores the cursor to its previous position and stops the task if it cannot do so.

## Stop all access

After you take over, the assistant can request control again. Background commands and file transfers can continue.

Choose **Exit** from the tray menu to stop all access. Reopen **DeskLink.exe** to restore access. If automatic startup is on, DeskLink will start again the next time you sign in.
