using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core;
using TrafficScope.Core.Runner;

namespace TrafficScope.ViewModels;

public enum EditMode { Compose, BreakRequest, BreakResponse }

public sealed class EditModel
{
    public EditMode Mode { get; init; }
    public string Title { get; init; } = "";
    public string Method { get; set; } = "GET";
    public string Url { get; set; } = "";
    public int Status { get; set; }
    public string Headers { get; set; } = "";
    public string Body { get; set; } = "";
    public bool Accepted { get; set; }
    public bool Abort { get; set; }
}

/// <summary>Things only the window can do (dialogs, clipboard, file pickers).</summary>
public interface IUiServices
{
    Task SetClipboardAsync(string text);
    Task<string?> PickSaveFileAsync(string suggestedName);
    Task<string?> PickOpenFileAsync();
    /// <summary>Shows the Download as CSV window; true when the user pressed Download CSV.</summary>
    Task<bool> ChooseCsvAsync(CsvExportVm model);
    Task EditAsync(EditModel model);
    Task<bool> OpenRulesAsync(AppSettings settings, int tab);
    void ShowCompare(Flow a, Flow b);
    Task<bool> ConfirmAsync(string title, string message, string confirmText);
}

public enum NoticeKind { Info, Success, Warning, Error }

public partial class MainViewModel : ObservableObject, IDisposable
{
    readonly ProxyEngine _engine = new(FavoritesStore.DataDir);
    readonly FavoritesStore _store = new();
    readonly SettingsStore _settingsStore = new();
    /// <summary>Oldest requests are dropped beyond this, so a long session cannot use unlimited memory.</summary>
    public const int MaxFlows = 5000;
    readonly List<FlowVm> _all = new();
    long _seq;
    readonly Dictionary<Flow, FlowVm> _byFlow = new();
    bool _countsQueued;
    public int DroppedFlows { get; private set; }
    readonly Dictionary<string, bool> _selected = new();
    readonly Dictionary<string, AppEntry> _favorites = new();
    readonly Dictionary<string, int> _counts = new();
    List<AppEntry> _running = new(), _installed = new();
    readonly DispatcherTimer _appTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    CancellationTokenSource? _toastCts;
    List<FlowVm> _multi = new();

    public IUiServices? Ui { get; set; }
    public AppSettings Settings { get; private set; }

    public ObservableCollection<AppItemVm> Favorites { get; } = new();
    public ObservableCollection<AppItemVm> Others { get; } = new();
    public FlowList Flows { get; } = new();
    public ObservableCollection<JsonNodeVm> RequestTree { get; } = new();
    public ObservableCollection<JsonNodeVm> ResponseTree { get; } = new();
    public ObservableCollection<NameValue> RequestHeaders { get; } = new();
    public ObservableCollection<NameValue> ResponseHeaders { get; } = new();
    public ObservableCollection<NameValue> QueryParams { get; } = new();
    public ObservableCollection<NameValue> FormFields { get; } = new();
    public ObservableCollection<NameValue> RequestCookies { get; } = new();
    public ObservableCollection<NameValue> ResponseCookies { get; } = new();
    public ObservableCollection<NameValue> TimingRows { get; } = new();

    [ObservableProperty] bool _isCapturing;
    [ObservableProperty] bool _isPaused;
    [ObservableProperty] bool _showInstalled;
    [ObservableProperty] bool _certTrusted = true;
    [ObservableProperty] string _appSearch = "";
    [ObservableProperty] string _filterText = "";
    [ObservableProperty] FlowFilterKind _filterKind = FlowFilterKind.All;
    [ObservableProperty] string _status = "Pick one or more apps, then press Record.";
    [ObservableProperty] string _toast = "";
    [ObservableProperty] FlowVm? _selectedFlow;
    [ObservableProperty] string _requestHexText = "";
    [ObservableProperty] string _responseHexText = "";
    [ObservableProperty] string _requestText = "";
    [ObservableProperty] string _responseText = "";
    [ObservableProperty] string _requestBodyText = "";
    [ObservableProperty] string _responseBodyText = "";
    [ObservableProperty] string _requestHeadersText = "";
    [ObservableProperty] string _responseHeadersText = "";
    [ObservableProperty] bool _showTree = true;
    [ObservableProperty] string _jwtText = "";
    [ObservableProperty] Bitmap? _responseImage;
    [ObservableProperty] string _selectedSummary = "No apps selected";
    [ObservableProperty] string _recordingText = "";
    [ObservableProperty] string _footerText = "";
    [ObservableProperty] string _breakpointBanner = "";

    [ObservableProperty] string _recordPillText = "Record";
    public string PauseText => IsPaused ? "Resume" : "Pause";
    public bool HasSelection => SelectedFlow != null;
    public bool CanCompare => _multi.Count == 2;
    public bool RequestIsJson => RequestTree.Count > 0 && ShowTree;
    public bool ResponseIsJson => ResponseTree.Count > 0 && ShowTree && ResponseImage == null;
    public bool RequestIsText => !RequestIsJson;
    public bool ResponseIsText => !ResponseIsJson && ResponseImage == null;
    public bool HasResponseImage => ResponseImage != null;
    /// <summary>
    /// The request or the response has a JSON tree (shown or not): the tree/text toggle and Expand all / Collapse all
    /// act on both trees, so they are shown only then, not for binary or empty bodies.
    /// </summary>
    public bool HasJsonTree => RequestTree.Count > 0 || (ResponseTree.Count > 0 && ResponseImage == null);
    public bool HasJwt => JwtText.Length > 0;
    public bool HasForm => FormFields.Count > 0;
    public bool HasQuery => QueryParams.Count > 0;
    public bool HasParams => HasForm || HasQuery;
    public bool NoParams => !HasParams;
    public string CertButtonText => CertTrusted ? "Verified" : "Install certificate";
    public string CertButtonTip => CertTrusted
        ? "The Tapline certificate is installed and trusted. Click to check again."
        : "Trust the Tapline certificate so HTTPS can be read (needed once)";

