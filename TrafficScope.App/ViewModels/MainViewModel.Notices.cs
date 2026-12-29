using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace TrafficScope.ViewModels;

/// <summary>Notification banner: what it says, its colour and when it hides.</summary>
public partial class MainViewModel
{
    // ---------- notification banner ----------
    [ObservableProperty] string _noticeText = "";
    [ObservableProperty] NoticeKind _noticeKind;
    CancellationTokenSource? _noticeCts;
    public bool HasNotice => NoticeText.Length > 0;
    public bool NoticeIsError => NoticeKind == NoticeKind.Error;
    public bool NoticeIsWarning => NoticeKind == NoticeKind.Warning;
    public bool NoticeIsSuccess => NoticeKind == NoticeKind.Success;
    public bool NoticeIsInfo => NoticeKind == NoticeKind.Info;
    public string NoticeGlyph => NoticeKind switch { NoticeKind.Success => "✓", NoticeKind.Info => "i", _ => "!" };
    partial void OnNoticeTextChanged(string value) => OnPropertyChanged(nameof(HasNotice));
    partial void OnNoticeKindChanged(NoticeKind value)
    {
        foreach (var p in new[] { nameof(NoticeIsError), nameof(NoticeIsWarning), nameof(NoticeIsSuccess), nameof(NoticeIsInfo), nameof(NoticeGlyph) })
            OnPropertyChanged(p);
    }
    NoticeKind? _nextKind;
    partial void OnStatusChanged(string value)
    {
        var kind = _nextKind ?? Classify(value); var file = _nextFile;
        _nextKind = null; _nextFile = null;
        Notify(value, kind, file);
    }
    string? _nextFile;

    // ---------- a saved file: Open / Show in Finder ----------
    /// <summary>The file the current notice is about, offered as Open and Show in Finder.</summary>
    [ObservableProperty] string? _noticeFile;
    public bool HasNoticeFile => !string.IsNullOrEmpty(NoticeFile);
    partial void OnNoticeFileChanged(string? value) => OnPropertyChanged(nameof(HasNoticeFile));
    public string RevealLabel => OperatingSystem.IsWindows() ? "Show in folder" : "Show in Finder";
    public static Action<string> OpenFileAction { get; set; } = path => StartShell(path, reveal: false);
    public static Action<string> RevealFileAction { get; set; } = path => StartShell(path, reveal: true);

    [RelayCommand] void OpenNoticeFile() { if (NoticeFile is { } p && File.Exists(p)) OpenFileAction(p); }
    [RelayCommand] void RevealNoticeFile() { if (NoticeFile is { } p && File.Exists(p)) RevealFileAction(p); }

    static void StartShell(string path, bool reveal)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                if (reveal) psi.ArgumentList.Add("-R");
                psi.ArgumentList.Add(path);
                System.Diagnostics.Process.Start(psi);
            }
            else if (OperatingSystem.IsWindows())
            {
                if (reveal) System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\"");
                else System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            }
            else System.Diagnostics.Process.Start("xdg-open", reveal ? Path.GetDirectoryName(path) ?? path : path);
        }
        catch { }
    }
    /// <summary>Sets the status with an explicit kind, so the colour never depends on the wording.</summary>
    void Say(string text, NoticeKind kind, string? file = null)
    {
        _nextKind = kind; _nextFile = file;
        if (Status == text) { _nextKind = null; _nextFile = null; Notify(text, kind, file); } else Status = text;
    }
    void Fail(string text) => Say(text, NoticeKind.Error);

    public static NoticeKind Classify(string text)
    {
        if (text.StartsWith("Could not") || text.StartsWith("Failed") || text.StartsWith("Not started") || text.Contains("not trusted yet"))
            return NoticeKind.Error;
        if (text.StartsWith("Select at least")) return NoticeKind.Warning;
        if (text.EndsWith("…")) return NoticeKind.Info;
        return NoticeKind.Success;
    }

    /// <summary>Tests shorten the time a message stays.</summary>
    internal static double NoticeTime { get; set; } = 1;

    /// <summary>Shows a small message that always hides itself; errors, and a saved file with its buttons, stay a little longer.</summary>
    public void Notify(string text, NoticeKind kind, string? file = null)
    {
        NoticeFile = file;
        var token = Renew(ref _noticeCts);
        NoticeKind = kind; NoticeText = text;
        if (string.IsNullOrEmpty(text)) return;
        // A saved file has buttons (Open, Show in Finder), and "…" waits for something, such as a password.
        var ms = kind == NoticeKind.Error || file != null || text.EndsWith('…') ? 8000 : kind == NoticeKind.Warning ? 6000 : 3000;
        _ = HideNoticeAfterAsync(ms, token);
    }

    async Task HideNoticeAfterAsync(int ms, CancellationToken token)
    {
        try { await Task.Delay((int)(ms * NoticeTime), token); if (NoticeText == _standing) _standing = null; NoticeText = ""; NoticeFile = null; ShowStanding(); }
        catch (TaskCanceledException) { }
    }

    /// <summary>The settings folder of an old copy that was used after the rename, when there is one.</summary>
    public static Func<string?> OldFolder { get; set; } = () => Core.DataFolder.LeftBeside(Core.FavoritesStore.DataDir);

    /// <summary>Two folders with data: nothing is merged, so say where the rest is instead of just not showing it. Shown at every start.</summary>
    internal void TellAboutOldFolder()
    {
        if (OldFolder() is not { } old) return;
        _standing = $"An old TrafficScope settings folder is also there. Tapline uses {Core.FavoritesStore.DataDir} and does not show the collections, settings and run history in {old}. Rows sent from there still count as sent. Do not send anything from the old app: use only Tapline.";
        if (string.IsNullOrEmpty(NoticeText)) ShowStanding();   // never over a message that is still up
    }

    /// <summary>A longer note: when another message takes its place, it comes back once, until it was up for its full time or is closed.</summary>
    string? _standing;
    void ShowStanding()
    {
        if (_standing is not { } text) return;
        var token = Renew(ref _noticeCts);
        NoticeFile = null; NoticeKind = NoticeKind.Warning; NoticeText = text;
        _ = HideNoticeAfterAsync(25000, token);
    }

    [RelayCommand] void DismissNotice()
    {
        if (NoticeText == _standing) _standing = null;
        _noticeCts?.Cancel(); NoticeText = ""; NoticeFile = null;
        ShowStanding();
    }
}
