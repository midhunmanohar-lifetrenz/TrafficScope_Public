# Tapline (formerly TrafficScope)

![Tapline](docs/brand/tapline/tapline-lockup.png)

Tapline (formerly TrafficScope) is a Proxyman/Fiddler-style HTTP(S) inspector for macOS (Apple Silicon) and Windows x64, with **per-app capture**.
Plan and market research: [PLAN.md](PLAN.md). What to send people: [RELEASE-NOTES.md](RELEASE-NOTES.md).
Version, company and product name live in `Directory.Build.props`.

The app, its files and the release files are named Tapline. Only the Git repositories, the
project files and the source names stay TrafficScope. On its first start Tapline renames the old settings folder and moves saved
secrets; the old certificate is replaced by "Tapline Root CA", which has to be approved once. See [docs/rename-audit.md](docs/rename-audit.md).

## First run
1. Open Tapline. If a yellow bar says "Set up once", press **Install certificate** and approve both prompts.
   Recording is refused until the certificate is trusted, so your apps never see certificate errors.
2. Switch on the apps to record (Running or Installed tab). Star apps to keep them as favourites.
3. Press **Record**, use your app, press **Stop** (restores the system proxy).
4. Optional (macOS): **Tools > Settings > Proxy permission > Don't ask for my password** installs `/etc/sudoers.d/tapline` (checked with visudo) allowing only the four `networksetup` proxy on/off commands, so Record and Stop stop asking for your password. **Remove permission** deletes it.

## Features
| Area | What you get |
|---|---|
| Capture | Only switched-on apps, only from the moment you press Record. Other apps pass through untouched. Pause/Resume, Clear. |
| List | Method badge, status dot (red for errors), host and path, tags (Mock, Edited, Replay, Resent, Tunnel), app, type, size, time. Filter chips: All, Errors, JSON, Images, Slow > 1 s. Search URL/app/status/body. |
| Inspector | Body (JSON tree, Expand/Collapse all, Raw toggle, image preview, decoded form), Headers (with JWT decode), Params (query + form), Cookies, Timing, Raw. Small copy icon on every pane. |
| Postman | Tools > Settings > Postman: paste your API key once (stored in macOS Keychain / Windows DPAPI), pick a workspace and collection. **Send to Postman** saves the request (method, URL, headers, JSON/form body) into that collection via the Postman API and opens Postman; open it there and press Send. Respects "mask secrets". |
| Actions | Copy cURL or code (Python, JavaScript, C#), Replay, Edit and resend, Compare two requests (Ctrl/Cmd+click), Save and Open sessions as HAR, Download as CSV (table icon above a JSON body, with preview). Right-click a row for shortcuts. |
| Tools (top-bar icons) | Mock responses, Breakpoints (edit request before send / response before the app), Map Local (answer from a file) and Map Remote (send to another server), Settings: decrypt-only hosts, slow network delay, mask secrets, Light/Dark/System theme, Reset all. Auto-stop toggle next to Record: stops after 15 idle minutes. |
| Footer | Recording state, app/request counts, total size, other-app connections ignored, active rules, selected URL. |

## Build and test
```
export PATH=$HOME/.dotnet:$PATH
dotnet test          # 80 tests (Postman API tested against a local fake): unit, live proxy integration (local server + curl), headless UI
./publish.sh         # dist/Tapline-<ver>-macOS-AppleSilicon.dmg, -Windows-Setup.exe, -Windows-Portable.zip, SHA256SUMS
```
Stack: .NET 10, Avalonia 11, Titanium.Web.Proxy. Icons: `tools/TaplineIconGen` (the pre-rename TrafficScope icons: `tools/IconGen`). Tests can use `TS_DATA_DIR` to avoid touching real settings.
Release builds are trimmed (about half the size). `publish.sh` runs the hidden self-test inside the built Mac app and stops if it fails; the release workflow does the same for the Windows exe. To check any published binary by hand: `Tapline --self-test <folder>` (exit code 0 = passed, details in `<folder>/selftest-result.json`; it uses its own data folder and never changes the system proxy, Keychain or trusted certificates).

## Known limits
- Capture uses the **system proxy** plus process lookup. Apps that ignore the system proxy will not appear (OS-level capture is the planned next step).
- Certificate-pinned apps fail while decrypted: add only your own hosts to "Decrypt only these hosts".
- Slow network adds latency per request; it does not limit bandwidth.
- HTTP/1.1 towards the client; WebSocket frames and SSE bodies are not shown.
- Postman has no deep link to open or run a request, so the saved request must be opened and sent from the Postman sidebar. Not yet tested against the real Postman API.
- Windows build is cross-compiled and has not been run on Windows. Mac app is ad-hoc signed, not notarized.

## Responsible use
Tapline decrypts HTTPS by installing its own root certificate on your computer. Use it only on devices and traffic
you own or are authorised to inspect. Recorded traffic stays on your machine; only **Send to Postman** uploads a request,
to your own Postman workspace. Remove the certificate when you no longer need it (Windows uninstaller offers this; it keeps
the record of rows already sent unless you also say Yes to deleting it; on
macOS delete "Tapline Root CA" in Keychain Access).

## Third-party components
.NET (MIT), Avalonia (MIT), Titanium.Web.Proxy (MIT), CommunityToolkit.Mvvm (MIT), SkiaSharp (MIT, icon tool only),
the Inter typeface (SIL Open Font License 1.1, see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)).

## License
MIT, see [LICENSE](LICENSE).
