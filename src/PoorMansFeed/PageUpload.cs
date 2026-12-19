using System.Diagnostics;
using PoorMansFeed.Core;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed;

/// <summary>
/// The upload a page runs right after its feed write or retire, for the sentence after the write's line.
/// </summary>
internal static class PageUpload
{
    private static readonly BlobUploadOutcome Unexpected =
        new(true, 0, 0, BlobUploadFailure.ServiceError, null, false, null, false, BlobLinkProblem.None);

    /// <summary>
    /// Null: no publisher, no upload link, or nothing the publisher took (NotSet); the page shows the write's line
    /// alone.
    /// </summary>
    internal static async Task<BlobUploadOutcome?> RunAsync(IBlobPublisher? blob, IReadOnlyList<FeedUploadFile> files,
                                                           Action showUploading, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(showUploading);
        if (blob is null || !blob.HasUploadLink || files.Count == 0)
            return null;
        showUploading();
        BlobUploadOutcome outcome;
        try
        {
            outcome = await blob.UploadFilesAsync(files, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Trace.TraceWarning($"A page's upload failed unexpectedly: {ex.GetType().Name}");
            return Unexpected;
        }

        return outcome.Attempted ? outcome : null;
    }

    internal static IReadOnlyList<FeedUploadFile> WrittenFiles(IReadOnlyList<FeedFileChange>? changes) =>
        changes is null ? [] : changes.Select(change => new FeedUploadFile(change.Path, change.WrittenSha256)).ToList();

    internal static IReadOnlyList<FeedUploadFile> RetiredFiles(IReadOnlyList<string> files) =>
        files.Select(path => new FeedUploadFile(path, null)).ToList();

    private static readonly BlobDeleteOutcome UnexpectedDelete =
        new(true, 0, 0, BlobUploadFailure.ServiceError, null, BlobLinkProblem.None);

    /// <summary>Null: no publisher, no upload link, a live feed, or nothing the publisher tried.</summary>
    internal static async Task<BlobDeleteOutcome?> DeleteAsync(IBlobPublisher? blob, SavedFeed feed, Action showDeleting,
                                                               CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(showDeleting);
        if (blob is null || !blob.HasUploadLink || !feed.Retired)
            return null;
        showDeleting();
        BlobDeleteOutcome outcome;
        try
        {
            outcome = await blob.DeleteRetiredFeedAsync(feed, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Trace.TraceWarning($"A page's Blob Storage delete failed unexpectedly: {ex.GetType().Name}");
            return UnexpectedDelete;
        }

        return outcome.Attempted ? outcome : null;
    }
}