    public bool ShowTunnels { get => Settings.ShowTunnels; set { Settings.ShowTunnels = value; SaveSettings(); ApplyFilter(); OnPropertyChanged(); } }
    public bool FullUrls { get => Settings.ShowFullUrls; set { Settings.ShowFullUrls = value; SaveSettings(); OnPropertyChanged(); OnPropertyChanged(nameof(FullUrlsTip)); } }
    public string FullUrlsTip => FullUrls ? "Show each address on one line" : "Show the full addresses";
    [RelayCommand] void ToggleFullUrls() => FullUrls = !FullUrls;
    public bool MaskSecrets { get => Settings.MaskSecrets; set { Settings.MaskSecrets = value; SaveSettings(); OnPropertyChanged(); } }
    public string TreeToggleText => ShowTree ? "Raw" : "Tree";
    public int TunnelCount => Stats.Tunnels;
    public string TunnelText => $"Show tunnels ({TunnelCount})";
    public string AllChip => $"All {Stats.Visible}";
    public string ErrorsChip => $"Errors {Stats.Errors}";

    /// <summary>Counts shown in the chips and the footer, computed in one pass and only again after the list changed.</summary>
    readonly record struct FlowStats(int Tunnels, int Visible, int Errors, long Bytes);
    FlowStats _stats;
    bool _statsDirty = true;
    FlowStats Stats
    {
        get
        {
            if (!_statsDirty) return _stats;
            int tunnels = 0, visible = 0, errors = 0; long bytes = 0;
            foreach (var f in _all)
            {
                if (f.Flow.IsTunnel) { tunnels++; continue; }
                visible++;
                if (f.IsError) errors++;
                bytes += (long)(f.Flow.ResponseBody?.Length ?? 0) + (f.Flow.RequestBody?.Length ?? 0);
            }
            _statsDirty = false;
            return _stats = new FlowStats(tunnels, visible, errors, bytes);
        }
    }
    public string RulesSummary
    {
        get
        {
            var parts = new List<string>();
            var m = Settings.Mocks.Count(x => x.Enabled); var b = Settings.Breakpoints.Count(x => x.Enabled);
            if (m > 0) parts.Add($"{m} mock{(m == 1 ? "" : "s")}");
            if (b > 0) parts.Add($"{b} breakpoint{(b == 1 ? "" : "s")}");
            var maps = Settings.Maps.Count(x => x.Enabled);
            if (maps > 0) parts.Add($"{maps} map{(maps == 1 ? "" : "s")}");
            if (Settings.DelayMs > 0) parts.Add($"+{Settings.DelayMs} ms delay");
            if (Settings.DecryptOnlyHosts.Count > 0) parts.Add("decrypt-only list");
            return parts.Count == 0 ? "" : "Active: " + string.Join(", ", parts);
        }
    }
    public bool HasRules => RulesSummary.Length > 0;

    public string StartHintText => CertTrusted
        ? "No requests yet. Pick apps on the left, press Record, then use your app."
        : "First press Install certificate (top right) once. Then pick apps on the left, press Record and use your app.";

    [RelayCommand]
    async Task ResetAll()
    {
        if (Ui == null) return;
        var ok = await Ui.ConfirmAsync("Reset Tapline?",
            "This clears the recorded requests, mocks, breakpoints, map rules, the decrypt-only list, slow network, theme and the other settings, " +
            "and disconnects Postman.\n\nYour favourite apps and the apps you switched on are kept. The certificate stays installed.",
            "Reset all");
        if (!ok) return;
        Clear();
        FilterText = ""; FilterKind = FlowFilterKind.All;
        var d = new AppSettings();
        Settings.Theme = d.Theme; Settings.MaskSecrets = d.MaskSecrets; Settings.ShowTunnels = d.ShowTunnels; Settings.DelayMs = d.DelayMs;
        Settings.DecryptOnlyHosts = d.DecryptOnlyHosts; Settings.Mocks = d.Mocks; Settings.Breakpoints = d.Breakpoints; Settings.Maps = d.Maps;
        FullUrls = d.ShowFullUrls;
        Settings.AutoStopWhenIdle = d.AutoStopWhenIdle; Settings.AutoStopMinutes = d.AutoStopMinutes; OnPropertyChanged(nameof(AutoStop));
        Settings.PostmanWorkspaceId = d.PostmanWorkspaceId; Settings.PostmanWorkspaceName = d.PostmanWorkspaceName;
        Settings.PostmanCollection = d.PostmanCollection; Settings.PostmanUser = d.PostmanUser;
        try { PostmanSetup.DeleteKey(); } catch { }
        SaveSettings();
        ApplyTheme();
        ApplyFilter();
        Status = "Everything was reset. Your favourites and selected apps were kept.";
    }

    public MainViewModel()
    {
        Settings = _settingsStore.Load();
        _engine.ApplySettings(Settings);
        foreach (var f in _store.Load()) _favorites[f.Key] = f;
        _engine.FlowStarted += f => QueueFromEngine(f, started: true);
        _engine.FlowUpdated += f => QueueFromEngine(f, started: false);
        _engine.BreakpointHandler = OnBreakpoint;
        JsonNodeVm.CsvHandler = DownloadNodeCsv;
        JsonNodeVm.CopyHandler = CopyNode;
        RulesVm.RemoveCertificate = () => IsCapturing
            ? (false, "Press Stop first. Removing the certificate while recording would break the apps being recorded.")
            : CertificateService.Remove(_engine.RootCertificate!, FavoritesStore.DataDir);
        _appTimer.Tick += async (_, _) => await RefreshAppsAsync();
        _appTimer.Start();
        _clock.Tick += (_, _) => { _statsDirty = true; Tick(); };   // bodies can grow in place; the footer catches up every second
        _clock.Start();
        _ = InitAsync();
        Tick();
    }

