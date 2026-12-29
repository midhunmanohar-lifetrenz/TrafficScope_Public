# Tapline 0.6.1

See every HTTP/HTTPS request and response from the apps you choose, on Mac and Windows.

## Downloads
| File | For |
|---|---|
| `Tapline-0.6.1-macOS-AppleSilicon.dmg` | Macs with Apple Silicon (M1 and later), macOS 12+ |
| `Tapline-0.6.1-Windows-Setup.exe` | Windows 10/11 x64, installs for the current user (no admin rights) |
| `Tapline-0.6.1-Windows-Portable.zip` | Windows x64 without installing (single `Tapline.exe`) |
| `SHA256SUMS-0.6.1.txt` | Checksums to confirm the files arrived intact |

## Install
**Mac:** open the dmg, drag Tapline to Applications, open it. The first time, macOS blocks it because the build is not
signed with an Apple Developer ID yet: click Done, then **System Settings > Privacy & Security > Open Anyway**.

**Windows:** run `Tapline-0.6.1-Windows-Setup.exe`. If SmartScreen says "Windows protected your PC", click
**More info > Run anyway** (the installer is not code-signed yet). Remove it from **Settings > Apps > Installed apps**.
IT/silent: `Tapline-0.6.1-Windows-Setup.exe /S` (add `/nodesktop` to skip the Desktop shortcut); uninstall with `/uninstall /S`.

## Coming from TrafficScope
Tapline is the new name of TrafficScope. Quit TrafficScope first. Your settings, collections and run history are kept.
- Press **Install certificate** once: the certificate has a new name too. The system may ask twice, once for the new one and once to remove the old one.
- **Mac:** delete the old TrafficScope app from Applications. **Windows:** the installer removes it; delete an old portable copy yourself.
- An old copy no longer starts after the move: a small file named TrafficScope in its settings place stops it, because it would not
  know which rows were already sent. To go back, quit Tapline, delete that file and rename the Tapline settings folder to TrafficScope.
  Then press **Install certificate** there again. On a Mac, saved passwords and tokens do not go back; enter them again.

## First use
1. Press **Install certificate** (top right) and approve the system prompt (needed to read HTTPS). It turns into a green **Verified** button.
2. Switch on the apps to inspect, press **Record**, use the app, press **Stop**.

## Features
- Per-app capture with favourites, only from the moment you press Record
- Inspector: JSON tree, decoded forms, headers with JWT decode, params, cookies, timing, raw; copy icons everywhere
- Filters (Errors, JSON, Images, Slow) and search across URL, app, status and body
- Replay, Edit and resend, Compare two requests, save and open sessions (HAR), copy as cURL or code, download JSON lists as CSV
- Mock responses, Map Local, Map Remote, request/response breakpoints, slow network, decrypt-only host list, secret masking
- Send to Postman (saves into your Postman workspace via the Postman API)
- Light, Dark and System themes
- New in 0.6.1:
  - **Messages** are small pop-ups at the top right. They always disappear by themselves and no longer push the page up
  - **Request and response boxes:** drag the divider between them up or down (double-click to go back), or press the arrows button to
    show one box over the whole page (Esc to go back)
  - **Full addresses:** the button in the "Host and path" title shows every address in full, on as many lines as it needs
- New in 0.6.0:
  - **New look for daily use:** calm neutral colours with one muted blue, smaller controls, sharper text (the Inter typeface comes with
    the app) and more rows on the screen, in Light and Dark. Every page and window has it; no function was removed or moved to another page
  - **Run history:** an API key that the sign-in puts after the "?" is compared too before a run is continued or a row is sent again
  - If the address holds a secret value, such as `?key={{token}}`, a run can only be continued while the last request it sent can be
    repeated exactly. After you renew a token, or change a header or a body value, start a new run with the same file: rows that were
    sent OK, or got no clear answer, are left out
  - Running a file again that was already sent completely no longer says that the server is not known
- New in 0.5.0:
  - **New name and look:** TrafficScope is now Tapline
  - **Collections:** save requests with variables and environments, import and export Postman collections, or add a captured request
  - **Runner:** send one request for every row of a CSV or JSON file, one row at a time, with a check before anything is sent.
    Failed and successful rows are listed apart; download them, or correct the body of a failed row and send it again
  - **Run history:** open an earlier run, continue what was not sent, or send a row again. Nothing is sent if the server, the path or a
    fixed value after the "?" (such as `?db=`) is no longer the one the run was started with
