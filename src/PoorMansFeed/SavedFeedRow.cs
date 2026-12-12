using PoorMansFeed.Core;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.History;

namespace PoorMansFeed;

/// <summary>
/// One saved feed, already formatted; Copy links, Retire and Remove send its own key and kind together.
/// </summary>
public sealed class SavedFeedRow
{
    private readonly FeedRefreshResult? _result;
    private readonly BlobUploadOutcome? _upload;

    private SavedFeedRow(SavedFeed feed, FeedRefreshResult? result, string? asName, BlobUploadOutcome? upload)
    {
        Feed = feed;
        _result = result;
        _upload = upload;
        Key = feed.Key;
        Kind = feed.Kind;
        IsRetired = feed.Retired;
        NameText = AppText.SavedFeedName(feed);
        AsNameText = asName is null ? "" : AppText.SavedFeedAsName(asName);
        DisplayNameText = AsNameText.Length == 0 ? NameText : NameText + AppText.Joiner + AsNameText;
        KindText = AppText.SavedFeedKind(feed.Kind);
        LastWriteText = AppText.SavedFeedLastWrite(feed.LastWriteUtc);
        string cell = result is null
            ? AppText.SavedFeedLastRefresh(feed.LastRefreshUtc)
            : AppText.SavedFeedRefreshCell(result);
        string tip = result is null ? cell : AppText.SavedFeedRefreshTip(result, feed.LastRefreshUtc);
        string uploadCell = upload is null ? "" : AppText.SavedFeedUploadCell(upload);
        LastRefreshText = uploadCell.Length == 0 ? cell : cell + AppText.Joiner + uploadCell;
        LastRefreshTip = upload is { Attempted: true } ? tip + AppText.Joiner + AppText.BlobUploadSentence(upload) : tip;
        IsRefreshWarning = result is not null && AppText.SavedFeedRefreshIsWarning(result)
                           || upload is not null && AppText.BlobUploadIsWarning(upload);
        StateText = feed.Retired ? AppText.SavedFeedRetiredState : "";
        RetireName = AppText.RetireSavedFeedName(NameText);
        RemoveName = AppText.RemoveSavedFeedName(NameText);
        CopyLinksName = AppText.CopyLinksName(NameText);
        AccessibleText = string.Join(", ", new[] { NameText, AsNameText, KindText, LastWriteText, LastRefreshTip, StateText }
            .Where(text => text.Length > 0));
    }

    /// <summary>With no result from the last Refresh all, the cell shows when the feed was last refreshed. The AS name,
    /// from the dataset, shows only beside the name: Retire, Remove and the history name the feed by its key.</summary>
    internal static SavedFeedRow From(SavedFeed feed, FeedRefreshResult? result = null, string? asName = null,
                                      BlobUploadOutcome? upload = null)
    {
        ArgumentNullException.ThrowIfNull(feed);
        return new SavedFeedRow(feed, result, asName, upload);
    }

    /// <summary>The same row with the AS name the dataset gave, or none.</summary>
    internal SavedFeedRow WithAsName(string? asName) => new(Feed, _result, asName, _upload);

    internal SavedFeed Feed { get; }

    public string Key { get; }
    public FeedKind Kind { get; }
    public bool IsRetired { get; }
    public string NameText { get; }
    public string AsNameText { get; }
    public string DisplayNameText { get; }
    public string KindText { get; }
    public string LastWriteText { get; }
    public string LastRefreshText { get; }
    public string LastRefreshTip { get; }
    public bool IsRefreshWarning { get; }
    public string StateText { get; }
    public string RetireName { get; }
    public string RemoveName { get; }
    public string CopyLinksName { get; }
    public string AccessibleText { get; }
}
