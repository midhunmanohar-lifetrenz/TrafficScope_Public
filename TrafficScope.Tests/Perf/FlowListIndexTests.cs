using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using TrafficScope.Core;
using TrafficScope.Tests.Ui;
using TrafficScope.ViewModels;

namespace TrafficScope.Tests.Perf;

/// <summary>
/// The request list is kept up to date incrementally (new and updated requests are tested against the current filter,
/// batches are added in one go, JSON tree rows are reused). These tests check, on random data with fixed seeds, that the
/// result is exactly what the straightforward way (filter everything again, add one by one, build new rows) gives.
/// </summary>
[Collection("Perf")]
public class FlowListIndexTests
{
    static readonly string[] Apps = { "SampleClinic", "Google Chrome", "Slack", "Postman" };
    static readonly string[] Methods = { "GET", "GET", "POST", "PUT", "DELETE" };
    static readonly string[] Kinds = { "orders", "patients", "invoices", "labs" };
    static readonly string[] Queries = { "", "orders", "ORDERS", "404", "500", "post", "needle", "Slack", "zz-none", " labs ", "ü", "1" };

    static Flow RandomFlow(Random r, int id)
    {
        var host = r.Next(2) == 0 ? "api.example.com" : "prod.example-clinic.test";
        var kind = Kinds[r.Next(Kinds.Length)];
        var f = new Flow
        {
            Id = id, AppName = Apps[r.Next(Apps.Length)], Method = Methods[r.Next(Methods.Length)],
            Url = $"https://{host}/v2/{kind}/{id}", Host = host, Path = $"/v2/{kind}/{id}",
            IsTunnel = r.Next(12) == 0,
        };
        f.RequestHeaders.Add(new("Content-Type", r.Next(3) == 0 ? "text/plain" : "application/json"));
        if (r.Next(2) == 0) f.RequestBody = Encoding.UTF8.GetBytes(r.Next(5) == 0 ? "{\"x\":\"Needle-ü\"}" : "{\"x\":1}");
        if (r.Next(3) > 0) Answer(r, f);   // the rest are still waiting for their answer
        return f;
    }

    static void Answer(Random r, Flow f)
    {
        f.StatusCode = r.Next(10) switch { 0 => 404, 1 => 500, 2 => 201, _ => 200 };
        f.Duration = TimeSpan.FromMilliseconds(r.Next(2000));
        f.ResponseHeaders.Add(new("Content-Type", r.Next(4) switch { 0 => "image/png", 1 => "text/html", _ => "application/json" }));
        f.ResponseBody = Encoding.UTF8.GetBytes(r.Next(6) == 0 ? "{\"marker\":\"NEEDLE\"}" : "{\"ok\":true}");
    }

    /// <summary>The old, one-by-one behaviour: add, drop the oldest beyond the cap (a dropped selected row hands the
    /// selection to the next row of the list), select the new request when nothing is selected.</summary>
    sealed class Model
    {
        public readonly List<Flow> All = new();
        public readonly HashSet<Flow> Listed = new();
        public Flow? Sel;
        public int Dropped;
        public Func<Flow, bool> Pass = _ => true;

        public void Add(Flow f)
        {
            All.Add(f);
            if (All.Count > MainViewModel.MaxFlows)
            {
                var gone = All[0];
                if (gone == Sel) Sel = All.Skip(1).Take(All.Count - 2).FirstOrDefault(Listed.Contains);
                All.RemoveAt(0); Listed.Remove(gone); Dropped++;
            }
            if (Pass(f)) Listed.Add(f);
            Sel ??= f;
        }

        public void Update(Flow f)
        {
            if (!All.Contains(f)) return;
            if (Pass(f)) Listed.Add(f);
            else if (f != Sel) Listed.Remove(f);
        }

        public List<long> Rows => All.Where(Listed.Contains).Select(f => f.Id).ToList();
    }

    static Func<Flow, bool> Filter(FlowFilterKind kind, string text, bool tunnels) =>
        f => (tunnels || !f.IsTunnel) && FlowFilter.Matches(f, kind) && OldMatchesText(f, text);

