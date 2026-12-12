using System.Reflection;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

/// <summary>Set link: the dialog, the save and the Test under one hold of the work gate.</summary>
public sealed class BlobLinkPromptTests
{
    // Made up, not a link: only the publisher's save may receive it, and no assertion names it
    private const string SentinelLink = "blob-upload-sentinel-0123456789";

    private static (BlobLinkPrompt Prompt, FakeUi Ui, FakeBlobPublisher Blob, WorkGate Gate) NewPrompt()
    {
        var ui = new FakeUi();
        var blob = new FakeBlobPublisher { HasUploadLink = false };
        var gate = new WorkGate();
        gate.SetStarted(true);
        return (new BlobLinkPrompt(ui, blob, gate), ui, blob, gate);
    }

    [Fact]
    public async Task ASavedLinkIsTestedAtOnceAndBothResultsComeBack()
    {
        var (prompt, ui, blob, _) = NewPrompt();
        ui.BlobLinkAnswers.Enqueue(SentinelLink);
        blob.SaveResult = new BlobLinkSaveResult(BlobLinkSave.Saved, BlobLinkProblem.None, null, true);
        using var cts = new CancellationTokenSource();

        BlobLinkPromptResult result = await prompt.AskSaveAndTestAsync(ct: cts.Token);

        Assert.Equal(BlobLinkOutcome.Saved, result.Outcome);
        Assert.Same(blob.SaveResult, result.Save);
        Assert.Same(blob.TestResult, result.Test);
        Assert.Equal((1, 1, 1), (ui.BlobLinkPrompts, blob.SaveCalls, blob.TestCalls));
        Assert.Equal(cts.Token, blob.LastTestToken);
        Assert.False(prompt.IsOpen);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankOrCancelledDialogSavesNothing(string? answer)
    {
        var (prompt, ui, blob, _) = NewPrompt();
        ui.BlobLinkAnswers.Enqueue(answer);

        BlobLinkPromptResult result = await prompt.AskSaveAndTestAsync();

        Assert.Equal(BlobLinkOutcome.Cancelled, result.Outcome);
        Assert.Null(result.Save);
        Assert.Equal((0, 0), (blob.SaveCalls, blob.TestCalls));
    }

    [Theory]
    [InlineData(BlobLinkSave.NotALink, "NotALink")]
    [InlineData(BlobLinkSave.Busy, "Busy")]
    [InlineData(BlobLinkSave.Failed, "SaveFailed")]
    public async Task ASaveThatDidntSaveRunsNoTest(BlobLinkSave save, string expected)
    {
        var (prompt, ui, blob, _) = NewPrompt();
        ui.BlobLinkAnswers.Enqueue(SentinelLink);
        blob.SaveResult = new BlobLinkSaveResult(save, BlobLinkProblem.CannotUpload, null, false);

        BlobLinkPromptResult result = await prompt.AskSaveAndTestAsync();

        Assert.Equal(expected, result.Outcome.ToString());
        Assert.Equal(save, result.Save!.Outcome);
        Assert.Null(result.Test);
        Assert.Equal((1, 0), (blob.SaveCalls, blob.TestCalls));
    }

    [Fact]
    public async Task ADialogThatFailsSavesNothing()
    {
        var (prompt, ui, blob, _) = NewPrompt();
        ui.FailBlobLinkPrompt = true;

        Assert.Equal(BlobLinkOutcome.DialogFailed, (await prompt.AskSaveAndTestAsync()).Outcome);
        Assert.Equal(0, blob.SaveCalls);
        Assert.False(prompt.IsOpen);
    }

    [Fact]
    public async Task ASaveThatThrowsIsSaveFailedAndATestThatThrowsLeavesNoTest()
    {
        var (prompt, ui, blob, _) = NewPrompt();
        ui.BlobLinkAnswers.Enqueue(SentinelLink);
        blob.ThrowOnSave = new IOException("disk");
        Assert.Equal(BlobLinkOutcome.SaveFailed, (await prompt.AskSaveAndTestAsync()).Outcome);

        blob.ThrowOnSave = null;
        blob.ThrowOnTest = new InvalidOperationException("test");
        ui.BlobLinkAnswers.Enqueue(SentinelLink);
        BlobLinkPromptResult result = await prompt.AskSaveAndTestAsync();

        Assert.Equal(BlobLinkOutcome.Saved, result.Outcome);
        Assert.Null(result.Test);
    }

    [Fact]
    public async Task ABusyOrUnstartedGateOpensNothing()
    {
        var (prompt, ui, blob, gate) = NewPrompt();
        ui.BlobLinkAnswers.Enqueue(SentinelLink);

        using (gate.Hold())
        {
            Assert.Equal(BlobLinkOutcome.Busy, (await prompt.AskSaveAndTestAsync()).Outcome);
        }

        gate.SetBusy(true);
        Assert.Equal(BlobLinkOutcome.Busy, (await prompt.AskSaveAndTestAsync()).Outcome);
        gate.SetBusy(false);
        gate.SetRefreshing(true);
        Assert.Equal(BlobLinkOutcome.Busy, (await prompt.AskSaveAndTestAsync()).Outcome);

        Assert.Equal((0, 0), (ui.BlobLinkPrompts, blob.SaveCalls));
    }

    [Fact]
    public async Task ASecondPromptWhileOneIsOpenIsBusy()
    {
        var (prompt, ui, blob, _) = NewPrompt();
        ui.BlobLinkAnswers.Enqueue(SentinelLink);
        BlobLinkOutcome? second = null;
        ui.OnDialogOpen = () =>
        {
            Task<BlobLinkPromptResult> nested = prompt.AskSaveAndTestAsync();
            Assert.True(nested.IsCompleted);
            second = nested.Result.Outcome;
        };

        Assert.Equal(BlobLinkOutcome.Saved, (await prompt.AskSaveAndTestAsync()).Outcome);

        Assert.Equal(BlobLinkOutcome.Busy, second);
        Assert.Equal(1, ui.BlobLinkPrompts);
        Assert.Equal(1, blob.SaveCalls);
    }

    [Fact]
    public async Task TestingIsShownAfterASavedSaveAndBeforeTheTestOnly()
    {
        var (prompt, ui, blob, _) = NewPrompt();
        ui.BlobLinkAnswers.Enqueue(SentinelLink);
        var seen = new List<(int Saves, int Tests)>();
        var testGate = new TaskCompletionSource();
        blob.TestGate = testGate;

        Task<BlobLinkPromptResult> run = prompt.AskSaveAndTestAsync(() => seen.Add((blob.SaveCalls, blob.TestCalls)));
        Assert.Equal([(1, 0)], seen);
        testGate.SetResult();
        Assert.Equal(BlobLinkOutcome.Saved, (await run).Outcome);
        Assert.Single(seen);

        ui.BlobLinkAnswers.Enqueue(SentinelLink);
        blob.SaveResult = new BlobLinkSaveResult(BlobLinkSave.NotALink, BlobLinkProblem.Invalid, null, false);
        Assert.Equal(BlobLinkOutcome.NotALink, (await prompt.AskSaveAndTestAsync(() => seen.Add((0, 0)))).Outcome);
        Assert.Single(seen);
    }

    [Fact]
    public async Task OneHoldCoversTheDialogTheSaveAndTheTest()
    {
        var (prompt, ui, blob, gate) = NewPrompt();
        ui.BlobLinkAnswers.Enqueue(SentinelLink);
        bool heldInDialog = false;
        ui.OnDialogOpen = () => heldInDialog = gate.IsHeld && prompt.IsOpen;
        var testGate = new TaskCompletionSource();
        blob.TestGate = testGate;

        Task<BlobLinkPromptResult> run = prompt.AskSaveAndTestAsync();
        Assert.False(run.IsCompleted);
        Assert.True(gate.IsHeld);
        Assert.True(prompt.IsOpen);
        Assert.False(gate.CanStart);

        testGate.SetResult();
        Assert.Equal(BlobLinkOutcome.Saved, (await run).Outcome);
        Assert.True(heldInDialog);
        Assert.False(gate.IsHeld);
        Assert.True(gate.CanStart);
    }

    [Fact]
    public void NeitherThePromptNorItsResultCanHoldText()
    {
        // The typed link lives only in a local: no field or property here is a string
        Type[] types = [typeof(BlobLinkPrompt), typeof(BlobLinkPromptResult)];
        foreach (Type type in types)
        {
            Assert.DoesNotContain(type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
                field => field.FieldType == typeof(string));
            Assert.DoesNotContain(type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
                property => property.PropertyType == typeof(string));
        }
    }
}
