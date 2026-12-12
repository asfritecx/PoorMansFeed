using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

/// <summary>The upload record in memory, applying each change to the record as it is then, as config.db does.</summary>
internal sealed class FakeBlobUploadRecords : IBlobUploadRecords
{
    private readonly object _lock = new();
    private BlobUploadRecord _record = BlobUploadRecord.Empty;

    public BlobUploadRecord Record
    {
        get { lock (_lock) return _record; }
        set { lock (_lock) _record = value; }
    }

    /// <summary>Every call of Change, the refused ones included.</summary>
    public int Changes { get; private set; }

    /// <summary>The changes that gave another record.</summary>
    public int Writes { get; private set; }

    /// <summary>What the next Change gives without calling the change; one-shot.</summary>
    public BlobRecordFailure? NextFailure { get; set; }

    /// <summary>
    /// Runs at the start of every Change, outside the fake's lock, so a test can look at or change the record.
    /// </summary>
    public Action? BeforeChange { get; set; }

    public BlobUploadRecord Read() => Record;

    public BlobRecordFailure Change(Func<BlobUploadRecord, BlobUploadRecord> change)
    {
        BeforeChange?.Invoke();
        lock (_lock)
        {
            Changes++;
            if (NextFailure is { } failure)
            {
                NextFailure = null;
                return failure;
            }
            if (_record.IsNewer)
                return BlobRecordFailure.Newer;
            BlobUploadRecord next = change(_record);
            if (!ReferenceEquals(next, _record))
            {
                _record = next;
                Writes++;
            }
            return BlobRecordFailure.None;
        }
    }
}