    async Task InitAsync()
    {
        _installed = await Task.Run(AppCatalog.GetInstalled);
        await RefreshAppsAsync();
        await CheckCertAsync();
        await CheckLeftoverProxyAsync();
        TellAboutOldFolder();
    }

    /// <summary>Read-only. Leftover is null when the setting could not be read: neither "still on" nor "off".</summary>
    public static Func<(bool? Leftover, string Detail)> DetectLeftoverProxy { get; set; } = SystemProxy.DetectLeftover;
    public static Func<(bool Ok, string Message)> RestoreProxy { get; set; } = SystemProxy.Disable;
    [ObservableProperty] string _leftoverProxy = "";
    public bool HasLeftoverProxy => LeftoverProxy.Length > 0 || ProxyStillOn;
    /// <summary>Stop ran but the system proxy could not be switched off (for example the password prompt was cancelled).</summary>
    [ObservableProperty] bool _proxyStillOn;
    /// <summary>Recording has ended and the proxy is being switched off (a password prompt may be open): it is still on until that is confirmed.</summary>
    [ObservableProperty] bool _switchingOff;
    public string LeftoverTitle => ProxyStillOn ? "Your system proxy is still switched on"
        : "Your proxy is still switched on, but nothing is answering on it";
    public string LeftoverDetail => ProxyStillOn
        ? _stoppedWhileAway && _awayRestoresEarlierProxy
            ? "Auto-stop ended the recording while you were away. Your apps keep working through Tapline. Putting back the proxy you had before recording (for example a company proxy) needs your Mac password, so Tapline asks now that you are back."
        : _stoppedWhileAway
            ? "Auto-stop ended the recording while you were away. Your apps keep working through Tapline. Switching the proxy off needs your Mac password, so Tapline asks now that you are back. To let Auto-stop do it alone, allow it in Settings > Proxy permission."
            : "Recording stopped, but the proxy could not be turned off. Your apps keep working while Tapline is open; turn it off before you quit."
        : "A previous session did not close properly, so some apps may have no internet. Proxy: " + LeftoverProxy;
    public string LeftoverButtonText => ProxyStillOn ? "Turn proxy off" : "Fix now";
    partial void OnLeftoverProxyChanged(string value) => NotifyLeftover();
    partial void OnProxyStillOnChanged(bool value) => NotifyLeftover();
    void NotifyLeftover()
    {
        foreach (var p in new[] { nameof(HasLeftoverProxy), nameof(LeftoverTitle), nameof(LeftoverDetail), nameof(LeftoverButtonText) })
            OnPropertyChanged(p);
    }

    public Task CheckLeftoverProxyAsync() => LeftoverCheckedAsync();

    /// <summary>False when the setting could not be read; what was known before then stays.</summary>
    async Task<bool> LeftoverCheckedAsync()
    {
        if (IsCapturing) { LeftoverProxy = ""; return true; }
        var (left, detail) = await Task.Run(DetectLeftoverProxy);
        if (IsCapturing) { LeftoverProxy = ""; return true; }   // Record was pressed meanwhile and replaced it
        if (left is not { } known) return false;
        LeftoverProxy = known ? detail : "";
        return true;
    }

    [RelayCommand]
    async Task FixLeftoverProxy()
    {
        if (ProxyStillOn) { _lastAsked = Now(); await TurnProxyOffNowAsync(); await CheckLeftoverProxyAsync(); return; }
        // Look again first: it may have been fixed or replaced since, and switching off now would undo that.
        var known = await LeftoverCheckedAsync();
        if (Busy || SwitchingOff) return;
        if (!known) { Fail("Could not check the system proxy, so nothing was changed. Try again in a moment."); return; }
        if (!HasLeftoverProxy) { Say("The dead proxy is no longer set. Nothing needed changing.", NoticeKind.Success); return; }
        var (ok, msg) = await RunSwitch(RestoreProxy);
        if (Busy) return;
        if (ok) LeftoverProxy = "";
        await CheckLeftoverProxyAsync();
        if (ok && !HasLeftoverProxy) Say("Proxy turned off. Your apps connect directly again.", NoticeKind.Success);
        else Fail("Could not turn the proxy off. " + msg);
    }

    public async Task CheckCertAsync()
    {
        try
        {
            _engine.EnsureRootCertificate();
            var cert = _engine.RootCertificate!;
            CertTrusted = await Task.Run(() => CertificateService.IsTrusted(cert));
        }
        catch { CertTrusted = false; }
    }

    partial void OnCertTrustedChanged(bool value)
    {
        OnPropertyChanged(nameof(CertButtonText)); OnPropertyChanged(nameof(CertButtonTip));
        OnPropertyChanged(nameof(StartHintText));
    }
    partial void OnIsCapturingChanged(bool value) { if (value) _lastActivity = Now(); }
    partial void OnIsPausedChanged(bool value)
    {
        _engine.Paused = value;
        _lastActivity = Now();   // the idle clock waits while paused and starts again on resume
        OnPropertyChanged(nameof(PauseText));
    }