    [AvaloniaTheory]
    [InlineData(11)]
    [InlineData(2024)]
    [InlineData(777)]
    public void Incremental_list_matches_one_by_one_adding_and_full_filtering(int seed)
    {
        var r = new Random(seed);
        var w = new MainWindow(); var vm = w.ViewModel; vm.Ui = new FakeUi();
        w.Show(); Dispatcher.UIThread.RunJobs();
        try
        {
            var tunnels = vm.ShowTunnels;
            var model = new Model { Pass = Filter(FlowFilterKind.All, "", tunnels) };
            var id = 0;
            var pending = new List<Flow>();
            for (var step = 0; step < 60; step++)
            {
                var op = r.Next(6);
                switch (op)
                {
                    case 0:   // change the search or the chip: full filter
                        var kind = (FlowFilterKind)r.Next(5);
                        var text = Queries[r.Next(Queries.Length)];
                        void Refilter()
                        {
                            model.Pass = Filter(vm.FilterKind, vm.FilterText, tunnels);
                            model.Listed.Clear();
                            foreach (var f in model.All) if (model.Pass(f)) model.Listed.Add(f);
                            Dispatcher.UIThread.RunJobs();
                            // A selection the filter hides is cleared by the grid (or kept by the view model when no grid is there).
                            if (model.Sel != null && !model.Listed.Contains(model.Sel)) model.Sel = vm.SelectedFlow?.Flow;
                        }
                        if (vm.FilterKind != kind) { vm.FilterKind = kind; Refilter(); }
                        if (vm.FilterText != text) { vm.FilterText = text; Refilter(); }
                        break;
                    case 1:   // a large batch, as when a file is opened (sometimes more than the cap)
                    {
                        var n = r.Next(3) == 0 ? MainViewModel.MaxFlows + r.Next(1, 700) : r.Next(200, 3000);
                        var batch = Enumerable.Range(0, n).Select(_ => RandomFlow(r, ++id)).ToList();
                        vm.AddFlows(batch);
                        foreach (var f in batch) { model.Add(f); if (f.StatusCode == null) pending.Add(f); }
                        break;
                    }
                    case 2:   // one by one
                        for (var k = r.Next(1, 40); k > 0; k--)
                        {
                            var f = RandomFlow(r, ++id);
                            vm.AddFlow(f); model.Add(f);
                            if (f.StatusCode == null) pending.Add(f);
                        }
                        break;
                    case 3:   // proxy traffic: starts and answers interleaved, handled in one job
                    {
                        var events = new List<(Flow F, bool Started)>();
                        for (var k = r.Next(1, 120); k > 0; k--)
                        {
                            if (pending.Count > 0 && r.Next(3) == 0)
                            {
                                var p = pending[r.Next(pending.Count)]; pending.Remove(p);
                                Answer(r, p); events.Add((p, false));
                            }
                            else
                            {
                                var f = RandomFlow(r, ++id);
                                events.Add((f, true));
                                if (f.StatusCode == null) pending.Add(f);
                            }
                        }
                        foreach (var e in events) vm.QueueFromEngine(e.F, e.Started);
                        Dispatcher.UIThread.RunJobs();
                        foreach (var e in events) { if (e.Started) model.Add(e.F); else model.Update(e.F); }
                        break;
                    }
                    case 4:   // the user picks a row
                        if (vm.Flows.Count > 0) { var row = vm.Flows[r.Next(vm.Flows.Count)]; vm.SelectedFlow = row; model.Sel = row.Flow; }
                        break;
                    case 5:   // answers arrive for requests that were waiting
                        foreach (var p in pending.Where(_ => r.Next(2) == 0).ToList())
                        {
                            pending.Remove(p); Answer(r, p);
                            vm.QueueFromEngine(p, started: false); Dispatcher.UIThread.RunJobs();
                            model.Update(p);
                        }
                        break;
                }
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(model.Rows, vm.Flows.Select(f => f.Id).ToList());
                Assert.True(model.Sel?.Id == vm.SelectedFlow?.Id, $"step {step} op {op}: model {model.Sel?.Id} listed={(model.Sel != null && model.Listed.Contains(model.Sel))} vm {vm.SelectedFlow?.Id} filter '{vm.FilterText}' {vm.FilterKind} rows {vm.Flows.Count}");
                Assert.Equal(model.Dropped, vm.DroppedFlows);
                Assert.Equal($"All {model.All.Count(f => !f.IsTunnel)}", vm.AllChip);
                Assert.Equal($"Errors {model.All.Count(f => !f.IsTunnel && (f.StatusCode >= 400 || f.Error != null))}", vm.ErrorsChip);
                // The incremental list is the full filter (the inspected request is kept until the next search).
                var full = model.All.Where(f => model.Pass(f) || (f == model.Sel && model.Listed.Contains(f))).Select(f => f.Id).ToList();
                Assert.Equal(full, vm.Flows.Select(f => f.Id).ToList());
                // The inspector shows the selected request, with its answer.
                if (vm.SelectedFlow?.Flow is { } sel)
                    Assert.Equal(sel.Duration is { } d ? $"{d.TotalMilliseconds:0} ms" : "pending", vm.TimingRows.Single(t => t.Name == "Total time").Value);
            }
        }
        finally { w.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    [AvaloniaFact]
    public void A_request_that_starts_passing_when_its_answer_arrives_appears_in_its_place()
    {
        var w = new MainWindow(); var vm = w.ViewModel; vm.Ui = new FakeUi();
        try
        {
            vm.FilterKind = FlowFilterKind.Errors;
            var flows = Enumerable.Range(1, 6).Select(i => new Flow { Id = i, AppName = "A", Method = "GET", Url = "https://a.test/" + i, Host = "a.test", Path = "/" + i, StatusCode = i % 2 == 0 ? 500 : null }).ToList();
            foreach (var f in flows) vm.AddFlow(f);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new long[] { 2, 4, 6 }, vm.Flows.Select(f => f.Id));
            flows[2].StatusCode = 404;
            vm.QueueFromEngine(flows[2], started: false);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new long[] { 2, 3, 4, 6 }, vm.Flows.Select(f => f.Id));
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public void An_answer_queued_with_its_request_is_shown_with_the_request()
    {
        var w = new MainWindow(); var vm = w.ViewModel; vm.Ui = new FakeUi();
        try
        {
            var f = new Flow { Id = 1, AppName = "A", Method = "GET", Url = "https://a.test/x", Host = "a.test", Path = "/x" };
            vm.QueueFromEngine(f, started: true);
            f.StatusCode = 200;
            vm.QueueFromEngine(f, started: false);
            Dispatcher.UIThread.RunJobs();
            Assert.Single(vm.Flows);
            Assert.Equal("200", vm.Flows[0].Status);
            Assert.Same(vm.Flows[0], vm.SelectedFlow);
        }
        finally { w.Close(); }
    }

    // ───────────── search ─────────────

    /// <summary>The search as it was before it was compiled once per search.</summary>
    static bool OldMatchesText(Flow f, string q)
    {
        q = q.Trim();
        if (q.Length == 0) return true;
        return f.Url.Contains(q, StringComparison.OrdinalIgnoreCase) || f.AppName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || (f.StatusCode?.ToString() ?? "").Equals(q) || f.Method.Equals(q, StringComparison.OrdinalIgnoreCase)
            || OldBodyContains(f.RequestContentType, f.RequestBody, q) || OldBodyContains(f.ResponseContentType, f.ResponseBody, q);
    }

    static bool OldBodyContains(string? contentType, byte[]? body, string q)
    {
        if (body is not { Length: > 0 } || q.Length == 0 || !Formatting.IsText(contentType, body)) return false;
        if (q.Any(c => c > 127)) return Encoding.UTF8.GetString(body).Contains(q, StringComparison.OrdinalIgnoreCase);
        var needle = q.Select(c => (byte)char.ToLowerInvariant(c)).ToArray();
        var first = needle[0]; var firstUpper = (byte)char.ToUpperInvariant((char)first);
        for (var i = 0; i <= body.Length - needle.Length; i++)
        {
            var b = body[i];
            if (b != first && b != firstUpper) continue;
            var j = 1;
            for (; j < needle.Length; j++) { var c = body[i + j]; if (c >= 'A' && c <= 'Z') c += 32; if (c != needle[j]) break; }
            if (j == needle.Length) return true;
        }
        return false;
    }

    [Fact]
    public void Compiled_search_gives_the_same_result_as_the_old_search()
    {
        var r = new Random(99);
        const string alphabet = "abcAB C-_{}\":0123456789ü/";
        for (var n = 0; n < 4000; n++)
        {
            var f = RandomFlow(r, n);
            if (r.Next(2) == 0)
            {
                var len = r.Next(0, 300);
                var sb = new StringBuilder();
                for (var k = 0; k < len; k++) sb.Append(alphabet[r.Next(alphabet.Length)]);
                f.ResponseBody = Encoding.UTF8.GetBytes(sb.ToString());
            }
            var q = r.Next(3) == 0 ? Queries[r.Next(Queries.Length)]
                : new string(Enumerable.Range(0, r.Next(1, 4)).Select(_ => alphabet[r.Next(alphabet.Length)]).ToArray());
            Assert.Equal(OldMatchesText(f, q), FlowFilter.MatchesText(f, q));
            Assert.Equal(OldMatchesText(f, q), FlowFilter.CompileText(q)(f));
            Assert.Equal(OldBodyContains("application/json", f.ResponseBody, q.Trim()), FlowFilter.BodyContains("application/json", f.ResponseBody, q.Trim()));
        }
    }

    [AvaloniaFact]
    public void Typing_in_the_search_box_filters_once_the_typing_pauses()
    {
        var w = new MainWindow(); var vm = w.ViewModel; vm.Ui = new FakeUi();
        w.Show();
        try
        {
            vm.AddFlow(Samples.Make(1, "SampleClinic", "GET", "https://api.example.com/v2/orders/1", 200, "application/json", "", "application/json", "{}", 10));
            vm.AddFlow(Samples.Make(2, "SampleClinic", "GET", "https://api.example.com/v2/labs/2", 200, "application/json", "", "application/json", "{}", 10));
            Dispatcher.UIThread.RunJobs();
            var box = w.FindControl<TextBox>("SearchBox")!;
            box.Text = "orders";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("", vm.FilterText);              // not yet: the search waits for a pause in typing
            // Let the dispatcher run its timers (RunJobs alone does not) until the pause has passed.
            Dispatcher.UIThread.MainLoop(new CancellationTokenSource(600).Token);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("orders", vm.FilterText);
            Assert.Single(vm.Flows);
            vm.ClearFiltersCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("", box.Text);                   // clearing from the view model shows at once
        }
        finally { w.Close(); }
    }

    // ───────────── JSON tree reuse ─────────────

    static JsonNodeInfo RandomJson(Random r, string name, int depth)
    {
        var kind = depth > 3 ? r.Next(4) : r.Next(6);
        switch (kind)
        {
            case 0: return new JsonNodeInfo { Name = name, Kind = "string", Value = "\"s" + r.Next(5) + "\"" };
            case 1: return new JsonNodeInfo { Name = name, Kind = "number", Value = r.Next(100).ToString() };
            case 2: return new JsonNodeInfo { Name = name, Kind = "bool", Value = r.Next(2) == 0 ? "true" : "false" };
            case 3: return new JsonNodeInfo { Name = name, Kind = "null", Value = "null" };
            default:
            {
                var isArray = kind == 4;
                var n = new JsonNodeInfo { Name = name, Kind = isArray ? "array" : "object", Value = "" };
                var count = r.Next(10) == 0 ? r.Next(95, 230) : r.Next(0, 6);
                for (var i = 0; i < count; i++)
                    n.Children.Add(RandomJson(r, isArray ? $"[{i}]" : "k" + r.Next(4), depth + 1));   // repeated keys too
                return n;
            }
        }
    }

    static void AssertSame(JsonNodeVm expected, JsonNodeVm actual)
    {
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.Value, actual.Value);
        Assert.Equal(expected.IsContainer, actual.IsContainer);
        Assert.Equal(expected.IsArray, actual.IsArray);
        Assert.Equal(expected.IsString, actual.IsString);
        Assert.Equal(expected.IsNumber, actual.IsNumber);
        Assert.Equal(expected.IsBool, actual.IsBool);
        Assert.Equal(expected.IsMore, actual.IsMore);
        Assert.Equal(expected.IsPlaceholder, actual.IsPlaceholder);
        Assert.Equal(expected.IsRequest, actual.IsRequest);
        Assert.Equal(expected.IsExpanded, actual.IsExpanded);
        Assert.Equal(expected.TotalChildren, actual.TotalChildren);
        Assert.Equal(expected.CanDownloadCsv, actual.CanDownloadCsv);
        Assert.Equal(expected.PlainValue, actual.PlainValue);
        Assert.Equal(expected.Path, actual.Path);
        Assert.Equal(expected.Children.Count, actual.Children.Count);
        for (var i = 0; i < expected.Children.Count; i++) AssertSame(expected.Children[i], actual.Children[i]);
    }

    [Fact]
    public void A_reused_json_tree_is_the_same_as_a_new_one()
    {
        var r = new Random(5150);
        for (var n = 0; n < 300; n++)
        {
            var open = r.Next(2) == 0 ? 3 : 1;
            var a = RandomJson(r, "", 0); var b = RandomJson(r, "", 0);
            var tree = new JsonNodeVm(a, 0, open);
            // The user opened, closed and paged rows of the first tree.
            var budget = r.Next(0, 400);
            if (r.Next(2) == 0) tree.SetExpanded(true, ref budget);
            if (r.Next(3) == 0) foreach (var c in tree.Children.Where(c => c.IsMore).ToList()) c.ShowMoreCommand.Execute(null);
            if (r.Next(3) == 0) tree.SetExpanded(false);
            if (!tree.Reuse(b, 0, open, Array.Empty<CsvPathSegment>(), false)) continue;
            AssertSame(new JsonNodeVm(b, 0, open), tree);
            // And it keeps working like a new one: open everything, page further.
            var b1 = int.MaxValue; var b2 = int.MaxValue;
            var fresh = new JsonNodeVm(b, 0, open);
            fresh.SetExpanded(true, ref b1); tree.SetExpanded(true, ref b2);
            AssertSame(fresh, tree);
        }
        Assert.False(new JsonNodeVm(RandomJson(r, "", 0), 0).Reuse(RandomJson(r, "", 0), 0, 3, Array.Empty<CsvPathSegment>(), isRequest: true));
    }

    [AvaloniaFact]
    public async Task Opening_a_file_after_old_requests_were_dropped_selects_the_first_opened_request()
    {
        static Flow F(int id, string host) => new() { Id = id, Method = "GET", Url = $"https://{host}/{id}", Host = host, Path = "/" + id, StatusCode = 200 };
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".har");
        try
        {
            File.WriteAllText(path, HarExporter.Build(Enumerable.Range(1, 5).Select(i => F(i, "opened.test")), false));
            using var vm = new MainViewModel { Ui = new FakeUi { OpenPath = path } };
            vm.AddFlows(Enumerable.Range(1, MainViewModel.MaxFlows + 1000).Select(i => F(i, "old.test")).ToList());
            Assert.Equal(1000, vm.DroppedFlows);
            for (var round = 0; round < 2; round++)      // this open drops 5 more itself; the second one follows other opened rows
            {
                await vm.OpenSessionCommand.ExecuteAsync(null);
                Assert.Equal(MainViewModel.MaxFlows - 5, vm.Flows.IndexOf(vm.SelectedFlow!));
                Assert.Equal("https://opened.test/1", vm.SelectedFlow!.Url);
            }
        }
        finally { File.Delete(path); }
    }
}
