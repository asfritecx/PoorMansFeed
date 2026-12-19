namespace PoorMansFeed.Core.BlobStorage;

public enum BlobLinkSave { Saved, NotALink, Busy, Failed }

public sealed record BlobLinkSaveResult(BlobLinkSave Outcome, BlobLinkProblem Problem, DateTimeOffset? ExpiresUtc, bool NamesPolicy);

public enum BlobLinkRemove { Removed, Busy, Failed }

/// <summary>
/// Whether a read link is the saved upload link; Untested when the record can't tell until a Test records the link.
/// </summary>
public enum BlobReadLinkMatch { Different, Same, Untested }

/// <summary>
/// A file a page wrote. A null Sha256 is a retire's file, sent only while it holds nothing but its header.
/// </summary>
public sealed record FeedUploadFile(string Path, string? Sha256);

public enum BlobUploadFailure
{
    None, NoLink, LinkUnavailable, LinkUnusable, LinkExpired, RecordNewer, RecordSaveFailed,
    NotTestedPrivate, ContainerPublic, FileUnreadable, FileChanged, BlobLocked, ContainerLocked,
    Refused, MissingRights, SharedKeyDisabled, ContainerNotFound, BodyRejected, TooLarge, Busy, ServiceError, Offline,
    Stopped, AccessUnknown, SavedFeedsUnreadable, FeedSavedAgain,
}

/// <summary>FailedFile is the file's key under the export folder, as in fortigate/AS13335_ipv4.txt.</summary>
public sealed record BlobUploadOutcome(bool Attempted, int Uploaded, int UpToDate, BlobUploadFailure Failure,
                                       string? FailedFile, bool ProbeUnknown, DateTimeOffset? LinkExpiresUtc,
                                       bool LinkExpiresSoon, BlobLinkProblem LinkProblem)
{
    /// <summary>No link, or nothing to upload: nothing was tried.</summary>
    public static BlobUploadOutcome NotSet { get; } =
        new(false, 0, 0, BlobUploadFailure.None, null, false, null, false, BlobLinkProblem.None);

    /// <summary>
    /// The pass's container still has AbuseIPDB blobs to empty and isn't known private, so anyone may still read them.
    /// </summary>
    public bool AbuseFeedsLeft { get; init; }
}

/// <summary>
/// A retired feed's blobs deleted. MissingRights: the link can't delete; FailedFile: the key a failure stopped at.
/// </summary>
public sealed record BlobDeleteOutcome(bool Attempted, int Deleted, int NotThere, BlobUploadFailure Failure, string? FailedFile,
                                       BlobLinkProblem LinkProblem)
{
    /// <summary>Not retired, or no link: nothing was tried.</summary>
    public static BlobDeleteOutcome NotSet { get; } = new(false, 0, 0, BlobUploadFailure.None, null, BlobLinkProblem.None);

    /// <summary>This feed's blobs the record lists under other containers; the delete leaves them.</summary>
    public int LeftElsewhere { get; init; }

    /// <summary>
    /// Blobs left because the record can't prove they hold the retire's header-only file; a blob known only under
    /// another container counts in LeftElsewhere alone.
    /// </summary>
    public int NotEmptied { get; init; }

    /// <summary>False for a refusal before the container was known, when no key was counted.</summary>
    public bool Classified { get; init; }

    /// <summary>Proven empty blobs the run didn't delete: refused, failed on, or never reached.</summary>
    public int Left { get; init; }

    /// <summary>The hold proven blobs met, ContainerLocked over BlobLocked, else None.</summary>
    /// <remarks>Kept when a later failure ends the run, because Failure then names that failure instead.</remarks>
    public BlobUploadFailure Hold { get; init; }

    /// <summary>The first blob a hold kept.</summary>
    public string? HeldFile { get; init; }

    /// <summary>Proven blobs a lease, legal hold or immutability policy kept; each also counts in Left.</summary>
    public int Held { get; init; }
}

public enum BlobTestState { Private, Public, Unknown, Failed, Busy }

public enum BlobAccessState { Untested, Private, Public, RecordNewer }

/// <summary>What the last check found for the saved link's container, read from the upload record.</summary>
public sealed record BlobContainerStatus(BlobAccessState Access, DateTimeOffset? CheckedUtc);

public sealed record BlobTestResult(BlobTestState State, BlobUploadFailure Failure, DateTimeOffset? LinkExpiresUtc,
                                    bool LinkExpiresSoon, bool NamesPolicy, bool UploadLinkCanRead, BlobLinkProblem LinkProblem)
{
    /// <summary>
    /// The link's container still has AbuseIPDB blobs to empty and isn't known private, so anyone may still read them.
    /// </summary>
    public bool AbuseFeedsLeft { get; init; }
}

/// <summary>
/// Publishes feed files to the container the saved upload link names. One call runs at a time; HasUploadLink,
/// CurrentContainer, CurrentStatus, HasQueueElsewhere, HasUploaded and IsSameAsUploadLink never read the link.
/// </summary>
public interface IBlobPublisher
{
    bool HasUploadLink { get; }
    bool IsBusy { get; }
    string? CurrentContainer { get; }
    /// <summary>Null without a saved link's container or when the record can't be read; RecordNewer for a newer record.</summary>
    BlobContainerStatus? CurrentStatus { get; }
    /// <summary>
    /// True while a container other than the current link's has AbuseIPDB blobs to empty; with no current link, any
    /// container's queue counts.
    /// </summary>
    bool HasQueueElsewhere { get; }
    Task<BlobLinkSaveResult> SaveUploadLinkAsync(string text);
    Task<BlobLinkRemove> RemoveUploadLinkAsync();
    Task<BlobTestResult> TestAsync(CancellationToken ct);
    Task<BlobUploadOutcome> UploadFilesAsync(IReadOnlyList<FeedUploadFile> files, CancellationToken ct);
    Task<IReadOnlyDictionary<string, BlobUploadOutcome>> UploadSavedFeedsAsync(IReadOnlyList<SavedFeed> feeds, CancellationToken ct);
    /// <summary>
    /// Deletes a retired feed's blobs from the tested link's container; a live feed's are never deleted.
    /// </summary>
    Task<BlobDeleteOutcome> DeleteRetiredFeedAsync(SavedFeed feed, CancellationToken ct);
    bool HasUploaded(string container, string blobKey);
    bool IsSameAsUploadLink(BlobReadLink readLink);
    /// <summary>Reads the record and memory only, never the saved link, so it never prompts and never waits.</summary>
    BlobReadLinkMatch CompareWithUploadLink(BlobReadLink readLink);
    Task StopAsync();
    /// <summary>
    /// While any hold is out, a pass or Test ends Stopped with nothing read or sent, and Save and Remove are Busy.
    /// </summary>
    IDisposable HoldForClose();
}