    /// <summary>"Copy value" in the JSON tree: a value as text, or an object or list as its JSON.</summary>
    async Task CopyNode(JsonNodeVm node)
    {
        if (!node.IsContainer) { await Copy(node.PlainValue, "Value copied"); return; }
        var f = Sel;
        var body = node.IsRequest ? f?.RequestBody : f?.ResponseBody;
        var json = await Task.Run(() => CsvExport.JsonAt(body, node.Path));
        if (!ReferenceEquals(Sel, f) || json == null) return;
        if (json.Length > Formatting.LargeBodyBytes) { Say($"This {(node.IsArray ? "list" : "object")} is too large to copy. Download it as CSV, or save the body to a file.", NoticeKind.Warning); return; }
        await Copy(json, node.IsArray ? "List copied as JSON" : "Object copied as JSON");
    }
    partial void OnShowInstalledChanged(bool value) { RebuildApps(); OnPropertyChanged(nameof(ShowRunningTab)); }
    public bool ShowRunningTab => !ShowInstalled;
    partial void OnAppSearchChanged(string value) => RebuildApps();
    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnFilterKindChanged(FlowFilterKind value)
    {
        ApplyFilter();
        foreach (var p in new[] { nameof(IsAllFilter), nameof(IsErrorsFilter), nameof(IsJsonFilter), nameof(IsImagesFilter), nameof(IsSlowFilter) }) OnPropertyChanged(p);
    }
    public bool IsAllFilter => FilterKind == FlowFilterKind.All;
    public bool IsErrorsFilter => FilterKind == FlowFilterKind.Errors;
    public bool IsJsonFilter => FilterKind == FlowFilterKind.Json;
    public bool IsImagesFilter => FilterKind == FlowFilterKind.Images;
    public bool IsSlowFilter => FilterKind == FlowFilterKind.Slow;
    partial void OnShowTreeChanged(bool value) { OnPropertyChanged(nameof(TreeToggleText)); NotifyBodyViews(); }
    partial void OnJwtTextChanged(string value) => OnPropertyChanged(nameof(HasJwt));
    partial void OnResponseImageChanged(Bitmap? oldValue, Bitmap? newValue)
    {
        NotifyBodyViews();
        // A bitmap holds native memory that only a finalizer would free otherwise. Dispose the old one once the view
        // has switched to the new image (after the next render), not while it may still be drawn.
        if (oldValue != null && !ReferenceEquals(oldValue, newValue))
            Dispatcher.UIThread.Post(oldValue.Dispose, DispatcherPriority.Background);
    }
    partial void OnSelectedFlowChanged(FlowVm? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        if (_inspectorHold == 0) LoadInspector();   // while held (a batch of changes), it loads once at the end
    }

    void NotifyBodyViews()
    {
        foreach (var p in new[] { nameof(RequestIsJson), nameof(ResponseIsJson), nameof(RequestIsText), nameof(ResponseIsText), nameof(HasResponseImage), nameof(HasJsonTree) })
            OnPropertyChanged(p);
    }

    void Tick()
    {
        RecordingText = IsCapturing && _engine.CaptureStartedAt is { } t
            ? (IsPaused ? "Paused " : "Recording ") + (DateTime.Now - t).ToString(@"mm\:ss") : "";
        RecordPillText = IsCapturing && _engine.CaptureStartedAt is { } t2
            ? "Stop  ·  " + (IsPaused ? "paused " : "") + (DateTime.Now - t2).ToString(@"mm\:ss") : "Record";
        var stats = Stats;
        var apps = SelectedKeys().Length;
        // the counts first: a small window cuts the end, and the Record button already shows whether it is capturing
        FooterText = $"{stats.Visible} request{(stats.Visible == 1 ? "" : "s")}  ·  {Formatting.Size(stats.Bytes)}  ·  {(IsCapturing ? (IsPaused ? "Paused" : "Capturing") : "Not capturing")}  ·  {apps} app{(apps == 1 ? "" : "s")}"
            + (IsCapturing ? $"  ·  {_engine.IgnoredConnections} other-app connections ignored" : "")
            + (DroppedFlows > 0 ? $"  ·  oldest {DroppedFlows} removed (keeps the latest {MaxFlows})" : "")
            + (AutoStopRemainingMinutes is { } left ? $"  ·  auto-stop in {left} min if idle" : "");
        CheckAutoStop();
    }

    // ---------- apps ----------
    /// <summary>Lists the running apps; tests replace it.</summary>
    public static Func<Task<List<AppEntry>>> GetRunningApps { get; set; } = AppCatalog.GetRunningAsync;
    bool _refreshingApps;

    /// <summary>
    /// Runs every 5 seconds from the timer (an async void handler): a failure must not end the app, and the next tick
    /// simply tries again. A tick that comes while the previous list is still being read is skipped.
    /// </summary>
    public async Task RefreshAppsAsync()
    {
        if (_refreshingApps) return;
        _refreshingApps = true;
        List<AppEntry> running;
        try { running = await GetRunningApps(); }
        catch (Exception ex) { ProxyLog.Write("could not list the running apps: " + ex.Message); return; }
        finally { _refreshingApps = false; }
        if (running.Count == _running.Count && running.Select(r => r.Key).SequenceEqual(_running.Select(r => r.Key))) return;
        _running = running;
        RebuildApps();
    }

    bool Selected(string key) => _selected.TryGetValue(key, out var s) && s;
    bool IsRunningKey(string key) => _running.Any(r => r.Key == key || AppMatcher.Matches(r.Key, key));

    void RebuildApps()
    {
        var q = AppSearch.Trim();
        bool Match(AppEntry a) => q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase);
        var source = ShowInstalled ? _installed.Select(i => i with { IsRunning = IsRunningKey(i.Key) }) : _running;

        AppItemVm Make(AppEntry a, bool run)
        {
            var vm = new AppItemVm(a.Name, a.Key, run, Selected(a.Key), _favorites.ContainsKey(a.Key), OnSelectionChanged, OnFavoriteToggled)
            { Count = _counts.TryGetValue(a.Key, out var c) ? c : 0 };
            _ = LoadIcon(vm);
            return vm;
        }

        Favorites.Clear();
        foreach (var f in _favorites.Values.Where(Match).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            Favorites.Add(Make(f, IsRunningKey(f.Key)));
        Others.Clear();
        foreach (var a in source.Where(a => !_favorites.ContainsKey(a.Key) && Match(a)))
            Others.Add(Make(a, a.IsRunning));
        UpdateSummary();
    }

    static async Task LoadIcon(AppItemVm vm)
    {
        var bmp = await AppIcons.GetAsync(vm.Key);
        if (bmp != null) Dispatcher.UIThread.Post(() => vm.Icon = bmp);
    }

