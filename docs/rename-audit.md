# Rename audit: TrafficScope -> Tapline (visible branding only)

> **Update, 25 December 2026:** the user asked for the new name everywhere except the Git repositories. Lines below that say
> otherwise are history. What happens to existing data:
> - Settings folder: renamed as a whole on the first start (`DataFolder`); when that fails the old folder stays in use.
>   A small file named TrafficScope then stays in the old place, so an old copy cannot start with an empty record of sent rows.
>   If an old folder with data does appear beside the new one, its sent rows are copied into the new record and the app says so.
> - Keychain entries: moved one by one when they are read (`SecretStore.GetOrMove`).
> - Certificate: a new "Tapline Root CA"; the old one is removed after the new one is approved (`CertificateService.RemoveOld`).
> - Proxy permission: an old rule keeps working and is deleted when the rule is installed again or removed.
> - Postman exports: `_tapline` is written, `_trafficscope` is still read. An untouched "TrafficScope" collection setting is changed once.
> - Windows: new folder `Programs\Tapline` and registry key; the installer removes the old program last.
> - Still TrafficScope: repositories, solution, projects, namespaces and the assembly name.

Method: `grep -rn "TrafficScope"` over the repo at the commit before this step, excluding `bin/`, `obj/`, `.git/` and the new `docs/brand/` assets. Every one of the **237** matching lines is classified below as **visible** (changed to Tapline) or **identifier** (kept, because existing installs, scripts, release automation or the code itself depend on it).

**Totals: 237 hits = 58 visible (changed) + 179 identifier/internal (kept).**

## Summary by category

| Id | Decision | Category | Hits |
|---|---|---|---|
| V1 | change | Window titles (main, tools) and sidebar brand text. (The macOS app-menu name was added as `Name="Tapline"` on the App.axaml x:Class line, which itself is counted under K1.) | 3 |
| V2 | change | In-app notices, tooltips, confirm dialogs, hints (ViewModels, RulesWindow, EditWindow) | 14 |
| V3 | change | Default save-file name for HAR | 1 |
| V4 | change | macOS admin/password prompt texts, sudoers rule comments, cert-removal message | 7 |
| V5 | change | Texts other apps/users see: breakpoint/Map Local response bodies, HAR creator, Postman collection description | 5 |
| V6 | change | Windows Setup: dialog texts/caption, AssemblyTitle, shortcut names, Add/Remove Programs DisplayName | 11 |
| V7 | change | macOS CFBundleName/CFBundleDisplayName, DMG volume name and "How to open" readme | 10 |
| V8 | change | README title/intro/first-run/responsible-use, GitHub release title | 4 |
| V9 | change | Tests asserting old visible strings | 3 |
| K1 | keep | Namespaces, usings, x:Class, xmlns, test app type | 88 |
| K2 | keep | Solution/project files: project names, RootNamespace, AssemblyName, ProjectReference, Directory.Build.props Product id | 13 |
| K3 | keep | avares:// resource URIs (assembly name) | 2 |
| K4 | keep | Release artifact names, dist paths, build/test commands (publish.sh, release.yml, README build line) | 19 |
| K5 | keep | Executable/bundle file names, process names, install folder, uninstaller name, uninstall registry key | 13 |
| K6 | keep | Data directory paths (AppCatalog.DataDir, uninstaller settings removal) | 3 |
| K7 | keep | Certificate subject/issuer name, exported cert file name, cert-store lookup, cert name in README | 5 |
| K8 | keep | SecretStore Keychain service name and item labels | 3 |
| K9 | keep | Postman default collection name (existing collections are matched by name), HTTP User-Agent, Postman tests | 10 |
| K10 | keep | Historical docs (RELEASE-NOTES for shipped 0.4.2, PLAN.md, runner-spec "do not rename") | 13 |
| K11 | keep | Code comments and test data (never shown to users) | 10 |

## Notes on edge cases

