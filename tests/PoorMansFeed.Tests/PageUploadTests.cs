using PoorMansFeed.Core;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

public sealed class PageUploadTests
{
    private static readonly IReadOnlyList<FeedUploadFile> Files = [new("/export/fortigate/AS13335_ipv4.txt", "ab12")];

    private static readonly BlobUploadOutcome Uploaded =
        new(true, 1, 0, BlobUploadFailure.None, null, false, null, false, BlobLinkProblem.None);

    internal static FeedFileChange Change(string path, string? hash) =>
        new(path, FeedType.Fortigate, FeedFamilies.IPv4, FeedEntryChanges.None, FeedEntryChanges.None,
            FeedFileState.Read, hash);

    [Fact]
    public async Task With_no_publisher_it_gives_null_and_shows_nothing()
    {
        int shown = 0;

        BlobUploadOutcome? outcome = await PageUpload.RunAsync(null, Files, () => shown++, CancellationToken.None);

        Assert.Null(outcome);
        Assert.Equal(0, shown);
    }

    [Fact]
    public async Task With_no_link_it_gives_null_and_calls_nothing()
    {
        var blob = new FakeBlobPublisher { HasUploadLink = false, UploadFilesResult = Uploaded };
        int shown = 0;

        BlobUploadOutcome? outcome = await PageUpload.RunAsync(blob, Files, () => shown++, CancellationToken.None);

        Assert.Null(outcome);
        Assert.Equal(0, shown);
        Assert.Equal(0, blob.UploadFilesCalls);
    }

    [Fact]
    public async Task With_no_files_it_gives_null_and_calls_nothing()
    {
        var blob = new FakeBlobPublisher { UploadFilesResult = Uploaded };
        int shown = 0;

        BlobUploadOutcome? outcome = await PageUpload.RunAsync(blob, [], () => shown++, CancellationToken.None);

        Assert.Null(outcome);
        Assert.Equal(0, shown);
        Assert.Equal(0, blob.UploadFilesCalls);
    }

    [Fact]
    public async Task It_shows_the_uploading_line_before_the_call_and_gives_the_outcome()
    {
        var gate = new TaskCompletionSource();
        var blob = new FakeBlobPublisher { UploadFilesResult = Uploaded, UploadFilesGate = gate };
        int shown = 0;
        int callsWhenShown = -1;

        Task<BlobUploadOutcome?> run = PageUpload.RunAsync(blob, Files, () =>
        {
            shown++;
            callsWhenShown = blob.UploadFilesCalls;
        }, CancellationToken.None);

        Assert.Equal(1, shown);
        Assert.Equal(0, callsWhenShown);
        Assert.False(run.IsCompleted);
        Assert.Equal(Files, blob.LastFiles);
        gate.SetResult();

        Assert.Same(Uploaded, await run.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task NotSet_from_the_publisher_gives_null()
    {
        var blob = new FakeBlobPublisher { UploadFilesResult = BlobUploadOutcome.NotSet };

        Assert.Null(await PageUpload.RunAsync(blob, Files, () => { }, CancellationToken.None));
        Assert.Equal(1, blob.UploadFilesCalls);
    }

    [Fact]
    public async Task Another_exception_gives_a_service_error_outcome()
    {
        var blob = new FakeBlobPublisher { ThrowOnUploadFiles = new InvalidOperationException("boom") };

        BlobUploadOutcome? outcome = await PageUpload.RunAsync(blob, Files, () => { }, CancellationToken.None);

        Assert.NotNull(outcome);
        Assert.True(outcome.Attempted);
        Assert.Equal(BlobUploadFailure.ServiceError, outcome.Failure);
        Assert.Equal(0, outcome.Uploaded);
        Assert.Equal(0, outcome.UpToDate);
    }

    [Fact]
    public async Task A_cancel_escapes()
    {
        using var cts = new CancellationTokenSource();
        var blob = new FakeBlobPublisher { UploadFilesResult = Uploaded, UploadFilesGate = new TaskCompletionSource() };

        Task<BlobUploadOutcome?> run = PageUpload.RunAsync(blob, Files, () => { }, cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void WrittenFiles_takes_each_change_with_its_hash()
    {
        IReadOnlyList<FeedUploadFile> files = PageUpload.WrittenFiles(
            [Change("/export/fortigate/a.txt", "11"), Change("/export/modsecurity/a.txt", null)]);

        Assert.Equal([new FeedUploadFile("/export/fortigate/a.txt", "11"), new FeedUploadFile("/export/modsecurity/a.txt", null)],
                     files);
        Assert.Empty(PageUpload.WrittenFiles(null));
    }

    [Fact]
    public void RetiredFiles_takes_each_path_with_no_hash()
    {
        Assert.Equal([new FeedUploadFile("/export/fortigate/a.txt", null), new FeedUploadFile("/export/fortigate/b.txt", null)],
                     PageUpload.RetiredFiles(["/export/fortigate/a.txt", "/export/fortigate/b.txt"]));
    }
}