    void OnSelectionChanged(AppItemVm item)
    {
        _selected[item.Key] = item.IsSelected;
        foreach (var other in Favorites.Concat(Others).Where(o => o.Key == item.Key && o != item))
            if (other.IsSelected != item.IsSelected) other.IsSelected = item.IsSelected;
        if (IsCapturing) _engine.SetSelectedApps(SelectedKeys());
        UpdateSummary();
    }

    void OnFavoriteToggled(AppItemVm item)
    {
        if (!_favorites.Remove(item.Key)) _favorites[item.Key] = new AppEntry(item.Name, item.Key);
        if (_store.Save(_favorites.Values) is { } error) Fail("Could not save your favourite apps: " + error);
        RebuildApps();
    }

    string[] SelectedKeys() => _selected.Where(kv => kv.Value).Select(kv => kv.Key).ToArray();

    void UpdateSummary()
    {
        var n = SelectedKeys().Length;
        SelectedSummary = n == 0 ? "No apps selected" : n == 1 ? "1 app selected" : $"{n} apps selected";
    }

    [RelayCommand] void ShowRunning() => ShowInstalled = false;
    [RelayCommand] void ShowInstalledApps() => ShowInstalled = true;

    // ---------- flows ----------
    public void AddFlow(Flow f) => AddFlows(new[] { f });

    /// <summary>
    /// Adds requests in order. The result is exactly what adding them one by one gives (the oldest beyond
    /// <see cref="MaxFlows"/> are dropped; a dropped selected row hands the selection to the next row of the list;
    /// with nothing selected the new request is selected), but the list, the selection and the inspector change once
    /// per batch instead of once per request.
    /// </summary>
    public void AddFlows(IReadOnlyList<Flow> flows)
    {
        if (flows.Count == 0) return;
        HoldInspector();
        try
        {
            var added = new List<FlowVm>(flows.Count);
            HashSet<string>? countedKeys = null;
            foreach (var f in flows)
            {
                if (IsCapturing && f.Source.Length == 0) _lastActivity = Now();   // replays and opened files do not count as activity
                var vm = new FlowVm(f) { Seq = ++_seq };
                vm.Listed = Passes(vm);
                added.Add(vm);
                if (f.Process != null)
                {
                    var key = _selected.Keys.FirstOrDefault(k => AppMatcher.Matches(f.Process.Path, k));
                    if (key != null)
                    {
                        _counts[key] = _counts.TryGetValue(key, out var c) ? c + 1 : 1;
                        (countedKeys ??= new()).Add(key);
                    }
                }
            }
            if (countedKeys != null)
                foreach (var a in Favorites.Concat(Others).Where(a => countedKeys.Contains(a.Key))) a.Count = _counts[a.Key];

            // Walk the combined list (current rows, then the new ones) as if they were added one at a time.
            var existing = _all.Count;
            FlowVm At(int i) => i < existing ? _all[i] : added[i - existing];
            var sel = SelectedFlow;
            var dropTo = 0;      // rows [0, dropTo) of the combined list are dropped
            for (var i = existing; i < existing + added.Count; i++)
            {
                if (i + 1 - dropTo > MaxFlows)
                {
                    var gone = At(dropTo++);
                    if (ReferenceEquals(gone, sel))
                    {
                        // The grid moves the selection to the next row of the list (the new request is not in it yet).
                        sel = null;
                        for (var j = dropTo; j < i; j++) if (At(j).Listed) { sel = At(j); break; }
                    }
                }
                sel ??= At(i);
            }

            var droppedOld = Math.Min(dropTo, existing);
            var droppedNew = dropTo - droppedOld;
            var kept = droppedNew == 0 ? added : added.GetRange(droppedNew, added.Count - droppedNew);
            // Rows of the list that are dropped are its first rows (the list keeps the order of _all).
            var removeFromList = 0;
            while (removeFromList < Flows.Count && Flows[removeFromList].Seq < (dropTo < existing ? _all[dropTo].Seq : kept.Count > 0 ? kept[0].Seq : long.MaxValue))
                removeFromList++;
            for (var i = 0; i < droppedOld; i++) { _byFlow.Remove(_all[i].Flow); _all[i].Listed = false; }
            if (droppedOld > 0) _all.RemoveRange(0, droppedOld);
            for (var i = 0; i < droppedNew; i++) added[i].Listed = false;
            foreach (var vm in kept) { _all.Add(vm); _byFlow[vm.Flow] = vm; }
            DroppedFlows += dropTo;
            _statsDirty = true;

            if (removeFromList > 0 && removeFromList == Flows.Count)
            {
                // Every row is replaced (for example a large file was opened): one Reset instead of thousands of events.
                Flows.ReplaceAll(kept.Where(v => v.Listed));
                SelectedFlow = sel;
            }
            else
            {
                if (ReferenceEquals(SelectedFlow, sel))
                {
                    // Same order as before: old rows out, then new rows in (the grid handles it fastest this way).
                    for (var i = 0; i < removeFromList; i++) Flows.RemoveAt(0);
                    foreach (var vm in kept) if (vm.Listed) Flows.Add(vm);
                }
                else
                {
                    foreach (var vm in kept) if (vm.Listed) Flows.Add(vm);
                    SelectedFlow = sel;     // before removing, so the grid never picks a row itself
                    for (var i = 0; i < removeFromList; i++) Flows.RemoveAt(0);
                }
            }
        }
        finally { ReleaseInspector(); }
        NotifyCounts();
    }