- **Certificate name.** The root certificate stays "TrafficScope Root CA" (subject/CN, Titanium issuer name, Windows cert-store lookup, exported `TrafficScopeRootCA.cer`). Visible texts now say "the Tapline certificate"; where the user must find it in Keychain Access the real name is quoted, e.g. `"TrafficScope Root CA" (the Tapline certificate)` (3 changed lines keep the CN on purpose: RulesWindow certificate card, MainViewModel Keychain hint, CertificateService "still trusted" message; README responsible-use line keeps it too).
- **macOS app bundle.** `CFBundleName`/`CFBundleDisplayName` are now Tapline (menu bar, Dock, About). The bundle file stays `TrafficScope.app`, the executable `TrafficScope` and the id `com.lifetrenz.trafficscope`, so the DMG readme says "Drag TrafficScope (the Tapline app)". Finder still lists the file as TrafficScope.app. The DMG volume and readme file are visible and renamed; the `.dmg` file name is not.
- **Avalonia app menu.** `Name="Tapline"` added to `<Application>` in App.axaml so the macOS app menu reads "About/Hide/Quit Tapline" (x:Class unchanged).
- **Windows shortcuts.** Start menu and Desktop shortcuts are now `Tapline.lnk`. On install the old `TrafficScope.lnk` shortcuts are deleted (and a Desktop shortcut is recreated under the new name if the user had one); uninstall removes both old and new names. Install folder `%LOCALAPPDATA%\Programs\TrafficScope`, `TrafficScope.exe`, `Uninstall TrafficScope.exe` and the uninstall registry key `TrafficScope` are unchanged, so upgrades replace the old Add/Remove Programs entry (now displayed as "Tapline"). Covered by the new test `UpgradeFromTrafficScopeNamedInstallRenamesShortcutsButKeepsIdentifiers`.
- **AssemblyTitle** (Windows file description / Task Manager) is now Tapline / Tapline Setup; **AssemblyName**, RootNamespace and `Directory.Build.props` `<Product>` are kept.
- **Postman.** Default collection name stays "TrafficScope" (users' existing collections are found by name; changing it would silently start a second collection). The description of a newly created collection now says Tapline. User-Agent kept.
- **SecretStore.** Keychain service `TrafficScope` and item labels kept (existing stored API keys are looked up by them).
- **sudoers.** Path `/etc/sudoers.d/trafficscope` kept. Only the comment lines inside a newly written rule changed; `IsInstalled()` asks sudo, it does not compare file contents, so existing rules keep working.
- **Env vars** `TS_*`: no hit contains "TrafficScope", unchanged.
- **Historical docs.** RELEASE-NOTES.md describes the already shipped 0.4.2 release and is left as is; PLAN.md and docs/runner-spec.md (which explicitly says not to rename) are unchanged.
- **Icons.** `TrafficScope.App/Resources/AppIcon.png|.icns|.ico` replaced with the Tapline icons from `docs/brand/tapline/`; file names and `avares://TrafficScope/Resources/...` URIs unchanged.

## Every hit

| Category | Decision | Location | Text (trimmed) |
|---|---|---|---|
| V1 | change | `TrafficScope.App/MainWindow.axaml:4` | `Title="TrafficScope" Width="1440" Height="900" MinWidth="1100" MinHeight="640"` |
| V1 | change | `TrafficScope.App/MainWindow.axaml:45` | `<TextBlock Text="TrafficScope" Classes="brand" VerticalAlignment="Center" />` |
| V1 | change | `TrafficScope.App/RulesWindow.axaml:3` | `Title="TrafficScope tools" Width="960" Height="680" MinWidth="760" MinHeight="520" WindowStartupLocation="C...` |
| V2 | change | `TrafficScope.App/EditWindow.axaml.cs:24` | `Hint.Text = "Sent directly from TrafficScope. The result appears in the list as Resent.";` |
| V2 | change | `TrafficScope.App/RulesWindow.axaml:152` | `<TextBlock Text="Record and Stop change your Mac's proxy settings, which normally needs your password every...` |
| V2 | change | `TrafficScope.App/RulesWindow.axaml:163` | `<TextBlock Text="TrafficScope reads HTTPS with its own certificate, which this computer trusts. If you stop...` |
| V2 | change | `TrafficScope.App/TrafficScope.App.csproj:11` | `<AssemblyTitle>TrafficScope</AssemblyTitle>` |
| V2 | change | `TrafficScope.App/ViewModels/MainViewModel.Capture.cs:102` | `Status = "Trusting the TrafficScope certificate (admin approval needed)…";` |
| V2 | change | `TrafficScope.App/ViewModels/MainViewModel.Capture.cs:111` | `Fail("Not started: the TrafficScope certificate is not trusted yet, so your apps would show certificate err...` |
| V2 | change | `TrafficScope.App/ViewModels/MainViewModel.Capture.cs:162` | `if (ok) Say("Stopped. System proxy restored; apps that are still using it keep working while TrafficScope i...` |
| V2 | change | `TrafficScope.App/ViewModels/MainViewModel.Capture.cs:41` | `+ "Allow TrafficScope to switch only the HTTP/HTTPS proxy on and off without a password. macOS asks for you...` |
| V2 | change | `TrafficScope.App/ViewModels/MainViewModel.cs:121` | `? "The TrafficScope certificate is installed and trusted. Click to check again."` |
| V2 | change | `TrafficScope.App/ViewModels/MainViewModel.cs:122` | `: "Trust the TrafficScope certificate so HTTPS can be read (needed once)";` |
| V2 | change | `TrafficScope.App/ViewModels/MainViewModel.cs:156` | `var ok = await Ui.ConfirmAsync("Reset TrafficScope?",` |
| V2 | change | `TrafficScope.App/ViewModels/MainViewModel.cs:215` | `? "Auto-stop ended the recording while you were away. Your apps keep working through TrafficScope. Switchin...` |
| V2 | change | `TrafficScope.App/ViewModels/MainViewModel.cs:216` | `: "Recording stopped, but the proxy could not be turned off. Your apps keep working while TrafficScope is o...` |
| V2 | change | `TrafficScope.App/ViewModels/MainViewModel.cs:724` | `else Fail("Certificate is not trusted yet" + (ok ? ". If it still is not trusted: open Keychain Access, log...` |
| V3 | change | `TrafficScope.App/ViewModels/MainViewModel.cs:577` | `var path = await Ui.PickSaveFileAsync($"TrafficScope-{DateTime.Now:yyyyMMdd-HHmm}.har");` |
| V4 | change | `TrafficScope.Core/CertificateService.cs:110` | `return IsTrusted(cert) ? (false, "The certificate is still trusted. Approve the system prompt, or remove Tr...` |
| V4 | change | `TrafficScope.Core/ProxyPermission.cs:30` | `return "# Installed by TrafficScope so Record/Stop can switch the HTTP/HTTPS proxy without a password.\n"` |
| V4 | change | `TrafficScope.Core/ProxyPermission.cs:31` | `+ "# Remove it in TrafficScope > Settings, or delete this file.\n"` |
| V4 | change | `TrafficScope.Core/ProxyPermission.cs:53` | `var (ok, msg) = MacShell.RunAdmin(InstallScript(user), "TrafficScope will stop asking for your password whe...` |
| V4 | change | `TrafficScope.Core/ProxyPermission.cs:75` | `var (ok, msg) = MacShell.RunAdmin($"/bin/rm -f {RulePath}", "TrafficScope will remove its proxy permission ...` |
| V4 | change | `TrafficScope.Core/SystemProxy.cs:31` | `var on = RunMac(MacCommands(true, port, services), "TrafficScope needs to set the system proxy.", true);` |
| V4 | change | `TrafficScope.Core/SystemProxy.cs:94` | `var result = RunMac(MacRestoreCommands(Services(), LoadMacBackup()), "TrafficScope needs to switch your pro...` |
| V5 | change | `TrafficScope.Core/HarExporter.cs:63` | `["creator"] = new JsonObject { ["name"] = "TrafficScope", ["version"] = AppInfo.Version },` |
| V5 | change | `TrafficScope.Core/PostmanClient.cs:72` | `["info"] = new JsonObject { ["name"] = name, ["description"] = "Requests sent from TrafficScope.", ["schema...` |
| V5 | change | `TrafficScope.Core/ProxyEngine.cs:212` | `e.GenericResponse("Request cancelled by TrafficScope breakpoint", HttpStatusCode.Forbidden, new Dictionary<...` |
| V5 | change | `TrafficScope.Core/ProxyEngine.cs:213` | `CompleteSynthetic(flow, 403, "Forbidden", "text/plain", "Request cancelled by TrafficScope breakpoint");` |
| V5 | change | `TrafficScope.Core/ProxyEngine.cs:236` | `bytes = System.Text.Encoding.UTF8.GetBytes($"TrafficScope Map Local could not read {file}: {ex.Message}"); ...` |
| V6 | change | `TrafficScope.Setup/Installer.cs:17` | `public string StartMenuLink => Path.Combine(StartMenuDir, "TrafficScope.lnk");` |
| V6 | change | `TrafficScope.Setup/Installer.cs:18` | `public string DesktopLink => Path.Combine(DesktopDir, "TrafficScope.lnk");` |
| V6 | change | `TrafficScope.Setup/Installer.cs:56` | `["DisplayName"] = "TrafficScope",` |
| V6 | change | `TrafficScope.Setup/Program.cs:29` | `if (Dialog.Show("TrafficScope is running. Close it (press Stop first if it is recording), then press Retry....` |
| V6 | change | `TrafficScope.Setup/Program.cs:40` | `$"Install TrafficScope {Installer.Version} for {Environment.UserName}?\n\n" +` |
| V6 | change | `TrafficScope.Setup/Program.cs:46` | `if (!silent && Dialog.Show("TrafficScope is installed.\n\nOpen it now?", Dialog.YesNo \| Dialog.Info) == Di...` |
| V6 | change | `TrafficScope.Setup/Program.cs:53` | `if (!silent && Dialog.Show("Remove TrafficScope from this PC?", Dialog.YesNo \| Dialog.Question) != Dialog....` |
| V6 | change | `TrafficScope.Setup/Program.cs:57` | `if (!silent && Dialog.Show("Also remove TrafficScope's certificate and your settings (favourites, rules, Po...` |
| V6 | change | `TrafficScope.Setup/Program.cs:60` | `if (!silent) Dialog.Show("TrafficScope has been removed.", Dialog.Ok \| Dialog.Info);` |
| V6 | change | `TrafficScope.Setup/TrafficScope.Setup.csproj:9` | `<AssemblyTitle>TrafficScope Setup</AssemblyTitle>` |
| V6 | change | `TrafficScope.Setup/WindowsSystem.cs:83` | `public static int Show(string text, uint type) => MessageBoxW(IntPtr.Zero, text, "TrafficScope Setup", type...` |
| V7 | change | `publish.sh:43` | `<key>CFBundleName</key><string>TrafficScope</string>` |
| V7 | change | `publish.sh:44` | `<key>CFBundleDisplayName</key><string>TrafficScope</string>` |
| V7 | change | `publish.sh:66` | `cat > "$STAGE/How to open TrafficScope.txt" <<TXT` |
| V7 | change | `publish.sh:67` | `TrafficScope ${VERSION} for Mac (Apple Silicon: M1, M2, M3, M4 and later)` |
| V7 | change | `publish.sh:69` | `1. Drag TrafficScope into the Applications folder.` |
| V7 | change | `publish.sh:73` | `System Settings > Privacy & Security > scroll down > "TrafficScope was blocked"` |
| V7 | change | `publish.sh:76` | `3. In TrafficScope press "Install certificate" and approve the macOS prompt.` |
| V7 | change | `publish.sh:81` | `- If TrafficScope ever quits while recording, open it again and press "Fix now"` |
| V7 | change | `publish.sh:86` | `hdiutil create -quiet -volname "TrafficScope ${VERSION}" -srcfolder "$STAGE" -ov -format UDZO "$DMG" 2>/dev...` |
| V7 | change | `publish.sh:87` | `\|\| diskutil image create from --format UDZO --volumeName "TrafficScope ${VERSION}" "$STAGE" "$DMG"` |
| V8 | change | `.github/workflows/release.yml:80` | `name: TrafficScope ${{ github.ref_name }}` |
| V8 | change | `README.md:1` | `# TrafficScope 0.3` |
| V8 | change | `README.md:42` | `TrafficScope decrypts HTTPS by installing its own root certificate on your computer. Use it only on devices...` |
| V8 | change | `README.md:8` | `1. Open TrafficScope. If a yellow bar says "Set up once", press **Install certificate** and approve both pr...` |
| V9 | change | `TrafficScope.Tests/ReleaseTests.cs:42` | `Assert.Equal("TrafficScope", e["DisplayName"]);` |
| V9 | change | `TrafficScope.Tests/Ui/UiTests.cs:470` | `[InlineData("Not started: the TrafficScope certificate is not trusted yet", NoticeKind.Error)]` |
| V9 | change | `TrafficScope.Tests/Ui/UiTests.cs:538` | `Assert.Equal("Reset TrafficScope?", ui.ConfirmTitle);` |
| K1 | keep | `TrafficScope.App/App.axaml.cs:5` | `namespace TrafficScope;` |
| K1 | keep | `TrafficScope.App/App.axaml:2` | `x:Class="TrafficScope.App" RequestedThemeVariant="Default">` |
| K1 | keep | `TrafficScope.App/AppIcons.cs:4` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/AppIcons.cs:6` | `namespace TrafficScope;` |
| K1 | keep | `TrafficScope.App/CompareWindow.axaml.cs:3` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/CompareWindow.axaml.cs:4` | `using TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/CompareWindow.axaml.cs:6` | `namespace TrafficScope;` |
| K1 | keep | `TrafficScope.App/CompareWindow.axaml:2` | `xmlns:vm="using:TrafficScope.ViewModels" x:Class="TrafficScope.CompareWindow"` |
| K1 | keep | `TrafficScope.App/CsvExportWindow.axaml.cs:6` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/CsvExportWindow.axaml.cs:7` | `using TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/CsvExportWindow.axaml.cs:9` | `namespace TrafficScope;` |
| K1 | keep | `TrafficScope.App/CsvExportWindow.axaml:2` | `xmlns:vm="using:TrafficScope.ViewModels" x:Class="TrafficScope.CsvExportWindow" x:DataType="vm:CsvExportVm"` |
| K1 | keep | `TrafficScope.App/EditWindow.axaml.cs:3` | `using TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/EditWindow.axaml.cs:5` | `namespace TrafficScope;` |
| K1 | keep | `TrafficScope.App/EditWindow.axaml:2` | `x:Class="TrafficScope.EditWindow" Title="Edit request" Width="860" Height="680" MinWidth="640" MinHeight="4...` |
| K1 | keep | `TrafficScope.App/MainWindow.axaml.cs:3` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/MainWindow.axaml.cs:4` | `using TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/MainWindow.axaml.cs:6` | `namespace TrafficScope;` |
| K1 | keep | `TrafficScope.App/MainWindow.axaml:2` | `xmlns:vm="using:TrafficScope.ViewModels" xmlns:core="using:TrafficScope.Core"` |
| K1 | keep | `TrafficScope.App/MainWindow.axaml:3` | `x:Class="TrafficScope.MainWindow" x:DataType="vm:MainViewModel"` |
| K1 | keep | `TrafficScope.App/Program.cs:3` | `namespace TrafficScope;` |
| K1 | keep | `TrafficScope.App/RulesWindow.axaml.cs:4` | `using TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/RulesWindow.axaml.cs:6` | `namespace TrafficScope;` |
| K1 | keep | `TrafficScope.App/RulesWindow.axaml:2` | `xmlns:vm="using:TrafficScope.ViewModels" xmlns:core="using:TrafficScope.Core" x:Class="TrafficScope.RulesWi...` |
| K1 | keep | `TrafficScope.App/ViewModels/AppItemVm.cs:6` | `namespace TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/ViewModels/CsvExportVm.cs:3` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/ViewModels/CsvExportVm.cs:5` | `namespace TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/ViewModels/ItemVms.cs:6` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/ViewModels/ItemVms.cs:8` | `namespace TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.Capture.cs:6` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.Capture.cs:8` | `namespace TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.EmptyState.cs:6` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.EmptyState.cs:8` | `namespace TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.Inspector.cs:6` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.Inspector.cs:8` | `namespace TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.Notices.cs:6` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.Notices.cs:8` | `namespace TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.Shell.cs:5` | `namespace TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.cs:6` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/ViewModels/MainViewModel.cs:8` | `namespace TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.App/ViewModels/RulesVm.cs:4` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.App/ViewModels/RulesVm.cs:6` | `namespace TrafficScope.ViewModels;` |
| K1 | keep | `TrafficScope.Core/AppCatalog.cs:4` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/AppInfo.cs:1` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/AppMatcher.cs:1` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/CertificateService.cs:4` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/CodeGen.cs:3` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/CsvExport.cs:5` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/CurlBuilder.cs:3` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/Formatting.cs:4` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/HarExporter.cs:5` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/HarImporter.cs:4` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/Inspectors.cs:5` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/LibProc.cs:4` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/Models.cs:1` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/PostmanClient.cs:6` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/PostmanSetup.cs:1` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/ProcessResolver.cs:6` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/ProxyEngine.cs:6` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/ProxyLog.cs:1` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/ProxyPermission.cs:4` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/Replayer.cs:5` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/SecretStore.cs:5` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/Settings.cs:3` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Core/SystemProxy.cs:4` | `namespace TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Setup/Installer.cs:3` | `namespace TrafficScope.Setup;` |
| K1 | keep | `TrafficScope.Setup/Program.cs:4` | `namespace TrafficScope.Setup;` |
| K1 | keep | `TrafficScope.Setup/WindowsSystem.cs:6` | `namespace TrafficScope.Setup;` |
| K1 | keep | `TrafficScope.Tests/CoreTests.cs:1` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Tests/CoreTests.cs:4` | `namespace TrafficScope.Tests;` |
| K1 | keep | `TrafficScope.Tests/CsvExportTests.cs:2` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Tests/CsvExportTests.cs:5` | `namespace TrafficScope.Tests;` |
| K1 | keep | `TrafficScope.Tests/InspectorTests.cs:3` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Tests/InspectorTests.cs:6` | `namespace TrafficScope.Tests;` |
| K1 | keep | `TrafficScope.Tests/IntegrationTests.cs:4` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Tests/IntegrationTests.cs:7` | `namespace TrafficScope.Tests;` |
| K1 | keep | `TrafficScope.Tests/PostmanTests.cs:4` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Tests/PostmanTests.cs:7` | `namespace TrafficScope.Tests;` |
| K1 | keep | `TrafficScope.Tests/ProxyPermissionTests.cs:2` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Tests/ProxyPermissionTests.cs:5` | `namespace TrafficScope.Tests;` |
| K1 | keep | `TrafficScope.Tests/ReleaseTests.cs:2` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Tests/ReleaseTests.cs:3` | `using TrafficScope.Setup;` |
| K1 | keep | `TrafficScope.Tests/ReleaseTests.cs:6` | `namespace TrafficScope.Tests;` |
| K1 | keep | `TrafficScope.Tests/Ui/UiTests.cs:12` | `[assembly: AvaloniaTestApplication(typeof(TrafficScope.Tests.Ui.TestAppBuilder))]` |
| K1 | keep | `TrafficScope.Tests/Ui/UiTests.cs:14` | `namespace TrafficScope.Tests.Ui;` |
| K1 | keep | `TrafficScope.Tests/Ui/UiTests.cs:32` | `return AppBuilder.Configure<TrafficScope.App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions {...` |
| K1 | keep | `TrafficScope.Tests/Ui/UiTests.cs:8` | `using TrafficScope.Core;` |
| K1 | keep | `TrafficScope.Tests/Ui/UiTests.cs:9` | `using TrafficScope.ViewModels;` |
| K2 | keep | `Directory.Build.props:5` | `<Product>TrafficScope</Product>` |
| K2 | keep | `TrafficScope.App/TrafficScope.App.csproj:25` | `<ProjectReference Include="..\TrafficScope.Core\TrafficScope.Core.csproj" />` |
| K2 | keep | `TrafficScope.App/TrafficScope.App.csproj:8` | `<RootNamespace>TrafficScope</RootNamespace>` |
| K2 | keep | `TrafficScope.App/TrafficScope.App.csproj:9` | `<AssemblyName>TrafficScope</AssemblyName>` |
| K2 | keep | `TrafficScope.Setup/TrafficScope.Setup.csproj:10` | `<ApplicationIcon>..\TrafficScope.App\Resources\AppIcon.ico</ApplicationIcon>` |
| K2 | keep | `TrafficScope.Setup/TrafficScope.Setup.csproj:7` | `<RootNamespace>TrafficScope.Setup</RootNamespace>` |
| K2 | keep | `TrafficScope.Setup/TrafficScope.Setup.csproj:8` | `<AssemblyName>TrafficScope-Setup</AssemblyName>` |
| K2 | keep | `TrafficScope.Tests/TrafficScope.Tests.csproj:26` | `<ProjectReference Include="..\TrafficScope.Core\TrafficScope.Core.csproj" />` |
| K2 | keep | `TrafficScope.Tests/TrafficScope.Tests.csproj:27` | `<ProjectReference Include="..\TrafficScope.App\TrafficScope.App.csproj" />` |
| K2 | keep | `TrafficScope.Tests/TrafficScope.Tests.csproj:28` | `<ProjectReference Include="..\TrafficScope.Setup\TrafficScope.Setup.csproj" />` |
| K2 | keep | `TrafficScope.sln:10` | `Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "TrafficScope.Setup", "TrafficScope.Setup\TrafficScope....` |
| K2 | keep | `TrafficScope.sln:6` | `Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "TrafficScope.Core", "TrafficScope.Core\TrafficScope.Co...` |
| K2 | keep | `TrafficScope.sln:8` | `Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "TrafficScope.Tests", "TrafficScope.Tests\TrafficScope....` |
| K3 | keep | `TrafficScope.App/MainWindow.axaml:44` | `<Image Source="avares://TrafficScope/Resources/AppIcon.png" Width="32" Height="32" />` |
| K3 | keep | `TrafficScope.App/MainWindow.axaml:5` | `Icon="avares://TrafficScope/Resources/AppIcon.png">` |
| K4 | keep | `.github/workflows/release.yml:20` | `- run: dotnet test TrafficScope.sln -c Release` |
| K4 | keep | `.github/workflows/release.yml:26` | `dist/TrafficScope-*` |
| K4 | keep | `.github/workflows/release.yml:54` | `$p = Start-Process portable/TrafficScope.exe -PassThru; Start-Sleep 12` |
| K4 | keep | `.github/workflows/release.yml:67` | `- run: dotnet test TrafficScope.sln -c Release --blame-hang-timeout 120s` |
| K4 | keep | `README.md:29` | `./publish.sh         # dist/TrafficScope-<ver>-macOS-AppleSilicon.dmg, -Windows-Setup.exe, -Windows-Portabl...` |
| K4 | keep | `publish.sh:10` | `APPPROJ="TrafficScope.App/TrafficScope.App.csproj"` |
| K4 | keep | `publish.sh:11` | `SETUPPROJ="TrafficScope.Setup/TrafficScope.Setup.csproj"` |
| K4 | keep | `publish.sh:20` | `local payload; payload="$(pwd)/dist/win-x64/TrafficScope.exe"` |
| K4 | keep | `publish.sh:22` | `cp dist/win-setup/TrafficScope-Setup.exe "dist/TrafficScope-${VERSION}-Windows-Setup.exe"` |
| K4 | keep | `publish.sh:23` | `rm -f "dist/TrafficScope-${VERSION}-Windows-Portable.zip"` |
| K4 | keep | `publish.sh:24` | `(cd dist/win-x64 && zip -q -9 "../TrafficScope-${VERSION}-Windows-Portable.zip" TrafficScope.exe)` |
| K4 | keep | `publish.sh:25` | `echo "    dist/TrafficScope-${VERSION}-Windows-Setup.exe"` |
| K4 | keep | `publish.sh:26` | `echo "    dist/TrafficScope-${VERSION}-Windows-Portable.zip"` |
| K4 | keep | `publish.sh:31` | `rm -rf dist/osx-arm64 dist/TrafficScope.app` |
| K4 | keep | `publish.sh:33` | `local APP="dist/TrafficScope.app"` |
| K4 | keep | `publish.sh:35` | `cp dist/osx-arm64/TrafficScope "$APP/Contents/MacOS/TrafficScope"` |
| K4 | keep | `publish.sh:38` | `cp TrafficScope.App/Resources/AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"` |
| K4 | keep | `publish.sh:61` | `local DMG="dist/TrafficScope-${VERSION}-macOS-AppleSilicon.dmg"` |
| K4 | keep | `publish.sh:99` | `(cd dist && shasum -a 256 TrafficScope-"${VERSION}"-* > "SHA256SUMS-${VERSION}.txt" && echo "==> checksums:...` |
| K5 | keep | `.github/workflows/release.yml:40` | `$exe = "$env:LOCALAPPDATA\Programs\TrafficScope\TrafficScope.exe"` |
| K5 | keep | `.github/workflows/release.yml:46` | `$un = "$env:LOCALAPPDATA\Programs\TrafficScope\Uninstall TrafficScope.exe"` |
| K5 | keep | `TrafficScope.Setup/Installer.cs:21` | `Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Traffi...` |
| K5 | keep | `TrafficScope.Setup/Installer.cs:29` | `public const string AppExeName = "TrafficScope.exe";` |
| K5 | keep | `TrafficScope.Setup/Installer.cs:30` | `public const string UninstallerName = "Uninstall TrafficScope.exe";` |
| K5 | keep | `TrafficScope.Setup/Installer.cs:31` | `public const string UninstallKey = "TrafficScope";` |
| K5 | keep | `TrafficScope.Setup/Program.cs:28` | `if (silent) { foreach (var p in Process.GetProcessesByName("TrafficScope")) try { p.CloseMainWindow(); p.Wa...` |
| K5 | keep | `TrafficScope.Setup/WindowsSystem.cs:12` | `public bool IsAppRunning() => Process.GetProcessesByName("TrafficScope").Length > 0;` |
| K5 | keep | `TrafficScope.Tests/ReleaseTests.cs:24` | `var p = new InstallPaths(Path.Combine(root, "Programs", "TrafficScope"), Path.Combine(root, "Start Menu"), ...` |
| K5 | keep | `TrafficScope.Tests/ReleaseTests.cs:26` | `var setup = Path.Combine(root, "TrafficScope-0.3.0-Setup.exe");` |
| K5 | keep | `publish.sh:36` | `chmod +x "$APP/Contents/MacOS/TrafficScope"` |
| K5 | keep | `publish.sh:48` | `<key>CFBundleExecutable</key><string>TrafficScope</string>` |
| K5 | keep | `publish.sh:70` | `2. Open Applications and double-click TrafficScope.` |
| K6 | keep | `TrafficScope.Core/AppCatalog.cs:105` | `? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Appl...` |
| K6 | keep | `TrafficScope.Core/AppCatalog.cs:106` | `: System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrafficScop...` |
| K6 | keep | `TrafficScope.Setup/Program.cs:96` | `var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrafficScope");` |
| K7 | keep | `README.md:45` | `macOS delete "TrafficScope Root CA" in Keychain Access).` |
| K7 | keep | `TrafficScope.Core/CertificateService.cs:10` | `public static string ExportPath(string dataDir) => Path.Combine(dataDir, "TrafficScopeRootCA.cer");` |
| K7 | keep | `TrafficScope.Core/CertificateService.cs:8` | `public const string RootName = "TrafficScope Root CA";` |
| K7 | keep | `TrafficScope.Core/ProxyEngine.cs:55` | `_proxy.CertificateManager.RootCertificateIssuerName = "TrafficScope";` |
| K7 | keep | `TrafficScope.Setup/Program.cs:91` | `foreach (var c in store.Certificates.Find(X509FindType.FindBySubjectName, "TrafficScope Root CA", false)) s...` |
| K8 | keep | `TrafficScope.Core/SecretStore.cs:10` | `const string Service = "TrafficScope";` |
| K8 | keep | `TrafficScope.Core/SecretStore.cs:39` | `return RunStdin($"add-generic-password -U -s {Service} -a {name} -l \"TrafficScope {name}\" -w {value}\n") ...` |
| K8 | keep | `TrafficScope.Core/SecretStore.cs:40` | `return Run("add-generic-password", "-U", "-s", Service, "-a", name, "-l", "TrafficScope " + name, "-w", val...` |
| K9 | keep | `TrafficScope.App/ViewModels/RulesVm.cs:180` | `_s.PostmanCollection = string.IsNullOrWhiteSpace(PostmanCollection) ? "TrafficScope" : PostmanCollection.Tr...` |
| K9 | keep | `TrafficScope.App/ViewModels/RulesVm.cs:25` | `_postmanCollection = string.IsNullOrWhiteSpace(s.PostmanCollection) ? "TrafficScope" : s.PostmanCollection;` |
| K9 | keep | `TrafficScope.Core/PostmanClient.cs:28` | `_http.DefaultRequestHeaders.UserAgent.ParseAdd("TrafficScope/" + AppInfo.Version);` |
| K9 | keep | `TrafficScope.Core/Settings.cs:87` | `public string PostmanCollection { get; set; } = "TrafficScope";` |
| K9 | keep | `TrafficScope.Tests/PostmanTests.cs:129` | `var r = await c.SaveRequestAsync("ws1", "TrafficScope", Login(), false);` |
| K9 | keep | `TrafficScope.Tests/PostmanTests.cs:138` | `var r1 = await c.SaveRequestAsync("ws2", "TrafficScope", Login(), false);` |
| K9 | keep | `TrafficScope.Tests/PostmanTests.cs:141` | `var r2 = await c.SaveRequestAsync("ws2", "TrafficScope", second, false);` |
| K9 | keep | `TrafficScope.Tests/PostmanTests.cs:149` | `Assert.Contains("Saved to Postman: TrafficScope", r2.Message);` |
| K9 | keep | `TrafficScope.Tests/PostmanTests.cs:158` | `await c.SaveRequestAsync("ws1", "TrafficScope", Login(), false);` |
| K9 | keep | `TrafficScope.Tests/PostmanTests.cs:159` | `await c.SaveRequestAsync("ws2", "TrafficScope", Login(), false);` |
| K10 | keep | `PLAN.md:1` | `# TrafficScope: plan and design (working name)` |
| K10 | keep | `RELEASE-NOTES.md:1` | `# TrafficScope 0.4.2` |
| K10 | keep | `RELEASE-NOTES.md:10` | `\| 'TrafficScope-0.4.2-Windows-Portable.zip' \| Windows x64 without installing (single 'TrafficScope.exe') \|` |
| K10 | keep | `RELEASE-NOTES.md:14` | `**Mac:** open the dmg, drag TrafficScope to Applications, open it. The first time, macOS blocks it because ...` |
| K10 | keep | `RELEASE-NOTES.md:17` | `**Windows:** run 'TrafficScope-0.4.2-Windows-Setup.exe'. If SmartScreen says "Windows protected your PC", c...` |
| K10 | keep | `RELEASE-NOTES.md:19` | `IT/silent: 'TrafficScope-0.4.2-Windows-Setup.exe /S' (add '/nodesktop' to skip the Desktop shortcut); unins...` |
| K10 | keep | `RELEASE-NOTES.md:69` | `after Stop, TrafficScope keeps passing their traffic through (without recording) until you quit it` |
| K10 | keep | `RELEASE-NOTES.md:8` | `\| 'TrafficScope-0.4.2-macOS-AppleSilicon.dmg' \| Macs with Apple Silicon (M1 and later), macOS 12+ \|` |
| K10 | keep | `RELEASE-NOTES.md:9` | `\| 'TrafficScope-0.4.2-Windows-Setup.exe' \| Windows 10/11 x64, installs for the current user (no admin rig...` |
| K10 | keep | `docs/runner-spec.md:14` | `stay 'TrafficScope'. Do not rename anything.` |
| K10 | keep | `docs/runner-spec.md:210` | `## 9. Tests (xUnit, 'TrafficScope.Tests/Runner/')` |
| K10 | keep | `docs/runner-spec.md:5` | `Core library only ('TrafficScope.Core/Runner/', namespace 'TrafficScope.Core.Runner') plus tests` |
| K10 | keep | `docs/runner-spec.md:6` | `('TrafficScope.Tests/Runner/'). No App/UI changes in phase 1. Core must not reference Avalonia.` |
| K11 | keep | `TrafficScope.App/ViewModels/MainViewModel.Capture.cs:144` | `// The proxy keeps listening as a silent pass-through until TrafficScope quits: some apps` |
| K11 | keep | `TrafficScope.App/ViewModels/MainViewModel.Capture.cs:308` | `_askWhenBack = AskWhen.Activation;   // ask again next time TrafficScope is brought to the front` |
| K11 | keep | `TrafficScope.App/ViewModels/RulesVm.cs:39` | `/// <summary>Set by the main window: removes trust in the TrafficScope root certificate.</summary>` |
| K11 | keep | `TrafficScope.Core/HarImporter.cs:6` | `/// <summary>Reads a HAR 1.2 file (saved by TrafficScope, a browser, Proxyman, Fiddler, Charles…) back into...` |
| K11 | keep | `TrafficScope.Core/SystemProxy.cs:198` | `/// Finds a system proxy that still points at a TrafficScope port nobody is listening on` |
| K11 | keep | `TrafficScope.Core/SystemProxy.cs:6` | `/// <summary>Points the OS HTTP/HTTPS proxy at TrafficScope and restores it afterwards.</summary>` |
| K11 | keep | `TrafficScope.Setup/Program.cs:67` | `/// <summary>If the proxy still points at 127.0.0.1 (TrafficScope), switch it off so the PC keeps working.<...` |
| K11 | keep | `TrafficScope.Tests/InspectorTests.cs:292` | `var dump = Formatting.HexDump(System.Text.Encoding.ASCII.GetBytes("Hello, TrafficScope!\n"));` |
| K11 | keep | `TrafficScope.Tests/IntegrationTests.cs:77` | `// Proxy variables from the machine (for example while TrafficScope itself is recording) would make curl` |
| K11 | keep | `TrafficScope.Tests/ReleaseTests.cs:111` | `[InlineData(true, "127.0.0.1:59309", true, false)]       // something is listening (TrafficScope or another...` |