- New in 0.4.2:
  - **Download as CSV:** a table icon above each JSON body opens a window with a spreadsheet-style preview; pick the
    list (for example `body.Data`) and save a file that opens in Excel. Right-click any list in the JSON tree for
    "Download this list as CSV". Nested fields become columns such as `uom.name`, lists inside a row are joined
    with "; ", and cells that Excel could run as formulas are neutralised
  - "Saved" notifications offer **Open** and **Show in Finder** (Windows: Show in folder)
  - **Auto-stop** toggle next to Record: stops recording after 15 minutes with no new requests (off by default; waits
    while paused)
  - "Copy value" in the JSON tree; on a list or object it copies the JSON
  - Expand all opens at most 1,000 rows at once, so large responses stay responsive
- New in 0.4.1 (large responses):
  - Clicking a large response no longer freezes the app: bodies over 256 KB are prepared in the background
  - Long JSON lists show 100 rows at a time with **Show next 100**; rows are built when you open them
  - **Save to file** icon next to each copy icon; above 1 MB, copy saves to a file instead
  - Raw and plain-text views show the first 200 KB of a large body; search still covers all of it and is faster
- New in 0.4.0:
  - **Open** a saved session or any `.har` file (from a browser, Proxyman, Fiddler or Charles); **Save** writes a
    `.har` you can open again or attach to a bug report
  - **Map Local:** answer matching requests from a file on your computer (re-read on every request)
  - **Map Remote:** send matching requests to another server, such as staging or localhost
  - **Hex** tab for request and response bodies
  - **Code** menu: copy a request as Python, JavaScript or C#
- New in 0.3.3 (security and reliability; updating is recommended):
  - **Certificate key is protected.** The key file is now readable only by you and has a random password kept in the
    Keychain (Windows: DPAPI). An existing key is converted on first start; the certificate stays the same and stays trusted
  - The optional Mac "don't ask for my password" rule is installed more safely and is narrower: it only allows pointing
    the proxy at this computer or switching it off. If you turned it on before, remove it and turn it on again in Settings
  - Bodies over 8 MB and binary streams of unknown size pass straight through instead of filling memory
  - Requests that cannot reach the server show **ERR** with the reason instead of staying pending
  - Mac: a proxy that was switched on before recording (for example a company proxy) is put back on Stop
  - Faster when not recording; the list keeps the latest 5,000 requests
  - Settings has **Remove certificate**
- New in 0.3.2:
  - New look: one calm surface with a pill search bar, a Record/Stop pill with a timer, pill chips and tabs, and the
    inspector as a rounded panel; Plum and gold colours for light and dark, with colour-coded method tags
  - **Stop no longer cuts apps off.** Apps such as Adobe AIR or Java apps keep using the proxy they saw at launch;
    after Stop, Tapline keeps passing their traffic through (without recording) until you quit it
  - If Stop cannot switch the system proxy off (for example the password prompt was cancelled), a red bar with
    **Turn proxy off** stays visible instead of a false "restored" message
  - Messages appear as notification banners (bottom right) that hide themselves and can be dismissed
  - The Tools menu is replaced by small icons: Mock responses, Breakpoints, Settings and **Reset all**
  - **Reset all** clears requests, mocks, breakpoints, the decrypt-only list, settings and the Postman connection,
    and keeps your favourites, selected apps and the certificate
- New in 0.3.1: when nothing shows up because of your decrypt-only list, the empty screen says how many
  connections were hidden, names their hosts, and offers **Decrypt <site>**, **Decrypt all hosts** or **Edit list…**;
  an empty list caused by a filter or search now offers **Clear filter**
- New in 0.3.0: Windows installer with uninstall; recovery bar if a previous session left the proxy on;
  optional Mac setting to stop the password prompt on Record/Stop; app icon and version details on Windows

## Known limits
- Apps that ignore the system proxy settings are not captured; apps that pin certificates fail while decrypted
  (leave their hosts out of "Decrypt only these hosts").
- Not code-signed or notarized yet, so first-run security prompts appear on both platforms. Some managed Windows PCs
  with Smart App Control block unsigned apps entirely.
- The Windows build is checked automatically on a Windows machine (silent install, launch, uninstall) but has had
  little hands-on use yet.
- Intel Macs are not supported in this build.

## Privacy
Recorded traffic stays on your computer. Only **Send to Postman** uploads a request, to your own Postman workspace.
Turn on **Mask Authorization, cookies and API keys** before copying, saving or sending if they contain secrets.