    void UpdateFlow(Flow f)
    {
        if (!_byFlow.TryGetValue(f, out var vm)) return;
        vm.Refresh();
        _statsDirty = true;
        // The answer can change whether the request passes the filter (Errors, JSON, a status or body search).
        var passes = Passes(vm);
        if (passes && !vm.Listed)
        {
            var at = Flows.SearchSeq(vm.Seq);
            if (at < 0) Flows.Insert(~at, vm);
            vm.Listed = true;
        }
        else if (!passes && vm.Listed && !ReferenceEquals(vm, SelectedFlow))   // the request being inspected stays until the next search
        {
            var at = Flows.SearchSeq(vm.Seq);
            if (at >= 0) Flows.RemoveAt(at);
            vm.Listed = false;
        }
        if (SelectedFlow == vm) LoadInspector();
        NotifyCounts();
    }

    // ---------- requests arriving from the proxy ----------
    readonly System.Collections.Concurrent.ConcurrentQueue<(Flow Flow, bool Started)> _incoming = new();
    int _drainQueued;

    /// <summary>
    /// Called on proxy threads. Requests and their answers are queued and handled together in one job on the screen
    /// thread, in the order they happened, so a burst of traffic updates the list once.
    /// </summary>
    public void QueueFromEngine(Flow f, bool started)
    {
        _incoming.Enqueue((f, started));
        if (Interlocked.Exchange(ref _drainQueued, 1) == 0) Dispatcher.UIThread.Post(DrainIncoming);
    }

    void DrainIncoming()
    {
        Volatile.Write(ref _drainQueued, 0);
        var batch = new List<Flow>();
        HashSet<Flow>? pending = null;
        HoldInspector();
        try
        {
            while (_incoming.TryDequeue(out var item))
            {
                if (item.Started) { batch.Add(item.Flow); (pending ??= new()).Add(item.Flow); }
                else if (pending == null || !pending.Contains(item.Flow)) UpdateFlow(item.Flow);
                // else: the request is still waiting in this batch; it is added with its answer already in it
            }
            AddFlows(batch);
        }
        finally { ReleaseInspector(); }
    }

    /// <summary>Counts are recomputed once per burst of traffic, not once per request.</summary>
    void NotifyCounts()
    {
        if (_countsQueued) return;
        _countsQueued = true;
        Dispatcher.UIThread.Post(FlushCounts, DispatcherPriority.Background);
    }

    void FlushCounts()
    {
        _countsQueued = false;
        OnPropertyChanged(nameof(AllChip)); OnPropertyChanged(nameof(ErrorsChip));
        OnPropertyChanged(nameof(TunnelText)); OnPropertyChanged(nameof(TunnelCount));
        NotifyEmptyState();
        Tick();
    }

    bool Passes(FlowVm f) => _matcher(f.Flow, ShowTunnels);

    Func<Flow, bool, bool> _matcher = (f, tunnels) => tunnels || !f.IsTunnel;
    void BuildMatcher()
    {
        var kind = FilterKind;
        var text = FlowFilter.CompileText(FilterText);
        _matcher = (f, tunnels) => (tunnels || !f.IsTunnel) && FlowFilter.Matches(f, kind) && text(f);
    }

    void ApplyFilter()
    {
        BuildMatcher();
        HoldInspector();
        try
        {
            var keep = SelectedFlow;
            var rows = new List<FlowVm>(_all.Count);
            foreach (var f in _all) { f.Listed = Passes(f); if (f.Listed) rows.Add(f); }
            Flows.ReplaceAll(rows);
            if (keep != null && keep.Listed) SelectedFlow = keep;
        }
        finally { ReleaseInspector(); }
        NotifyEmptyState();
    }

    [RelayCommand] void SetFilter(string kind) => FilterKind = Enum.Parse<FlowFilterKind>(kind);

    public void SetMultiSelection(IEnumerable<FlowVm> items)
    {
        _multi = items.ToList();
        OnPropertyChanged(nameof(CanCompare));
    }

    // ---------- copy ----------
    async Task Copy(string text, string message)
    {
        if (Ui != null) await Ui.SetClipboardAsync(text);
        await ShowToast(message);
    }

    /// <summary>Cancels and disposes the previous source (its waits end as cancelled) and stores a new one.</summary>
    static CancellationToken Renew(ref CancellationTokenSource? cts)
    {
        cts?.Cancel(); cts?.Dispose();
        cts = new CancellationTokenSource();
        return cts.Token;
    }

