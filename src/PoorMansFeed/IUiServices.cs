using PoorMansFeed.Core;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed;

/// <summary>
/// Everything the view model needs from a window, behind an interface so tests use a fake and never open a dialog,
/// the clipboard or a folder. Every dialog returns null (or false) when it is cancelled.
/// </summary>
public interface IUiServices
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText);
    Task CopyTextAsync(string text);
    Task OpenFolderAsync(string path);
    Task OpenFileAsync(string path);

    /// <summary>Asks the default browser to show the page; throws when it can't be asked.</summary>
    Task OpenWebPageAsync(WebPage page);

    /// <summary>
    /// Shows an owned notice whose only button is <see cref="GraphiteUi.AppInfo.CloseAppText"/>, before the app closes.
    /// Completes however it is dismissed.
    /// </summary>
    Task ShowClosingNoticeAsync(string title, string message);

    /// <summary>Closes the main window without the busy-close prompt, which ends the app.</summary>
    void CloseApplication();

    /// <summary>Asks for the IPinfo API token. Null = cancelled.</summary>
    Task<string?> PromptForTokenAsync(TokenPromptReason reason);

    /// <summary>Asks for the AbuseIPDB key, with the texts for <paramref name="why"/>. Null = cancelled.</summary>
    Task<string?> PromptForAbuseIpDbKeyAsync(AbuseKeyAsk why);

    /// <summary>Asks for the Blob Storage upload link, in an empty masked box. Null = cancelled.</summary>
    Task<string?> PromptForBlobUploadLinkAsync();

    /// <summary>
    /// Asks for the Blob Storage read link, filled with <paramref name="savedReadLink"/>. Returns the trimmed text, empty to
    /// clear the link; null = cancelled. A changed link the read link rule refuses can't be saved.
    /// </summary>
    Task<string?> PromptForBlobReadLinkAsync(string savedReadLink, Func<BlobReadLink, bool>? isUploadLink);

    /// <summary>Asks for a folder, starting in startFolder when it exists. Null = cancelled or not a local folder.</summary>
    Task<string?> ChooseFolderAsync(string? startFolder);

    /// <summary>Asks which large ranges to export. Null = cancelled; otherwise the networks to include.</summary>
    Task<IReadOnlyList<string>?> ChooseLargeRangesAsync(LargeRangePrompt prompt);

    /// <summary>
    /// Shows the new addresses until the user closes the dialog. Copy, inside the dialog, puts CopyText on the clipboard
    /// </summary>
    Task ShowNewAddressesAsync(NewAddressesPrompt prompt);

    /// <summary>Shows the rules for the prompt's files until the dialog is closed; nothing in it is saved.</summary>
    Task ShowModSecurityRulesAsync(ModSecurityRulesPrompt prompt);

    /// <summary>Lists the feed's links until the dialog is closed; each row's Copy copies its one whole link.</summary>
    Task ShowCopyLinksAsync(CopyLinksPrompt prompt);

    /// <summary>Says no feed type is ticked and offers the Settings page. Completes however it is dismissed.</summary>
    Task<ConfigureFeedsChoice> AskToConfigureFeedsAsync();

    /// <summary>
    /// Shows the dataset update window, or brings it forward when it is already open, and returns at once: closing the
    /// window only hides it, so nothing waits on it.
    /// </summary>
    void ShowDatasetUpdate();

    /// <summary>
    /// Shows the Settings page, as its nav item does, on the tab given; with none it keeps the tab already selected.
    /// While start-up has stopped it does nothing, the tab included.
    /// </summary>
    void ShowSettingsPage(SettingsTab? tab = null);

    /// <summary>Runs the action later on the UI thread, without waiting; a Core event's listener posts here.</summary>
    void PostToUiThread(Action action);
}
