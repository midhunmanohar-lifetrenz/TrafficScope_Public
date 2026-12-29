using Avalonia.Controls;
using Avalonia.Platform.Storage;
using TrafficScope.Runner;

namespace TrafficScope;

/// <summary>Dialogs of the Runner pages, and the questions about a run and unsaved changes before the window closes.</summary>
public partial class MainWindow : IRunnerUi
{
    bool _closeAgreed, _askingToClose;

    void InitRunner()
    {
        _vm.Runner.Ui = this;
        Closing += OnClosingWithUnsavedChanges;   // before the handler that shuts the capture down
    }

    void OnClosingWithUnsavedChanges(object? sender, WindowClosingEventArgs e)
    {
        // At log-off or shutdown there is no time to ask, and the system proxy must still be switched off.
        if (e.CloseReason == WindowCloseReason.OSShutdown) { if (_vm.HasActiveRun) _vm.Runner.Run.StopNow(); return; }
        if (_closeAgreed || !(_vm.HasUnsavedCollectionChanges || _vm.HasActiveRun)) return;
        e.Cancel = true;
        if (!_askingToClose) _ = AskThenCloseAsync();
    }

    async Task AskThenCloseAsync()
    {
        _askingToClose = true;
        try
        {
            var editorLeft = false;
            while (true)   // looked at again after every question: the window never closes over a run
            {
                if (_vm.HasActiveRun)
                {
                    _vm.Page = ViewModels.ShellPage.Runner;
                    if (!await RunnerDialogs.ConfirmAsync(this, "A run is still going on",
                            "Tapline has to stay open while rows are being sent.\n\nStop and quit: the row that is on its way is finished first, then the app closes. The rows after it are not sent. The results so far are saved.", "Stop and quit")) return;
                    await _vm.Runner.Run.StopAndWaitAsync();
                }
                else if (!editorLeft && _vm.HasUnsavedCollectionChanges)
                {
                    _vm.Page = ViewModels.ShellPage.Collections;
                    if (!await _vm.Runner.Collections.LeaveEditorAsync()) return;
                    editorLeft = true;   // saved, or the user chose not to save
                }
                else break;
            }
            _closeAgreed = true;
            Close();
        }
        finally { _askingToClose = false; }
    }

    public Task<string?> AskTextAsync(string title, string label, string initial, string confirmText, Func<string, string?> check) =>
        RunnerDialogs.AskTextAsync(this, title, label, initial, confirmText, check);

    public Task<SaveChoice> AskUnsavedAsync(string what) => RunnerDialogs.AskUnsavedAsync(ActiveDialog ?? this, what);

    /// <summary>The environments window asks its questions on top of itself, not behind it.</summary>
    Window? ActiveDialog => OwnedWindows.OfType<EnvironmentsWindow>().LastOrDefault();

    Task<bool> IRunnerUi.ConfirmAsync(string title, string message, string confirmText) =>
        ActiveDialog is { } d ? RunnerDialogs.ConfirmAsync(d, title, message, confirmText) : ConfirmAsync(title, message, confirmText);

    static readonly FilePickerFileType PostmanFiles = new("Postman collection or environment") { Patterns = ["*.json"] };

    public async Task<string?> PickImportFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = "Import a Postman collection or environment", AllowMultiple = false, FileTypeFilter = [PostmanFiles, FilePickerFileTypes.All] });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickExportFileAsync(string suggestedName)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        { Title = "Export as a Postman v2.1 collection", SuggestedFileName = suggestedName, DefaultExtension = "json", FileTypeChoices = [PostmanFiles] });
        return file?.TryGetLocalPath();
    }

    static readonly FilePickerFileType DataFiles = new("Data file (CSV or JSON)") { Patterns = ["*.csv", "*.tsv", "*.txt", "*.json"] };

    public async Task<string?> PickDataFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = "Choose a data file", AllowMultiple = false, FileTypeFilter = [DataFiles, FilePickerFileTypes.All] });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickSaveFileAsync(string title, string suggestedName)
    {
        var ending = System.IO.Path.GetExtension(suggestedName).TrimStart('.');
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        { Title = title, SuggestedFileName = suggestedName, DefaultExtension = ending, FileTypeChoices = [new(ending.ToUpperInvariant() + " file") { Patterns = ["*." + ending] }] });
        return file?.TryGetLocalPath();
    }

    public Task<bool> ShowImportAsync(ImportVm model) => new ImportWindow(model).ShowDialog<bool>(this);
    public Task ShowEnvironmentsAsync(EnvironmentsVm model) => new EnvironmentsWindow(model).ShowDialog(this);
    public Task<bool> ShowAddToCollectionAsync(AddToCollectionVm model) => new AddToCollectionWindow(model).ShowDialog<bool>(this);
}
