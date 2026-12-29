using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Threading;

namespace TrafficScope.Runner;

public partial class KeyValueEditor : UserControl { public KeyValueEditor() => InitializeComponent(); }
public partial class VariablesEditor : UserControl { public VariablesEditor() => InitializeComponent(); }
public partial class AuthEditor : UserControl { public AuthEditor() => InitializeComponent(); }
public partial class RuleEditor : UserControl { public RuleEditor() => InitializeComponent(); }
public partial class VariableUses : UserControl { public VariableUses() => InitializeComponent(); }
public partial class CollectionEditorView : UserControl { public CollectionEditorView() => InitializeComponent(); }
public partial class FolderEditorView : UserControl { public FolderEditorView() => InitializeComponent(); }

public partial class RequestEditorView : UserControl
{
    /// <summary>From this width the variables stand next to the editor; below it they are a tab.</summary>
    const double WideFrom = 800;

    public RequestEditorView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Fit(e.NewSize.Width);
    }

    void Fit(double width)
    {
        var wide = width >= WideFrom;
        Aside.IsVisible = wide;
        VariablesTab.IsVisible = !wide;
        if (wide && Tabs.SelectedItem == VariablesTab) Tabs.SelectedIndex = 0;
    }
}

public partial class CollectionsPage : UserControl
{
    public CollectionsPage()
    {
        InitializeComponent();
        EditorHost.ContentTemplate = new EditorTemplate();
        Tree.AddHandler(ContextRequestedEvent, OnTreeMenu, handledEventsToo: true);
        Tree.AddHandler(KeyDownEvent, OnTreeKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPageKey, handledEventsToo: true);
        SizeChanged += (_, e) => EnvironmentLabel.MaxWidth = e.NewSize.Width < 820 ? 0 : double.PositiveInfinity;
    }

    /// <summary>A new view for every opened item. A reused one would keep the text boxes' undo history, and Undo could then put another request's body into this one.</summary>
    sealed class EditorTemplate : IDataTemplate
    {
        public bool Match(object? data) => data is NodeEditorVm;
        public Control? Build(object? data) => data switch
        {
            RequestEditorVm => new RequestEditorView(), CollectionEditorVm => new CollectionEditorView(), FolderEditorVm => new FolderEditorView(), _ => null,
        };
    }

    CollectionsVm? Vm => DataContext as CollectionsVm;
    /// <summary>The menu that was opened last (tests check and click its items).</summary>
    public ContextMenu? LastMenu { get; private set; }

    void OnMore(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TreeRowVm row } c) OpenMenu(c, row);
    }

    void OnTreeMenu(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Source is not Control c) return;
        var row = c.DataContext as TreeRowVm ?? Vm?.SelectedRow;
        if (row is null) return;
        OpenMenu(c, row);
        e.Handled = true;
    }

    void OpenMenu(Control target, TreeRowVm row)
    {
        if (Vm is not { } vm) return;
        MenuItem Item(string header, System.Windows.Input.ICommand command) => new() { Header = header, Command = command, CommandParameter = row };
        var items = new List<Control>();
        if (row.IsRequest) { items.Add(Item("Run with data file", vm.RunWithDataFileCommand)); items.Add(Item("Duplicate", vm.DuplicateCommand)); }
        else { items.Add(Item("New request…", vm.NewRequestCommand)); items.Add(Item("New folder…", vm.NewFolderCommand)); }
        items.Add(Item("Rename…", vm.RenameCommand));
        if (row.IsCollection) items.Add(Item("Export…", vm.ExportCommand));
        items.Add(new Separator());
        items.Add(Item("Delete…", vm.DeleteCommand));
        LastMenu?.Close();
        LastMenu = new ContextMenu { ItemsSource = items };
        LastMenu.Open(target);
    }

    void OnTreeKey(object? sender, KeyEventArgs e)
    {
        if (Vm is not { SelectedRow: { } row } vm || e.KeyModifiers != KeyModifiers.None) return;
        switch (e.Key)
        {
            case Key.Left or Key.Right:
                vm.SetOpen(row, e.Key == Key.Right);
                Dispatcher.UIThread.Post(() => { if (vm.SelectedRow is { } s) Tree.ContainerFromItem(s)?.Focus(); }, DispatcherPriority.Background);
                break;
            case Key.F2: vm.RenameCommand.Execute(row); break;
            case Key.Delete: vm.DeleteCommand.Execute(row); break;
            default: return;
        }
        e.Handled = true;
    }

    void OnPageKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.S || e.KeyModifiers is not (KeyModifiers.Control or KeyModifiers.Meta) || Vm?.Editor is not { IsDirty: true }) return;
        Vm.SaveCommand.Execute(null);
        e.Handled = true;
    }
}
