using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed;

/// <summary>What became of one Set link. The link itself is never part of it.</summary>
internal enum BlobLinkOutcome { Saved, Cancelled, Busy, NotALink, SaveFailed, DialogFailed }

/// <summary>
/// The outcome, the save's result once a save ran, and after Saved the Test's result, which is null when the Test
/// couldn't run. A class, not a record, though it holds no link: nothing here may grow to print one.
/// </summary>
internal sealed class BlobLinkPromptResult(BlobLinkOutcome outcome, BlobLinkSaveResult? save = null, BlobTestResult? test = null)
{
    public BlobLinkOutcome Outcome { get; } = outcome;
    public BlobLinkSaveResult? Save { get; } = save;
    public BlobTestResult? Test { get; } = test;
}

/// <summary>
/// Set link on the Settings page: the dialog, the save and the Test under one hold of the work gate. The typed link
/// passes straight from the dialog to the publisher, in a local variable only, and is never returned, stored or raised.
/// </summary>
internal sealed class BlobLinkPrompt(IUiServices ui, IBlobPublisher blob, IWorkGate gate)
{
    private bool _isOpen;

    /// <summary>True while the dialog is open or its save or Test runs.</summary>
    public bool IsOpen => _isOpen;

    /// <summary>The gate the prompt holds, so a view model can refuse a prompt built on another one.</summary>
    internal IWorkGate Gate => gate;

    public event EventHandler? IsOpenChanged;

    /// <summary>The dialog, the save and on Saved the Test; showTesting runs between the save and the Test.</summary>
    public async Task<BlobLinkPromptResult> AskSaveAndTestAsync(Action? showTesting = null, CancellationToken ct = default)
    {
        if (_isOpen || !gate.CanStart)
        {
            return new BlobLinkPromptResult(BlobLinkOutcome.Busy);
        }

        SetOpen(true);
        try
        {
            using IDisposable hold = gate.Hold();
            string? link;
            try
            {
                link = await ui.PromptForBlobUploadLinkAsync();
            }
            catch (Exception)
            {
                return new BlobLinkPromptResult(BlobLinkOutcome.DialogFailed);
            }

            if (string.IsNullOrWhiteSpace(link))
            {
                return new BlobLinkPromptResult(BlobLinkOutcome.Cancelled);
            }

            BlobLinkSaveResult save;
            try
            {
                save = await blob.SaveUploadLinkAsync(link);
            }
            catch (Exception)
            {
                return new BlobLinkPromptResult(BlobLinkOutcome.SaveFailed);
            }

            BlobLinkOutcome outcome = save.Outcome switch
            {
                BlobLinkSave.Saved => BlobLinkOutcome.Saved,
                BlobLinkSave.NotALink => BlobLinkOutcome.NotALink,
                BlobLinkSave.Busy => BlobLinkOutcome.Busy,
                _ => BlobLinkOutcome.SaveFailed,
            };
            if (outcome != BlobLinkOutcome.Saved)
            {
                return new BlobLinkPromptResult(outcome, save);
            }

            // A saved link forgets the container's access, so nothing uploads until a Test finds it private
            showTesting?.Invoke();
            BlobTestResult? test;
            try
            {
                test = await blob.TestAsync(ct);
            }
            catch (Exception)
            {
                test = null;
            }

            return new BlobLinkPromptResult(BlobLinkOutcome.Saved, save, test);
        }
        finally
        {
            SetOpen(false);
        }
    }

    private void SetOpen(bool open)
    {
        _isOpen = open;
        IsOpenChanged?.Invoke(this, EventArgs.Empty);
    }
}
