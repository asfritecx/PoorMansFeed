using PoorMansFeed.Core;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

public sealed class BlobUploadCloseParticipantTests
{
    private readonly WorkGate _gate = new();
    private readonly FakeUi _ui = new();
    private readonly FakeBlobPublisher _blob = new();

    private BlobUploadCloseParticipant Participant(bool noUi = false) => new(_blob, _gate, noUi ? null : _ui);

    [Fact]
    public async Task NotBusyItAsksNothingAgreesAndItsStopReturnsAtOnce()
    {
        BlobUploadCloseParticipant participant = Participant();

        Assert.False(participant.AsksBeforeClose);
        Assert.False(participant.HoldsClose);
        // Stopped in the chain's final loop, so a later no to the update leaves a running upload to finish
        Assert.False(((ICloseParticipant)participant).StopsWhenAgreed);
        Assert.True(await participant.AskBeforeCloseAsync());
        Assert.Empty(_ui.Confirms);
        Task stop = participant.StopForCloseAsync();

        Assert.True(stop.IsCompletedSuccessfully);
        Assert.False(participant.HoldsClose);
    }

    [Fact]
    public async Task BusyWithNoDialogsItAgreesWithoutAsking()
    {
        _blob.IsBusy = true;

        Assert.True(await Participant(noUi: true).AskBeforeCloseAsync());
        Assert.Empty(_ui.Confirms);
    }

    [Fact]
    public async Task BusyItAsksTheUploadQuestionHoldingTheGateWhileOpen()
    {
        _blob.IsBusy = true;
        BlobUploadCloseParticipant participant = Participant();
        bool? heldWhileOpen = null;
        _ui.OnDialogOpen = () => heldWhileOpen = _gate.IsHeld;

        Assert.True(participant.AsksBeforeClose);
        Assert.True(participant.HoldsClose);
        Assert.True(await participant.AskBeforeCloseAsync());

        var (title, message, button) = Assert.Single(_ui.Confirms);
        Assert.Equal(AppText.CloseUploadTitle, title);
        Assert.Equal(AppText.CloseUploadBody, message);
        Assert.Equal(AppText.CloseUploadButton, button);
        Assert.True(heldWhileOpen);
        Assert.False(_gate.IsHeld);
        Assert.Equal(0, _blob.StopCalls);
    }

    [Fact]
    public void HoldRunsForCloseIsThePublishersHoldAndReleasesIt()
    {
        BlobUploadCloseParticipant participant = Participant();

        IDisposable? hold = participant.HoldRunsForClose();

        Assert.NotNull(hold);
        Assert.Equal(1, _blob.Holds);
        hold.Dispose();
        Assert.Equal(0, _blob.Holds);
    }

    [Fact]
    public async Task ItsStopStopsThePublisherAndWaitsForIt()
    {
        _blob.UploadGate = new TaskCompletionSource();
        Task<IReadOnlyDictionary<string, BlobUploadOutcome>> upload = _blob.UploadSavedFeedsAsync([Feed()], CancellationToken.None);
        BlobUploadCloseParticipant participant = Participant();
        Assert.True(await participant.AskBeforeCloseAsync());
        var stopGate = new TaskCompletionSource();
        _blob.StopGate = stopGate;

        Task stop = participant.StopForCloseAsync();
        await upload;

        Assert.Equal(1, _blob.StopCalls);
        Assert.False(stop.IsCompleted);
        Assert.False(_blob.IsBusy);
        Assert.True(participant.HoldsClose);
        stopGate.SetResult();
        await stop;
        Assert.False(participant.HoldsClose);
    }

    private static SavedFeed Feed() =>
        new("AS64500", PoorMansFeed.Core.History.FeedKind.Asn,
            new SavedFeedPick("64500", null, false, null, null, null, [], [], [], [], true, 12, 24), DateTimeOffset.UnixEpoch, null, false);

    [Fact]
    public async Task ANoOrAFailedDialogIsFalseAndStopsNothing()
    {
        _blob.IsBusy = true;
        BlobUploadCloseParticipant participant = Participant();

        _ui.ConfirmResult = false;
        Assert.False(await participant.AskBeforeCloseAsync());
        _ui.ConfirmResult = true;
        _ui.ConfirmException = new InvalidOperationException("no dialog");
        Assert.False(await participant.AskBeforeCloseAsync());

        Assert.Equal(0, _blob.StopCalls);
        Assert.True(_blob.IsBusy);
        Assert.False(_gate.IsHeld);
    }

    [Fact]
    public async Task AStopThatFailsDoesntThrowAndNoLongerHolds()
    {
        _blob.UploadGate = new TaskCompletionSource();
        Task<IReadOnlyDictionary<string, BlobUploadOutcome>> upload = _blob.UploadSavedFeedsAsync([Feed()], CancellationToken.None);
        _blob.StopFailure = new InvalidOperationException("broken");
        BlobUploadCloseParticipant participant = Participant();

        await participant.StopForCloseAsync();
        await upload;

        Assert.Equal(1, _blob.StopCalls);
        Assert.False(participant.HoldsClose);
    }
}
