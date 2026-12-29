namespace TrafficScope.Runner;

public enum SaveChoice { Save, Discard, Cancel }

/// <summary>Dialogs and file pickers of the Runner pages. The main window implements it; tests use a fake or the real windows.</summary>
public interface IRunnerUi
{
    /// <summary>One line of text; null when cancelled. <paramref name="check"/> returns why a text cannot be used, or null.</summary>
    Task<string?> AskTextAsync(string title, string label, string initial, string confirmText, Func<string, string?> check);
    Task SetClipboardAsync(string text);
    Task<bool> ConfirmAsync(string title, string message, string confirmText);
    Task<SaveChoice> AskUnsavedAsync(string what);
    Task<string?> PickImportFileAsync();
    Task<string?> PickExportFileAsync(string suggestedName);
    /// <summary>A CSV or JSON data file to run.</summary>
    Task<string?> PickDataFileAsync();
    /// <summary>Where to write a file; the type comes from the ending of <paramref name="suggestedName"/>.</summary>
    Task<string?> PickSaveFileAsync(string title, string suggestedName);
    /// <summary>What an import found; true when the user pressed Import.</summary>
    Task<bool> ShowImportAsync(ImportVm model);
    Task ShowEnvironmentsAsync(EnvironmentsVm model);
    /// <summary>True when the request was added.</summary>
    Task<bool> ShowAddToCollectionAsync(AddToCollectionVm model);
}
