using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PoorMansFeed.Core.AbuseIpDb;
using PoorMansFeed.Core.Secrets;

namespace PoorMansFeed.Core.BlobStorage;

/// <summary>
/// Saves the upload link, tests its container and uploads feed files to it. The cheap refusals come before the link is
/// read, so a keychain prompt is never raised for nothing; every record change is a delta on the record as it is then.
/// </summary>
public sealed class BlobPublisher : IBlobPublisher
{
    internal const string TestBlobPath = "poormansfeed-test.txt";
    internal static readonly TimeSpan MaxBlobAge = TimeSpan.FromHours(24);
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private const string TestBlobText = "# PoorMansFeed Blob Storage test: safe to delete\n";
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IIpInfoService _ipinfo;
    private readonly TimeProvider _time;
    private readonly TokenStore _link;
    private readonly IBlobUploadRecords _records;
    private readonly BlobClient _client;
    private readonly BlobEndpoint _endpoint;
    private readonly string _defaultExportFolder;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Over the record: a Readable answer counts even when its record change fails, until a Test records a verdict or
    // a forget lands
    private readonly ConcurrentDictionary<string, BlobContainerAccess> _accessHeld = new(StringComparer.Ordinal);
    // Per container, the AbuseIPDB keys a Readable answer put in doubt and not yet emptied, whatever the record says;
    // each set is swapped whole under the lock, so a read outside it sees one set
    private readonly ConcurrentDictionary<string, ImmutableSortedSet<string>> _heldToEmpty = new(StringComparer.Ordinal);
    private readonly object _stopLock = new();
    private CancellationTokenSource _stop = new();
    private int _closeHolds;

    public static BlobPublisher ForCurrentUser(AppPaths paths, IpInfoService ipinfo, CoreOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(ipinfo);
        // Its own client, because .NET sends a request's query on to wherever a redirect points, and the query is the
        // SAS. The timeout is infinite because the client applies its own per-request budget
        var http = new HttpClient(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        return new BlobPublisher(http, ipinfo, options, time, SecretStores.BlobUploadLinkForCurrentUser(paths),
                                 ipinfo.BlobUploads, BlobEndpoint.Azure, paths.DefaultExportFolder);
    }

    internal static SocketsHttpHandler CreateHandler() =>
        new() { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };

    internal BlobPublisher(HttpClient http, IIpInfoService ipinfo, CoreOptions options, TimeProvider time,
                           ISecretStore linkStore, IBlobUploadRecords records, BlobEndpoint endpoint,
                           string defaultExportFolder)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(ipinfo);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(linkStore);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(defaultExportFolder);
        _ipinfo = ipinfo;
        _time = time;
        _link = new TokenStore(linkStore, "Blob Storage upload link");
        _records = records;
        _client = new BlobClient(http, options);
        _endpoint = endpoint;
        _defaultExportFolder = defaultExportFolder;
    }

    /// <summary>The most a file may hold to be uploaded; tests lower it.</summary>
    internal long MaxFileBytes { get; init; } = FeedFileEntries.MaxBytes;

    public bool HasUploadLink => _link.HasToken;

    public bool IsBusy => _gate.CurrentCount == 0;

    public string? CurrentContainer => _records.Read() is { IsNewer: false } record ? record.Current?.Container : null;

    public BlobContainerStatus? CurrentStatus
    {
        get
        {
            if (!_link.HasToken)
                return null;
            BlobUploadRecord record = _records.Read();
            if (record.IsNewer)
                return new BlobContainerStatus(BlobAccessState.RecordNewer, null);
            if (record.Current is not { } current)
                return null;
            // The time is the record's only when the record holds the same finding; one held in memory alone has none
            BlobTarget? target = record.Find(current.Container);
            BlobContainerAccess access = AccessOf(record, current.Container);
            DateTimeOffset? at = target?.Access == access ? target.AccessCheckedUtc : null;
            return access switch
            {
                BlobContainerAccess.Private => new BlobContainerStatus(BlobAccessState.Private, at),
                BlobContainerAccess.Public => new BlobContainerStatus(BlobAccessState.Public, at),
                _ => new BlobContainerStatus(BlobAccessState.Untested, null),
            };
        }
    }

    public bool HasQueueElsewhere =>
        _records.Read() is { IsNewer: false } record
        && (record.Targets.Any(target => !string.Equals(target.Container, record.Current?.Container, StringComparison.Ordinal)
                                         && target.ToEmpty.Any(IsRollingKey))
            || _heldToEmpty.Any(held => !held.Value.IsEmpty
                                        && !string.Equals(held.Key, record.Current?.Container, StringComparison.Ordinal)));

