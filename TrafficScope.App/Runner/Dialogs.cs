using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace TrafficScope.Runner;

public partial class ImportWindow : Window
{
    public ImportWindow() => InitializeComponent();
    public ImportWindow(ImportVm vm) : this() => DataContext = vm;
    void OnCancel(object? s, RoutedEventArgs e) => Close(false);
    async void OnImport(object? s, RoutedEventArgs e) { if (DataContext is ImportVm vm && await vm.SaveAsync()) Close(true); }
    /// <summary>Not while it is being stored: the caller has to learn the result.</summary>
    protected override void OnClosing(WindowClosingEventArgs e) { if (DataContext is ImportVm { IsBusy: true } && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true; base.OnClosing(e); }
}

public partial class AddToCollectionWindow : Window
{
    public AddToCollectionWindow() => InitializeComponent();
    public AddToCollectionWindow(AddToCollectionVm vm) : this() => DataContext = vm;
    void OnCancel(object? s, RoutedEventArgs e) => Close(false);
    async void OnAdd(object? s, RoutedEventArgs e) { if (DataContext is AddToCollectionVm vm && await vm.AddAsync()) Close(true); }
    protected override void OnClosing(WindowClosingEventArgs e) { if (DataContext is AddToCollectionVm { IsBusy: true } && e.CloseReason == WindowCloseReason.WindowClosing) e.Cancel = true; base.OnClosing(e); }
}

public partial class EnvironmentEditor : UserControl { public EnvironmentEditor() => InitializeComponent(); }

public partial class EnvironmentsWindow : Window
{
    bool _agreed, _asking;
    public EnvironmentsWindow()
    {
        InitializeComponent();
        // a new view per environment, so Undo in a text box never brings back another environment's value
        EditHost.ContentTemplate = new FreshTemplate();
    }
    public EnvironmentsWindow(EnvironmentsVm vm) : this() => DataContext = vm;

    sealed class FreshTemplate : IDataTemplate
    {
        public bool Match(object? data) => data is EnvironmentEditVm;
        public Control? Build(object? data) => data is null ? null : new EnvironmentEditor();
    }

    void OnClose(object? s, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_agreed && e.CloseReason is not (WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown) && DataContext is EnvironmentsVm vm)
        {
            e.Cancel = true;
            if (!_asking) _ = AskAsync(vm);
        }
        base.OnClosing(e);
    }

    async Task AskAsync(EnvironmentsVm vm)
    {
        _asking = true;
        try { if (await vm.MayCloseAsync()) { _agreed = true; Close(); } }
        finally { _asking = false; }
    }
}

/// <summary>Small questions, in the look of the other dialogs.</summary>
public static class RunnerDialogs
{
    static Window Make(string title, params Control[] content)
    {
        return new Window
        {
            Title = title, Width = 440, SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = Layout(title, content[..^1], content[^1]),
        };
    }

    /// <summary>The look of every small window: a heading, the text, and a bar at the bottom with the buttons.</summary>
    internal static Control Layout(string title, Control[] content, Control buttons)
    {
        var body = new StackPanel { Margin = new Thickness(16, 14, 16, 16), Spacing = 8 };
        body.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, Classes = { "windowTitle" } });
        foreach (var c in content) body.Children.Add(c);
        return new StackPanel { Children = { body, new Border { Classes = { "windowFoot" }, Child = buttons } } };
    }

    internal static StackPanel Buttons(params Control[] buttons)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        p.Children.AddRange(buttons);
        return p;
    }

    internal static TextBlock Message(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "body" }, LineHeight = 19 };

    public static async Task<string?> AskTextAsync(Window owner, string title, string label, string initial, string confirmText, Func<string, string?> check)
    {
        var box = new TextBox { Name = "TextInput", Text = initial };
        AutomationProperties.SetName(box, label);
        var error = new TextBlock { Classes = { "danger" }, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var ok = new Button { Name = "OkButton", Content = confirmText, Classes = { "primary" }, IsDefault = true };
        var cancel = new Button { Content = "Cancel", Classes = { "secondary" }, IsCancel = true };
        var dlg = Make(title, new StackPanel { Children = { new TextBlock { Text = label, Classes = { "fieldLabel" } }, box } }, error, Buttons(cancel, ok));
        string? result = null;
        ok.Click += (_, _) =>
        {
            if (check(box.Text ?? "") is { } problem) { error.Text = problem; error.IsVisible = true; box.Focus(); return; }
            result = box.Text ?? "";
            dlg.Close();
        };
        cancel.Click += (_, _) => dlg.Close();
        dlg.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        await dlg.ShowDialog(owner);
        return result;
    }

    public static async Task<bool> ConfirmAsync(Window owner, string title, string message, string confirmText)
    {
        var result = false;
        var ok = new Button { Name = "OkButton", Content = confirmText, Classes = { "primary", "stop" } };
        var cancel = new Button { Content = "Cancel", Classes = { "secondary" }, IsCancel = true };
        var dlg = Make(title, Message(message), Buttons(cancel, ok));
        ok.Click += (_, _) => { result = true; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        await dlg.ShowDialog(owner);
        return result;
    }

    public static async Task<SaveChoice> AskUnsavedAsync(Window owner, string what)
    {
        var result = SaveChoice.Cancel;
        var save = new Button { Name = "SaveChoice", Content = "Save", Classes = { "primary" }, IsDefault = true };
        var discard = new Button { Name = "DiscardChoice", Content = "Discard changes", Classes = { "ghost" } };
        var cancel = new Button { Name = "CancelChoice", Content = "Cancel", Classes = { "secondary" }, IsCancel = true };
        var dlg = Make("Save the changes?", Message($"There are changes in {what} that are not saved."), Buttons(discard, cancel, save));
        save.Click += (_, _) => { result = SaveChoice.Save; dlg.Close(); };
        discard.Click += (_, _) => { result = SaveChoice.Discard; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        await dlg.ShowDialog(owner);
        return result;
    }
}
