using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrafficScope.Core;
using TrafficScope.Core.Runner;

namespace TrafficScope.ViewModels;

/// <summary>Fills the inspector tabs for the selected request.</summary>
public partial class MainViewModel
{
    // ---------- inspector ----------
    /// <summary>Everything about a request that takes real work to prepare. Built off the screen thread for large bodies.</summary>
    sealed record InspectorData(string RequestBody, string ResponseBody, string RequestRaw, string ResponseRaw,
        string RequestHex, string ResponseHex, JsonNodeInfo? RequestTree, JsonNodeInfo? ResponseTree, bool Large,
        List<CsvSource> RequestCsv, List<CsvSource> ResponseCsv);

    /// <summary>Bodies above this are prepared in the background so the window never freezes.</summary>
    public const int BackgroundLoadBytes = 256 * 1024;
    int _inspectorVersion;
    int _inspectorHold;
    FlowVm? _inspectorFor;
    bool _inspectorLoaded;

    /// <summary>While held, selection changes do not reload the inspector; releasing loads it once if the selection really changed.</summary>
    void HoldInspector() => _inspectorHold++;
    void ReleaseInspector()
    {
        if (--_inspectorHold == 0 && (!_inspectorLoaded || !ReferenceEquals(_inspectorFor, SelectedFlow))) LoadInspector();
    }
    [ObservableProperty] bool _inspectorLoading;

    static long BodyBytes(Flow f) => (long)(f.RequestBody?.Length ?? 0) + (f.ResponseBody?.Length ?? 0);

    static InspectorData Prepare(Flow f)
    {
        var large = BodyBytes(f) > BackgroundLoadBytes;
        var requestBody = f.RequestBodyNote ?? (f.RequestBody is not { Length: > 0 } ? "No request body"
            : FormParser.IsForm(f.RequestContentType)
                ? "Form fields (decoded, see Raw for the original)\n\n" + string.Join("\n", FormParser.Parse(System.Text.Encoding.UTF8.GetString(f.RequestBody)).Select(p => $"{p.Name} = {p.Value}"))
                : Formatting.BodyText(f.RequestContentType, f.RequestBody));
        var responseRaw = Formatting.RawResponse(f);
        var responseBody = f.IsTunnel ? responseRaw : f.ResponseBodyNote ?? (f.ResponseBody is { Length: > 0 } ? Formatting.BodyText(f.ResponseContentType, f.ResponseBody)
            : f.StatusCode == null ? (f.Error ?? "Waiting for response…") : "No response body");
        return new InspectorData(
            Formatting.Preview(requestBody, f.RequestBody?.Length ?? 0),
            Formatting.Preview(responseBody, f.ResponseBody?.Length ?? 0),
            Formatting.Preview(Formatting.RawRequest(f), f.RequestBody?.Length ?? 0),
            Formatting.Preview(responseRaw, f.ResponseBody?.Length ?? 0),
            Formatting.HexDump(f.RequestBody) is { Length: > 0 } rh ? rh : f.RequestBodyNote ?? "No request body",
            Formatting.HexDump(f.ResponseBody) is { Length: > 0 } sh ? sh : f.ResponseBodyNote ?? "No response body",
            JsonTree.LooksLikeJson(f.RequestContentType, f.RequestBody) ? JsonTree.Build(f.RequestBody) : null,
            JsonTree.LooksLikeJson(f.ResponseContentType, f.ResponseBody) ? JsonTree.Build(f.ResponseBody) : null,
            large,
            JsonTree.LooksLikeJson(f.RequestContentType, f.RequestBody) ? CsvExport.FindSources(f.RequestBody) : new(),
            JsonTree.LooksLikeJson(f.ResponseContentType, f.ResponseBody) ? CsvExport.FindSources(f.ResponseBody) : new());
    }