    static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        cts?.Cancel(); cts?.Dispose();
        cts = null;
    }

    public async Task ShowToast(string message)
    {
        var token = Renew(ref _toastCts);
        Toast = message;
        Notify(message, NoticeKind.Success);
        try { await Task.Delay(2500, token); Toast = ""; } catch (TaskCanceledException) { }
    }

    Flow? Sel => SelectedFlow?.Flow;
    bool M => Settings.MaskSecrets;
    string Hdr(IEnumerable<KeyValuePair<string, string>> h) => string.Join("\n", Redactor.Apply(h, M).Select(x => $"{x.Key}: {x.Value}"));

    [RelayCommand] Task CopyRequest() => Sel == null ? Task.CompletedTask : Copy(Formatting.RawRequest(Sel, true, M), "Request copied");
    [RelayCommand] Task CopyResponse() => Sel == null ? Task.CompletedTask : Copy(Formatting.RawResponse(Sel, true, M), "Response copied");
    [RelayCommand] Task CopyRequestBody() => CopyOrSaveBody(true);
    [RelayCommand] Task CopyResponseBody() => CopyOrSaveBody(false);
    [RelayCommand] Task CopyRequestHeaders() => Sel == null ? Task.CompletedTask : Copy(Hdr(Sel.RequestHeaders), "Request headers copied");
    [RelayCommand] Task CopyResponseHeaders() => Sel == null ? Task.CompletedTask : Copy(Hdr(Sel.ResponseHeaders), "Response headers copied");
    [RelayCommand] Task CopyUrl() => Sel == null ? Task.CompletedTask : Copy(Sel.Url, "URL copied");
    [RelayCommand] Task CopyCurl() => Sel == null ? Task.CompletedTask : Copy(CurlBuilder.Build(Sel, M), "cURL copied");
    [RelayCommand] Task CopyJwt() => JwtText.Length == 0 ? Task.CompletedTask : Copy(JwtText, "Token details copied");

    [RelayCommand]
    async Task SendToPostman()
    {
        if (Sel == null) { await ShowToast("Select a request first."); return; }
        if (Sel.IsTunnel) { await ShowToast("Tunnels are not decrypted, so there is no request to send."); return; }
        var key = PostmanSetup.GetKey();
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(Settings.PostmanWorkspaceId))
        {
            await ShowToast("Connect Postman once in Settings, then Send to Postman saves requests there.");
            await OpenRules(2);
            if (string.IsNullOrEmpty(Settings.PostmanWorkspaceId)) return;
            key = PostmanSetup.GetKey();
            if (string.IsNullOrEmpty(key)) return;
        }
        var flow = Sel;
        Toast = "Saving to Postman…";
        using var client = PostmanSetup.ClientFactory(key);
        var r = await client.SaveRequestAsync(Settings.PostmanWorkspaceId, Settings.PostmanCollection, flow, M);
        if (r.Ok)
        {
            Status = $"{r.Message} (workspace {Settings.PostmanWorkspaceName}). Open it in Postman and press Send.";
            await ShowToast(r.Message + (M ? " (secrets masked)" : "") + ". Opening Postman…");
            OpenPostmanApp();
        }
        else Fail(r.Message);
    }

    public Action OpenPostmanApp { get; set; } = PostmanLauncher.Open;

    // ---------- replay, edit, compare, save ----------
    [RelayCommand]
    async Task Replay()
    {
        if (Sel == null || Sel.IsTunnel) return;
        var r = await Replayer.ReplayAsync(Sel, _engine.NextId());
        AddFlow(r);
        SelectedFlow = _all.Last();
        await ShowToast(r.Error == null ? $"Replayed: {r.StatusCode}" : "Replay failed: " + r.Error);
    }

    [RelayCommand]
    async Task EditAndResend()
    {
        if (Ui == null) return;
        var src = Sel;
        var m = new EditModel
        {
            Mode = EditMode.Compose, Title = "Edit and resend",
            Method = src?.Method ?? "GET", Url = src?.Url ?? "https://",
            Headers = src == null ? "" : string.Join("\n", src.RequestHeaders.Select(h => $"{h.Key}: {h.Value}")),
            Body = src?.RequestBody is { Length: > 0 } b ? System.Text.Encoding.UTF8.GetString(b) : "",
        };
        await Ui.EditAsync(m);
        if (!m.Accepted) return;
        if (!Uri.TryCreate(m.Url, UriKind.Absolute, out _)) { await ShowToast("That URL is not valid."); return; }
        var headers = Formatting.ParseHeaders(m.Headers);
        var r = await Replayer.SendAsync(_engine.NextId(), m.Method.Trim().ToUpperInvariant(), m.Url.Trim(), headers,
            m.Body.Length > 0 ? System.Text.Encoding.UTF8.GetBytes(m.Body) : null, "Resent");
        AddFlow(r);
        SelectedFlow = _all.Last();
        await ShowToast(r.Error == null ? $"Sent: {r.StatusCode}" : "Send failed: " + r.Error);
    }

    [RelayCommand]
    void Compare()
    {
        if (_multi.Count != 2 || Ui == null) { _ = ShowToast("Select two requests (Ctrl/Cmd+click) to compare."); return; }
        Ui.ShowCompare(_multi[0].Flow, _multi[1].Flow);
    }

    [RelayCommand]
    async Task SaveHar()
    {
        if (Ui == null) return;
        var flows = _all.Where(f => !f.Flow.IsTunnel).Select(f => f.Flow).ToList();
        if (flows.Count == 0) { await ShowToast("Nothing to save yet."); return; }
        var path = await Ui.PickSaveFileAsync($"Tapline-{DateTime.Now:yyyyMMdd-HHmm}.har");
        if (path == null) return;
        var mask = M;
        try
        {
            // Built and written off the screen thread (a full session can be large), to a temporary file first so a
            // failure never leaves half a file under the chosen name.
            await Task.Run(() =>
            {
                var tmp = path + ".part";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) HarExporter.Write(flows, mask, fs);
                AtomicFile.Replace(tmp, path);
            });
            Say($"Saved {flows.Count} requests" + (mask ? " (secrets masked)" : "") + $" to {Path.GetFileName(path)}.", NoticeKind.Success, path);
        }
        catch (Exception ex)
        {
            try { File.Delete(path + ".part"); } catch { }
            Fail("Could not save the HAR file. " + ex.Message);
        }
    }

    /// <summary>Opens a saved session or any HAR file and adds its requests to the list.</summary>
    [RelayCommand]
    async Task OpenSession()
    {
        if (Ui == null) return;
        var path = await Ui.PickOpenFileAsync();
        if (path == null) return;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > 300L * 1024 * 1024) { Fail("That file is larger than 300 MB, which is too big to open."); return; }
            var flows = await Task.Run(() => HarImporter.Parse(File.ReadAllText(path), _engine.NextId));
            if (flows.Count == 0) { Say("That file has no requests in it.", NoticeKind.Warning); return; }
            var first = _all.Count;
            var droppedBefore = DroppedFlows;     // counts the whole session, so only the difference is from this file
            AddFlows(flows);
            if (FilterText.Length > 0 || FilterKind != FlowFilterKind.All) ClearFilters();
            SelectedFlow = _all.Count > 0 ? _all[Math.Min(Math.Max(0, first - (DroppedFlows - droppedBefore)), _all.Count - 1)] : null;
            Say($"Opened {flows.Count} request{(flows.Count == 1 ? "" : "s")} from {Path.GetFileName(path)}."
                + (flows.Count > MaxFlows ? $" Only the latest {MaxFlows} are kept." : ""), NoticeKind.Success);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
        { Fail("Could not open that file: it is not a valid HAR file. " + (ex is FormatException ? ex.Message : "")); }
        catch (Exception ex) { Fail("Could not open that file. " + ex.Message); }
    }

    public string[] CodeLanguages => CodeGen.Languages;
    [RelayCommand]
    Task CopyCode(string language) => Sel == null || Sel.IsTunnel ? ShowToast("Select a request first.")
        : Copy(CodeGen.Build(language, Sel, M), $"{language} code copied" + (M ? " (secrets masked)" : ""));

    [RelayCommand] Task OpenMaps() => OpenRules(3);

    [RelayCommand]
    async Task MapLocalFromSelected()
    {
        if (Sel == null || Ui == null || Sel.IsTunnel) return;
        var path = Sel.Path.Split('?')[0];
        Settings.Maps.Add(new MapRule { Name = "Map Local " + path, Method = Sel.Method, UrlContains = path, Status = Sel.StatusCode is >= 100 and <= 599 ? Sel.StatusCode.Value : 200 });
        await OpenRules(3);
    }

    [RelayCommand]
    async Task MapRemoteFromSelected()
    {
        if (Sel == null || Ui == null || Sel.IsTunnel) return;
        Settings.Maps.Add(new MapRule { Name = "Map Remote " + Sel.Host, IsRemote = true, UrlContains = Sel.Host });
        await OpenRules(3);
    }

    // ---------- rules ----------
    [RelayCommand] Task OpenMocks() => OpenRules(0);
    [RelayCommand] Task OpenBreakpoints() => OpenRules(1);
    [RelayCommand] Task OpenSettings() => OpenRules(2);

    async Task OpenRules(int tab)
    {
        if (Ui == null) return;
        await Ui.OpenRulesAsync(Settings, tab);
        SaveSettings();
        ApplyTheme();
        await CheckCertAsync();   // the certificate can be removed from Settings
    }

    [RelayCommand]
    async Task MockFromSelected()
    {
        if (Sel == null || Ui == null) return;
        var path = Sel.Path.Split('?')[0];
        Settings.Mocks.Add(new MockRule
        {
            Name = "Mock " + path, Method = Sel.Method, UrlContains = path, Status = Sel.StatusCode ?? 200,
            ContentType = Sel.ResponseContentType ?? "application/json",
            Body = Sel.ResponseBody is { Length: > 0 } b && Formatting.IsText(Sel.ResponseContentType, b) ? System.Text.Encoding.UTF8.GetString(b) : "{}",
        });
        await OpenRules(0);
    }

    [RelayCommand]
    async Task BreakpointFromSelected()
    {
        if (Sel == null || Ui == null) return;
        Settings.Breakpoints.Add(new BreakpointRule { UrlContains = Sel.Path.Split('?')[0], Method = Sel.Method, OnRequest = true });
        await OpenRules(1);
    }

    public void SaveSettings()
    {
        if (_settingsStore.Save(Settings) is { } error) Fail("Could not save your settings: " + error);
        _engine.ApplySettings(Settings);
        OnPropertyChanged(nameof(RulesSummary)); OnPropertyChanged(nameof(HasRules));
        OnPropertyChanged(nameof(MaskSecrets)); OnPropertyChanged(nameof(ShowTunnels));
        NotifyEmptyState();
    }

    public void ApplyTheme()
    {
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = Settings.Theme switch
            {
                "Dark" => Avalonia.Styling.ThemeVariant.Dark,
                "Light" => Avalonia.Styling.ThemeVariant.Light,
                _ => Avalonia.Styling.ThemeVariant.Default
            };
    }

    async Task OnBreakpoint(BreakpointContext ctx)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (Ui == null) return;
            BreakpointBanner = $"Paused at {(ctx.Stage == BreakStage.Request ? "request" : "response")}: {ctx.Method} {ctx.Url}";
            var m = new EditModel
            {
                Mode = ctx.Stage == BreakStage.Request ? EditMode.BreakRequest : EditMode.BreakResponse,
                Title = ctx.Stage == BreakStage.Request ? "Breakpoint: edit request before it is sent" : "Breakpoint: edit response before the app gets it",
                Method = ctx.Method, Url = ctx.Url, Status = ctx.StatusCode, Headers = ctx.HeadersText, Body = ctx.BodyText,
            };
            await Ui.EditAsync(m);
            if (m.Abort) ctx.Abort = true;
            else if (m.Accepted)
            {
                ctx.Method = m.Method.Trim().ToUpperInvariant(); ctx.Url = m.Url.Trim(); ctx.StatusCode = m.Status;
                ctx.HeadersText = m.Headers; ctx.BodyText = m.Body;
            }
            BreakpointBanner = "";
        });
    }

    [RelayCommand]
    async Task InstallCertificate()
    {
        if (CertTrusted)
        {
            await CheckCertAsync();
            if (CertTrusted) await Task.Run(() => CertificateService.RemoveOld(FavoritesStore.DataDir));   // left when its prompt was cancelled
            if (CertTrusted) { Status = "Certificate verified: installed and trusted on this computer."; return; }
        }
        _engine.EnsureRootCertificate();
        Status = "Installing certificate (approve the prompts)…";
        var (ok, msg) = await Task.Run(() => CertificateService.Install(_engine.RootCertificate!, FavoritesStore.DataDir));
        await CheckCertAsync();
        if (CertTrusted) Say("Certificate installed and trusted. Pick apps and press Record.", NoticeKind.Success);
        else Fail("Certificate is not trusted yet" + (ok ? ". If it still is not trusted: open Keychain Access, login keychain, double-click \"Tapline Root CA\", Trust, When using this certificate: Always Trust." : ". " + msg));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _appTimer.Stop(); _clock.Stop();
        CancelAndDispose(ref _watchCts); CancelAndDispose(ref _toastCts); CancelAndDispose(ref _noticeCts);
        SwitchProxyOffOnQuit();
        _engine.Dispose();
        ResponseImage = null;   // frees the last bitmap
    }
}
