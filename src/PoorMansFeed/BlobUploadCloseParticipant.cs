using System.Diagnostics;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed;

/// <summary>
/// The close's question while the publisher is busy; a yes takes its hold, and the chain's final loop stops it.
/// </summary>
internal sealed class BlobUploadCloseParticipant(IBlobPublisher blob, IWorkGate? gate, IUiServices? ui) : ICloseParticipant
{
    private bool _stopping;

    public bool HoldsClose => blob.IsBusy || _stopping;

    public bool AsksBeforeClose => blob.IsBusy;

    /// <summary>Holds the gate while the question is open; a dialog that fails to show is a no.</summary>
    public async Task<bool> AskBeforeCloseAsync()
    {
        if (!blob.IsBusy || ui is null)
            return true;

        using IDisposable? hold = gate?.Hold();
        try
        {
            return await ui.ConfirmAsync(AppText.CloseUploadTitle, AppText.CloseUploadBody, AppText.CloseUploadButton);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Taken at the yes, so a pass that starts after it ends Stopped and sends nothing; a later no releases it
    // and leaves a running pass to finish
    public IDisposable? HoldRunsForClose() => blob.HoldForClose();

    public async Task StopForCloseAsync()
    {
        _stopping = true;
        try
        {
            await blob.StopAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"The upload's stop failed unexpectedly: {ex.GetType().Name}");
        }
        finally
        {
            _stopping = false;
        }
    }
}