    public bool HasUploaded(string container, string blobKey)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(blobKey);
        return _records.Read().Find(container)?.Blobs.ContainsKey(blobKey) == true;
    }

    public bool IsSameAsUploadLink(BlobReadLink readLink)
    {
        ArgumentNullException.ThrowIfNull(readLink);
        return _records.Read().Current is { } current
               && Matches(current.Container, current.SignatureHash, current.PolicyId, readLink);
    }

    public BlobReadLinkMatch CompareWithUploadLink(BlobReadLink readLink)
    {
        ArgumentNullException.ThrowIfNull(readLink);
        // The read judge refuses a link that shows create or write, so only one that shows no rights can be the upload
        // link, and with no current link the record can't tell which it is
        if (readLink.NamesPolicy && readLink.Permissions is null && _link.HasToken && CurrentContainer is null)
        {
            return BlobReadLinkMatch.Untested;
        }

        return IsSameAsUploadLink(readLink) ? BlobReadLinkMatch.Same : BlobReadLinkMatch.Different;
    }

    // A shared policy is the same link only when the read link takes its rights from the policy; whether Azure reads
    // a policy name's case is undocumented, so a name that differs only in case counts as the same policy
    private static bool Matches(string container, string signatureHash, string? policyId, BlobReadLink readLink) =>
        string.Equals(container, readLink.ContainerUri.AbsoluteUri, StringComparison.Ordinal)
        && (string.Equals(signatureHash, readLink.SignatureHash, StringComparison.Ordinal)
            || (policyId is not null && readLink.Permissions is null
                && string.Equals(policyId, readLink.PolicyId, StringComparison.OrdinalIgnoreCase)));

    public Task<BlobLinkSaveResult> SaveUploadLinkAsync(string text) => Task.Run(() =>
    {
        if (!_gate.Wait(0))
            return new BlobLinkSaveResult(BlobLinkSave.Busy, BlobLinkProblem.None, null, false);
        try
        {
            // Checked once the lock is held, so a close that takes its hold before this lock is never written after
            if (HeldForClose)
                return new BlobLinkSaveResult(BlobLinkSave.Busy, BlobLinkProblem.None, null, false);
            string trimmed = (text ?? "").Trim();
            DateTimeOffset now = _time.GetUtcNow();
            BlobLinkCheck<BlobUploadLink> check = BlobLinks.CheckUploadLink(trimmed, now, _endpoint);
            if (check.Link is not { } link)
                return new BlobLinkSaveResult(BlobLinkSave.NotALink, check.Problem, null, false);
            // The current link is cleared before the store is written, so a save the record can't finish leaves none,
            // which every reader takes as untested until a Test records the saved link, after a restart too
            if (_records.Read().Current is not null
                && _records.Change(record => record.WithCurrent(null)) != BlobRecordFailure.None)
            {
                Trace.TraceWarning("The Blob Storage upload record could not be changed, so the upload link was not saved.");
                return new BlobLinkSaveResult(BlobLinkSave.Failed, BlobLinkProblem.None, null, false);
            }

            if (!_link.Save(trimmed))
                return new BlobLinkSaveResult(BlobLinkSave.Failed, BlobLinkProblem.None, null, false);

            string container = link.ContainerUri.AbsoluteUri;
            var identity = new BlobCurrentLink(container, link.SignatureHash, link.PolicyId);
            // A link saved again may be for a container emptied or made again, so what was uploaded there is forgotten
            if (_records.Change(record => Forget(record.WithCurrent(identity), container, now)) != BlobRecordFailure.None)
            {
                _accessHeld[container] = BlobContainerAccess.Untested;
                Trace.TraceWarning("The Blob Storage upload link was saved, but the upload record could not be updated.");
            }
            else
            {
                _accessHeld.TryRemove(container, out _);
            }
            return new BlobLinkSaveResult(BlobLinkSave.Saved, BlobLinkProblem.None, link.ExpiresUtc, link.NamesPolicy);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"The Blob Storage upload link could not be saved ({ex.GetType().Name}).");
            return new BlobLinkSaveResult(BlobLinkSave.Failed, BlobLinkProblem.None, null, false);
        }
        finally
        {
            _gate.Release();
        }
    });

    public Task<BlobLinkRemove> RemoveUploadLinkAsync() => Task.Run(() =>
    {
        if (!_gate.Wait(0))
            return BlobLinkRemove.Busy;
        try
        {
            if (HeldForClose)
                return BlobLinkRemove.Busy;
            if (!_link.Clear())
                return BlobLinkRemove.Failed;
            if (_records.Change(record => record.WithCurrent(null)) != BlobRecordFailure.None)
                Trace.TraceWarning("The Blob Storage upload link was removed, but the upload record could not be updated.");
            return BlobLinkRemove.Removed;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"The Blob Storage upload link could not be removed ({ex.GetType().Name}).");
            return BlobLinkRemove.Failed;
        }
        finally
        {
            _gate.Release();
        }
    });

    public async Task StopAsync()
    {
        CancellationTokenSource stopping;
        lock (_stopLock)
            stopping = _stop;
        stopping.Cancel();
        await _gate.WaitAsync();
        _gate.Release();
        lock (_stopLock)
        {
            if (ReferenceEquals(_stop, stopping))
                _stop = new CancellationTokenSource();
        }
    }

    public async Task<BlobUploadOutcome> UploadFilesAsync(IReadOnlyList<FeedUploadFile> files, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (!HasUploadLink)
            return BlobUploadOutcome.NotSet;

        BlobUploadOutcome[]? outcomes = await RunAsync(1, () => files.Any(file => file?.Path is { } path && MayBeFeedFile(path)),
                                                       folder => PageFiles(folder, files), ct);
        return outcomes?[0] ?? BlobUploadOutcome.NotSet;
    }

    public async Task<IReadOnlyDictionary<string, BlobUploadOutcome>> UploadSavedFeedsAsync(IReadOnlyList<SavedFeed> feeds,
                                                                                        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(feeds);
        var map = new Dictionary<string, BlobUploadOutcome>(StringComparer.OrdinalIgnoreCase);
        if (!HasUploadLink || feeds.Count == 0)
            return map;

        BlobUploadOutcome[]? outcomes = await RunAsync(feeds.Count, () => true,
                                                       folder => [.. feeds.Select(feed => SavedFiles(folder, feed))], ct);
        if (outcomes is null)
            return map;
        for (int i = 0; i < feeds.Count; i++)
            map[feeds[i].Key] = outcomes[i];
        return map;
    }

    public async Task<BlobDeleteOutcome> DeleteRetiredFeedAsync(SavedFeed feed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (!feed.Retired || !HasUploadLink)
            return BlobDeleteOutcome.NotSet;
        // Every name a retire writes; the delete then sends only those the record proves hold its header-only file
        string[] keys = [.. RetiredFeedWriter.RetiredFileKeys(feed.Kind, feed.Key)];
        if (keys.Length == 0)
            return BlobDeleteOutcome.NotSet;

        var run = new DeleteRun();
        using CancellationTokenSource linked = Linked(ct);
        CancellationToken token = linked.Token;
        try
        {
            if (HeldForClose)
                return run.Result(BlobUploadFailure.Stopped);
            if (_records.Read().IsNewer)
                return run.Result(BlobUploadFailure.RecordNewer);

            await _gate.WaitAsync(token);
            try
            {
                return await Task.Run(() => LockedDeleteAsync(run, feed.Key, keys, token), token);
            }
            finally
            {
                _gate.Release();
            }
        }
        // Each key already gone was forgotten as it went
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && token.IsCancellationRequested)
        {
            return run.Result(BlobUploadFailure.Stopped);
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, ct))
        {
            Trace.TraceError($"The Blob Storage delete failed unexpectedly ({ex.GetType().Name}).");
            return run.Result(BlobUploadFailure.ServiceError);
        }
    }

    private async Task<BlobDeleteOutcome> LockedDeleteAsync(DeleteRun run, string feedKey, string[] keys, CancellationToken token)
    {
        if (HeldForClose)
            return run.Result(BlobUploadFailure.Stopped);
        // A page write records its feed before it waits here to upload, so one saved live after the Remove shows
        SavedFeedsRead saved = _ipinfo.Records.ReadSavedFeeds();
        if (!saved.Available)
            return run.Result(BlobUploadFailure.SavedFeedsUnreadable);
        if (saved.Feeds.Any(other => !other.Retired && string.Equals(other.Key, feedKey, StringComparison.OrdinalIgnoreCase)))
            return run.Result(BlobUploadFailure.FeedSavedAgain);
        BlobUploadRecord record = _records.Read();
        if (record.IsNewer)
            return run.Result(BlobUploadFailure.RecordNewer);
        if (!_link.HasToken)
            return run.Result(BlobUploadFailure.NoLink);
        if (record.Current is not { } current)
            return run.Result(BlobUploadFailure.NotTestedPrivate);
        (BlobUploadLink? link, BlobUploadFailure linkFailure, BlobLinkProblem problem) = LoadLink();
        if (link is null)
            return run.Result(linkFailure, problem: problem);
        string container = link.ContainerUri.AbsoluteUri;
        List<string> proven = Classify(run, record, container, keys);
        // Nothing would be sent, so no refusal below has anything to stop
        if (proven.Count == 0)
            return run.Result(BlobUploadFailure.None);
        // Set link records the container as current before any Test, so the guard asks what a Test found
        if (!string.Equals(current.Container, container, StringComparison.Ordinal)
            || AccessOf(record, container) is not (BlobContainerAccess.Private or BlobContainerAccess.Public))
            return run.Result(BlobUploadFailure.NotTestedPrivate);
        // A stored policy's rights aren't in the link, so only the service can tell
        if (link.Permissions is { } rights && !rights.Contains('d', StringComparison.Ordinal))
            return run.Result(BlobUploadFailure.MissingRights);

        foreach (string key in proven)
        {
            BlobRequestFailure deleted = await DeleteAsync(link, key, token);
            switch (deleted)
            {
                case BlobRequestFailure.None:
                    run.Deleted++;
                    run.RecordFailed |= !Gone(container, key);
                    break;
                case BlobRequestFailure.NotFound:
                    run.NotThere++;
                    run.RecordFailed |= !Gone(container, key);
                    break;
                case BlobRequestFailure.BlobLocked or BlobRequestFailure.ContainerLocked:
                    run.Refused(Mapped(deleted), key);
                    break;
                default:
                    return run.Result(Mapped(deleted), key);
            }
        }
        return run.Result(run.FirstRefusal, run.FirstRefused);
    }

    /// <summary>The proven keys in order; each key is counted before any refusal that needs the container.</summary>
    private List<string> Classify(DeleteRun run, BlobUploadRecord record, string container, string[] keys)
    {
        string folder = ExportFolders.Resolve(_ipinfo.Settings, _defaultExportFolder);
        IReadOnlyDictionary<string, BlobUpload> uploaded = record.Find(container)?.Blobs
            ?? new Dictionary<string, BlobUpload>(StringComparer.Ordinal);
        var proven = new List<string>();
        foreach (string key in keys)
        {
            bool elsewhere = record.Targets.Any(target =>
                !string.Equals(target.Container, container, StringComparison.Ordinal) && target.Blobs.ContainsKey(key));
            if (elsewhere)
                run.LeftElsewhere++;
            switch (Emptied(uploaded, folder, key))
            {
                case true:
                    proven.Add(key);
                    break;
                // Its one known blob is in the other container, so the elsewhere count already names it
                case false when elsewhere && !uploaded.ContainsKey(key):
                    break;
                case false:
                    run.NotEmptied++;
                    break;
                // Neither uploaded here nor written here, as far as the app knows, so there is nothing to ask for
                case null:
                    break;
            }
        }
        run.Classified(proven.Count);
        return proven;
    }

    /// <summary>True when the header-only local file is the blob's last upload; null when neither exists.</summary>
    private bool? Emptied(IReadOnlyDictionary<string, BlobUpload> uploaded, string folder, string key)
    {
        (byte[]? bytes, BlobUploadFailure failure) = ReadFile(PathOf(folder, key));
        bool hasEntry = uploaded.TryGetValue(key, out BlobUpload? upload);
        if (bytes is null)
            return failure == BlobUploadFailure.FileChanged && !hasEntry ? null : false;
        return hasEntry && IsHeaderOnly(bytes)
            && string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), upload!.Sha256, StringComparison.Ordinal);
    }

    // At once, so a stop or a later failure leaves no deleted blob in the record for the skip or Copy links to trust
    private bool Gone(string container, string key)
    {
        Unhold(container, key);
        // The store skips the write only for the same instance
        BlobRecordFailure changed = _records.Change(record =>
            record.Find(container) is { } target
            && (target.Blobs.ContainsKey(key) || target.ToEmpty.Contains(key, StringComparer.Ordinal))
                ? record.With(target with
                {
                    Blobs = target.Blobs.Where(pair => !string.Equals(pair.Key, key, StringComparison.Ordinal))
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                    ToEmpty = [.. target.ToEmpty.Where(queued => !string.Equals(queued, key, StringComparison.Ordinal))],
                })
                : record);
        if (changed == BlobRecordFailure.None)
            return true;
        Trace.TraceWarning("A Blob Storage blob was deleted, but the upload record could not forget it.");
        return false;
    }

    public async Task<BlobTestResult> TestAsync(CancellationToken ct)
    {
        if (!_gate.Wait(0))
            return new BlobTestResult(BlobTestState.Busy, BlobUploadFailure.None, null, false, false, false, BlobLinkProblem.None);
        try
        {
            using CancellationTokenSource linked = Linked(ct);
            CancellationToken token = linked.Token;
            var test = new TestRun(this);
            if (HeldForClose)
                return test.Result(BlobTestState.Failed, BlobUploadFailure.Stopped);
            try
            {
                return await Task.Run(() => TestCoreAsync(test, token), token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && token.IsCancellationRequested)
            {
                return test.Result(BlobTestState.Failed, BlobUploadFailure.Stopped);
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, ct))
            {
                Trace.TraceError($"The Blob Storage test failed unexpectedly ({ex.GetType().Name}).");
                return test.Result(BlobTestState.Failed, BlobUploadFailure.ServiceError);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<BlobTestResult> TestCoreAsync(TestRun test, CancellationToken token)
    {
        if (_records.Read().IsNewer)
            return test.Result(BlobTestState.Failed, BlobUploadFailure.RecordNewer);
        if (!_link.HasToken)
            return test.Result(BlobTestState.Failed, BlobUploadFailure.NoLink);
        (BlobUploadLink? link, BlobUploadFailure linkFailure, BlobLinkProblem problem) = LoadLink();
        if (link is null)
            return test.Result(BlobTestState.Failed, linkFailure, problem);
        test.Expires = link.ExpiresUtc;
        test.ExpiresSoon = BlobLinks.ExpiresSoon(link, _time.GetUtcNow());
        test.NamesPolicy = link.NamesPolicy;

        string container = link.ContainerUri.AbsoluteUri;
        test.Container = container;
        var identity = new BlobCurrentLink(container, link.SignatureHash, link.PolicyId);
        // A record lost or made again since the link was saved gets the link back, and forgets as a save does; so does
        // a container held untested, whose forget didn't land
        DateTimeOffset now = _time.GetUtcNow();
        bool forgetMissed = _accessHeld.TryGetValue(container, out BlobContainerAccess held) && held == BlobContainerAccess.Untested;
        if (forgetMissed || !Equals(_records.Read().Current, identity))
        {
            BlobRecordFailure forgot = _records.Change(record => Forget(record.WithCurrent(identity), container, now));
            if (RecordFailure(forgot, gone: false) is { } forgetFailure)
            {
                Trace.TraceWarning("The Blob Storage test could not put the saved link back in the upload record.");
                return test.Result(BlobTestState.Failed, forgetFailure);
            }
        }

        BlobUploadFailure emptied = await EmptyQueueAsync(link, container, token);
        if (emptied != BlobUploadFailure.None)
            return test.Result(BlobTestState.Failed, emptied);

        // Twice, because the second is an overwrite, which a link that can create but not write is refused
        byte[] body = Utf8.GetBytes(TestBlobText);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            BlobRequestFailure put = await PutAsync(link, TestBlobPath, body, token);
            if (put != BlobRequestFailure.None)
                return test.Result(BlobTestState.Failed, Failed(put, container));
        }

        test.CanRead = await _client.ReadWithLinkAsync(link, TestBlobPath, token) == BlobLinkRead.CanRead;
        BlobAnonymousRead read = await _client.ReadAnonymouslyAsync(link, TestBlobPath, token);
        if (read == BlobAnonymousRead.Unknown)
            return test.Result(BlobTestState.Unknown, BlobUploadFailure.None);

        if (read == BlobAnonymousRead.Readable)
        {
            BlobUploadFailure? notRecorded = await MarkPublicAsync(link, container, null, token);
            if (notRecorded is null)
                _accessHeld.TryRemove(container, out _);
            return test.Result(BlobTestState.Public, notRecorded ?? BlobUploadFailure.None);
        }

        DateTimeOffset at = _time.GetUtcNow();
        BlobRecordFailure changed = _records.Change(record =>
            record.With(Accessed(record.Find(container), container, BlobContainerAccess.Private, at)));
        if (RecordFailure(changed, gone: false) is { } failure)
            return test.Result(BlobTestState.Failed, failure);
        _accessHeld.TryRemove(container, out _);
        return test.Result(BlobTestState.Private, BlobUploadFailure.None);
    }

    private async Task<BlobUploadOutcome[]?> RunAsync(int count, Func<bool> hasAnything,
                                                     Func<string, IReadOnlyList<PassFile>?[]?> resolve, CancellationToken ct)
    {
        var pass = new Pass(this, count);
        using CancellationTokenSource linked = Linked(ct);
        CancellationToken token = linked.Token;
        try
        {
            if (!hasAnything())
                return null;
            // Checked after the linked token is made: a hold taken before the close's stop means that stop cancels this
            if (HeldForClose)
                return pass.All(BlobUploadFailure.Stopped);
            BlobUploadRecord record = _records.Read();
            if (record.IsNewer)
                return pass.All(BlobUploadFailure.RecordNewer);
            if (Unpublishable(record) is { } refused)
                return pass.All(refused);

            await _gate.WaitAsync(token);
            try
            {
                return await Task.Run(() => LockedPassAsync(pass, resolve, token), token);
            }
            finally
            {
                _gate.Release();
            }
        }
        // A stop alone: every feed already done keeps its own outcome
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && token.IsCancellationRequested)
        {
            return pass.All(BlobUploadFailure.Stopped);
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, ct))
        {
            Trace.TraceError($"The Blob Storage upload failed unexpectedly ({ex.GetType().Name}).");
            return pass.All(BlobUploadFailure.ServiceError);
        }
    }

    private async Task<BlobUploadOutcome[]?> LockedPassAsync(Pass pass, Func<string, IReadOnlyList<PassFile>?[]?> resolve,
                                                            CancellationToken token)
    {
        if (HeldForClose)
            return pass.All(BlobUploadFailure.Stopped);
        BlobUploadRecord record = _records.Read();
        if (record.IsNewer)
            return pass.All(BlobUploadFailure.RecordNewer);
        // A Remove that got the lock first
        if (!_link.HasToken)
            return pass.All(BlobUploadFailure.NoLink);
        // Read once the lock is held, so a pass that waited runs on the settings current when it gets in
        string folder = ExportFolders.Resolve(_ipinfo.Settings, _defaultExportFolder);
        if (resolve(folder) is not { } feeds)
            return null;
        if (Unpublishable(record) is { } refused)
            return pass.All(refused);
        string container = record.Current!.Container;
        pass.Container = container;

        if (HasQueue(record, container))
        {
            if (LinkFor(pass, container) is { } linkFailure)
                return pass.All(linkFailure, pass.LinkProblem);
            BlobUploadFailure emptied = await EmptyQueueAsync(pass.Link!, container, token);
            if (emptied != BlobUploadFailure.None)
                return pass.All(emptied);
        }
        if (AccessRefusal(AccessOf(_records.Read(), container)) is { } access)
            return pass.All(access);

        for (int i = 0; i < feeds.Length; i++)
        {
            if (await FeedAsync(pass, i, feeds[i], container, folder, token) is { } ending)
                return pass.All(ending, pass.LinkProblem);
        }
        return pass.All(BlobUploadFailure.ServiceError);
    }

    /// <summary>
    /// Reads and checks the link at the pass's first request; gives the failure that ends the pass, if any.
    /// </summary>
    private BlobUploadFailure? LinkFor(Pass pass, string container)
    {
        if (pass.Link is not null)
            return null;
        (BlobUploadLink? link, BlobUploadFailure linkFailure, BlobLinkProblem problem) = LoadLink();
        if (link is null)
        {
            pass.LinkProblem = problem;
            return linkFailure;
        }
        pass.LinkRead = true;
        pass.Expires = link.ExpiresUtc;
        pass.ExpiresSoon = BlobLinks.ExpiresSoon(link, _time.GetUtcNow());
        if (!string.Equals(link.ContainerUri.AbsoluteUri, container, StringComparison.Ordinal))
            return BlobUploadFailure.NotTestedPrivate;
        pass.Link = link;
        return null;
    }

    /// <summary>
    /// Uploads one feed's files, all checked before any is sent; gives the failure that ends the pass, if any.
    /// </summary>
    private async Task<BlobUploadFailure?> FeedAsync(Pass pass, int index, IReadOnlyList<PassFile>? files, string container,
                                                     string folder, CancellationToken token)
    {
        // The app won't vouch for bytes it has no hash for
        if (files is null)
            return pass.Set(index, BlobUploadFailure.FileChanged, endsPass: false);
        if (files.Count == 0)
        {
            pass.SetNotSet(index);
            return null;
        }
        BlobUploadRecord known = _records.Read();
        if (known.Find(container) is not { } target)
            return pass.Set(index, BlobUploadFailure.NotTestedPrivate, endsPass: true);
        if (AccessRefusal(AccessOf(known, container)) is { } access)
            return pass.Set(index, access, endsPass: true);

        DateTimeOffset now = _time.GetUtcNow();
        int upToDate = 0;
        var sends = new List<(string Key, byte[] Bytes, string Hash, bool AbuseData)>();
        foreach (PassFile file in files)
        {
            if (file.Sha256 is { } given && IsYoung(target, file.Key, given, now))
            {
                upToDate++;
                continue;
            }

            (byte[]? bytes, BlobUploadFailure readFailure) = ReadFile(PathOf(folder, file.Key));
            if (bytes is null)
                return pass.Set(index, readFailure, endsPass: false, file: file.Key);
            string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            bool expected = file.Sha256 is { } wanted ? string.Equals(hash, wanted, StringComparison.Ordinal) : IsHeaderOnly(bytes);
            if (!expected)
                return pass.Set(index, BlobUploadFailure.FileChanged, endsPass: false, file: file.Key);
            if (file.Sha256 is null && IsYoung(target, file.Key, hash, now))
            {
                upToDate++;
                continue;
            }
            // A retire's header-only AbuseIPDB file carries no entry, so it waits for no check
            sends.Add((file.Key, bytes, hash, IsRollingKey(file.Key) && !IsHeaderOnly(bytes)));
        }
        if (sends.Count == 0)
            return pass.Set(index, BlobUploadFailure.None, endsPass: false, null, 0, upToDate);
        if (LinkFor(pass, container) is { } linkFailure)
            return linkFailure;
        BlobUploadLink link = pass.Link!;

        // AbuseIPDB data goes only to a container this pass has itself seen refuse an anonymous read
        if (sends.Exists(send => send.AbuseData) && !pass.AccessUncertain && !pass.PreProbed
            && await PreProbeAsync(pass, index, upToDate, link, container, token) is { } ending)
            return ending.EndsPass ? ending.Failure : null;

        int uploaded = 0;
        bool unknown = false;
        bool heldBack = false;
        foreach ((string key, byte[] bytes, string hash, bool abuseData) in sends)
        {
            // Only live data waits: a header-only file left unsent would keep an old list readable
            if (abuseData && pass.AccessUncertain)
            {
                heldBack = true;
                continue;
            }
            BlobRequestFailure put = await PutAsync(link, key, bytes, token);
            if (put != BlobRequestFailure.None)
                return pass.Set(index, Failed(put, container), !IsBlobScoped(put), key, uploaded, upToDate, unknown);
            uploaded++;

            // Recorded only once the probe answers, so a pass stopped between the two uploads and probes it again
            BlobAnonymousRead read = await _client.ReadAnonymouslyAsync(link, key, token);
            if (read == BlobAnonymousRead.Unknown)
            {
                unknown = true;
                pass.AccessUncertain = true;
                continue;
            }

            DateTimeOffset at = _time.GetUtcNow();
            if (read == BlobAnonymousRead.Readable)
            {
                await MarkPublicAsync(link, container, new SentBlob(key, hash, at), token);
                return pass.Set(index, BlobUploadFailure.ContainerPublic, endsPass: true, null, uploaded, upToDate, unknown);
            }

            // Live AbuseIPDB data now in a private container leaves the queue, so no later pass empties it header-only
            bool gone = false;
            BlobRecordFailure changed = _records.Change(record =>
            {
                if (record.Find(container) is not { } current)
                {
                    gone = true;
                    return record;
                }
                BlobTarget next = Recorded(current, key, hash, at);
                if (abuseData)
                    next = next with { ToEmpty = [.. next.ToEmpty.Where(queued => !string.Equals(queued, key, StringComparison.Ordinal))] };
                return record.With(next);
            });
            if (abuseData)
                Unhold(container, key);
            if (RecordFailure(changed, gone) is { } failure)
                return pass.Set(index, failure, endsPass: true, null, uploaded, upToDate, unknown);
        }

        if (heldBack)
            return pass.Set(index, BlobUploadFailure.AccessUnknown, endsPass: false, null, uploaded, upToDate, probeUnknown: true);
        return pass.Set(index, BlobUploadFailure.None, endsPass: false, null, uploaded, upToDate, unknown);
    }

    /// <summary>
    /// Puts the test blob and reads it without the link; gives the feed's outcome when the feed can't go on. An unknown
    /// answer only leaves the access uncertain, so the feed's files without AbuseIPDB data still go.
    /// </summary>
    private async Task<(BlobUploadFailure Failure, bool EndsPass)?> PreProbeAsync(Pass pass, int index, int upToDate,
                                                                                BlobUploadLink link, string container,
                                                                                CancellationToken token)
    {
        BlobRequestFailure put = await PutAsync(link, TestBlobPath, Utf8.GetBytes(TestBlobText), token);
        if (put != BlobRequestFailure.None)
        {
            BlobUploadFailure failure = Failed(put, container);
            pass.Set(index, failure, endsPass: false, TestBlobPath, 0, upToDate);
            return (failure, !IsBlobScoped(put));
        }

        switch (await _client.ReadAnonymouslyAsync(link, TestBlobPath, token))
        {
            case BlobAnonymousRead.Readable:
                await MarkPublicAsync(link, container, null, token);
                pass.Set(index, BlobUploadFailure.ContainerPublic, endsPass: false, null, 0, upToDate);
                return (BlobUploadFailure.ContainerPublic, true);
            case BlobAnonymousRead.Unknown:
                pass.AccessUncertain = true;
                return null;
            default:
                pass.PreProbed = true;
                return null;
        }
    }

    /// <summary>
    /// Rewrites the target's queued AbuseIPDB blobs header-only, then records what was emptied in one change.
    /// </summary>
    private async Task<BlobUploadFailure> EmptyQueueAsync(BlobUploadLink link, string container, CancellationToken token)
    {
        IEnumerable<string> queued = _records.Read().Find(container)?.ToEmpty.Where(IsRollingKey) ?? [];
        string[] keys = [.. queued.Union(HeldToEmpty(container), StringComparer.Ordinal)];
        if (keys.Length == 0)
            return BlobUploadFailure.None;

        (List<SentBlob> emptied, BlobUploadFailure failure) = await EmptyAsync(link, container, keys, token);
        if (emptied.Count < keys.Length)
            Trace.TraceWarning("Some Blob Storage AbuseIPDB blobs could not be emptied and stay queued.");
        if (emptied.Count == 0 || failure == BlobUploadFailure.ContainerNotFound)
            return failure;
        BlobUploadFailure? notRecorded = RecordEmptied(container, emptied);
        return failure == BlobUploadFailure.None && notRecorded is { } recordFailure ? recordFailure : failure;
    }

    /// <summary>
    /// Holds the container public and its AbuseIPDB keys as not emptied, records that, empties them and records the
    /// whole state again, so either change alone keeps the verdict; gives the failure leaving it unrecorded, if any.
    /// </summary>
    private async Task<BlobUploadFailure?> MarkPublicAsync(BlobUploadLink link, string container, SentBlob? uploaded,
                                                          CancellationToken token)
    {
        _accessHeld[container] = BlobContainerAccess.Public;
        // All four, not only those recorded, so a record that was lost still empties them
        string[] keys = WithRollingKeys(_records.Read().Find(container)?.ToEmpty.Where(IsRollingKey) ?? []);
        _heldToEmpty[container] = ImmutableSortedSet.Create(StringComparer.Ordinal, keys);
        DateTimeOffset at = _time.GetUtcNow();
        BlobRecordFailure changed = _records.Change(record =>
        {
            BlobTarget target = Accessed(record.Find(container), container, BlobContainerAccess.Public, at);
            if (uploaded is not null)
                target = Recorded(target, uploaded.Key, uploaded.Hash, uploaded.At);
            return record.With(target with { ToEmpty = [.. target.ToEmpty.Union(keys, StringComparer.Ordinal)] });
        });
        BlobUploadFailure? notRecorded = RecordFailure(changed, gone: false);
        if (notRecorded is not null)
            Trace.TraceWarning("The Blob Storage container was found public, but the upload record could not be updated.");

        (List<SentBlob> emptied, BlobUploadFailure failure) = await EmptyAsync(link, container, keys, token);
        // The caller tells the user from the state left, whatever stopped the emptying
        if (emptied.Count < keys.Length)
            Trace.TraceWarning("Some AbuseIPDB blobs in a public Blob Storage container could not be emptied.");
        if (failure == BlobUploadFailure.ContainerNotFound)
            return failure;
        DateTimeOffset done = _time.GetUtcNow();
        // Makes the target when the intent change didn't, so the result alone keeps the verdict
        BlobRecordFailure result = _records.Change(record =>
        {
            BlobTarget target = Accessed(record.Find(container), container, BlobContainerAccess.Public, done);
            if (uploaded is not null)
                target = Recorded(target, uploaded.Key, uploaded.Hash, uploaded.At);
            target = target with { ToEmpty = [.. target.ToEmpty.Union(keys, StringComparer.Ordinal)] };
            return record.With(WithEmptied(target, emptied));
        });
        if (RecordFailure(result, gone: false) is { } resultFailure)
        {
            Trace.TraceWarning("The Blob Storage AbuseIPDB blobs were emptied, but the upload record could not be updated.");
            return resultFailure;
        }
        return null;
    }

    /// <summary>
    /// Records the emptied blobs' hashes and takes them off the queue; a target that isn't there records nothing.
    /// </summary>
    private BlobUploadFailure? RecordEmptied(string container, List<SentBlob> emptied)
    {
        BlobRecordFailure changed = _records.Change(record =>
            record.Find(container) is { } current ? record.With(WithEmptied(current, emptied)) : record);
        if (RecordFailure(changed, gone: false) is not { } failure)
            return null;
        Trace.TraceWarning("The Blob Storage AbuseIPDB blobs were emptied, but the upload record could not be updated.");
        return failure;
    }

    private static string[] WithRollingKeys(IEnumerable<string> queued) =>
        [.. AbuseIpDbFeedWriter.RollingKeys.Union(queued, StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private ImmutableSortedSet<string> HeldToEmpty(string container) =>
        _heldToEmpty.TryGetValue(container, out ImmutableSortedSet<string>? keys) ? keys : [];

    // Whether or not a record change follows: a key emptied again later could wipe the live data put there since
    private void Unhold(string container, string key)
    {
        if (!_heldToEmpty.TryGetValue(container, out ImmutableSortedSet<string>? keys))
            return;
        ImmutableSortedSet<string> left = keys.Remove(key);
        if (left.IsEmpty)
            _heldToEmpty.TryRemove(container, out _);
        else
            _heldToEmpty[container] = left;
    }

    /// <summary>
    /// Puts each AbuseIPDB key header-only: a blob that refused stays queued and the next is tried; any other failure
    /// stops, leaving it and the rest queued.
    /// </summary>
    private async Task<(List<SentBlob> Emptied, BlobUploadFailure Failure)> EmptyAsync(BlobUploadLink link, string container,
                                                                                    IEnumerable<string> keys,
                                                                                    CancellationToken token)
    {
        var emptied = new List<SentBlob>();
        foreach (string key in keys)
        {
            if (!AbuseIpDbFeedWriter.TryReadRollingKey(key, out FeedType type, out bool ipv6))
                continue;
            DateTimeOffset at = _time.GetUtcNow();
            string text = AbuseIpDbFeedWriter.HeaderOnlyText(type, ipv6, at);
            BlobRequestFailure put = await PutAsync(link, key, Utf8.GetBytes(text), token);
            if (IsBlobScoped(put))
                continue;
            if (put != BlobRequestFailure.None)
                return (emptied, Failed(put, container));
            emptied.Add(new SentBlob(key, SavedFeedWriteProof.HashOf(text), at));
            Unhold(container, key);
        }
        return (emptied, BlobUploadFailure.None);
    }

    private static BlobTarget WithEmptied(BlobTarget target, List<SentBlob> emptied)
    {
        foreach (SentBlob blob in emptied)
            target = Recorded(target, blob.Key, blob.Hash, blob.At);
        return target with
        {
            ToEmpty = [.. target.ToEmpty.Where(key => !emptied.Exists(blob => string.Equals(blob.Key, key, StringComparison.Ordinal)))],
        };
    }

    private static bool IsBlobScoped(BlobRequestFailure put) =>
        put is BlobRequestFailure.BlobLocked or BlobRequestFailure.BodyRejected or BlobRequestFailure.TooLarge;

    private static bool IsRollingKey(string key) => AbuseIpDbFeedWriter.TryReadRollingKey(key, out _, out _);

    // Put Blob of the same bytes is idempotent, so a busy or failing service is asked once more; no answer, a timeout
    // among them, is not, so a slow service doesn't cost two budgets
    private async Task<BlobRequestFailure> PutAsync(BlobUploadLink link, string key, byte[] body, CancellationToken token)
    {
        BlobRequestFailure put = await _client.PutAsync(link, key, body, token);
        if (put is not (BlobRequestFailure.Busy or BlobRequestFailure.ServiceError))
            return put;
        await Task.Delay(RetryDelay, _time, token);
        return await _client.PutAsync(link, key, body, token);
    }

    // A delete of a blob already gone answers 404, so asking once more is as safe as a repeated put
    private async Task<BlobRequestFailure> DeleteAsync(BlobUploadLink link, string key, CancellationToken token)
    {
        BlobRequestFailure deleted = await _client.DeleteAsync(link, key, token);
        if (deleted is not (BlobRequestFailure.Busy or BlobRequestFailure.ServiceError))
            return deleted;
        await Task.Delay(RetryDelay, _time, token);
        return await _client.DeleteAsync(link, key, token);
    }

    private (BlobUploadLink? Link, BlobUploadFailure Failure, BlobLinkProblem Problem) LoadLink()
    {
        if (_link.TryLoad() is not { } text)
            return (null, BlobUploadFailure.LinkUnavailable, BlobLinkProblem.None);
        BlobLinkCheck<BlobUploadLink> check = BlobLinks.CheckUploadLink(text, _time.GetUtcNow(), _endpoint);
        if (check.Link is { } link)
            return (link, BlobUploadFailure.None, BlobLinkProblem.None);
        return (null, check.Problem == BlobLinkProblem.Expired ? BlobUploadFailure.LinkExpired : BlobUploadFailure.LinkUnusable,
                check.Problem);
    }

    /// <summary>The mapped failure; a container that isn't there any more is forgotten, its queue too.</summary>
    private BlobUploadFailure Failed(BlobRequestFailure put, string container)
    {
        BlobUploadFailure failure = Mapped(put);
        if (failure == BlobUploadFailure.ContainerNotFound)
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (_records.Change(record => ForgetMissing(record, container, now)) != BlobRecordFailure.None)
            {
                _accessHeld[container] = BlobContainerAccess.Untested;
                Trace.TraceWarning("The Blob Storage upload record could not forget a container that was not found.");
            }
            else
            {
                _accessHeld.TryRemove(container, out _);
                _heldToEmpty.TryRemove(container, out _);
            }
        }
        return failure;
    }

    private static BlobUploadFailure Mapped(BlobRequestFailure request) => request switch
    {
        BlobRequestFailure.Refused => BlobUploadFailure.Refused,
        BlobRequestFailure.MissingRights => BlobUploadFailure.MissingRights,
        BlobRequestFailure.SharedKeyDisabled => BlobUploadFailure.SharedKeyDisabled,
        BlobRequestFailure.ContainerNotFound => BlobUploadFailure.ContainerNotFound,
        BlobRequestFailure.ContainerLocked => BlobUploadFailure.ContainerLocked,
        BlobRequestFailure.BlobLocked => BlobUploadFailure.BlobLocked,
        BlobRequestFailure.BodyRejected => BlobUploadFailure.BodyRejected,
        BlobRequestFailure.TooLarge => BlobUploadFailure.TooLarge,
        BlobRequestFailure.Busy => BlobUploadFailure.Busy,
        BlobRequestFailure.Offline => BlobUploadFailure.Offline,
        _ => BlobUploadFailure.ServiceError,
    };

    private static BlobUploadFailure? RecordFailure(BlobRecordFailure changed, bool gone) => changed switch
    {
        BlobRecordFailure.StorageError => BlobUploadFailure.RecordSaveFailed,
        BlobRecordFailure.Newer => BlobUploadFailure.RecordNewer,
        _ when gone => BlobUploadFailure.NotTestedPrivate,
        _ => null,
    };

    /// <summary>Null when the current container may be published to, or has AbuseIPDB blobs still to empty.</summary>
    private BlobUploadFailure? Unpublishable(BlobUploadRecord record)
    {
        if (record.Current is not { } current)
            return BlobUploadFailure.NotTestedPrivate;
        return HasQueue(record, current.Container) ? null : AccessRefusal(AccessOf(record, current.Container));
    }

    // A key held as not emptied counts as queued, whatever the record says
    private bool HasQueue(BlobUploadRecord record, string container) =>
        !HeldToEmpty(container).IsEmpty || record.Find(container)?.ToEmpty.Any(IsRollingKey) == true;

    // From the state the work left, so a failure that stopped the emptying is told as surely as a blob that refused
    private bool AbuseFeedsLeft(string container)
    {
        BlobUploadRecord record = _records.Read();
        return HasQueue(record, container) && AccessOf(record, container) != BlobContainerAccess.Private;
    }

    private BlobContainerAccess AccessOf(BlobUploadRecord record, string container) =>
        _accessHeld.TryGetValue(container, out BlobContainerAccess held)
            ? held
            : record.Find(container)?.Access ?? BlobContainerAccess.Untested;

    private static BlobUploadFailure? AccessRefusal(BlobContainerAccess access) => access switch
    {
        BlobContainerAccess.Private => null,
        BlobContainerAccess.Public => BlobUploadFailure.ContainerPublic,
        _ => BlobUploadFailure.NotTestedPrivate,
    };

    // Its queue is kept, so a public container's AbuseIPDB blobs are still emptied after its link is saved again
    private static BlobUploadRecord Forget(BlobUploadRecord record, string container, DateTimeOffset now) =>
        record.Find(container) is { } target
            ? record.With(target with
            {
                Access = BlobContainerAccess.Untested, AccessCheckedUtc = null, LastUsedUtc = now,
                Blobs = new Dictionary<string, BlobUpload>(StringComparer.Ordinal),
            })
            : record;

    // A container that isn't there holds nothing to read, and whatever finds it public again queues all four keys
    private static BlobUploadRecord ForgetMissing(BlobUploadRecord record, string container, DateTimeOffset now) =>
        Forget(record, container, now) is var forgot && forgot.Find(container) is { } target
            ? forgot.With(target with { ToEmpty = [] })
            : forgot;

    private static BlobTarget Accessed(BlobTarget? target, string container, BlobContainerAccess access, DateTimeOffset at) =>
        target is null
            ? new BlobTarget(container, access, at, at, new Dictionary<string, BlobUpload>(StringComparer.Ordinal), [])
            : target with { Access = access, AccessCheckedUtc = at, LastUsedUtc = at };

    private static BlobTarget Recorded(BlobTarget target, string key, string hash, DateTimeOffset at)
    {
        Dictionary<string, BlobUpload> blobs = target.Blobs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (!blobs.ContainsKey(key) && blobs.Count >= BlobUploadRecord.MaxBlobsPerTarget)
        {
            string oldest = blobs.OrderBy(pair => pair.Value.UploadedUtc).ThenBy(pair => pair.Key, StringComparer.Ordinal).First().Key;
            blobs.Remove(oldest);
        }
        blobs[key] = new BlobUpload(hash, at);
        return target with { Blobs = blobs, LastUsedUtc = at };
    }

    private static bool IsYoung(BlobTarget target, string key, string hash, DateTimeOffset now) =>
        target.Blobs.TryGetValue(key, out BlobUpload? upload)
        && string.Equals(upload.Sha256, hash, StringComparison.Ordinal)
        && now - upload.UploadedUtc >= TimeSpan.Zero && now - upload.UploadedUtc < MaxBlobAge;

    // Before the folder is read: a file outside a type folder (the ASN report) is never sent
    private static bool MayBeFeedFile(string path) =>
        path.EndsWith(".txt", StringComparison.Ordinal)
        && Path.GetFileName(Path.GetDirectoryName(path)) is { } parent
        && FeedTypes.All.Any(type => string.Equals(FeedTypes.FolderName(type), parent, StringComparison.Ordinal));

    private static IReadOnlyList<PassFile>?[]? PageFiles(string folder, IReadOnlyList<FeedUploadFile> files)
    {
        var kept = new List<PassFile>();
        foreach (FeedUploadFile file in files)
        {
            if (file?.Path is { } path && SavedFeedWriteProof.KeyOf(folder, path) is { } key
                && !kept.Any(other => string.Equals(other.Key, key, StringComparison.Ordinal)))
                kept.Add(new PassFile(key, file.Sha256));
        }
        return kept.Count == 0 ? null : [kept];
    }

    /// <summary>
    /// The files a pass takes for a saved feed: a live feed's proof, sorted, or a retired feed's that exist.
    /// </summary>
    public static IReadOnlyList<string> SavedFeedFileKeys(string exportFolder, SavedFeed feed)
    {
        ArgumentNullException.ThrowIfNull(exportFolder);
        ArgumentNullException.ThrowIfNull(feed);
        return SavedFiles(exportFolder, feed) is { } files ? [.. files.Select(file => file.Key)] : [];
    }

    /// <summary>
    /// A live feed's proof, or a retired feed's files that exist; null when a live feed has no proof.
    /// </summary>
    private static IReadOnlyList<PassFile>? SavedFiles(string folder, SavedFeed feed)
    {
        if (feed.Retired)
        {
            return [.. RetiredFeedWriter.RetiredFileKeys(feed.Kind, feed.Key)
                .Where(key => File.Exists(PathOf(folder, key)))
                .Select(key => new PassFile(key, null))];
        }
        if (!SavedFeedWriteProof.IsValid(feed.Proof))
            return null;
        return [.. feed.Proof!.FileSha256.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new PassFile(pair.Key, pair.Value))];
    }

    private static string PathOf(string folder, string key) =>
        Path.Combine(folder, key.Replace('/', Path.DirectorySeparatorChar));

    private (byte[]? Bytes, BlobUploadFailure Failure) ReadFile(string path)
    {
        try
        {
            // Not the ReparsePoint attribute: a OneDrive file is one in every state; only a link is refused
            var info = new FileInfo(path);
            if (info.LinkTarget is not null)
                return (null, BlobUploadFailure.FileUnreadable);
            if (!info.Exists)
                return (null, BlobUploadFailure.FileChanged);
            if (info.Length > MaxFileBytes)
                return (null, BlobUploadFailure.TooLarge);

            // Delete too, so on Windows a feed write's move over the file isn't refused while it is read
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[81920];
            long total = 0;
            int read;
            while ((read = stream.Read(chunk, 0, (int)Math.Min(chunk.Length, MaxFileBytes + 1 - total))) > 0)
            {
                buffer.Write(chunk, 0, read);
                total += read;
                if (total > MaxFileBytes)
                    return (null, BlobUploadFailure.TooLarge);
            }
            return (buffer.ToArray(), BlobUploadFailure.None);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, BlobUploadFailure.FileChanged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"A feed file could not be read for its upload ({ex.GetType().Name}).");
            return (null, BlobUploadFailure.FileUnreadable);
        }
    }

    // What a retire writes: not empty, no CR, every line a comment and ended by LF
    private static bool IsHeaderOnly(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes[^1] != (byte)'\n' || Array.IndexOf(bytes, (byte)'\r') >= 0)
            return false;
        for (int start = 0; start < bytes.Length; start = Array.IndexOf(bytes, (byte)'\n', start) + 1)
        {
            if (bytes[start] != (byte)'#')
                return false;
        }
        return true;
    }

    public IDisposable HoldForClose()
    {
        Interlocked.Increment(ref _closeHolds);
        return new CloseHold(this);
    }

    private bool HeldForClose => Volatile.Read(ref _closeHolds) > 0;

    private sealed class CloseHold(BlobPublisher owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Interlocked.Decrement(ref owner._closeHolds);
        }
    }

    private CancellationTokenSource Linked(CancellationToken ct)
    {
        lock (_stopLock)
            return CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
    }

    private static bool IsCallerCancellation(Exception ex, CancellationToken token) =>
        ex is OperationCanceledException && token.IsCancellationRequested;

    private sealed record PassFile(string Key, string? Sha256);

    private sealed record SentBlob(string Key, string Hash, DateTimeOffset At);

    private sealed class DeleteRun
    {
        public int Deleted { get; set; }

        public int NotThere { get; set; }

        public int LeftElsewhere { get; set; }

        public int NotEmptied { get; set; }

        public bool RecordFailed { get; set; }

        public bool IsClassified { get; private set; }

        public int Proven { get; private set; }

        public void Classified(int proven)
        {
            IsClassified = true;
            Proven = proven;
        }

        public BlobUploadFailure FirstRefusal { get; private set; }

        public string? FirstRefused { get; private set; }

        public int Held { get; private set; }

        // A container's immutability policy keeps every blob in it, so it outranks a lease on one
        public BlobUploadFailure Hold { get; private set; }

        public void Refused(BlobUploadFailure failure, string key)
        {
            Held++;
            if (Hold != BlobUploadFailure.ContainerLocked)
                Hold = failure;
            if (FirstRefused is not null)
                return;
            FirstRefusal = failure;
            FirstRefused = key;
        }

        public BlobDeleteOutcome Result(BlobUploadFailure failure, string? file = null,
                                        BlobLinkProblem problem = BlobLinkProblem.None)
        {
            bool unsaved = failure == BlobUploadFailure.None && RecordFailed;
            return new(true, Deleted, NotThere, unsaved ? BlobUploadFailure.RecordSaveFailed : failure,
                       unsaved ? null : file, problem)
            {
                LeftElsewhere = LeftElsewhere,
                NotEmptied = NotEmptied,
                Classified = IsClassified,
                Left = IsClassified ? Proven - Deleted - NotThere : 0,
                Hold = Hold,
                HeldFile = FirstRefused,
                Held = Held,
            };
        }
    }

    /// <summary>One outcome per feed, filled as the pass goes; what isn't filled when it ends gets that end.</summary>
    private sealed class Pass(BlobPublisher owner, int count)
    {
        private readonly BlobUploadOutcome?[] _outcomes = new BlobUploadOutcome?[count];

        public string? Container { get; set; }

        public BlobUploadLink? Link { get; set; }

        public bool LinkRead { get; set; }

        public BlobLinkProblem LinkProblem { get; set; }

        public DateTimeOffset? Expires { get; set; }

        public bool ExpiresSoon { get; set; }

        public bool PreProbed { get; set; }

        public bool AccessUncertain { get; set; }

        public BlobUploadFailure? Set(int index, BlobUploadFailure failure, bool endsPass, string? file = null,
                                      int uploaded = 0, int upToDate = 0, bool probeUnknown = false)
        {
            _outcomes[index] = new BlobUploadOutcome(true, uploaded, upToDate, failure, file, probeUnknown, null, false,
                                                     BlobLinkProblem.None);
            return endsPass ? failure : null;
        }

        public void SetNotSet(int index) => _outcomes[index] = BlobUploadOutcome.NotSet;

        // The expiry and what is left readable are filled in last, so a feed done before either was known carries them
        public BlobUploadOutcome[] All(BlobUploadFailure failure, BlobLinkProblem problem = BlobLinkProblem.None)
        {
            bool left = Container is { } container && owner.AbuseFeedsLeft(container);
            return [.. _outcomes.Select(outcome => outcome
                    ?? new BlobUploadOutcome(true, 0, 0, failure, null, false, null, false, problem))
                .Select(outcome => outcome.Attempted && LinkRead
                    ? outcome with { LinkExpiresUtc = Expires, LinkExpiresSoon = ExpiresSoon }
                    : outcome)
                .Select(outcome => outcome.Attempted ? outcome with { AbuseFeedsLeft = left } : outcome)];
        }
    }

    private sealed class TestRun(BlobPublisher owner)
    {
        public string? Container { get; set; }

        public DateTimeOffset? Expires { get; set; }

        public bool ExpiresSoon { get; set; }

        public bool NamesPolicy { get; set; }

        public bool CanRead { get; set; }

        public BlobTestResult Result(BlobTestState state, BlobUploadFailure failure,
                                     BlobLinkProblem problem = BlobLinkProblem.None) =>
            new(state, failure, Expires, ExpiresSoon, NamesPolicy, CanRead, problem)
            {
                AbuseFeedsLeft = Container is { } container && owner.AbuseFeedsLeft(container),
            };
    }
}