    void LoadInspector()
    {
        var f = SelectedFlow?.Flow;
        _inspectorFor = SelectedFlow; _inspectorLoaded = true;
        var version = ++_inspectorVersion;
        // The JSON trees are kept for a small body: ApplyPrepared reuses their rows (much faster than new ones).
        if (f == null || BodyBytes(f) > BackgroundLoadBytes) { RequestTree.Clear(); ResponseTree.Clear(); }
        RequestHeaders.Clear(); ResponseHeaders.Clear();
        _requestCsv = new(); _responseCsv = new(); NotifyCsv();
        QueryParams.Clear(); FormFields.Clear(); RequestCookies.Clear(); ResponseCookies.Clear(); TimingRows.Clear();
        ResponseImage = null; JwtText = "";
        InspectorLoading = false;
        OnPropertyChanged(nameof(CanSaveRequestBody)); OnPropertyChanged(nameof(CanSaveResponseBody));
        if (f == null)
        {
            RequestHexText = ResponseHexText = "";
            RequestText = ResponseText = RequestBodyText = ResponseBodyText = RequestHeadersText = ResponseHeadersText = "";
            NotifyInspector(); return;
        }
        if (BodyBytes(f) > BackgroundLoadBytes)
        {
            // Large body: show the light parts now, prepare text and tree in the background.
            InspectorLoading = true;
            var loading = $"Loading {Formatting.Size(BodyBytes(f))}…";
            RequestBodyText = ResponseBodyText = RequestText = ResponseText = RequestHexText = ResponseHexText = loading;
            _ = Task.Run(() => Prepare(f)).ContinueWith(t =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (version != _inspectorVersion) return;          // another request was selected meanwhile
                    InspectorLoading = false;
                    if (t.IsCompletedSuccessfully) ApplyPrepared(t.Result);
                    else RequestBodyText = ResponseBodyText = "Could not show this body. Use the save icon to get it as a file.";
                    NotifyInspector();
                }));
        }
        else ApplyPrepared(Prepare(f));
        RequestHeadersText = string.Join("\n", f.RequestHeaders.Select(h => $"{h.Key}: {h.Value}"));
        ResponseHeadersText = string.Join("\n", f.ResponseHeaders.Select(h => $"{h.Key}: {h.Value}"));

        if ((f.ResponseContentType ?? "").StartsWith("image/") && f.ResponseBody is { Length: > 0 } img && !(f.ResponseContentType ?? "").Contains("svg"))
        {
            try { using var ms = new MemoryStream(img); ResponseImage = new Bitmap(ms); } catch { ResponseImage = null; }
        }
        foreach (var h in f.RequestHeaders) RequestHeaders.Add(new NameValue(h.Key, h.Value));
        foreach (var h in f.ResponseHeaders) ResponseHeaders.Add(new NameValue(h.Key, h.Value));
        if (JwtDecoder.FindInHeaders(f.RequestHeaders) is { } jwt)
        {
            var exp = jwt.ExpiresUtc is { } e ? $"Expires {e.ToLocalTime():dd MMM yyyy HH:mm}" + (e < DateTime.UtcNow ? " (expired)" : "") + "\n" : "";
            JwtText = exp + "Header\n" + jwt.HeaderJson + "\n\nPayload\n" + jwt.PayloadJson;
        }
        foreach (var q in FormParser.Query(f.Url)) QueryParams.Add(q);
        if (FormParser.IsForm(f.RequestContentType) && f.RequestBody is { Length: > 0 } fb)
            foreach (var p in FormParser.Parse(System.Text.Encoding.UTF8.GetString(fb))) FormFields.Add(p);
        foreach (var c in CookieParser.Request(f.RequestHeaders)) RequestCookies.Add(c);
        foreach (var c in CookieParser.Response(f.ResponseHeaders)) ResponseCookies.Add(c);

        TimingRows.Add(new("Started", f.StartedAt.ToString("dd MMM yyyy HH:mm:ss.fff")));
        TimingRows.Add(new("Total time", f.Duration is { } d ? $"{d.TotalMilliseconds:0} ms" : "pending"));
        TimingRows.Add(new("Request size", Formatting.Size(f.RequestBody?.Length ?? 0)));
        TimingRows.Add(new("Response size", Formatting.Size(f.ResponseBody?.Length ?? 0)));
        TimingRows.Add(new("Protocol", f.HttpVersion));
        TimingRows.Add(new("App", f.Process != null ? $"{f.AppName} (pid {f.Process.Pid})" : f.AppName));
        if (f.Process != null) TimingRows.Add(new("Executable", f.Process.Path));
        if (f.Mapped == "Local") TimingRows.Add(new("Map Local", "Answered from " + f.MappedTo + "; the server was not called."));
        if (f.Mapped == "Remote") TimingRows.Add(new("Map Remote", "Sent to " + f.MappedTo));
        if (f.Mocked && f.Mapped.Length == 0) TimingRows.Add(new("Note", "Answered by a mock rule; the server was not called."));
        if (f.Edited) TimingRows.Add(new("Note", "Changed at a breakpoint."));
        if (Settings.DelayMs > 0) TimingRows.Add(new("Slow network", $"+{Settings.DelayMs} ms added per request"));
        NotifyInspector();
    }

    void ApplyPrepared(InspectorData d)
    {
        RequestBodyText = d.RequestBody; ResponseBodyText = d.ResponseBody;
        RequestText = d.RequestRaw; ResponseText = d.ResponseRaw;
        RequestHexText = d.RequestHex; ResponseHexText = d.ResponseHex;
        // Large responses open one level only; every list shows 100 rows at a time.
        var open = d.Large ? 1 : 3;
        SetTree(RequestTree, d.RequestTree, open, isRequest: true);
        SetTree(ResponseTree, d.ResponseTree, open, isRequest: false);
        _requestCsv = d.RequestCsv; _responseCsv = d.ResponseCsv;
        NotifyCsv();
    }

    /// <summary>Shows a tree. The rows already on screen are given the new values when they can be (same result as new rows).</summary>
    static void SetTree(ObservableCollection<JsonNodeVm> tree, JsonNodeInfo? info, int open, bool isRequest)
    {
        if (info == null) { tree.Clear(); return; }
        if (tree.Count == 1 && tree[0].Reuse(info, 0, open, Array.Empty<CsvPathSegment>(), isRequest)) return;
        tree.Clear();
        tree.Add(new JsonNodeVm(info, 0, open, isRequest: isRequest));
    }

    // ---------- download as CSV ----------
    /// <summary>Lists found in the selected request's bodies (largest first, then "whole body"), prepared in the background.</summary>
    List<CsvSource> _requestCsv = new(), _responseCsv = new();
    public bool CanDownloadRequestCsv => _requestCsv.Count > 0;
    public bool CanDownloadResponseCsv => _responseCsv.Count > 0;

    void NotifyCsv() { OnPropertyChanged(nameof(CanDownloadRequestCsv)); OnPropertyChanged(nameof(CanDownloadResponseCsv)); }

    [RelayCommand] Task DownloadRequestCsv() => Sel is { } f ? OpenCsvWindow(f, true, _requestCsv, null) : Task.CompletedTask;
    [RelayCommand] Task DownloadResponseCsv() => Sel is { } f ? OpenCsvWindow(f, false, _responseCsv, null) : Task.CompletedTask;

    /// <summary>From the request list's right-click menu.</summary>
    [RelayCommand]
    async Task DownloadResponseCsvFromList()
    {
        var f = Sel;
        if (f == null || f.IsTunnel) return;
        var sources = _responseCsv;
        if (sources.Count == 0 && JsonTree.LooksLikeJson(f.ResponseContentType, f.ResponseBody))
        {
            var body = f.ResponseBody;
            sources = await Task.Run(() => CsvExport.FindSources(body));
            if (!ReferenceEquals(Sel, f)) return;   // another request was selected meanwhile
            _responseCsv = sources;
            NotifyCsv();
        }
        if (sources.Count == 0) { Say("This response is not JSON, so it cannot be saved as CSV. Use the save icon to keep the body as it is.", NoticeKind.Warning); return; }
        await OpenCsvWindow(f, false, sources, null);
    }

    /// <summary>From the JSON tree: "Download this list as CSV" on any list, including one inside a row.</summary>
    async Task DownloadNodeCsv(JsonNodeVm node)
    {
        var f = Sel;
        var body = node.IsRequest ? f?.RequestBody : f?.ResponseBody;
        if (f == null || body == null) return;
        var src = await Task.Run(() => CsvExport.SourceAt(body, node.Path));
        if (!ReferenceEquals(Sel, f)) return;
        if (src == null) { Fail("Could not find that list in the body."); return; }
        await OpenCsvWindow(f, node.IsRequest, node.IsRequest ? _requestCsv : _responseCsv, src);
    }

    /// <summary>
    /// Opens the Download as CSV window for one request; when the user presses Download CSV, asks where to save and
    /// writes the file. Everything is taken from that request, so selecting another one meanwhile cannot mix them.
    /// </summary>
    async Task OpenCsvWindow(Flow f, bool request, IReadOnlyList<CsvSource> found, CsvSource? preselect)
    {
        var body = request ? f.RequestBody : f.ResponseBody;
        if (Ui == null || body is not { Length: > 0 }) return;
        var sources = found.ToList();
        if (preselect != null && !sources.Contains(preselect, CsvSourceComparer.Instance)) sources.Insert(0, preselect);
        if (sources.Count == 0) return;
        var tail = Uri.TryCreate(f.Url, UriKind.Absolute, out var u) ? u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).TakeLast(4).ToArray() : Array.Empty<string>();
        var subtitle = f.Host + (tail.Length > 0 ? " · …/" + string.Join("/", tail) : "") + " · " + (request ? "request body" : "response body");
        var stamp = LocalNow();   // one time for the name shown and the name saved
        var vm = new CsvExportVm(subtitle, body, sources, preselect, s => CsvExport.FileName(f.Url, s, request, stamp));
        if (!await Ui.ChooseCsvAsync(vm) || vm.Selected == null) return;
        if (vm.Choice == CsvAction.Copy) await CopyCsv(body, vm.Selected.Source);
        else if (vm.Choice == CsvAction.Download) await SaveCsv(f, body, request, vm.Selected.Source, stamp);
    }

    /// <summary>Most text Copy will put on the clipboard; larger tables are better downloaded.</summary>
    public const int MaxClipboardChars = 20 * 1024 * 1024;

    async Task CopyCsv(byte[] body, CsvSource source)
    {
        try
        {
            var (text, r) = await Task.Run(() => CsvExport.ToClipboardText(body, source));
            if (text.Length > MaxClipboardChars) { Say($"This table is {Formatting.Size(text.Length)}, too large to copy comfortably. Use Download CSV instead.", NoticeKind.Warning); return; }
            await Copy(text, $"Copied {r.Rows:N0} row{(r.Rows == 1 ? "" : "s")} and {r.Columns:N0} column{(r.Columns == 1 ? "" : "s")}. Paste into Excel, Numbers or Google Sheets.");
        }
        catch (Exception ex) { Fail("Could not copy the table. " + ex.Message); }
    }

    /// <summary>Local time for file names; tests fix it.</summary>
    public static Func<DateTime> LocalNow { get; set; } = () => DateTime.Now;

    async Task SaveCsv(Flow f, byte[] body, bool request, CsvSource source, DateTime stamp)
    {
        var path = await Ui!.PickSaveFileAsync(CsvExport.FileName(f.Url, source, request, stamp));
        if (path == null) return;
        try
        {
            var r = await Task.Run(() =>
            {
                var tmp = path + ".part";
                CsvResult res;
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) res = CsvExport.Write(body, source, fs);
                AtomicFile.Replace(tmp, path);
                return res;
            });
            Say($"Saved {r.Rows:N0} row{(r.Rows == 1 ? "" : "s")} and {r.Columns:N0} column{(r.Columns == 1 ? "" : "s")} to {Path.GetFileName(path)}.", NoticeKind.Success, path);
        }
        catch (Exception ex)
        {
            try { File.Delete(path + ".part"); } catch { }
            Fail("Could not save the CSV file. " + ex.Message);
        }
    }

    // ---------- save a body to a file ----------
    public bool CanSaveRequestBody => Sel?.RequestBody is { Length: > 0 };
    public bool CanSaveResponseBody => Sel?.ResponseBody is { Length: > 0 };

    [RelayCommand] Task SaveRequestBody() => SaveBody(true);
    [RelayCommand] Task SaveResponseBody() => SaveBody(false);

    async Task<bool> SaveBody(bool request)
    {
        var f = Sel;
        var body = request ? f?.RequestBody : f?.ResponseBody;
        if (f == null || Ui == null || body is not { Length: > 0 }) { await ShowToast(request ? "This request has no body to save." : "This response has no body to save."); return false; }
        var type = request ? f.RequestContentType : f.ResponseContentType;
        if (JsonTree.LooksLikeJson(type, body) && Formatting.IsText(type, body)) type = "application/json";
        var path = await Ui.PickSaveFileAsync(Formatting.BodyFileName(f.Url, type, request, LocalNow()));
        if (path == null) return false;
        try
        {
            await File.WriteAllBytesAsync(path, body);
            Say($"Saved {Formatting.Size(body.Length)} to {Path.GetFileName(path)}.", NoticeKind.Success, path);
            return true;
        }
        catch (Exception ex) { Fail("Could not save the file. " + ex.Message); return false; }
    }

    /// <summary>Copies a body, or for a large one saves it to a file instead (a huge clipboard text freezes most apps).</summary>
    async Task CopyOrSaveBody(bool request)
    {
        var f = Sel; if (f == null) return;
        var body = request ? f.RequestBody : f.ResponseBody;
        if (body is { Length: > Formatting.LargeBodyBytes })
        {
            Say($"This body is {Formatting.Size(body.Length)}, too large to copy comfortably, so choose where to save it as a file.", NoticeKind.Info);
            await SaveBody(request);
            return;
        }
        await Copy(Formatting.BodyForCopy(request ? f.RequestContentType : f.ResponseContentType, body), request ? "Request body copied" : "Response body copied");
    }

    void NotifyInspector()
    {
        NotifyBodyViews();
        foreach (var p in new[] { nameof(HasForm), nameof(HasQuery), nameof(HasParams), nameof(NoParams), nameof(HasJwt) }) OnPropertyChanged(p);
    }

    [RelayCommand] void ToggleTree() => ShowTree = !ShowTree;
    /// <summary>Most rows "Expand all" will open at once; beyond that the rest stay closed so the window stays responsive.</summary>
    public const int ExpandAllBudget = 1000;
    [RelayCommand]
    void ExpandAll()
    {
        var budget = ExpandAllBudget;
        foreach (var n in RequestTree.Concat(ResponseTree)) n.SetExpanded(true, ref budget);
        if (budget <= 0) _ = ShowToast("Opened the first 1,000 rows. Open the rest row by row, or save the body to a file.");
    }
    [RelayCommand] void CollapseAll() { foreach (var n in RequestTree.Concat(ResponseTree)) { n.SetExpanded(false); n.IsExpanded = true; } }
}
