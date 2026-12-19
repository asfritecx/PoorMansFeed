using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using PoorMansFeed.Core;
using PoorMansFeed.Core.AbuseIpDb;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.History;

namespace PoorMansFeed.Tests;

/// <summary>The publisher over a stub HTTP handler, a secret store and an upload record in memory.</summary>
public sealed class BlobPublisherTests : IDisposable
{
    private const string Signature = "c2VudGluZWwtc2lnbmF0dXJl%2Bx%3D";
    private const string Container = "https://pmfsentinel.blob.core.windows.net/feeds";
    private const string LinkText = Container + "?sv=2026-04-06&sr=c&sp=cw&se=2027-06-01T00:00:00Z&sig=" + Signature;
    private const string PolicyLinkText = Container + "?sv=2026-04-06&sr=c&si=pmf-upload&sig=" + Signature;
    private const string Ipv4 = "fortigate/AS13335_ipv4.txt";
    private const string Ipv6 = "fortigate/AS13335_ipv6.txt";
    private const string ModIpv4 = "modsecurity/AS13335_ipv4.txt";
    private const string Retired = "# PoorMansFeed - Fortigate Threat Feed\n# Retired by hand\n# Entries: 0\n";
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
    private static readonly SavedFeedPick Pick = new(null, null, false, null, null, null, [], [], [], [], null, null, null);

    private readonly TempFolder _temp = new();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly FakeIpInfoService _ipinfo;
    private readonly InMemorySecretStore _links = new();
    private readonly FakeBlobUploadRecords _records = new();
    private readonly RecordingRecords _saved = new() { Saved = new SavedFeedsRead(true, []) };
    private readonly StubHttpHandler _handler;
    private readonly HoldingHandler _holding;
    private readonly HttpClient _http;
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = Default;

    public BlobPublisherTests()
    {
        _ipinfo = new FakeIpInfoService
        {
            Settings = new UserSettings { ExportFolder = Path.Combine(_temp.Path, "exports"), WriteFortigateFeeds = true },
            Records = _saved,
        };
        _handler = new StubHttpHandler((request, _) => _respond(request));
        _holding = new HoldingHandler(_handler);
        _http = new HttpClient(_holding) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose()
    {
        _http.Dispose();
        _temp.Dispose();
    }

    private string ExportFolder => Path.Combine(_temp.Path, "exports");

    private BlobPublisher Publisher(long maxFileBytes = FeedFileEntries.MaxBytes) =>
        new(_http, _ipinfo, new CoreOptions(), _time, _links, _records, BlobEndpoint.Azure, Path.Combine(_temp.Path, "default"))
        {
            MaxFileBytes = maxFileBytes,
        };

    private static BlobUploadLink Judged(string text)
    {
        BlobLinkCheck<BlobUploadLink> check = BlobLinks.CheckUploadLink(text, Now);
        Assert.Equal(BlobLinkProblem.None, check.Problem);
        return check.Link!;
    }

    private static BlobCurrentLink Identity(string text = LinkText)
    {
        BlobUploadLink link = Judged(text);
        return new BlobCurrentLink(link.ContainerUri.AbsoluteUri, link.SignatureHash, link.PolicyId);
    }

    private void SaveLink(string text = LinkText)
    {
        _links.Secret = Encoding.UTF8.GetBytes(text);
        _links.Marker = true;
    }

    private static Dictionary<string, BlobUpload> Blobs(params (string Key, string Hash, DateTimeOffset At)[] blobs) =>
        blobs.ToDictionary(blob => blob.Key, blob => new BlobUpload(blob.Hash, blob.At), StringComparer.Ordinal);

    private void Target(BlobContainerAccess access, IReadOnlyList<string>? toEmpty = null,
                        params (string Key, string Hash, DateTimeOffset At)[] blobs) =>
        _records.Record = BlobUploadRecord.Empty.WithCurrent(Identity())
            .With(new BlobTarget(Container, access, Now, Now, Blobs(blobs), toEmpty ?? []));

    /// <summary>A link saved, and its container tested private.</summary>
    private void Ready(IReadOnlyList<string>? toEmpty = null, params (string Key, string Hash, DateTimeOffset At)[] blobs)
    {
        SaveLink();
        Target(BlobContainerAccess.Private, toEmpty, blobs);
    }

    private BlobTarget TargetNow => _records.Record.Find(Container)!;

    private void FailChange(int number)
    {
        int seen = 0;
        _records.BeforeChange = () =>
        {
            if (++seen == number)
                _records.NextFailure = BlobRecordFailure.StorageError;
        };
    }

    private string Write(string key, string text)
    {
        string path = Path.Combine(ExportFolder, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
        return path;
    }

    private static string Feed(string network) => "# PoorMansFeed - Fortigate Threat Feed\n" + network + "\n";

    private static string Hash(string text) => SavedFeedWriteProof.HashOf(text);

    private static SavedFeed Live(string key, params (string FileKey, string Hash)[] files) =>
        new(key, FeedKind.Asn, Pick, Now, null, false,
            new SavedFeedWriteProof("render=1", files.ToDictionary(file => file.FileKey, file => file.Hash, StringComparer.Ordinal)));

    /// <summary>Each request as its method and path under the container, with "?" when it carried a query.</summary>
    private List<string> Requests() =>
        [.. _handler.RequestedUris.Select((uri, i) =>
            _handler.Methods[i].Method + " " + uri.AbsolutePath["/feeds/".Length..] + (uri.Query.Length > 0 ? "?" : ""))];

    private static HttpResponseMessage Service(HttpRequestMessage request, HttpStatusCode status)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(""), RequestMessage = request };
        response.Headers.TryAddWithoutValidation("x-ms-request-id", "4f1c2b3a-0001-0002-0003-000000000000");
        return response;
    }

    private static HttpResponseMessage Coded(HttpRequestMessage request, HttpStatusCode status, string code)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(""), RequestMessage = request };
        response.Headers.TryAddWithoutValidation("x-ms-error-code", code);
        return response;
    }

    // Every upload is created, the link can't read, and no blob is public
    private static HttpResponseMessage Default(HttpRequestMessage request) =>
        request.Method == HttpMethod.Put ? Service(request, HttpStatusCode.Created) : Service(request, HttpStatusCode.Forbidden);

    private static bool IsAnonymous(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.Query.Length == 0;

    // ---------- Nothing read, nothing sent ----------

    [Fact]
    public async Task With_no_link_file_no_pass_reads_the_store_or_sends_anything()
    {
        Target(BlobContainerAccess.Private);
        string path = Write(Ipv4, Feed("1.1.1.0/24"));

        Assert.Same(BlobUploadOutcome.NotSet,
            await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None));
        Assert.Empty(await Publisher().UploadSavedFeedsAsync([Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24"))))], CancellationToken.None));
        Assert.False(Publisher().HasUploadLink);
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_page_pass_with_only_the_report_and_a_pass_of_no_feed_read_nothing()
    {
        Ready();
        string report = Write("AS13335.txt", "AS13335 report");
        Directory.CreateDirectory(Path.Combine(ExportFolder, "fortigate"));
        string elsewhere = Path.Combine(_temp.Path, "fortigate", "AS1_ipv4.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
        File.WriteAllText(elsewhere, Feed("1.1.1.0/24"));

        Assert.Same(BlobUploadOutcome.NotSet,
            await Publisher().UploadFilesAsync([new FeedUploadFile(report, Hash("AS13335 report"))], CancellationToken.None));
        // In a folder named fortigate, but not the export folder's
        Assert.Same(BlobUploadOutcome.NotSet,
            await Publisher().UploadFilesAsync([new FeedUploadFile(elsewhere, Hash(Feed("1.1.1.0/24")))], CancellationToken.None));
        Assert.Same(BlobUploadOutcome.NotSet, await Publisher().UploadFilesAsync([], CancellationToken.None));
        Assert.Empty(await Publisher().UploadSavedFeedsAsync([], CancellationToken.None));
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_newer_record_gives_every_feed_RecordNewer_with_no_read_and_no_request()
    {
        SaveLink();
        _records.Record = BlobUploadRecord.Newer;
        string path = Write(Ipv4, Feed("1.1.1.0/24"));

        BlobUploadOutcome page = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        IReadOnlyDictionary<string, BlobUploadOutcome> all = await Publisher().UploadSavedFeedsAsync(
            [Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))), Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash("x")))],
            CancellationToken.None);

        Assert.Equal(BlobUploadFailure.RecordNewer, page.Failure);
        Assert.True(page.Attempted);
        Assert.Equal([BlobUploadFailure.RecordNewer, BlobUploadFailure.RecordNewer], all.Values.Select(outcome => outcome.Failure));
        Assert.Equal(BlobUploadFailure.RecordNewer, all["as13335"].Failure);
        Assert.Null(Publisher().CurrentContainer);
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    [Theory]
    [InlineData(BlobContainerAccess.Untested, BlobUploadFailure.NotTestedPrivate)]
    [InlineData(BlobContainerAccess.Public, BlobUploadFailure.ContainerPublic)]
    internal async Task A_container_not_tested_private_with_nothing_queued_reads_nothing(BlobContainerAccess access,
                                                                                       BlobUploadFailure expected)
    {
        SaveLink();
        Target(access);
        string path = Write(Ipv4, Feed("1.1.1.0/24"));

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);

        Assert.Equal(expected, outcome.Failure);
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task With_no_current_link_or_no_target_the_pass_is_NotTestedPrivate_and_reads_nothing()
    {
        SaveLink();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];

        Assert.Equal(BlobUploadFailure.NotTestedPrivate, (await Publisher().UploadFilesAsync(files, CancellationToken.None)).Failure);
        _records.Record = BlobUploadRecord.Empty.WithCurrent(Identity());
        Assert.Equal(BlobUploadFailure.NotTestedPrivate, (await Publisher().UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task After_Start_fresh_with_the_link_still_saved_a_pass_is_NotTestedPrivate_and_reads_no_secret()
    {
        SaveLink();
        _records.Record = BlobUploadRecord.Empty;
        Write(Ipv4, Feed("1.1.1.0/24"));

        BlobUploadOutcome outcome = (await Publisher().UploadSavedFeedsAsync(
            [Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24"))))], CancellationToken.None))["AS13335"];

        Assert.Equal((true, BlobUploadFailure.NotTestedPrivate), (outcome.Attempted, outcome.Failure));
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_page_pass_of_the_report_alone_is_NotSet_even_with_a_newer_record()
    {
        SaveLink();
        _records.Record = BlobUploadRecord.Newer;
        string report = Write("AS13335.txt", "AS13335 report");

        Assert.Same(BlobUploadOutcome.NotSet,
            await Publisher().UploadFilesAsync([new FeedUploadFile(report, Hash("AS13335 report"))], CancellationToken.None));
        Assert.Equal(0, _links.Reads);
    }

    [Fact]
    public async Task A_pass_whose_files_are_all_up_to_date_reads_no_secret()
    {
        string text = Feed("1.1.1.0/24");
        Ready(null, (Ipv4, Hash(text), Now.AddHours(-1)));
        string path = Write(Ipv4, text);

        BlobUploadOutcome page = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(text))], CancellationToken.None);
        BlobUploadOutcome saved = (await Publisher().UploadSavedFeedsAsync([Live("AS13335", (Ipv4, Hash(text)))],
            CancellationToken.None))["AS13335"];

        Assert.Equal(new BlobUploadOutcome(true, 0, 1, BlobUploadFailure.None, null, false, null, false, BlobLinkProblem.None), page);
        Assert.Equal(page, saved);
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_retired_feed_with_no_file_left_is_NotSet_and_reads_no_secret()
    {
        Ready();
        var retired = new SavedFeed("AS13335", FeedKind.Asn, Pick, Now, null, true);

        BlobUploadOutcome outcome = (await Publisher().UploadSavedFeedsAsync([retired], CancellationToken.None))["AS13335"];

        Assert.Same(BlobUploadOutcome.NotSet, outcome);
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task The_link_is_read_at_the_first_request_and_its_expiry_reaches_every_attempted_outcome()
    {
        string young = Feed("1.1.1.0/24");
        Ready(null, (Ipv4, Hash(young), Now.AddHours(-1)));
        Write(Ipv4, young);
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        _links.BeforeRead = () => Assert.Empty(Requests());
        var expires = new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
        [
            Live("AS13335", (Ipv4, Hash(young))),
            Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24")))),
            new SavedFeed("AS1", FeedKind.Asn, Pick, Now, null, true),
        ], CancellationToken.None);

        Assert.Equal((1, (DateTimeOffset?)expires), (outcomes["AS13335"].UpToDate, outcomes["AS13335"].LinkExpiresUtc));
        Assert.Equal((1, (DateTimeOffset?)expires), (outcomes["AS15169"].Uploaded, outcomes["AS15169"].LinkExpiresUtc));
        Assert.Same(BlobUploadOutcome.NotSet, outcomes["AS1"]);
        Assert.Equal(1, _links.Reads);
    }

    [Fact]
    public async Task A_link_that_fails_its_check_at_a_later_feed_ends_the_pass_from_that_feed_on()
    {
        string young = Feed("1.1.1.0/24");
        Ready(null, (Ipv4, Hash(young), Now.AddHours(-1)));
        SaveLink(Container + "?sv=2026-04-06&sr=c&sp=cw&se=2026-12-08T08:00:00Z&sig=" + Signature);
        Write(Ipv4, young);
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        Write("fortigate/AS1_ipv4.txt", Feed("9.9.9.0/24"));

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
        [
            Live("AS13335", (Ipv4, Hash(young))),
            Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24")))),
            Live("AS1", ("fortigate/AS1_ipv4.txt", Hash(Feed("9.9.9.0/24")))),
        ], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, 1), (outcomes["AS13335"].Failure, outcomes["AS13335"].UpToDate));
        Assert.Equal((BlobUploadFailure.LinkExpired, BlobLinkProblem.Expired), (outcomes["AS15169"].Failure, outcomes["AS15169"].LinkProblem));
        Assert.Equal((BlobUploadFailure.LinkExpired, BlobLinkProblem.Expired), (outcomes["AS1"].Failure, outcomes["AS1"].LinkProblem));
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_pass_that_waited_behind_a_Remove_gives_NoLink_and_reads_nothing()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        BlobPublisher publisher = Publisher();
        _holding.HoldNext();

        Task<BlobUploadOutcome> first = publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        Task<IReadOnlyDictionary<string, BlobUploadOutcome>> waiting = publisher.UploadSavedFeedsAsync(
            [Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24"))))], CancellationToken.None);
        // As a Remove that got the lock first leaves them
        _links.Marker = false;
        _records.Record = _records.Record.WithCurrent(null);
        _holding.Release();

        await first.WaitAsync(TimeSpan.FromSeconds(10));
        BlobUploadOutcome outcome = (await waiting.WaitAsync(TimeSpan.FromSeconds(10)))["AS15169"];
        Assert.Equal((true, BlobUploadFailure.NoLink), (outcome.Attempted, outcome.Failure));
        Assert.Equal(1, _links.Reads);
        Assert.Equal(2, _handler.Calls);
    }

    // ---------- Save and Remove ----------

    [Theory]
    [InlineData("https://pmfsentinel.blob.core.windows.net/feeds?sv=2026-04-06&sr=c&sp=cw&se=2026-12-01T00:00:00Z&sig=abc", BlobLinkProblem.Expired)]
    [InlineData("https://pmfsentinel.blob.core.windows.net/feeds?sv=2026-04-06&sr=c&sp=rcw&se=2027-06-01T00:00:00Z&sig=abc", BlobLinkProblem.CanRead)]
    [InlineData("   ", BlobLinkProblem.Empty)]
    public async Task A_refused_link_is_NotALink_and_nothing_is_saved(string text, BlobLinkProblem problem)
    {
        BlobLinkSaveResult result = await Publisher().SaveUploadLinkAsync(text);

        Assert.Equal(new BlobLinkSaveResult(BlobLinkSave.NotALink, problem, null, false), result);
        Assert.Null(_links.Secret);
        Assert.Equal(0, _records.Changes);
    }

    [Fact]
    public async Task A_good_link_is_saved_trimmed_sets_the_current_link_and_forgets_its_target_but_keeps_the_queue()
    {
        _records.Record = BlobUploadRecord.Empty
            .With(new BlobTarget(Container, BlobContainerAccess.Public, Now.AddDays(-2), Now.AddDays(-2),
                                 Blobs((Ipv4, Hash("a"), Now.AddDays(-2))), [AbuseIpDbFeedWriter.RollingKeys[0]]))
            .With(new BlobTarget("https://other.blob.core.windows.net/x", BlobContainerAccess.Private, Now, Now,
                                 Blobs((Ipv4, Hash("b"), Now)), []));
        _time.Advance(TimeSpan.FromHours(1));

        BlobLinkSaveResult result = await Publisher().SaveUploadLinkAsync("  " + LinkText + "\n");

        Assert.Equal(new BlobLinkSaveResult(BlobLinkSave.Saved, BlobLinkProblem.None,
            new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero), false), result);
        Assert.Equal(LinkText, Encoding.UTF8.GetString(_links.Secret!));
        Assert.Equal(Identity(), _records.Record.Current);
        Assert.Null(_records.Record.Current!.PolicyId);
        BlobTarget forgotten = TargetNow;
        Assert.Equal(BlobContainerAccess.Untested, forgotten.Access);
        Assert.Null(forgotten.AccessCheckedUtc);
        Assert.Empty(forgotten.Blobs);
        Assert.Equal([AbuseIpDbFeedWriter.RollingKeys[0]], forgotten.ToEmpty);
        Assert.Equal(Now.AddHours(1), forgotten.LastUsedUtc);
        Assert.Single(_records.Record.Find("https://other.blob.core.windows.net/x")!.Blobs);
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_policy_link_saves_its_policy_id_and_says_it_names_a_policy()
    {
        BlobLinkSaveResult result = await Publisher().SaveUploadLinkAsync(PolicyLinkText);

        Assert.Equal(new BlobLinkSaveResult(BlobLinkSave.Saved, BlobLinkProblem.None, null, true), result);
        Assert.Equal("pmf-upload", _records.Record.Current!.PolicyId);
        Assert.Null(_records.Record.Find(Container));
    }

    [Fact]
    public async Task A_store_failure_is_Failed_and_leaves_the_record_alone()
    {
        _links.DropWrites = true;

        Assert.Equal(BlobLinkSave.Failed, (await Publisher().SaveUploadLinkAsync(LinkText)).Outcome);
        Assert.Equal(0, _records.Changes);
        Assert.Null(_records.Record.Current);
    }

    [Fact]
    public async Task A_store_failure_after_the_current_link_was_cleared_leaves_none_so_a_Test_comes_first()
    {
        Ready();
        _links.DropWrites = true;
        BlobPublisher publisher = Publisher();

        Assert.Equal(BlobLinkSave.Failed, (await publisher.SaveUploadLinkAsync(PolicyLinkText)).Outcome);
        Assert.Null(_records.Record.Current);
        Assert.Equal(1, _records.Changes);
    }

    [Fact]
    public async Task A_current_link_that_cannot_be_cleared_fails_the_save_and_writes_no_link()
    {
        Ready();
        byte[] before = _links.Secret!;
        _records.NextFailure = BlobRecordFailure.StorageError;

        Assert.Equal(BlobLinkSave.Failed, (await Publisher().SaveUploadLinkAsync(PolicyLinkText)).Outcome);
        Assert.Equal(before, _links.Secret);
        Assert.Equal(Identity(), _records.Record.Current);
    }

    [Fact]
    public async Task A_record_change_that_fails_after_the_store_saved_is_still_Saved()
    {
        _records.NextFailure = BlobRecordFailure.StorageError;

        Assert.Equal(BlobLinkSave.Saved, (await Publisher().SaveUploadLinkAsync(LinkText)).Outcome);
        Assert.NotNull(_links.Secret);
        Assert.Equal(1, _records.Changes);
    }

    [Fact]
    public async Task A_save_whose_forget_fails_holds_the_container_untested_until_a_Test()
    {
        Ready(null, (Ipv4, Hash(Feed("1.1.1.0/24")), Now));
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        BlobPublisher publisher = Publisher();
        FailChange(2);

        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(LinkText)).Outcome);
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
        Assert.Null(_records.Record.Current);
        BlobUploadOutcome refused = await publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);

        Assert.Equal(BlobUploadFailure.NotTestedPrivate, refused.Failure);
        Assert.Equal(0, _handler.Calls);
        Assert.Equal(BlobTestState.Private, (await publisher.TestAsync(CancellationToken.None)).State);
        // The Test forgot what the save couldn't, so the young hash no longer keeps the file back
        BlobUploadOutcome after = await publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        Assert.Equal((BlobUploadFailure.None, 1, 0), (after.Failure, after.Uploaded, after.UpToDate));
    }

    [Fact]
    public async Task A_save_that_lands_after_a_public_verdict_gives_passes_NotTestedPrivate_unread()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);

        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(LinkText)).Outcome);
        (int calls, int reads) = (_handler.Calls, _links.Reads);

        Assert.Equal(BlobUploadFailure.NotTestedPrivate, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal((calls, reads), (_handler.Calls, _links.Reads));
    }

    [Fact]
    public async Task A_save_that_lands_while_the_four_may_hold_entries_still_has_the_next_pass_empty_them_first()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        // Public, the intent not recorded, and the emptying refused at its first put
        _records.NextFailure = BlobRecordFailure.StorageError;
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK)
            : request.Method == HttpMethod.Put && _handler.Calls > 2 ? Service(request, HttpStatusCode.Unauthorized)
            : Default(request);
        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(3, _handler.Calls);

        _respond = Default;
        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(LinkText)).Outcome);
        BlobUploadOutcome next = await publisher.UploadFilesAsync(files, CancellationToken.None);

        Assert.Equal(BlobUploadFailure.NotTestedPrivate, next.Failure);
        Assert.Equal(RollingPuts, Requests().Skip(3));
        AssertHeaderOnlyFrom(3);
    }

    [Fact]
    public async Task A_404_whose_forget_fails_holds_the_container_untested()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _respond = request => Service(request, HttpStatusCode.NotFound);
        _records.NextFailure = BlobRecordFailure.StorageError;

        Assert.Equal(BlobUploadFailure.ContainerNotFound, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
        Assert.Equal(BlobUploadFailure.NotTestedPrivate, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(1, _handler.Calls);
    }

    [Fact]
    public void HasQueueElsewhere_is_true_only_while_another_target_has_an_AbuseIPDB_blob_queued()
    {
        BlobPublisher publisher = Publisher();
        Assert.False(publisher.HasQueueElsewhere);

        Ready([AbuseIpDbFeedWriter.RollingKeys[0]]);
        Assert.False(publisher.HasQueueElsewhere);

        const string Other = "https://other.blob.core.windows.net/x";
        _records.Record = _records.Record.With(new BlobTarget(Other, BlobContainerAccess.Public, Now, Now, Blobs(), [Ipv4]));
        Assert.False(publisher.HasQueueElsewhere);
        _records.Record = _records.Record.With(new BlobTarget(Other, BlobContainerAccess.Public, Now, Now, Blobs(),
                                                              [AbuseIpDbFeedWriter.RollingKeys[3]]));
        Assert.True(publisher.HasQueueElsewhere);
        _records.Record = _records.Record.WithCurrent(null);
        Assert.True(publisher.HasQueueElsewhere);
        // With no current link, the queue of the container the link named last counts too
        _records.Record = _records.Record.With(new BlobTarget(Other, BlobContainerAccess.Public, Now, Now, Blobs(), []));
        Assert.True(publisher.HasQueueElsewhere);

        _records.Record = BlobUploadRecord.Newer;
        Assert.False(publisher.HasQueueElsewhere);
        Assert.Equal(0, _links.Reads);
    }

    [Fact]
    public async Task Remove_clears_the_store_and_the_current_link_and_keeps_the_targets()
    {
        Ready(null, (Ipv4, Hash("a"), Now));

        Assert.Equal(BlobLinkRemove.Removed, await Publisher().RemoveUploadLinkAsync());
        Assert.False(_links.Marker);
        Assert.Null(_records.Record.Current);
        Assert.Single(TargetNow.Blobs);

        SaveLink();
        _links.DeleteFailure = new IOException("held");
        Assert.Equal(BlobLinkRemove.Failed, await Publisher().RemoveUploadLinkAsync());
        _links.DeleteFailure = null;
        _records.NextFailure = BlobRecordFailure.StorageError;
        Assert.Equal(BlobLinkRemove.Removed, await Publisher().RemoveUploadLinkAsync());
    }

    // ---------- The current container's status ----------

    [Fact]
    public async Task CurrentStatus_is_null_without_a_saved_link_or_a_current_link_and_reads_no_secret()
    {
        BlobPublisher publisher = Publisher();
        Target(BlobContainerAccess.Private);
        Assert.Null(publisher.CurrentStatus);

        SaveLink();
        _records.Record = _records.Record.WithCurrent(null);
        Assert.Null(publisher.CurrentStatus);

        Ready();
        Assert.Equal(BlobLinkRemove.Removed, await publisher.RemoveUploadLinkAsync());
        Assert.Null(publisher.CurrentStatus);
        Assert.Equal(0, _links.Reads);
    }

    [Fact]
    public async Task CurrentStatus_is_Untested_after_a_save_and_Private_with_the_Tests_time_after_a_private_Test()
    {
        BlobPublisher publisher = Publisher();
        _records.Record = BlobUploadRecord.Empty
            .With(new BlobTarget(Container, BlobContainerAccess.Private, Now.AddDays(-2), Now.AddDays(-2), Blobs(), []));
        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(LinkText)).Outcome);
        int saved = _links.Reads;
        Assert.Equal(new BlobContainerStatus(BlobAccessState.Untested, null), publisher.CurrentStatus);
        Assert.Equal(saved, _links.Reads);

        _time.Advance(TimeSpan.FromHours(3));
        Assert.Equal(BlobTestState.Private, (await publisher.TestAsync(CancellationToken.None)).State);
        int tested = _links.Reads;
        Assert.Equal(new BlobContainerStatus(BlobAccessState.Private, Now.AddHours(3)), publisher.CurrentStatus);
        Assert.Equal(tested, _links.Reads);
    }

    [Fact]
    public async Task CurrentStatus_is_Public_after_a_pass_reads_a_blob_anonymously_even_when_only_memory_holds_it()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        _records.BeforeChange = () => _records.NextFailure = BlobRecordFailure.StorageError;

        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
        int reads = _links.Reads;

        Assert.Equal(new BlobContainerStatus(BlobAccessState.Public, null), publisher.CurrentStatus);
        Assert.Equal(reads, _links.Reads);
    }

    [Fact]
    public async Task CurrentStatus_is_Public_with_the_records_time_once_the_finding_is_recorded()
    {
        Ready();
        _time.Advance(TimeSpan.FromHours(2));
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);

        Assert.Equal(BlobUploadFailure.ContainerPublic,
            (await publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None)).Failure);

        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Equal(new BlobContainerStatus(BlobAccessState.Public, TargetNow.AccessCheckedUtc), publisher.CurrentStatus);
    }

    [Fact]
    public void CurrentStatus_is_RecordNewer_with_no_time_for_a_newer_record_and_reads_no_secret()
    {
        SaveLink();
        _records.Record = BlobUploadRecord.Newer;

        Assert.Equal(new BlobContainerStatus(BlobAccessState.RecordNewer, null), Publisher().CurrentStatus);
        Assert.Equal(0, _links.Reads);
    }

    // ---------- Which files, and their checks ----------

    [Fact]
    public async Task A_page_pass_uploads_each_type_folder_file_whose_bytes_match_and_skips_the_report()
    {
        Ready();
        string fortigate = Write(Ipv4, Feed("1.1.1.0/24"));
        string modsecurity = Write(ModIpv4, "# PoorMansFeed - ModSecurity IP list\n1.1.1.0/24\n");
        string report = Write("AS13335.txt", "report");

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync(
        [
            new FeedUploadFile(fortigate, Hash(Feed("1.1.1.0/24"))),
            new FeedUploadFile(modsecurity, Hash("# PoorMansFeed - ModSecurity IP list\n1.1.1.0/24\n")),
            new FeedUploadFile(report, Hash("report")),
        ], CancellationToken.None);

        Assert.Equal(new BlobUploadOutcome(true, 2, 0, BlobUploadFailure.None, null, false,
            new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero), false, BlobLinkProblem.None), outcome);
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4, "PUT " + ModIpv4 + "?", "GET " + ModIpv4], Requests());
        Assert.Equal(Encoding.UTF8.GetBytes(Feed("1.1.1.0/24")), _handler.Bodies[0]);
        Assert.Equal(new BlobUpload(Hash(Feed("1.1.1.0/24")), Now), TargetNow.Blobs[Ipv4]);
        Assert.Equal(2, TargetNow.Blobs.Count);
        Assert.Equal(1, _links.Reads);
    }

    [Fact]
    public async Task A_feed_with_one_changed_file_sends_nothing_at_all()
    {
        Ready();
        string first = Write(Ipv4, Feed("1.1.1.0/24"));
        string second = Write(Ipv6, Feed("2606:4700::/32"));

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync(
            [new FeedUploadFile(first, Hash(Feed("1.1.1.0/24"))), new FeedUploadFile(second, Hash(Feed("2001:4860::/32")))],
            CancellationToken.None);

        Assert.Equal(BlobUploadFailure.FileChanged, outcome.Failure);
        Assert.Equal(Ipv6, outcome.FailedFile);
        Assert.Equal(0, outcome.Uploaded);
        Assert.Equal(0, _handler.Calls);
        Assert.Empty(TargetNow.Blobs);
    }

    [Fact]
    public async Task A_retired_file_is_sent_only_while_it_holds_nothing_but_its_header()
    {
        Ready();
        string retired = Write(Ipv4, Retired);
        string written = Write(Ipv6, Feed("2606:4700::/32"));

        BlobUploadOutcome refused = await Publisher().UploadFilesAsync(
            [new FeedUploadFile(retired, null), new FeedUploadFile(written, null)], CancellationToken.None);
        Assert.Equal(BlobUploadFailure.FileChanged, refused.Failure);
        Assert.Equal(Ipv6, refused.FailedFile);
        Assert.Equal(0, _handler.Calls);

        // A lone CR would hide an entry from a reader that splits on LF; a missing final LF is not what a retire writes
        foreach (string notHeaderOnly in new[] { "", "\n", "# a\n\n", "# a\n1.1.1.1", "#a\n#b\r\n x\n", "# x\r8.8.8.8\n",
                                                 Retired.TrimEnd('\n'), "# a\r\n" })
        {
            File.WriteAllText(retired, notHeaderOnly);
            Assert.Equal(BlobUploadFailure.FileChanged,
                (await Publisher().UploadFilesAsync([new FeedUploadFile(retired, null)], CancellationToken.None)).Failure);
        }

        Assert.Equal(0, _handler.Calls);
        File.WriteAllText(retired, Retired);
        BlobUploadOutcome sent = await Publisher().UploadFilesAsync([new FeedUploadFile(retired, null)], CancellationToken.None);
        Assert.Equal((BlobUploadFailure.None, 1), (sent.Failure, sent.Uploaded));
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4], Requests());

        // Its bytes now match a young record, so it isn't sent again
        BlobUploadOutcome again = await Publisher().UploadFilesAsync([new FeedUploadFile(retired, null)], CancellationToken.None);
        Assert.Equal((0, 1), (again.Uploaded, again.UpToDate));
        Assert.Equal(2, _handler.Calls);
    }

    [Fact]
    public async Task Refresh_all_skips_a_young_matching_file_unread_and_uploads_an_old_one()
    {
        string young = Feed("1.1.1.0/24");
        string old = Feed("2606:4700::/32");
        Ready(null, (Ipv4, Hash(young), Now.AddHours(-23)), (Ipv6, Hash(old), Now.AddHours(-24)));
        // Not there to read: a file that were read would be FileChanged
        Write(Ipv6, old);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
            [Live("AS13335", (Ipv4, Hash(young)), (Ipv6, Hash(old)))], CancellationToken.None);

        BlobUploadOutcome outcome = outcomes["AS13335"];
        Assert.Equal((BlobUploadFailure.None, 1, 1), (outcome.Failure, outcome.Uploaded, outcome.UpToDate));
        Assert.Equal(["PUT " + Ipv6 + "?", "GET " + Ipv6], Requests());
        Assert.Equal(Now, TargetNow.Blobs[Ipv6].UploadedUtc);
        Assert.Equal(Now.AddHours(-23), TargetNow.Blobs[Ipv4].UploadedUtc);
    }

    [Fact]
    public async Task Refresh_all_uploads_a_feed_whose_record_is_behind_its_proof()
    {
        Ready(null, (Ipv4, Hash(Feed("8.8.8.0/24")), Now));
        Write(Ipv4, Feed("1.1.1.0/24"));

        BlobUploadOutcome outcome = (await Publisher().UploadSavedFeedsAsync(
            [Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24"))))], CancellationToken.None))["AS13335"];

        Assert.Equal((BlobUploadFailure.None, 1), (outcome.Failure, outcome.Uploaded));
        Assert.Equal(Hash(Feed("1.1.1.0/24")), TargetNow.Blobs[Ipv4].Sha256);
    }

    [Fact]
    public async Task Refresh_all_gives_a_feed_with_no_proof_FileChanged_and_goes_on()
    {
        Ready();
        Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        var noProof = new SavedFeed("AS13335", FeedKind.Asn, Pick, Now, null, false);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
            [noProof, Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24"))))], CancellationToken.None);

        Assert.Equal(BlobUploadFailure.FileChanged, outcomes["AS13335"].Failure);
        Assert.Null(outcomes["AS13335"].FailedFile);
        Assert.Equal((BlobUploadFailure.None, 1), (outcomes["AS15169"].Failure, outcomes["AS15169"].Uploaded));
        Assert.Equal(["PUT fortigate/AS15169_ipv4.txt?", "GET fortigate/AS15169_ipv4.txt"], Requests());
    }

    [Fact]
    public async Task Refresh_all_uploads_a_retired_feeds_existing_header_only_files_by_their_retired_names()
    {
        Ready();
        Write(Ipv4, Retired);
        Write("modsecurity/AS13335.txt", Retired.Replace("Fortigate Threat Feed", "ModSecurity IP list", StringComparison.Ordinal));
        Write("AS13335.txt", "the report");
        var retired = new SavedFeed("AS13335", FeedKind.Asn, Pick, Now, null, true);

        BlobUploadOutcome outcome = (await Publisher().UploadSavedFeedsAsync([retired], CancellationToken.None))["AS13335"];

        Assert.Equal((BlobUploadFailure.None, 2), (outcome.Failure, outcome.Uploaded));
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4, "PUT modsecurity/AS13335.txt?", "GET modsecurity/AS13335.txt"],
            Requests());
    }

    [Fact]
    public async Task A_link_at_a_files_path_is_FileUnreadable()
    {
        Ready();
        string target = Path.Combine(_temp.Path, "elsewhere.txt");
        File.WriteAllText(target, Feed("1.1.1.0/24"));
        string path = Path.Combine(ExportFolder, "fortigate", "AS13335_ipv4.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.CreateSymbolicLink(path, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account can't make a symbolic link.");
            return;
        }

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync(
            [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.FileUnreadable, Ipv4), (outcome.Failure, outcome.FailedFile));
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_file_over_the_cap_is_TooLarge_with_no_request_and_one_at_it_is_sent()
    {
        Ready();
        string text = Feed("1.1.1.0/24");
        string path = Write(Ipv4, text);
        long size = Encoding.UTF8.GetByteCount(text);

        BlobUploadOutcome over = await Publisher(size - 1).UploadFilesAsync([new FeedUploadFile(path, Hash(text))], CancellationToken.None);
        Assert.Equal((BlobUploadFailure.TooLarge, Ipv4), (over.Failure, over.FailedFile));
        Assert.Equal(0, _handler.Calls);

        BlobUploadOutcome at = await Publisher(size).UploadFilesAsync([new FeedUploadFile(path, Hash(text))], CancellationToken.None);
        Assert.Equal((BlobUploadFailure.None, 1), (at.Failure, at.Uploaded));
    }

    // ---------- Failures ----------

    public static TheoryData<int, string?, BlobUploadFailure> PassEnding() => new()
    {
        { 401, null, BlobUploadFailure.Refused },
        { 403, "AuthorizationPermissionMismatch", BlobUploadFailure.MissingRights },
        { 403, "KeyBasedAuthenticationNotPermitted", BlobUploadFailure.SharedKeyDisabled },
        { 404, null, BlobUploadFailure.ContainerNotFound },
        { 409, "ContainerBeingDeleted", BlobUploadFailure.ContainerLocked },
        { 503, null, BlobUploadFailure.Busy },
        { 502, null, BlobUploadFailure.ServiceError },
        { 0, null, BlobUploadFailure.Offline },
    };

    [Theory]
    [MemberData(nameof(PassEnding))]
    public async Task A_pass_ending_failure_ends_the_pass_and_every_later_feed_carries_it(int status, string? code,
                                                                                        BlobUploadFailure expected)
    {
        Ready();
        Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        _respond = request => request.Method != HttpMethod.Put ? Default(request)
            : status == 0 ? throw new HttpRequestException("no route")
            : code is null ? Service(request, (HttpStatusCode)status) : Coded(request, (HttpStatusCode)status, code);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Advancing(Publisher().UploadSavedFeedsAsync(
        [
            Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))),
            Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24")))),
        ], CancellationToken.None));

        Assert.Equal((expected, Ipv4), (outcomes["AS13335"].Failure, outcomes["AS13335"].FailedFile));
        Assert.Equal((expected, (string?)null), (outcomes["AS15169"].Failure, outcomes["AS15169"].FailedFile));
        // A busy or failing service is asked once more; no answer, a timeout among them, is not
        bool retried = expected is BlobUploadFailure.Busy or BlobUploadFailure.ServiceError;
        Assert.Equal(retried ? ["PUT " + Ipv4 + "?", "PUT " + Ipv4 + "?"] : ["PUT " + Ipv4 + "?"], Requests());
    }

    /// <summary>Moves the clock on by the retry delay until the task ends.</summary>
    private async Task<T> Advancing<T>(Task<T> task)
    {
        for (int i = 0; i < 500 && !task.IsCompleted; i++)
        {
            await Task.Delay(10);
            _time.Advance(BlobPublisher.RetryDelay);
        }
        return await task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_busy_put_is_sent_once_more_after_the_retry_delay_and_its_second_answer_stands()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        int puts = 0;
        _respond = request => request.Method == HttpMethod.Put && ++puts == 1 ? Service(request, HttpStatusCode.ServiceUnavailable) : Default(request);
        var time = new TimerSignallingTimeProvider(Now);
        var publisher = new BlobPublisher(_http, _ipinfo, new CoreOptions(), time, _links, _records, BlobEndpoint.Azure,
                                          Path.Combine(_temp.Path, "default"));

        Task<BlobUploadOutcome> pass = publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        Assert.Equal(BlobPublisher.RetryDelay, await time.TimerDue.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(pass.IsCompleted);
        Assert.Equal(1, _handler.Calls);
        // A fake timer fires inside Advance, so one not yet due has sent nothing when Advance returns
        time.Advance(BlobPublisher.RetryDelay - TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, _handler.Calls);
        time.Advance(TimeSpan.FromMilliseconds(1));

        BlobUploadOutcome outcome = await pass.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((BlobUploadFailure.None, 1), (outcome.Failure, outcome.Uploaded));
        Assert.Equal(["PUT " + Ipv4 + "?", "PUT " + Ipv4 + "?", "GET " + Ipv4], Requests());
        Assert.Equal(TimeSpan.FromSeconds(5), BlobPublisher.RetryDelay);
    }

    /// <summary>A fake clock that gives the due time of the first timer made on it.</summary>
    private sealed class TimerSignallingTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly TaskCompletionSource<TimeSpan> _due = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TimeSpan> TimerDue => _due.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = base.CreateTimer(callback, state, dueTime, period);
            _due.TrySetResult(dueTime);
            return timer;
        }
    }

    public static TheoryData<int, string?, BlobUploadFailure> FeedEnding() => new()
    {
        { 409, null, BlobUploadFailure.BlobLocked },
        { 412, null, BlobUploadFailure.BlobLocked },
        { 400, "Md5Mismatch", BlobUploadFailure.BodyRejected },
        { 413, null, BlobUploadFailure.TooLarge },
    };

    [Theory]
    [MemberData(nameof(FeedEnding))]
    public async Task A_feed_ending_failure_ends_only_its_feed_and_keeps_what_was_uploaded(int status, string? code,
                                                                                          BlobUploadFailure expected)
    {
        Ready();
        Write(Ipv4, Feed("1.1.1.0/24"));
        Write(Ipv6, Feed("2606:4700::/32"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        _respond = request => request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith(Ipv6, StringComparison.Ordinal)
            ? code is null ? Service(request, (HttpStatusCode)status) : Coded(request, (HttpStatusCode)status, code)
            : Default(request);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
        [
            Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24"))), (Ipv6, Hash(Feed("2606:4700::/32")))),
            Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24")))),
        ], CancellationToken.None);

        Assert.Equal((expected, Ipv6, 1), (outcomes["AS13335"].Failure, outcomes["AS13335"].FailedFile, outcomes["AS13335"].Uploaded));
        Assert.Equal((BlobUploadFailure.None, 1), (outcomes["AS15169"].Failure, outcomes["AS15169"].Uploaded));
        Assert.True(TargetNow.Blobs.ContainsKey(Ipv4));
        Assert.False(TargetNow.Blobs.ContainsKey(Ipv6));
        Assert.True(TargetNow.Blobs.ContainsKey("fortigate/AS15169_ipv4.txt"));
    }

    [Fact]
    public async Task A_404_forgets_the_target_and_its_queue()
    {
        string queued = AbuseIpDbFeedWriter.RollingKeys[1];
        Ready([queued], (Ipv4, Hash("a"), Now.AddDays(-2)));
        Write(Ipv6, Feed("2606:4700::/32"));
        _respond = request => request.Method == HttpMethod.Put ? Service(request, HttpStatusCode.NotFound) : Default(request);

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync(
            [new FeedUploadFile(Path.Combine(ExportFolder, "fortigate", "AS13335_ipv6.txt"), Hash(Feed("2606:4700::/32")))],
            CancellationToken.None);

        Assert.Equal(BlobUploadFailure.ContainerNotFound, outcome.Failure);
        Assert.Equal(["PUT " + queued + "?"], Requests());
        Assert.Equal(BlobContainerAccess.Untested, TargetNow.Access);
        Assert.Null(TargetNow.AccessCheckedUtc);
        Assert.Empty(TargetNow.Blobs);
        Assert.Empty(TargetNow.ToEmpty);
    }

    [Fact]
    public async Task An_expired_link_sends_no_request_and_a_link_for_another_container_is_NotTestedPrivate()
    {
        Ready();
        SaveLink(Container + "?sv=2026-04-06&sr=c&sp=cw&se=2026-12-08T08:00:00Z&sig=" + Signature);
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];

        BlobUploadOutcome expired = await Publisher().UploadFilesAsync(files, CancellationToken.None);
        Assert.Equal((BlobUploadFailure.LinkExpired, BlobLinkProblem.Expired), (expired.Failure, expired.LinkProblem));

        SaveLink("https://pmfsentinel.blob.core.windows.net/other?sv=2026-04-06&sr=c&sp=cw&se=2027-06-01T00:00:00Z&sig=" + Signature);
        Assert.Equal(BlobUploadFailure.NotTestedPrivate, (await Publisher().UploadFilesAsync(files, CancellationToken.None)).Failure);

        SaveLink(Container + "?sv=2026-04-06&sr=c&sp=rcw&se=2027-06-01T00:00:00Z&sig=" + Signature);
        BlobUploadOutcome unusable = await Publisher().UploadFilesAsync(files, CancellationToken.None);
        Assert.Equal((BlobUploadFailure.LinkUnusable, BlobLinkProblem.CanRead), (unusable.Failure, unusable.LinkProblem));

        _links.ReadFailure = new IOException("locked");
        Assert.Equal(BlobUploadFailure.LinkUnavailable, (await Publisher().UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(0, _handler.Calls);
    }

    [Theory]
    [InlineData(BlobRecordFailure.StorageError, BlobUploadFailure.RecordSaveFailed)]
    [InlineData(BlobRecordFailure.Newer, BlobUploadFailure.RecordNewer)]
    internal async Task A_record_change_that_fails_ends_the_pass(BlobRecordFailure failure, BlobUploadFailure expected)
    {
        Ready();
        Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        _records.NextFailure = failure;

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
        [
            Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))),
            Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24")))),
        ], CancellationToken.None);

        Assert.Equal((expected, 1), (outcomes["AS13335"].Failure, outcomes["AS13335"].Uploaded));
        Assert.Equal(expected, outcomes["AS15169"].Failure);
        Assert.Equal(2, _handler.Calls);
    }

    [Fact]
    public async Task A_target_gone_while_the_pass_runs_ends_it_NotTestedPrivate_and_changes_nothing()
    {
        Ready();
        Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        _records.BeforeChange = () => _records.Record = _records.Record.Without(Container);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
        [
            Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))),
            Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24")))),
        ], CancellationToken.None);

        Assert.Equal(BlobUploadFailure.NotTestedPrivate, outcomes["AS13335"].Failure);
        Assert.Equal(BlobUploadFailure.NotTestedPrivate, outcomes["AS15169"].Failure);
        Assert.Null(_records.Record.Find(Container));
        Assert.Equal(0, _records.Writes);
    }

    [Theory]
    [InlineData((int)BlobContainerAccess.Public, BlobUploadFailure.ContainerPublic)]
    [InlineData((int)BlobContainerAccess.Untested, BlobUploadFailure.NotTestedPrivate)]
    public async Task A_target_not_tested_private_has_its_queue_emptied_and_then_no_feed_file_is_put(int access,
                                                                                                      BlobUploadFailure expected)
    {
        SaveLink();
        Target((BlobContainerAccess)access, [AbuseIpDbFeedWriter.RollingKeys[1], AbuseIpDbFeedWriter.RollingKeys[2]]);
        string path = Write(Ipv4, Feed("1.1.1.0/24"));

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);

        Assert.Equal(expected, outcome.Failure);
        Assert.Equal(["PUT " + AbuseIpDbFeedWriter.RollingKeys[1] + "?", "PUT " + AbuseIpDbFeedWriter.RollingKeys[2] + "?"], Requests());
        foreach (byte[]? body in _handler.Bodies)
            Assert.All(Encoding.UTF8.GetString(body!).Split('\n')[..^1], line => Assert.StartsWith("#", line, StringComparison.Ordinal));
        Assert.Empty(TargetNow.ToEmpty);
        Assert.Equal(2, TargetNow.Blobs.Count);
        Assert.Equal(1, _records.Changes);
    }

    [Fact]
    public async Task A_full_target_drops_the_blob_uploaded_earliest_ties_by_key_for_a_new_key()
    {
        var blobs = new List<(string Key, string Hash, DateTimeOffset At)>();
        for (int i = 0; i < BlobUploadRecord.MaxBlobsPerTarget; i++)
            blobs.Add(($"fortigate/AS{i + 100}_ipv4.txt", Hash("x"), i < 2 ? Now.AddDays(-3) : Now.AddDays(-1)));
        Ready(null, [.. blobs]);
        string path = Write(Ipv4, Feed("1.1.1.0/24"));

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, 1), (outcome.Failure, outcome.Uploaded));
        Assert.Equal(BlobUploadRecord.MaxBlobsPerTarget, TargetNow.Blobs.Count);
        Assert.True(TargetNow.Blobs.ContainsKey(Ipv4));
        // AS100 and AS101 tie on the earliest time; AS100 sorts first
        Assert.False(TargetNow.Blobs.ContainsKey("fortigate/AS100_ipv4.txt"));
        Assert.True(TargetNow.Blobs.ContainsKey("fortigate/AS101_ipv4.txt"));
    }

    [Fact]
    public async Task A_link_expiring_within_two_weeks_says_so_in_the_outcome()
    {
        Ready();
        SaveLink(Container + "?sv=2026-04-06&sr=c&sp=cw&se=2026-12-15T00:00:00Z&sig=" + Signature);
        string path = Write(Ipv4, Feed("1.1.1.0/24"));

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, true, (DateTimeOffset?)new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero)),
            (outcome.Failure, outcome.LinkExpiresSoon, outcome.LinkExpiresUtc));
    }

    [Fact]
    public async Task An_upload_recorded_in_the_future_is_not_young_so_the_file_is_sent_again()
    {
        string text = Feed("1.1.1.0/24");
        // The clock went back since it was recorded
        Ready(null, (Ipv4, Hash(text), Now.AddMinutes(10)));
        string path = Write(Ipv4, text);

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(text))], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, 1, 0), (outcome.Failure, outcome.Uploaded, outcome.UpToDate));
        Assert.Equal(Now, TargetNow.Blobs[Ipv4].UploadedUtc);
    }

    // ---------- The public-access probe ----------

    [Fact]
    public async Task The_read_without_the_link_follows_each_put_and_the_hash_is_recorded_only_after_it()
    {
        Ready();
        string first = Write(Ipv4, Feed("1.1.1.0/24"));
        string second = Write(Ipv6, Feed("2606:4700::/32"));
        var callsAtChange = new List<int>();
        _records.BeforeChange = () => callsAtChange.Add(_handler.Calls);

        await Publisher().UploadFilesAsync(
            [new FeedUploadFile(first, Hash(Feed("1.1.1.0/24"))), new FeedUploadFile(second, Hash(Feed("2606:4700::/32")))],
            CancellationToken.None);

        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4, "PUT " + Ipv6 + "?", "GET " + Ipv6], Requests());
        Assert.Equal([2, 4], callsAtChange);
        Assert.False(_handler.Headers[1].ContainsKey("Authorization"));
    }

    [Fact]
    public async Task A_readable_blob_marks_the_target_public_empties_the_four_AbuseIPDB_blobs_and_stops_every_feed()
    {
        Ready(null, (AbuseIpDbFeedWriter.RollingKeys[2], Hash("old"), Now));
        Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
        [
            Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))),
            Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24")))),
        ], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.ContainerPublic, 1), (outcomes["AS13335"].Failure, outcomes["AS13335"].Uploaded));
        Assert.Equal((BlobUploadFailure.ContainerPublic, 0), (outcomes["AS15169"].Failure, outcomes["AS15169"].Uploaded));
        Assert.Equal(
            ["PUT " + Ipv4 + "?", "GET " + Ipv4, .. AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal).Select(key => "PUT " + key + "?")],
            Requests());
        foreach (string key in AbuseIpDbFeedWriter.RollingKeys)
        {
            int index = Requests().IndexOf("PUT " + key + "?");
            Assert.True(AbuseIpDbFeedWriter.TryReadRollingKey(key, out FeedType type, out bool ipv6));
            string text = AbuseIpDbFeedWriter.HeaderOnlyText(type, ipv6, Now);
            Assert.Equal(Encoding.UTF8.GetBytes(text), _handler.Bodies[index]);
            Assert.Equal(new BlobUpload(Hash(text), Now), TargetNow.Blobs[key]);
        }
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Empty(TargetNow.ToEmpty);
        Assert.Equal(Hash(Feed("1.1.1.0/24")), TargetNow.Blobs[Ipv4].Sha256);
        // The intent, then what was emptied
        Assert.Equal(2, _records.Changes);
    }

    [Fact]
    public async Task A_readable_answer_whose_record_change_fails_still_empties_and_later_passes_refuse_unread()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        _records.NextFailure = BlobRecordFailure.StorageError;

        BlobUploadOutcome outcome = await publisher.UploadFilesAsync(files, CancellationToken.None);

        Assert.Equal((BlobUploadFailure.ContainerPublic, 1), (outcome.Failure, outcome.Uploaded));
        Assert.Equal(
            ["PUT " + Ipv4 + "?", "GET " + Ipv4, .. AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal).Select(key => "PUT " + key + "?")],
            Requests());
        // The result change carries the verdict the intent couldn't
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Equal(2, _records.Changes);

        _time.Advance(TimeSpan.FromDays(2));
        BlobUploadOutcome later = await publisher.UploadFilesAsync(files, CancellationToken.None);
        Assert.Equal(BlobUploadFailure.ContainerPublic, later.Failure);
        Assert.Equal(6, _handler.Calls);
        Assert.Equal(1, _links.Reads);

        // Only a Test that records its verdict lets the pass go on again
        _respond = Default;
        Assert.Equal(BlobTestState.Private, (await publisher.TestAsync(CancellationToken.None)).State);
        BlobUploadOutcome after = await publisher.UploadFilesAsync(files, CancellationToken.None);
        Assert.Equal((BlobUploadFailure.None, 1), (after.Failure, after.Uploaded));
        Assert.Equal("PUT " + Ipv4 + "?", Requests()[^2]);
    }

    [Fact]
    public async Task A_readable_answer_keeps_a_locked_AbuseIPDB_blob_queued_and_records_the_rest_after_the_intent()
    {
        string locked = AbuseIpDbFeedWriter.RollingKeys[2];
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK)
            : request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith(locked, StringComparison.Ordinal)
                ? Service(request, HttpStatusCode.Conflict)
                : Default(request);

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);

        Assert.Equal(BlobUploadFailure.ContainerPublic, outcome.Failure);
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Equal([locked], TargetNow.ToEmpty);
        Assert.Equal(4, TargetNow.Blobs.Count);
        Assert.False(TargetNow.Blobs.ContainsKey(locked));
        // The intent, then what was emptied
        Assert.Equal(2, _records.Changes);
    }

    [Fact]
    public async Task A_readable_answer_whose_emptying_is_refused_keeps_that_key_and_the_rest_queued()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        string[] order = [.. AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal)];
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK)
            : request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith(order[1], StringComparison.Ordinal)
                ? Service(request, HttpStatusCode.Unauthorized)
                : Default(request);

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);

        Assert.Equal(BlobUploadFailure.ContainerPublic, outcome.Failure);
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4, "PUT " + order[0] + "?", "PUT " + order[1] + "?"], Requests());
        Assert.Equal(order[1..], TargetNow.ToEmpty);
        Assert.True(TargetNow.Blobs.ContainsKey(order[0]));
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
    }

    private static readonly string[] RollingPuts =
        [.. AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal).Select(key => "PUT " + key + "?")];

    private void AssertHeaderOnlyFrom(int first)
    {
        for (int i = first; i < _handler.Bodies.Count; i++)
            Assert.All(Encoding.UTF8.GetString(_handler.Bodies[i]!).Split('\n')[..^1], line => Assert.StartsWith("#", line, StringComparison.Ordinal));
    }

    /// <summary>
    /// A page pass whose blob reads public, stopped at the first emptying put; gives the publisher and the files.
    /// </summary>
    private async Task<(BlobPublisher Publisher, FeedUploadFile[] Files)> StoppedWhileEmptyingAsync()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        _holding.HoldNext(skip: 2);

        Task<BlobUploadOutcome> pass = publisher.UploadFilesAsync(files, CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await publisher.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(BlobUploadFailure.Stopped, (await pass.WaitAsync(TimeSpan.FromSeconds(10))).Failure);
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4], Requests());
        return (publisher, files);
    }

    [Fact]
    public async Task A_stop_during_the_public_emptying_leaves_the_four_queued_and_the_next_pass_empties_them_and_puts_no_feed_file()
    {
        (BlobPublisher publisher, FeedUploadFile[] files) = await StoppedWhileEmptyingAsync();

        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Equal(AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal), TargetNow.ToEmpty.Order(StringComparer.Ordinal));
        Assert.Equal(Hash(Feed("1.1.1.0/24")), TargetNow.Blobs[Ipv4].Sha256);

        _respond = Default;
        BlobUploadOutcome next = await publisher.UploadFilesAsync(files, CancellationToken.None);

        Assert.Equal(BlobUploadFailure.ContainerPublic, next.Failure);
        Assert.Equal(RollingPuts, Requests().Skip(2));
        AssertHeaderOnlyFrom(2);
        Assert.Equal(2, _links.Reads);
        Assert.Empty(TargetNow.ToEmpty);

        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(6, _handler.Calls);
        Assert.Equal(2, _links.Reads);
    }

    [Fact]
    public async Task A_stop_during_the_public_emptying_whose_intent_was_not_recorded_still_lets_the_next_pass_empty_the_four()
    {
        Ready();
        _records.NextFailure = BlobRecordFailure.StorageError;
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        _holding.HoldNext(skip: 2);

        Task<BlobUploadOutcome> pass = publisher.UploadFilesAsync(files, CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await publisher.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
        Assert.Empty(TargetNow.ToEmpty);

        _respond = Default;
        BlobUploadOutcome next = await publisher.UploadFilesAsync(files, CancellationToken.None);

        Assert.Equal(BlobUploadFailure.ContainerPublic, next.Failure);
        Assert.Equal(RollingPuts, Requests().Skip(2));
        AssertHeaderOnlyFrom(2);
        Assert.Equal(4, TargetNow.Blobs.Count(blob => AbuseIpDbFeedWriter.TryReadRollingKey(blob.Key, out _, out _)));
        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(6, _handler.Calls);
        Assert.Equal(2, _links.Reads);
    }

    [Fact]
    public async Task A_full_public_emptying_whose_record_changes_all_fail_refuses_later_passes_without_a_link_read()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        _records.BeforeChange = () => _records.NextFailure = BlobRecordFailure.StorageError;

        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4, .. RollingPuts], Requests());
        Assert.Equal(2, _records.Changes);
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);

        _respond = Default;
        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(6, _handler.Calls);
        Assert.Equal(1, _links.Reads);
    }

    [Fact]
    public async Task Test_of_a_readable_container_stopped_during_the_emptying_records_the_four_queued()
    {
        Ready();
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        _holding.HoldNext(skip: 4);

        Task<BlobTestResult> test = publisher.TestAsync(CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await publisher.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        BlobTestResult result = await test.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((BlobTestState.Failed, BlobUploadFailure.Stopped), (result.State, result.Failure));
        Assert.Equal(4, _handler.Calls);
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Equal(AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal), TargetNow.ToEmpty.Order(StringComparer.Ordinal));
    }

    private static bool IsPutOf(HttpRequestMessage request, string key) =>
        request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith(key, StringComparison.Ordinal);

    [Fact]
    public async Task A_key_left_locked_by_a_public_emptying_is_the_only_one_a_later_pass_empties_once_the_container_is_private()
    {
        string locked = AbuseIpDbFeedWriter.RollingKeys[3];
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK)
            : IsPutOf(request, locked) ? Service(request, HttpStatusCode.Conflict)
            : Default(request);
        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);

        _respond = request => IsPutOf(request, locked) ? Service(request, HttpStatusCode.Conflict) : Default(request);
        Assert.Equal(BlobTestState.Private, (await publisher.TestAsync(CancellationToken.None)).State);
        (SavedFeed rolling, _, _) = RollingFeed();
        string key2 = AbuseIpDbFeedWriter.RollingKeys[2];
        string text2 = "# PoorMansFeed - ModSecurity IP list\n9.9.9.9\n";
        Write(key2, text2);
        SavedFeed third = Live(AbuseIpDbFeedWriter.FileStem + "2", (key2, Hash(text2)));
        IReadOnlyDictionary<string, BlobUploadOutcome> live = await publisher.UploadSavedFeedsAsync([rolling, third], CancellationToken.None);
        Assert.All(live.Values, outcome => Assert.Equal(BlobUploadFailure.None, outcome.Failure));

        int from = _handler.Calls;
        _time.Advance(TimeSpan.FromDays(2));
        BlobUploadOutcome page = await publisher.UploadFilesAsync(files, CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, 1), (page.Failure, page.Uploaded));
        Assert.Equal(["PUT " + locked + "?", "PUT " + Ipv4 + "?", "GET " + Ipv4], Requests().Skip(from));
    }

    // The header-only put stays locked while the live put lands, so only the live put probed private can free the key
    [Fact]
    public async Task A_live_put_probed_private_takes_its_locked_rolling_key_off_the_queue_and_the_hold()
    {
        string locked = AbuseIpDbFeedWriter.RollingKeys[0];
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK)
            : IsPutOf(request, locked) ? Service(request, HttpStatusCode.Conflict)
            : Default(request);
        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);

        _respond = request => IsPutOf(request, locked) ? Service(request, HttpStatusCode.Conflict) : Default(request);
        Assert.Equal(BlobTestState.Private, (await publisher.TestAsync(CancellationToken.None)).State);
        Assert.Contains(locked, TargetNow.ToEmpty);

        (SavedFeed rolling, _, _) = RollingFeed();
        _respond = request => IsPutOf(request, locked)
                              && !request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("8.8.8.8", StringComparison.Ordinal)
            ? Service(request, HttpStatusCode.Conflict)
            : Default(request);
        int rollingFrom = _handler.Calls;
        BlobUploadOutcome live = Assert.Single(await publisher.UploadSavedFeedsAsync([rolling], CancellationToken.None)).Value;
        Assert.Equal(BlobUploadFailure.None, live.Failure);
        Assert.Equal(2, Requests().Skip(rollingFrom).Count(request => request == "PUT " + locked + "?"));
        Assert.DoesNotContain(locked, TargetNow.ToEmpty);

        _respond = Default;
        int from = _handler.Calls;
        _time.Advance(TimeSpan.FromDays(2));
        BlobUploadOutcome page = await publisher.UploadFilesAsync(files, CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, 1), (page.Failure, page.Uploaded));
        Assert.DoesNotContain("PUT " + locked + "?", Requests().Skip(from));
    }

    [Fact]
    public async Task A_key_emptied_whose_record_change_failed_is_not_emptied_again_and_a_key_not_emptied_is()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        string[] order = [.. AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal)];
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK)
            : IsPutOf(request, order[1]) ? Service(request, HttpStatusCode.Unauthorized)
            : Default(request);
        _records.BeforeChange = () => _records.NextFailure = BlobRecordFailure.StorageError;
        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4, "PUT " + order[0] + "?", "PUT " + order[1] + "?"], Requests());

        _records.BeforeChange = null;
        _respond = Default;
        BlobUploadOutcome next = await publisher.UploadFilesAsync(files, CancellationToken.None);

        Assert.Equal(BlobUploadFailure.ContainerPublic, next.Failure);
        Assert.Equal(order[1..].Select(key => "PUT " + key + "?"), Requests().Skip(4));
    }

    [Fact]
    public async Task A_public_result_change_that_lands_after_a_failed_intent_keeps_the_verdict_and_only_the_keys_not_emptied()
    {
        string locked = AbuseIpDbFeedWriter.RollingKeys[2];
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK)
            : IsPutOf(request, locked) ? Service(request, HttpStatusCode.Conflict)
            : Default(request);
        _records.NextFailure = BlobRecordFailure.StorageError;

        Assert.Equal(BlobUploadFailure.ContainerPublic, (await Publisher().UploadFilesAsync(files, CancellationToken.None)).Failure);

        Assert.Equal(2, _records.Changes);
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Equal(Hash(Feed("1.1.1.0/24")), TargetNow.Blobs[Ipv4].Sha256);
        Assert.Equal([locked], TargetNow.ToEmpty);

        _respond = Default;
        int from = _handler.Calls;
        Assert.Equal(BlobUploadFailure.ContainerPublic, (await Publisher().UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(["PUT " + locked + "?"], Requests().Skip(from));
        Assert.Empty(TargetNow.ToEmpty);
    }

    // The probe's answer fails the intent change, so only the result change can make the missing target
    [Fact]
    public async Task A_public_result_change_after_a_failed_intent_makes_a_missing_target_with_the_keys_not_emptied()
    {
        string locked = AbuseIpDbFeedWriter.RollingKeys[1];
        SaveLink();
        _records.Record = BlobUploadRecord.Empty.WithCurrent(Identity());
        _respond = request =>
        {
            if (!IsAnonymous(request))
                return IsPutOf(request, locked) ? Service(request, HttpStatusCode.Conflict) : Default(request);
            _records.NextFailure = BlobRecordFailure.StorageError;
            return Service(request, HttpStatusCode.OK);
        };

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Public, BlobUploadFailure.None), (result.State, result.Failure));
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Equal([locked], TargetNow.ToEmpty);
        Assert.Equal(3, TargetNow.Blobs.Count);
        Assert.DoesNotContain(locked, TargetNow.Blobs.Keys);
    }

    [Fact]
    public async Task A_Test_whose_forget_fails_is_RecordSaveFailed_before_any_request_and_keeps_the_untested_hold()
    {
        Ready(null, (Ipv4, Hash(Feed("1.1.1.0/24")), Now));
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        BlobPublisher publisher = Publisher();
        FailChange(2);
        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(LinkText)).Outcome);

        _records.BeforeChange = null;
        _records.NextFailure = BlobRecordFailure.StorageError;
        BlobTestResult test = await publisher.TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Failed, BlobUploadFailure.RecordSaveFailed), (test.State, test.Failure));
        Assert.Equal(0, _handler.Calls);
        int reads = _links.Reads;
        BlobUploadOutcome refused = await publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        Assert.Equal(BlobUploadFailure.NotTestedPrivate, refused.Failure);
        Assert.Equal((0, reads), (_handler.Calls, _links.Reads));
    }

    [Fact]
    public async Task HasQueueElsewhere_is_true_for_another_container_whose_intent_failed_and_whose_emptying_was_stopped()
    {
        Ready();
        _records.NextFailure = BlobRecordFailure.StorageError;
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        _holding.HoldNext(skip: 2);
        Task<BlobUploadOutcome> pass = publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await publisher.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(TargetNow.ToEmpty);

        const string OtherLink = "https://other.blob.core.windows.net/feeds?sv=2026-04-06&sr=c&sp=cw&se=2027-06-01T00:00:00Z&sig=" + Signature;
        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(OtherLink)).Outcome);
        int reads = _links.Reads;

        Assert.True(publisher.HasQueueElsewhere);
        Assert.Equal(reads, _links.Reads);
    }

    [Fact]
    public async Task A_public_result_change_that_fails_after_the_intent_landed_has_the_next_pass_empty_the_four_from_the_record()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        _records.BeforeChange = () =>
        {
            if (_records.Changes == 1)
                _records.NextFailure = BlobRecordFailure.StorageError;
        };
        Assert.Equal(BlobUploadFailure.ContainerPublic, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        Assert.Equal(AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal), TargetNow.ToEmpty.Order(StringComparer.Ordinal));

        _records.BeforeChange = null;
        _respond = Default;
        BlobUploadOutcome next = await publisher.UploadFilesAsync(files, CancellationToken.None);

        Assert.Equal(BlobUploadFailure.ContainerPublic, next.Failure);
        Assert.Equal(RollingPuts, Requests().Skip(6));
        AssertHeaderOnlyFrom(6);
        Assert.Equal(2, _links.Reads);
        Assert.Empty(TargetNow.ToEmpty);
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
    }

    // ---------- AbuseIPDB data waits for the pass's own check ----------

    private const string TestPut = "PUT " + BlobPublisher.TestBlobPath + "?";
    private const string TestGet = "GET " + BlobPublisher.TestBlobPath;
    private static readonly string Rolling4 = AbuseIpDbFeedWriter.RollingKeys[0];
    private static readonly string Rolling6 = AbuseIpDbFeedWriter.RollingKeys[1];

    private (SavedFeed Feed, string Text4, string Text6) RollingFeed(int first = 0)
    {
        string text4 = "# PoorMansFeed - Fortigate Threat Feed\n8.8.8.8\n";
        string text6 = "# PoorMansFeed - Fortigate Threat Feed\n2001:4860::8888\n";
        string key4 = AbuseIpDbFeedWriter.RollingKeys[first];
        string key6 = AbuseIpDbFeedWriter.RollingKeys[first + 1];
        Write(key4, text4);
        Write(key6, text6);
        return (Live(AbuseIpDbFeedWriter.FileStem + first, (key4, Hash(text4)), (key6, Hash(text6))), text4, text6);
    }

    [Fact]
    public async Task The_AbuseIPDB_feed_is_sent_only_after_the_test_blob_is_put_and_read_without_the_link()
    {
        Ready();
        (SavedFeed rolling, string text4, _) = RollingFeed();

        BlobUploadOutcome outcome = (await Publisher().UploadSavedFeedsAsync([rolling], CancellationToken.None))[rolling.Key];

        Assert.Equal((BlobUploadFailure.None, 2, false), (outcome.Failure, outcome.Uploaded, outcome.ProbeUnknown));
        Assert.Equal([TestPut, TestGet, "PUT " + Rolling4 + "?", "GET " + Rolling4, "PUT " + Rolling6 + "?", "GET " + Rolling6],
            Requests());
        Assert.Equal(Encoding.UTF8.GetBytes(text4), _handler.Bodies[2]);
        Assert.False(TargetNow.Blobs.ContainsKey(BlobPublisher.TestBlobPath));
    }

    [Fact]
    public async Task The_test_blob_is_put_once_per_pass_and_only_for_a_feed_with_an_AbuseIPDB_key_to_send()
    {
        Ready();
        Write(Ipv4, Feed("1.1.1.0/24"));
        (SavedFeed fortigate, _, _) = RollingFeed(0);
        (SavedFeed modsecurity, _, _) = RollingFeed(2);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
            [Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))), fortigate, modsecurity], CancellationToken.None);

        Assert.All(outcomes.Values, outcome => Assert.Equal(BlobUploadFailure.None, outcome.Failure));
        Assert.Equal(1, Requests().Count(request => request == TestPut));
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4, TestPut, TestGet], Requests().Take(4));
        Assert.Equal(12, Requests().Count);
    }

    [Fact]
    public async Task A_readable_test_blob_puts_no_AbuseIPDB_entry_empties_the_four_and_ends_the_pass_public()
    {
        Ready();
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        (SavedFeed rolling, _, _) = RollingFeed();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
            [rolling, Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24"))))], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.ContainerPublic, 0), (outcomes[rolling.Key].Failure, outcomes[rolling.Key].Uploaded));
        Assert.Equal(BlobUploadFailure.ContainerPublic, outcomes["AS15169"].Failure);
        Assert.Equal([TestPut, TestGet, .. AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal).Select(key => "PUT " + key + "?")],
            Requests());
        for (int i = 2; i < 6; i++)
        {
            string body = Encoding.UTF8.GetString(_handler.Bodies[i]!);
            Assert.All(body.Split('\n')[..^1], line => Assert.StartsWith("#", line, StringComparison.Ordinal));
        }
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Empty(TargetNow.ToEmpty);
    }

    [Fact]
    public async Task An_unknown_test_blob_read_gives_the_AbuseIPDB_feed_AccessUnknown_and_the_pass_goes_on()
    {
        Ready();
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        (SavedFeed rolling, _, _) = RollingFeed();
        (SavedFeed second, _, _) = RollingFeed(2);
        _respond = request => IsAnonymous(request) && request.RequestUri!.AbsolutePath.EndsWith(BlobPublisher.TestBlobPath, StringComparison.Ordinal)
            ? Service(request, HttpStatusCode.InternalServerError)
            : Default(request);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
            [rolling, Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24")))), second], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.AccessUnknown, true, 0),
            (outcomes[rolling.Key].Failure, outcomes[rolling.Key].ProbeUnknown, outcomes[rolling.Key].Uploaded));
        Assert.Equal((BlobUploadFailure.None, 1), (outcomes["AS15169"].Failure, outcomes["AS15169"].Uploaded));
        Assert.Equal((BlobUploadFailure.AccessUnknown, true), (outcomes[second.Key].Failure, outcomes[second.Key].ProbeUnknown));
        Assert.Equal([TestPut, TestGet, "PUT fortigate/AS15169_ipv4.txt?", "GET fortigate/AS15169_ipv4.txt"], Requests());
    }

    [Fact]
    public async Task An_unknown_read_after_an_earlier_feeds_upload_refuses_a_later_AbuseIPDB_feed()
    {
        Ready();
        Write(Ipv4, Feed("1.1.1.0/24"));
        (SavedFeed rolling, _, _) = RollingFeed();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.InternalServerError) : Default(request);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
            [Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))), rolling], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, true), (outcomes["AS13335"].Failure, outcomes["AS13335"].ProbeUnknown));
        Assert.Equal((BlobUploadFailure.AccessUnknown, true), (outcomes[rolling.Key].Failure, outcomes[rolling.Key].ProbeUnknown));
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4], Requests());
    }

    [Fact]
    public async Task A_refused_test_blob_put_names_the_test_blob_as_the_failed_file()
    {
        Ready();
        (SavedFeed rolling, _, _) = RollingFeed();
        _respond = request => request.Method == HttpMethod.Put
                              && request.RequestUri!.AbsolutePath.EndsWith(BlobPublisher.TestBlobPath, StringComparison.Ordinal)
            ? Service(request, HttpStatusCode.Conflict)
            : Default(request);

        BlobUploadOutcome outcome = (await Publisher().UploadSavedFeedsAsync([rolling], CancellationToken.None))[rolling.Key];

        Assert.Equal((BlobUploadFailure.BlobLocked, "poormansfeed-test.txt", 0),
            (outcome.Failure, outcome.FailedFile, outcome.Uploaded));
        Assert.Equal([TestPut], Requests());
    }

    [Fact]
    public async Task An_unknown_read_of_the_first_AbuseIPDB_blob_stops_the_rest_of_its_feed()
    {
        Ready();
        (SavedFeed rolling, _, _) = RollingFeed();
        _respond = request => IsAnonymous(request) && request.RequestUri!.AbsolutePath.EndsWith(Rolling4, StringComparison.Ordinal)
            ? Service(request, HttpStatusCode.InternalServerError)
            : Default(request);

        BlobUploadOutcome outcome = (await Publisher().UploadSavedFeedsAsync([rolling], CancellationToken.None))[rolling.Key];

        Assert.Equal((BlobUploadFailure.AccessUnknown, 1, true, (string?)null),
            (outcome.Failure, outcome.Uploaded, outcome.ProbeUnknown, outcome.FailedFile));
        Assert.Equal([TestPut, TestGet, "PUT " + Rolling4 + "?", "GET " + Rolling4], Requests());
    }

    // ---------- AbuseIPDB blobs left readable ----------

    private Func<HttpRequestMessage, HttpResponseMessage> PublicWithPutAnswer(string key,
                                                                             Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK)
            : request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith(key, StringComparison.Ordinal)
                ? answer(request)
                : Default(request);

    [Fact]
    public async Task Test_of_a_public_container_whose_AbuseIPDB_blob_is_leased_says_the_AbuseIPDB_feeds_are_left()
    {
        string locked = AbuseIpDbFeedWriter.RollingKeys[2];
        Ready();
        _respond = PublicWithPutAnswer(locked, request => Coded(request, HttpStatusCode.Conflict, "LeaseIdMissing"));

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Public, true), (result.State, result.AbuseFeedsLeft));
        Assert.Equal([locked], TargetNow.ToEmpty);
    }

    [Fact]
    public async Task Test_of_a_public_container_whose_emptying_cannot_reach_the_service_says_the_AbuseIPDB_feeds_are_left()
    {
        string[] order = [.. AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal)];
        Ready();
        _respond = PublicWithPutAnswer(order[1], _ => throw new HttpRequestException("no route"));

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Public, true), (result.State, result.AbuseFeedsLeft));
        Assert.Equal(order[1..], TargetNow.ToEmpty);
    }

    [Fact]
    public async Task Test_of_a_public_container_that_empties_all_four_leaves_no_AbuseIPDB_feed()
    {
        Ready();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Public, false), (result.State, result.AbuseFeedsLeft));
        Assert.Empty(TargetNow.ToEmpty);
    }

    [Fact]
    public async Task Test_of_a_private_container_with_a_leased_key_still_queued_leaves_no_AbuseIPDB_feed_readable()
    {
        string locked = AbuseIpDbFeedWriter.RollingKeys[0];
        Ready([locked]);
        _respond = request => request.Method == HttpMethod.Put
                              && request.RequestUri!.AbsolutePath.EndsWith(locked, StringComparison.Ordinal)
            ? Coded(request, HttpStatusCode.Conflict, "LeaseIdMissing")
            : Default(request);

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Private, false), (result.State, result.AbuseFeedsLeft));
        Assert.Equal([locked], TargetNow.ToEmpty);
    }

    [Fact]
    public async Task A_pass_ended_public_with_a_key_left_queued_says_so_on_every_attempted_outcome()
    {
        string locked = AbuseIpDbFeedWriter.RollingKeys[2];
        Ready();
        Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        _respond = PublicWithPutAnswer(locked, request => Coded(request, HttpStatusCode.Conflict, "LeaseIdMissing"));

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
            [Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))),
             Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24"))))], CancellationToken.None);

        Assert.All(outcomes.Values, outcome =>
            Assert.Equal((BlobUploadFailure.ContainerPublic, true), (outcome.Failure, outcome.AbuseFeedsLeft)));
        Assert.Equal([locked], TargetNow.ToEmpty);
    }

    private string HeaderOnlyRolling(string key)
    {
        Assert.True(AbuseIpDbFeedWriter.TryReadRollingKey(key, out FeedType type, out bool ipv6));
        return Write(key, AbuseIpDbFeedWriter.HeaderOnlyText(type, ipv6, Now));
    }

    [Fact]
    public async Task An_unknown_test_blob_read_holds_back_only_the_live_AbuseIPDB_file_and_sends_the_header_only_one()
    {
        Ready();
        string live = Write(Rolling4, "# PoorMansFeed - Fortigate Threat Feed\n8.8.8.8\n");
        string empty = HeaderOnlyRolling(Rolling6);
        _respond = request => IsAnonymous(request) && request.RequestUri!.AbsolutePath.EndsWith(BlobPublisher.TestBlobPath, StringComparison.Ordinal)
            ? Service(request, HttpStatusCode.InternalServerError)
            : Default(request);

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync(
            [new FeedUploadFile(live, Hash(File.ReadAllText(live))), new FeedUploadFile(empty, Hash(File.ReadAllText(empty)))],
            CancellationToken.None);

        Assert.Equal((BlobUploadFailure.AccessUnknown, true, 1), (outcome.Failure, outcome.ProbeUnknown, outcome.Uploaded));
        Assert.Equal([TestPut, TestGet, "PUT " + Rolling6 + "?", "GET " + Rolling6], Requests());
    }

    [Fact]
    public async Task After_an_unknown_read_in_the_feed_a_later_header_only_AbuseIPDB_file_goes_and_a_live_one_is_held()
    {
        Ready();
        string asn = Write(Ipv4, Feed("1.1.1.0/24"));
        string live = Write(Rolling4, "# PoorMansFeed - Fortigate Threat Feed\n8.8.8.8\n");
        string empty = HeaderOnlyRolling(Rolling6);
        _respond = request => IsAnonymous(request) && request.RequestUri!.AbsolutePath.EndsWith(Ipv4, StringComparison.Ordinal)
            ? Service(request, HttpStatusCode.InternalServerError)
            : Default(request);

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync(
            [new FeedUploadFile(asn, Hash(Feed("1.1.1.0/24"))), new FeedUploadFile(live, Hash(File.ReadAllText(live))),
             new FeedUploadFile(empty, Hash(File.ReadAllText(empty)))],
            CancellationToken.None);

        Assert.Equal((BlobUploadFailure.AccessUnknown, true, 2), (outcome.Failure, outcome.ProbeUnknown, outcome.Uploaded));
        Assert.Equal([TestPut, TestGet, "PUT " + Ipv4 + "?", "GET " + Ipv4, "PUT " + Rolling6 + "?", "GET " + Rolling6],
            Requests());
    }

    /// <summary>A retired AbuseIPDB feed's four header-only files, as a retire leaves them.</summary>
    private SavedFeed RetiredRolling()
    {
        foreach (string key in AbuseIpDbFeedWriter.RollingKeys)
        {
            Assert.True(AbuseIpDbFeedWriter.TryReadRollingKey(key, out FeedType type, out bool ipv6));
            var header = new AbuseFeedHeader(null, Now, null, null);
            string text = FeedTypes.FirstLine(type) + FeedText.LineEnd
                          + AbuseFeedBody.Of(new AbuseFeedFamily(ipv6, [], 0, 0), header).Text;
            Assert.Contains(RetiredFeedWriter.RetiredLine, text, StringComparison.Ordinal);
            Write(key, text);
        }
        return new SavedFeed(AbuseIpDbFeedWriter.FileStem, FeedKind.AbuseIpDbRolling, Pick, Now, null, true);
    }

    [Fact]
    public async Task A_retired_AbuseIPDB_feeds_header_only_files_need_no_test_blob_and_go_while_access_is_uncertain()
    {
        Ready();
        SavedFeed retired = RetiredRolling();
        _respond = request => IsAnonymous(request) && request.RequestUri!.AbsolutePath.EndsWith(BlobPublisher.TestBlobPath, StringComparison.Ordinal)
            ? Service(request, HttpStatusCode.InternalServerError)
            : Default(request);

        BlobUploadOutcome alone = (await Publisher().UploadSavedFeedsAsync([retired], CancellationToken.None))[retired.Key];

        Assert.Equal((BlobUploadFailure.None, 4, false), (alone.Failure, alone.Uploaded, alone.ProbeUnknown));
        Assert.DoesNotContain(TestPut, Requests());

        // An earlier feed's unknown read leaves the access uncertain; header-only files still go
        _time.Advance(TimeSpan.FromDays(2));
        int before = _handler.Calls;
        Write(Ipv4, Feed("1.1.1.0/24"));
        _respond = request => IsAnonymous(request) && request.RequestUri!.AbsolutePath.EndsWith(Ipv4, StringComparison.Ordinal)
            ? Service(request, HttpStatusCode.InternalServerError)
            : Default(request);

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await Publisher().UploadSavedFeedsAsync(
            [Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))), retired], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, true), (outcomes["AS13335"].Failure, outcomes["AS13335"].ProbeUnknown));
        Assert.Equal((BlobUploadFailure.None, 4, false),
            (outcomes[retired.Key].Failure, outcomes[retired.Key].Uploaded, outcomes[retired.Key].ProbeUnknown));
        Assert.DoesNotContain(TestPut, Requests().Skip(before));
    }

    [Fact]
    public async Task A_queued_key_that_is_locked_stays_queued_and_is_tried_again_by_the_next_pass_and_by_Test()
    {
        string locked = AbuseIpDbFeedWriter.RollingKeys[0];
        string other = AbuseIpDbFeedWriter.RollingKeys[3];
        Ready([locked, other]);
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        _respond = request => request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith(locked, StringComparison.Ordinal)
            ? Service(request, HttpStatusCode.Conflict)
            : Default(request);

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, 1), (outcome.Failure, outcome.Uploaded));
        Assert.Equal(["PUT " + locked + "?", "PUT " + other + "?", "PUT " + Ipv4 + "?", "GET " + Ipv4], Requests());
        Assert.Equal([locked], TargetNow.ToEmpty);
        Assert.True(TargetNow.Blobs.ContainsKey(other));

        await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        Assert.Equal(2, Requests().Count(request => request == "PUT " + locked + "?"));

        await Publisher().TestAsync(CancellationToken.None);
        Assert.Equal(3, Requests().Count(request => request == "PUT " + locked + "?"));
        Assert.Equal([locked], TargetNow.ToEmpty);
    }

    [Fact]
    public async Task An_unknown_probe_sets_ProbeUnknown_and_records_no_hash()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.InternalServerError) : Default(request);

        BlobUploadOutcome outcome = await Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, 1, true), (outcome.Failure, outcome.Uploaded, outcome.ProbeUnknown));
        Assert.Empty(TargetNow.Blobs);
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
    }

    [Fact]
    public async Task A_cancel_between_the_put_and_the_read_throws_and_leaves_the_hash_unrecorded()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        using var cancel = new CancellationTokenSource();
        _respond = request =>
        {
            if (request.Method == HttpMethod.Put)
                cancel.Cancel();
            return Default(request);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Publisher().UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], cancel.Token));

        Assert.Equal(["PUT " + Ipv4 + "?"], Requests());
        Assert.Empty(TargetNow.Blobs);
        Assert.False(Publisher().IsBusy);
    }

    // ---------- Test ----------

    [Fact]
    public async Task Test_empties_the_queue_first_puts_the_test_blob_twice_and_reads_it_with_and_without_the_link()
    {
        string queued = AbuseIpDbFeedWriter.RollingKeys[1];
        SaveLink();
        Target(BlobContainerAccess.Untested, [queued]);
        _time.Advance(TimeSpan.FromMinutes(5));
        _respond = request => request.Method == HttpMethod.Get && !IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal(new BlobTestResult(BlobTestState.Private, BlobUploadFailure.None,
            new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero), false, false, true, BlobLinkProblem.None), result);
        Assert.Equal(
        [
            "PUT " + queued + "?", "PUT " + BlobPublisher.TestBlobPath + "?", "PUT " + BlobPublisher.TestBlobPath + "?",
            "GET " + BlobPublisher.TestBlobPath + "?", "GET " + BlobPublisher.TestBlobPath,
        ], Requests());
        Assert.Equal(Encoding.UTF8.GetBytes("# PoorMansFeed Blob Storage test: safe to delete\n"), _handler.Bodies[1]);
        Assert.Equal((BlobContainerAccess.Private, (DateTimeOffset?)Now.AddMinutes(5)), (TargetNow.Access, TargetNow.AccessCheckedUtc));
        Assert.Empty(TargetNow.ToEmpty);
        Assert.DoesNotContain(_handler.Methods, method => method == HttpMethod.Delete);
    }

    [Fact]
    public async Task Test_of_a_readable_container_gives_Public_and_queues_and_empties_the_AbuseIPDB_blobs()
    {
        Ready();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Public, BlobUploadFailure.None, false), (result.State, result.Failure, result.UploadLinkCanRead));
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Empty(TargetNow.ToEmpty);
        Assert.Equal(AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal).Select(key => "PUT " + key + "?"),
            Requests().Skip(4));
        Assert.Equal(4, TargetNow.Blobs.Count);
    }

    [Fact]
    public async Task Test_of_a_readable_container_whose_record_changes_fail_is_Public_with_RecordSaveFailed_and_still_empties()
    {
        Ready();
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        _records.BeforeChange = () => _records.NextFailure = BlobRecordFailure.StorageError;

        BlobTestResult result = await publisher.TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Public, BlobUploadFailure.RecordSaveFailed), (result.State, result.Failure));
        Assert.Equal(AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal).Select(key => "PUT " + key + "?"),
            Requests().Skip(4));
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);

        // Held public in memory, so a pass refuses before it reads the link
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        BlobUploadOutcome pass = await publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        Assert.Equal(BlobUploadFailure.ContainerPublic, pass.Failure);
        Assert.Equal(8, _handler.Calls);
        Assert.Equal(1, _links.Reads);
    }

    [Fact]
    public async Task Test_with_an_unknown_answer_changes_nothing()
    {
        Ready();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.ServiceUnavailable) : Default(request);
        BlobUploadRecord before = _records.Record;

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal(BlobTestState.Unknown, result.State);
        Assert.Same(before, _records.Record);
    }

    [Theory]
    [InlineData("UnauthorizedBlobOverwrite", BlobUploadFailure.MissingRights)]
    [InlineData("AuthenticationFailed", BlobUploadFailure.Refused)]
    public async Task Test_whose_overwrite_is_refused_is_Failed_with_the_mapped_failure(string code, BlobUploadFailure expected)
    {
        Ready();
        _respond = request => request.Method == HttpMethod.Put && _handler.Calls == 2
            ? Coded(request, HttpStatusCode.Forbidden, code)
            : Default(request);

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Failed, expected), (result.State, result.Failure));
        Assert.Equal(2, _handler.Calls);
    }

    [Fact]
    public async Task Test_of_a_missing_container_is_Failed_and_forgets_its_target()
    {
        Ready(null, (Ipv4, Hash("a"), Now));
        _respond = request => Service(request, HttpStatusCode.NotFound);

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Failed, BlobUploadFailure.ContainerNotFound), (result.State, result.Failure));
        Assert.Empty(TargetNow.Blobs);
        Assert.Equal(BlobContainerAccess.Untested, TargetNow.Access);
    }

    private void EightOtherQueuedTargets()
    {
        SaveLink();
        BlobUploadRecord record = BlobUploadRecord.Empty.WithCurrent(Identity());
        for (int i = 0; i < BlobUploadRecord.MaxTargets; i++)
            record = record.With(new BlobTarget($"https://other{i}.blob.core.windows.net/feeds", BlobContainerAccess.Public,
                                                Now, Now.AddHours(-i), Blobs((Ipv4, Hash("a"), Now)), [Rolling4]));
        _records.Record = record;
    }

    [Fact]
    public async Task Test_of_a_ninth_container_found_private_is_recorded_private_while_eight_others_hold_queues()
    {
        EightOtherQueuedTargets();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        BlobPublisher publisher = Publisher();

        BlobTestResult result = await publisher.TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Private, false), (result.State, result.AbuseFeedsLeft));
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
        Assert.Equal(BlobUploadRecord.MaxTargets + 1, _records.Record.Targets.Count);
        BlobUploadOutcome outcome = await publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))],
                                                                     CancellationToken.None);
        Assert.Equal((BlobUploadFailure.None, 1), (outcome.Failure, outcome.Uploaded));
    }

    [Fact]
    public async Task Test_of_a_ninth_container_found_public_empties_its_AbuseIPDB_blobs_while_eight_others_hold_queues()
    {
        EightOtherQueuedTargets();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Public, false), (result.State, result.AbuseFeedsLeft));
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
        Assert.Empty(TargetNow.ToEmpty);
        Assert.Equal(RollingPuts, Requests().Where(request => request.Contains("AbuseIPDB", StringComparison.Ordinal)));
        Assert.All(AbuseIpDbFeedWriter.RollingKeys, key => Assert.True(TargetNow.Blobs.ContainsKey(key)));
        for (int i = 0; i < _handler.Bodies.Count; i++)
        {
            if (Requests()[i].Contains("AbuseIPDB", StringComparison.Ordinal))
                Assert.All(Encoding.UTF8.GetString(_handler.Bodies[i]!).Split('\n')[..^1],
                           line => Assert.StartsWith("#", line, StringComparison.Ordinal));
        }
    }

    /// <summary>A Test that finds the container public while its emptying can't reach the service.</summary>
    private async Task<BlobPublisher> PublicWithEveryAbuseFeedLeftAsync()
    {
        Ready();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK)
            : request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("AbuseIPDB", StringComparison.Ordinal)
                ? throw new HttpRequestException("no route")
                : Default(request);
        BlobPublisher publisher = Publisher();
        BlobTestResult first = await publisher.TestAsync(CancellationToken.None);
        Assert.Equal((BlobTestState.Public, true), (first.State, first.AbuseFeedsLeft));
        Assert.Equal(AbuseIpDbFeedWriter.RollingKeys.Count, TargetNow.ToEmpty.Count);
        return publisher;
    }

    [Fact]
    public async Task Test_of_a_missing_container_drops_its_queue_and_leaves_no_AbuseIPDB_feed()
    {
        BlobPublisher publisher = await PublicWithEveryAbuseFeedLeftAsync();
        _respond = request => Service(request, HttpStatusCode.NotFound);

        BlobTestResult result = await publisher.TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Failed, BlobUploadFailure.ContainerNotFound, false),
                     (result.State, result.Failure, result.AbuseFeedsLeft));
        Assert.Empty(TargetNow.ToEmpty);
        // Not current any more, so a queue held in memory alone would count as elsewhere
        _records.Record = _records.Record.WithCurrent(null);
        Assert.False(publisher.HasQueueElsewhere);
    }

    [Fact]
    public async Task A_pass_to_a_missing_container_drops_its_queue_and_leaves_no_AbuseIPDB_feed()
    {
        BlobPublisher publisher = await PublicWithEveryAbuseFeedLeftAsync();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        _respond = request => Service(request, HttpStatusCode.NotFound);

        BlobUploadOutcome outcome = await publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))],
                                                                     CancellationToken.None);

        Assert.Equal((BlobUploadFailure.ContainerNotFound, false), (outcome.Failure, outcome.AbuseFeedsLeft));
        Assert.Empty(TargetNow.ToEmpty);
        _records.Record = _records.Record.WithCurrent(null);
        Assert.False(publisher.HasQueueElsewhere);
    }

    // The first AbuseIPDB blob is emptied, then the container answers as gone
    private Func<HttpRequestMessage, HttpResponseMessage> GoneAfterOneEmptied(bool anonymousReads)
    {
        int abusePuts = 0;
        return request =>
            IsAnonymous(request) ? Service(request, anonymousReads ? HttpStatusCode.OK : HttpStatusCode.NotFound)
            : request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("AbuseIPDB", StringComparison.Ordinal)
                ? Service(request, ++abusePuts == 1 ? HttpStatusCode.Created : HttpStatusCode.NotFound)
                : Default(request);
    }

    private void AssertForgotten()
    {
        Assert.Equal(BlobContainerAccess.Untested, TargetNow.Access);
        Assert.Empty(TargetNow.ToEmpty);
        Assert.Empty(TargetNow.Blobs);
    }

    [Fact]
    public async Task Test_of_a_public_container_gone_while_it_is_emptied_records_nothing_it_emptied_before()
    {
        Ready();
        _respond = GoneAfterOneEmptied(anonymousReads: true);

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobUploadFailure.ContainerNotFound, false), (result.Failure, result.AbuseFeedsLeft));
        Assert.Equal(AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal).Take(2).Select(key => "PUT " + key + "?"),
            Requests().Skip(4));
        AssertForgotten();
    }

    [Fact]
    public async Task A_queue_whose_container_is_gone_while_it_is_emptied_records_nothing_it_emptied_before()
    {
        BlobPublisher publisher = await PublicWithEveryAbuseFeedLeftAsync();
        int before = _handler.Calls;
        _respond = GoneAfterOneEmptied(anonymousReads: false);

        BlobTestResult result = await publisher.TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Failed, BlobUploadFailure.ContainerNotFound, false),
                     (result.State, result.Failure, result.AbuseFeedsLeft));
        Assert.Equal(AbuseIpDbFeedWriter.RollingKeys.Order(StringComparer.Ordinal).Take(2).Select(key => "PUT " + key + "?"),
            Requests().Skip(before));
        AssertForgotten();
    }

    [Fact]
    public async Task A_pass_whose_container_is_gone_while_its_queue_is_emptied_records_nothing_it_emptied_before()
    {
        BlobPublisher publisher = await PublicWithEveryAbuseFeedLeftAsync();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        _respond = GoneAfterOneEmptied(anonymousReads: false);

        BlobUploadOutcome outcome = await publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))],
                                                                     CancellationToken.None);

        Assert.Equal((BlobUploadFailure.ContainerNotFound, false), (outcome.Failure, outcome.AbuseFeedsLeft));
        AssertForgotten();
    }

    [Fact]
    public async Task A_404_whose_forget_fails_keeps_the_queue_held()
    {
        BlobPublisher publisher = await PublicWithEveryAbuseFeedLeftAsync();
        _respond = request => Service(request, HttpStatusCode.NotFound);
        _records.NextFailure = BlobRecordFailure.StorageError;

        BlobTestResult result = await publisher.TestAsync(CancellationToken.None);

        Assert.Equal((BlobUploadFailure.ContainerNotFound, true), (result.Failure, result.AbuseFeedsLeft));
        _records.Record = _records.Record.WithCurrent(null).With(TargetNow with { ToEmpty = [] });
        Assert.True(publisher.HasQueueElsewhere);
    }

    [Fact]
    public async Task A_pass_that_reaches_its_container_and_leaves_AbuseIPDB_blobs_queued_says_so_and_one_refused_before_does_not()
    {
        BlobPublisher publisher = await PublicWithEveryAbuseFeedLeftAsync();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];

        BlobUploadOutcome reached = await publisher.UploadFilesAsync(files, CancellationToken.None);
        Assert.True(reached.Attempted);
        Assert.True(reached.AbuseFeedsLeft);

        // With no current link the pass is refused before it knows its container
        _records.Record = _records.Record.WithCurrent(null);
        BlobUploadOutcome refused = await publisher.UploadFilesAsync(files, CancellationToken.None);
        Assert.Equal((BlobUploadFailure.NotTestedPrivate, false), (refused.Failure, refused.AbuseFeedsLeft));
        Assert.NotEmpty(TargetNow.ToEmpty);
    }

    [Fact]
    public async Task Test_puts_back_a_lost_current_link_and_adds_the_target()
    {
        SaveLink(PolicyLinkText);

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Private, true), (result.State, result.NamesPolicy));
        Assert.Equal(Identity(PolicyLinkText), _records.Record.Current);
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
    }

    [Fact]
    public async Task Test_that_puts_back_a_lost_current_link_forgets_what_was_uploaded_there()
    {
        SaveLink();
        _records.Record = BlobUploadRecord.Empty
            .With(new BlobTarget(Container, BlobContainerAccess.Private, Now, Now, Blobs((Ipv4, Hash("a"), Now)), []));

        BlobTestResult result = await Publisher().TestAsync(CancellationToken.None);

        Assert.Equal(BlobTestState.Private, result.State);
        Assert.Equal(Identity(), _records.Record.Current);
        Assert.Empty(TargetNow.Blobs);
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
    }

    [Fact]
    public async Task Test_without_a_link_a_usable_link_or_a_readable_record_is_Failed_and_sends_nothing()
    {
        BlobTestResult noLink = await Publisher().TestAsync(CancellationToken.None);
        Assert.Equal((BlobTestState.Failed, BlobUploadFailure.NoLink), (noLink.State, noLink.Failure));
        Assert.Equal(0, _links.Reads);

        SaveLink(Container + "?sv=2026-04-06&sr=c&sp=cw&se=2026-12-01&sig=" + Signature);
        BlobTestResult expired = await Publisher().TestAsync(CancellationToken.None);
        Assert.Equal((BlobUploadFailure.LinkExpired, BlobLinkProblem.Expired), (expired.Failure, expired.LinkProblem));

        _records.Record = BlobUploadRecord.Newer;
        Assert.Equal(BlobUploadFailure.RecordNewer, (await Publisher().TestAsync(CancellationToken.None)).Failure);
        Assert.Equal(0, _handler.Calls);
    }

    // ---------- The close's hold ----------

    [Fact]
    public async Task Under_a_close_hold_a_pass_is_Stopped_for_every_feed_with_nothing_read_or_sent()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        BlobPublisher publisher = Publisher();
        using IDisposable hold = publisher.HoldForClose();

        IReadOnlyDictionary<string, BlobUploadOutcome> saved = await publisher.UploadSavedFeedsAsync(
            [Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))), Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24"))))],
            CancellationToken.None);
        BlobUploadOutcome page = await publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))],
                                                                  CancellationToken.None);

        Assert.Equal(["AS13335", "AS15169"], saved.Keys.Order(StringComparer.Ordinal));
        Assert.All(saved.Values.Append(page), outcome =>
            Assert.Equal((true, BlobUploadFailure.Stopped, 0), (outcome.Attempted, outcome.Failure, outcome.Uploaded)));
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
        Assert.Empty(TargetNow.Blobs);
    }

    [Fact]
    public async Task Under_a_close_hold_Test_is_Failed_Stopped_and_Save_and_Remove_are_Busy()
    {
        Ready();
        BlobPublisher publisher = Publisher();
        using IDisposable hold = publisher.HoldForClose();

        BlobTestResult test = await publisher.TestAsync(CancellationToken.None);

        Assert.Equal((BlobTestState.Failed, BlobUploadFailure.Stopped), (test.State, test.Failure));
        Assert.Equal(BlobLinkSave.Busy, (await publisher.SaveUploadLinkAsync(PolicyLinkText)).Outcome);
        Assert.Equal(BlobLinkRemove.Busy, await publisher.RemoveUploadLinkAsync());
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
        Assert.Equal(0, _records.Changes);
        Assert.True(Encoding.UTF8.GetBytes(LinkText).SequenceEqual(_links.Secret!));
    }

    [Fact]
    public async Task A_pass_waiting_for_the_lock_when_a_hold_is_taken_is_Stopped_once_it_gets_in()
    {
        Ready();
        string page = Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        BlobPublisher publisher = Publisher();
        _holding.HoldNext();

        Task<BlobUploadOutcome> first = publisher.UploadFilesAsync([new FeedUploadFile(page, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        Task<IReadOnlyDictionary<string, BlobUploadOutcome>> second = publisher.UploadSavedFeedsAsync(
            [Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24"))))], CancellationToken.None);
        await Task.Delay(100);
        using IDisposable hold = publisher.HoldForClose();
        _holding.Release();

        Assert.Equal(1, (await first.WaitAsync(TimeSpan.FromSeconds(10))).Uploaded);
        Assert.Equal(BlobUploadFailure.Stopped, (await second.WaitAsync(TimeSpan.FromSeconds(10)))["AS15169"].Failure);
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4], Requests());
        Assert.Equal(1, _links.Reads);
    }

    [Fact]
    public async Task Once_every_hold_is_released_a_pass_runs_again_and_a_hold_released_twice_counts_once()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        IDisposable first = publisher.HoldForClose();
        IDisposable second = publisher.HoldForClose();

        first.Dispose();
        first.Dispose();
        Assert.Equal(BlobUploadFailure.Stopped, (await publisher.UploadFilesAsync(files, CancellationToken.None)).Failure);
        second.Dispose();
        BlobUploadOutcome later = await publisher.UploadFilesAsync(files, CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, 1), (later.Failure, later.Uploaded));
        Assert.Equal(BlobTestState.Private, (await publisher.TestAsync(CancellationToken.None)).State);
    }

    // ---------- One lock ----------

    [Fact]
    public async Task While_a_pass_holds_the_lock_Save_Remove_and_Test_are_Busy_and_a_second_pass_waits()
    {
        Ready();
        string page = Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        BlobPublisher publisher = Publisher();
        _holding.HoldNext();

        Task<BlobUploadOutcome> first = publisher.UploadFilesAsync([new FeedUploadFile(page, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        Task<IReadOnlyDictionary<string, BlobUploadOutcome>> second = publisher.UploadSavedFeedsAsync(
            [Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24"))))], CancellationToken.None);

        Assert.True(publisher.IsBusy);
        Assert.Equal(BlobLinkSave.Busy, (await publisher.SaveUploadLinkAsync(LinkText)).Outcome);
        Assert.Equal(BlobLinkRemove.Busy, await publisher.RemoveUploadLinkAsync());
        Assert.Equal(BlobTestState.Busy, (await publisher.TestAsync(CancellationToken.None)).State);
        await Task.Delay(100);
        Assert.False(second.IsCompleted);
        Assert.Equal(0, _handler.Calls);

        _holding.Release();
        Assert.Equal(1, (await first.WaitAsync(TimeSpan.FromSeconds(10))).Uploaded);
        Assert.Equal(1, (await second.WaitAsync(TimeSpan.FromSeconds(10)))["AS15169"].Uploaded);
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4, "PUT fortigate/AS15169_ipv4.txt?", "GET fortigate/AS15169_ipv4.txt"],
            Requests());
        Assert.False(publisher.IsBusy);
        Assert.Equal(2, _links.Reads);
    }

    [Fact]
    public async Task Stop_ends_a_pass_that_is_out_as_Stopped_returns_once_the_lock_is_free_and_a_later_call_works()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        FeedUploadFile[] files = [new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))];
        BlobPublisher publisher = Publisher();
        _holding.HoldNext();

        Task<BlobUploadOutcome> pass = publisher.UploadFilesAsync(files, CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        Task stop = publisher.StopAsync();

        BlobUploadOutcome stopped = await pass.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((true, BlobUploadFailure.Stopped, 0), (stopped.Attempted, stopped.Failure, stopped.Uploaded));
        await stop.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(publisher.IsBusy);
        Assert.Empty(TargetNow.Blobs);

        BlobUploadOutcome later = await publisher.UploadFilesAsync(files, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((BlobUploadFailure.None, 1), (later.Failure, later.Uploaded));
        Assert.Equal(BlobTestState.Private, (await publisher.TestAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task A_stop_during_a_Refresh_all_pass_keeps_the_done_feeds_outcomes_and_stops_the_rest()
    {
        Ready();
        Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        Write("fortigate/AS1_ipv4.txt", Feed("9.9.9.0/24"));
        BlobPublisher publisher = Publisher();
        _holding.HoldNext(skip: 2);

        Task<IReadOnlyDictionary<string, BlobUploadOutcome>> pass = publisher.UploadSavedFeedsAsync(
        [
            Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))),
            Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24")))),
            Live("AS1", ("fortigate/AS1_ipv4.txt", Hash(Feed("9.9.9.0/24")))),
        ], CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await publisher.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await pass.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((BlobUploadFailure.None, 1), (outcomes["AS13335"].Failure, outcomes["AS13335"].Uploaded));
        Assert.Equal(BlobUploadFailure.Stopped, outcomes["AS15169"].Failure);
        Assert.Equal(BlobUploadFailure.Stopped, outcomes["AS1"].Failure);
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4], Requests());
        Assert.False(publisher.IsBusy);
    }

    [Fact]
    public async Task A_stop_while_a_pass_waits_for_the_lock_gives_it_Stopped()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        BlobPublisher publisher = Publisher();
        _holding.HoldNext();

        Task<BlobUploadOutcome> first = publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        Task<IReadOnlyDictionary<string, BlobUploadOutcome>> waiting = publisher.UploadSavedFeedsAsync(
            [Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24"))))], CancellationToken.None);
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);

        await publisher.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(BlobUploadFailure.Stopped, (await first.WaitAsync(TimeSpan.FromSeconds(10))).Failure);
        Assert.Equal(BlobUploadFailure.Stopped, (await waiting.WaitAsync(TimeSpan.FromSeconds(10)))["AS15169"].Failure);
        // The held put was stopped before the stub saw it
        Assert.Equal(0, _handler.Calls);
        Assert.False(publisher.IsBusy);
    }

    [Fact]
    public async Task The_callers_own_cancel_while_a_pass_waits_for_the_lock_throws_and_leaves_the_lock_free()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        Write("fortigate/AS15169_ipv4.txt", Feed("8.8.8.0/24"));
        BlobPublisher publisher = Publisher();
        _holding.HoldNext();
        using var cancel = new CancellationTokenSource();

        Task<BlobUploadOutcome> first = publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        Task<IReadOnlyDictionary<string, BlobUploadOutcome>> waiting = publisher.UploadSavedFeedsAsync(
            [Live("AS15169", ("fortigate/AS15169_ipv4.txt", Hash(Feed("8.8.8.0/24"))))], cancel.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        _holding.Release();
        Assert.Equal(1, (await first.WaitAsync(TimeSpan.FromSeconds(10))).Uploaded);
        Assert.False(publisher.IsBusy);
        Assert.Equal(["PUT " + Ipv4 + "?", "GET " + Ipv4], Requests());
    }

    [Fact]
    public async Task A_stop_during_Test_gives_Failed_with_Stopped()
    {
        Ready();
        BlobPublisher publisher = Publisher();
        _holding.HoldNext();

        Task<BlobTestResult> test = publisher.TestAsync(CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await publisher.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        BlobTestResult result = await test.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((BlobTestState.Failed, BlobUploadFailure.Stopped), (result.State, result.Failure));
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
        Assert.False(publisher.IsBusy);
    }

    [Fact]
    public async Task The_callers_own_cancel_during_Test_throws()
    {
        Ready();
        BlobPublisher publisher = Publisher();
        using var cancel = new CancellationTokenSource();
        _respond = request =>
        {
            cancel.Cancel();
            return Default(request);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.TestAsync(cancel.Token));
        Assert.False(publisher.IsBusy);
    }

    [Fact]
    public async Task A_change_made_while_a_pass_waits_on_the_service_is_not_undone_by_the_pass()
    {
        Ready();
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        BlobPublisher publisher = Publisher();
        _holding.HoldNext();

        Task<BlobUploadOutcome> pass = publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(BlobRecordFailure.None, _records.Change(record => record
            .With(new BlobTarget("https://other.blob.core.windows.net/x", BlobContainerAccess.Private, Now, Now, Blobs(), []))
            .With(record.Find(Container)! with { Blobs = Blobs((ModIpv4, Hash("m"), Now)) })));
        _holding.Release();
        await pass.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(_records.Record.Find("https://other.blob.core.windows.net/x"));
        Assert.Equal([ModIpv4, Ipv4], TargetNow.Blobs.Keys.Order(StringComparer.Ordinal).Reverse());
    }

    // ---------- What reads only the record ----------

    [Fact]
    public void HasUploaded_CurrentContainer_and_IsSameAsUploadLink_read_only_the_record()
    {
        BlobPublisher publisher = Publisher();
        BlobReadLink same = ReadLink(Container + "?sv=2026-04-06&sr=c&sp=r&se=2027-06-01T00:00:00Z&sig=" + Signature);
        Assert.Null(publisher.CurrentContainer);
        Assert.False(publisher.IsSameAsUploadLink(same));

        Ready(null, (Ipv4, Hash("a"), Now));
        Assert.Equal(Container, publisher.CurrentContainer);
        Assert.True(publisher.HasUploaded(Container, Ipv4));
        Assert.False(publisher.HasUploaded(Container, Ipv6));
        Assert.False(publisher.HasUploaded("https://other.blob.core.windows.net/x", Ipv4));
        Assert.True(publisher.IsSameAsUploadLink(same));
        Assert.False(publisher.IsSameAsUploadLink(ReadLink(Container + "?sv=2026-04-06&sr=c&sp=r&se=2027-06-01T00:00:00Z&sig=other")));
        Assert.False(publisher.IsSameAsUploadLink(
            ReadLink("https://pmfsentinel.blob.core.windows.net/other?sv=2026-04-06&sr=c&sp=r&se=2027-06-01T00:00:00Z&sig=" + Signature)));

        _records.Record = _records.Record.WithCurrent(Identity(PolicyLinkText));
        Assert.True(publisher.IsSameAsUploadLink(ReadLink(Container + "?sv=2026-04-06&sr=c&si=pmf-upload&sig=other")));
        Assert.False(publisher.IsSameAsUploadLink(ReadLink(Container + "?sv=2026-04-06&sr=c&si=pmf-read&sig=other")));
        Assert.False(publisher.IsSameAsUploadLink(ReadLink(Container + "?sv=2026-04-06&sr=c&sp=r&se=2027-06-01T00:00:00Z&sig=other")));
        // A link that shows its own rights takes them from itself, not from the policy both links name
        Assert.False(publisher.IsSameAsUploadLink(ReadLink(Container + "?sv=2026-04-06&sr=c&si=pmf-upload&sp=r&sig=other")));
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    // ---------- The files a saved feed's uploads take ----------

    [Fact]
    public void SavedFeedFileKeys_gives_a_live_feeds_proof_sorted_and_a_retired_feeds_files_that_exist()
    {
        SavedFeed live = Live("AS13335", (ModIpv4, Hash("m")), (Ipv6, Hash("b")), (Ipv4, Hash("a")));
        Assert.Equal([Ipv4, Ipv6, ModIpv4], BlobPublisher.SavedFeedFileKeys(ExportFolder, live));

        SavedFeed retired = live with { Retired = true, Proof = null };
        Assert.Empty(BlobPublisher.SavedFeedFileKeys(ExportFolder, retired));
        Write(Ipv6, Feed("2001:db8::/32"));
        Write(ModIpv4, Feed("1.1.1.0/24"));
        Assert.Equal([Ipv6, ModIpv4],
            BlobPublisher.SavedFeedFileKeys(ExportFolder, retired).Order(StringComparer.Ordinal));

        Assert.Empty(BlobPublisher.SavedFeedFileKeys(ExportFolder, live with { Proof = null }));
        Assert.Empty(BlobPublisher.SavedFeedFileKeys(ExportFolder, Live("AS13335", ("other/AS13335_ipv4.txt", Hash("a")))));
    }

    // ---------- The read link against the saved upload link ----------

    private const string PolicyReadText = Container + "?sv=2026-04-06&sr=c&si=pmf-upload&sig=readsig";

    [Fact]
    public void With_a_current_link_the_compare_is_the_records_and_reads_nothing()
    {
        SaveLink(PolicyLinkText);
        _records.Record = _records.Record.WithCurrent(Identity(PolicyLinkText));
        BlobPublisher publisher = Publisher();

        Assert.Equal(BlobReadLinkMatch.Same, publisher.CompareWithUploadLink(ReadLink(PolicyReadText)));
        Assert.Equal(BlobReadLinkMatch.Different, publisher.CompareWithUploadLink(
            ReadLink(Container + "?sv=2026-04-06&sr=c&si=pmf-read&sig=readsig")));
        Assert.Equal(0, _links.Reads);
    }

    [Fact]
    public void With_no_current_link_a_read_link_naming_a_policy_with_no_rights_is_Untested_and_nothing_is_read()
    {
        SaveLink(PolicyLinkText);
        BlobPublisher publisher = Publisher();
        Assert.Null(publisher.CurrentContainer);

        Assert.Equal(BlobReadLinkMatch.Different, publisher.CompareWithUploadLink(
            ReadLink(Container + "?sv=2026-04-06&sr=c&sp=r&se=2027-06-01T00:00:00Z&sig=readsig")));
        Assert.Equal(BlobReadLinkMatch.Different, publisher.CompareWithUploadLink(
            ReadLink(Container + "?sv=2026-04-06&sr=c&si=pmf-upload&sp=r&sig=readsig")));
        Assert.Equal(BlobReadLinkMatch.Untested, publisher.CompareWithUploadLink(ReadLink(PolicyReadText)));
        Assert.Equal(BlobReadLinkMatch.Untested, publisher.CompareWithUploadLink(
            ReadLink(Container + "?sv=2026-04-06&sr=c&si=pmf-read&sig=readsig")));
        Assert.Equal(BlobReadLinkMatch.Untested, publisher.CompareWithUploadLink(
            ReadLink("https://pmfsentinel.blob.core.windows.net/other?sv=2026-04-06&sr=c&si=pmf-upload&sig=readsig")));
        Assert.Equal(0, _links.Reads);
        Assert.False(publisher.IsBusy);
    }

    [Fact]
    public void With_no_upload_link_saved_the_compare_is_Different_and_reads_nothing()
    {
        BlobPublisher publisher = Publisher();

        Assert.Equal(BlobReadLinkMatch.Different, publisher.CompareWithUploadLink(ReadLink(PolicyReadText)));
        Assert.Equal(0, _links.Reads);
    }

    [Fact]
    public async Task After_a_save_whose_record_change_failed_the_compare_is_Untested_after_a_restart_too_until_a_Test()
    {
        Ready();
        BlobPublisher publisher = Publisher();
        FailChange(2);

        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(PolicyLinkText)).Outcome);
        Assert.Null(_records.Record.Current);
        Assert.Equal(BlobReadLinkMatch.Untested, publisher.CompareWithUploadLink(ReadLink(PolicyReadText)));
        Assert.Equal(BlobReadLinkMatch.Untested, Publisher().CompareWithUploadLink(ReadLink(PolicyReadText)));
        Assert.Equal(BlobReadLinkMatch.Different, publisher.CompareWithUploadLink(
            ReadLink(Container + "?sv=2026-04-06&sr=c&sp=r&se=2027-06-01T00:00:00Z&sig=readsig")));

        Assert.Equal(BlobTestState.Private, (await publisher.TestAsync(CancellationToken.None)).State);
        Assert.Equal(BlobReadLinkMatch.Same, publisher.CompareWithUploadLink(ReadLink(PolicyReadText)));
    }

    [Fact]
    public async Task A_later_save_that_records_the_link_ends_the_Untested_answer()
    {
        Ready();
        BlobPublisher publisher = Publisher();
        FailChange(2);
        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(PolicyLinkText)).Outcome);
        _records.BeforeChange = null;
        Assert.Equal(BlobReadLinkMatch.Untested, publisher.CompareWithUploadLink(ReadLink(PolicyReadText)));

        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(PolicyLinkText)).Outcome);
        Assert.Equal(BlobReadLinkMatch.Same, publisher.CompareWithUploadLink(ReadLink(PolicyReadText)));
    }

    [Fact]
    public void Policy_names_are_compared_ignoring_case_so_a_doubt_refuses()
    {
        SaveLink(PolicyLinkText);
        _records.Record = _records.Record.WithCurrent(Identity(PolicyLinkText));
        BlobPublisher publisher = Publisher();

        BlobReadLink upper = ReadLink(Container + "?sv=2026-04-06&sr=c&si=PMF-Upload&sig=readsig");
        Assert.True(publisher.IsSameAsUploadLink(upper));
        Assert.Equal(BlobReadLinkMatch.Same, publisher.CompareWithUploadLink(upper));
    }

    [Fact]
    public async Task The_compare_answers_while_the_lock_is_held_or_a_close_hold_is_out()
    {
        Ready();
        string page = Write(Ipv4, Feed("1.1.1.0/24"));
        BlobPublisher publisher = Publisher();
        _holding.HoldNext();
        Task<BlobUploadOutcome> pass = publisher.UploadFilesAsync([new FeedUploadFile(page, Hash(Feed("1.1.1.0/24")))],
                                                                  CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        SaveLink(PolicyLinkText);
        _records.Record = _records.Record.WithCurrent(Identity(PolicyLinkText));

        Assert.Equal(BlobReadLinkMatch.Same, publisher.CompareWithUploadLink(ReadLink(PolicyReadText)));
        _holding.Release();
        await pass.WaitAsync(TimeSpan.FromSeconds(10));

        _records.Record = _records.Record.WithCurrent(null);
        using (publisher.HoldForClose())
            Assert.Equal(BlobReadLinkMatch.Untested, publisher.CompareWithUploadLink(ReadLink(PolicyReadText)));
    }

    // ---------- Deleting a retired feed's blobs ----------

    private const string DeleteLinkText = Container + "?sv=2026-04-06&sr=c&sp=cwd&se=2027-06-01T00:00:00Z&sig=" + Signature;
    private const string Ipv4Combined = "fortigate/AS13335.txt";
    private const string Other = "fortigate/AS15169_ipv4.txt";

    private static readonly string[] AsnKeys =
    [
        "fortigate/AS13335_ipv4.txt", "fortigate/AS13335_ipv6.txt", "fortigate/AS13335.txt",
        "modsecurity/AS13335_ipv4.txt", "modsecurity/AS13335_ipv6.txt", "modsecurity/AS13335.txt",
    ];

    private static SavedFeed RetiredFeed(string key = "AS13335", FeedKind kind = FeedKind.Asn) =>
        new(key, kind, Pick, Now, null, true);

    /// <summary>A link that can delete saved, and its container tested as given.</summary>
    private void ReadyToDelete(string text = DeleteLinkText, BlobContainerAccess access = BlobContainerAccess.Private,
                               IReadOnlyList<string>? toEmpty = null, params (string Key, string Hash, DateTimeOffset At)[] blobs)
    {
        SaveLink(text);
        _records.Record = BlobUploadRecord.Empty.WithCurrent(Identity(text))
            .With(new BlobTarget(Container, access, Now, Now, Blobs(blobs), toEmpty ?? []));
    }

    /// <summary>Each key's local file written header-only, with the record entry its upload would have left.</summary>
    private (string Key, string Hash, DateTimeOffset At)[] Proven(params string[] keys)
    {
        foreach (string key in keys)
            Write(key, Retired);
        return [.. keys.Select(key => (key, Hash(Retired), Now))];
    }

    private static IEnumerable<string> Deletes(IEnumerable<string> keys) => keys.Select(key => "DELETE " + key + "?");

    private static bool IsDeleteOf(HttpRequestMessage request, string key) =>
        request.Method == HttpMethod.Delete && request.RequestUri!.AbsolutePath.EndsWith("/feeds/" + key, StringComparison.Ordinal);

    [Fact]
    public async Task A_retired_feed_deletes_every_proven_name_in_both_folders_and_forgets_each()
    {
        ReadyToDelete(blobs: [.. Proven(AsnKeys), (Other, Hash(Feed("8.8.8.0/24")), Now)]);
        _respond = request => IsDeleteOf(request, Ipv6) ? Service(request, HttpStatusCode.NotFound) : Service(request, HttpStatusCode.Accepted);
        BlobPublisher publisher = Publisher();

        BlobDeleteOutcome outcome = await publisher.DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 5, 1, BlobUploadFailure.None, null, BlobLinkProblem.None) { Classified = true }, outcome);
        Assert.Equal(AsnKeys, RetiredFeedWriter.RetiredFileKeys(FeedKind.Asn, "AS13335"));
        Assert.Equal(Deletes(AsnKeys), Requests());
        Assert.All(_handler.Headers, headers => Assert.Equal("include", headers["x-ms-delete-snapshots"]));
        Assert.All(_handler.RequestedUris, uri => Assert.Contains("sig=", uri.Query, StringComparison.Ordinal));
        Assert.All(_handler.Headers, headers =>
            Assert.All(headers.Values, value => Assert.DoesNotContain("c2VudGluZWwtc2lnbmF0dXJl", value, StringComparison.Ordinal)));
        Assert.Equal([Other], TargetNow.Blobs.Keys);
        Assert.False(publisher.HasUploaded(Container, Ipv4));
        Assert.True(publisher.HasUploaded(Container, Other));
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
        Assert.Equal(1, _links.Reads);
    }

    [Fact]
    public async Task The_rolling_feed_deletes_its_four_keys_and_they_leave_the_record_and_its_queue()
    {
        string[] rolling = [.. AbuseIpDbFeedWriter.RollingKeys];
        ReadyToDelete(access: BlobContainerAccess.Public, toEmpty: rolling,
                      blobs: [.. Proven(rolling), (Ipv4, Hash(Feed("1.1.1.0/24")), Now)]);
        _respond = request => Service(request, HttpStatusCode.Accepted);
        BlobPublisher publisher = Publisher();

        BlobDeleteOutcome outcome = await publisher.DeleteRetiredFeedAsync(
            RetiredFeed(AbuseIpDbFeedWriter.FileStem, FeedKind.AbuseIpDbRolling), CancellationToken.None);

        Assert.Equal((BlobUploadFailure.None, 4, 0), (outcome.Failure, outcome.Deleted, outcome.NotThere));
        Assert.Equal(Deletes(RetiredFeedWriter.RetiredFileKeys(FeedKind.AbuseIpDbRolling, AbuseIpDbFeedWriter.FileStem)), Requests());
        Assert.Equal(rolling.Order(StringComparer.Ordinal),
            RetiredFeedWriter.RetiredFileKeys(FeedKind.AbuseIpDbRolling, AbuseIpDbFeedWriter.FileStem).Order(StringComparer.Ordinal));
        Assert.Empty(TargetNow.ToEmpty);
        Assert.Equal([Ipv4], TargetNow.Blobs.Keys);
        Assert.Equal(BlobContainerAccess.Public, TargetNow.Access);
    }

    [Fact]
    public async Task Not_retired_or_with_no_link_nothing_is_read_or_sent()
    {
        ReadyToDelete();
        Assert.Same(BlobDeleteOutcome.NotSet,
            await Publisher().DeleteRetiredFeedAsync(Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24")))), CancellationToken.None));

        _links.Secret = null;
        _links.Marker = false;
        Assert.Same(BlobDeleteOutcome.NotSet, await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None));
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_link_whose_rights_show_no_delete_is_MissingRights_with_no_request()
    {
        Write(Ipv6, Retired);
        ReadyToDelete(LinkText, blobs: [.. Proven(Ipv4), (Ipv6, Hash(Feed("1.1.1.0/24")), Now)]);

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.MissingRights, null, BlobLinkProblem.None)
                     {
                         NotEmptied = 1,
                         Classified = true,
                         Left = 1,
                     },
                     outcome);
        Assert.Equal(0, _handler.Calls);
        Assert.Equal([Ipv4, Ipv6], TargetNow.Blobs.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_policy_link_is_tried_and_a_service_403_for_its_rights_stops_at_the_first_key()
    {
        ReadyToDelete(PolicyLinkText, blobs: Proven(Ipv4));
        _respond = request => Coded(request, HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch");

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.MissingRights, Ipv4, BlobLinkProblem.None)
                     {
                         Classified = true,
                         Left = 1,
                     },
                     outcome);
        Assert.Equal(Deletes([Ipv4]), Requests());
        Assert.Equal([Ipv4], TargetNow.Blobs.Keys);
    }

    [Fact]
    public async Task A_link_no_Test_recorded_or_one_for_another_container_is_NotTestedPrivate_with_no_request()
    {
        SaveLink(DeleteLinkText);
        BlobDeleteOutcome untested = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal((true, BlobUploadFailure.NotTestedPrivate, false), (untested.Attempted, untested.Failure, untested.Classified));
        Assert.Equal(0, _links.Reads);

        string elsewhere = "https://pmfsentinel.blob.core.windows.net/other?sv=2026-04-06&sr=c&sp=cwd&se=2027-06-01T00:00:00Z&sig=" + Signature;
        _records.Record = BlobUploadRecord.Empty.WithCurrent(Identity(elsewhere))
            .With(new BlobTarget(Container, BlobContainerAccess.Private, Now, Now, Blobs(Proven(Ipv4)), []));
        BlobDeleteOutcome other = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal((BlobUploadFailure.NotTestedPrivate, true, 1), (other.Failure, other.Classified, other.Left));
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_close_hold_or_a_newer_record_sends_nothing()
    {
        ReadyToDelete();
        BlobPublisher publisher = Publisher();
        using (publisher.HoldForClose())
        {
            BlobDeleteOutcome held = await publisher.DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
            Assert.Equal((true, BlobUploadFailure.Stopped, false), (held.Attempted, held.Failure, held.Classified));
        }

        _records.Record = BlobUploadRecord.Newer;
        BlobDeleteOutcome newer = await publisher.DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal((BlobUploadFailure.RecordNewer, false, 0), (newer.Failure, newer.Classified, newer.Left));
        Assert.Equal(0, _links.Reads);
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_stop_during_the_deletes_is_Stopped_and_the_keys_already_gone_are_forgotten()
    {
        ReadyToDelete(blobs: Proven(Ipv4, Ipv6, Ipv4Combined));
        _respond = request => Service(request, HttpStatusCode.Accepted);
        BlobPublisher publisher = Publisher();
        _holding.HoldNext(skip: 2);

        Task<BlobDeleteOutcome> run = publisher.DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await publisher.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        BlobDeleteOutcome outcome = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new BlobDeleteOutcome(true, 2, 0, BlobUploadFailure.Stopped, null, BlobLinkProblem.None)
                     {
                         Classified = true,
                         Left = 1,
                     },
                     outcome);
        Assert.Equal(Deletes(AsnKeys.Take(2)), Requests());
        Assert.Equal([Ipv4Combined], TargetNow.Blobs.Keys);
        Assert.False(publisher.IsBusy);
    }

    [Fact]
    public async Task A_missing_container_counts_each_key_as_not_there_and_forgets_neither_the_target_nor_its_queue()
    {
        string[] rolling = [.. AbuseIpDbFeedWriter.RollingKeys];
        ReadyToDelete(toEmpty: rolling, blobs: [.. Proven(AsnKeys), (Other, Hash(Feed("8.8.8.0/24")), Now)]);
        _respond = request => Coded(request, HttpStatusCode.NotFound, "ContainerNotFound");

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 0, 6, BlobUploadFailure.None, null, BlobLinkProblem.None) { Classified = true },
                     outcome);
        Assert.Equal(BlobContainerAccess.Private, TargetNow.Access);
        Assert.Equal(rolling.Order(StringComparer.Ordinal), TargetNow.ToEmpty.Order(StringComparer.Ordinal));
        Assert.Equal([Other], TargetNow.Blobs.Keys);
        Assert.Equal(Identity(DeleteLinkText), _records.Record.Current);
    }

    [Fact]
    public async Task A_locked_blob_is_noted_and_the_rest_are_still_deleted()
    {
        ReadyToDelete(blobs: Proven(AsnKeys));
        _respond = request => IsDeleteOf(request, Ipv4) ? Coded(request, HttpStatusCode.Conflict, "BlobImmutableDueToPolicy")
            : IsDeleteOf(request, Ipv6) ? Coded(request, HttpStatusCode.PreconditionFailed, "LeaseIdMissing")
            : Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 4, 0, BlobUploadFailure.BlobLocked, Ipv4, BlobLinkProblem.None)
                     {
                         Classified = true,
                         Left = 2,
                         Hold = BlobUploadFailure.BlobLocked,
                         HeldFile = Ipv4,
                         Held = 2,
                     },
                     outcome);
        Assert.Equal(Deletes(AsnKeys), Requests());
        Assert.Equal([Ipv4, Ipv6], TargetNow.Blobs.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_busy_delete_is_asked_once_more_and_any_other_failure_stops_there()
    {
        ReadyToDelete(blobs: Proven(Ipv4, Ipv6));
        int ipv4 = 0;
        _respond = request =>
            IsDeleteOf(request, Ipv4) && ++ipv4 == 1 ? Service(request, HttpStatusCode.ServiceUnavailable)
            : IsDeleteOf(request, Ipv6) ? throw new HttpRequestException("no route")
            : Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome outcome = await Advancing(Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None));

        Assert.Equal(new BlobDeleteOutcome(true, 1, 0, BlobUploadFailure.Offline, Ipv6, BlobLinkProblem.None)
                     {
                         Classified = true,
                         Left = 1,
                     },
                     outcome);
        Assert.Equal(Deletes([Ipv4, Ipv4, Ipv6]), Requests());
        Assert.Equal([Ipv6], TargetNow.Blobs.Keys);
    }

    [Fact]
    public async Task A_lock_noted_before_a_failure_that_ends_the_run_stays_in_the_outcome()
    {
        ReadyToDelete(blobs: Proven(Ipv4, Ipv6));
        _respond = request => IsDeleteOf(request, Ipv4) ? Coded(request, HttpStatusCode.PreconditionFailed, "LeaseIdMissing")
            : IsDeleteOf(request, Ipv6) ? throw new HttpRequestException("no route")
            : Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome outcome = await Advancing(Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None));

        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.Offline, Ipv6, BlobLinkProblem.None)
                     {
                         Classified = true,
                         Left = 2,
                         Hold = BlobUploadFailure.BlobLocked,
                         HeldFile = Ipv4,
                         Held = 1,
                     },
                     outcome);
        Assert.Equal(Deletes([Ipv4, Ipv6]), Requests());
        Assert.Equal([Ipv4, Ipv6], TargetNow.Blobs.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_container_policy_after_a_lease_is_the_hold_the_outcome_keeps()
    {
        ReadyToDelete(blobs: Proven(Ipv4, Ipv6, ModIpv4));
        _respond = request => IsDeleteOf(request, Ipv4) ? Coded(request, HttpStatusCode.PreconditionFailed, "LeaseIdMissing")
            : IsDeleteOf(request, Ipv6) ? Coded(request, HttpStatusCode.Conflict, "ContainerBeingDeleted")
            : IsDeleteOf(request, ModIpv4) ? throw new HttpRequestException("no route")
            : Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome outcome = await Advancing(Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None));

        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.Offline, ModIpv4, BlobLinkProblem.None)
                     {
                         Classified = true,
                         Left = 3,
                         Hold = BlobUploadFailure.ContainerLocked,
                         HeldFile = Ipv4,
                         Held = 2,
                     },
                     outcome);
        Assert.Equal(Deletes([Ipv4, Ipv6, ModIpv4]), Requests());
    }

    [Fact]
    public async Task A_record_that_cannot_forget_a_deleted_blob_ends_RecordSaveFailed_unless_another_failure_ended_it()
    {
        ReadyToDelete(blobs: Proven(AsnKeys));
        _respond = request => Service(request, HttpStatusCode.Accepted);
        FailChange(1);

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 6, 0, BlobUploadFailure.RecordSaveFailed, null, BlobLinkProblem.None) { Classified = true },
                     outcome);
        Assert.Equal([Ipv4], TargetNow.Blobs.Keys);

        ReadyToDelete(blobs: Proven(AsnKeys));
        _respond = request => IsDeleteOf(request, ModIpv4) ? Coded(request, HttpStatusCode.Conflict, "BlobImmutableDueToPolicy")
            : Service(request, HttpStatusCode.Accepted);
        FailChange(1);
        BlobDeleteOutcome locked = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal(new BlobDeleteOutcome(true, 5, 0, BlobUploadFailure.BlobLocked, ModIpv4, BlobLinkProblem.None)
                     {
                         Classified = true,
                         Left = 1,
                         Hold = BlobUploadFailure.BlobLocked,
                         HeldFile = ModIpv4,
                         Held = 1,
                     },
                     locked);
    }

    [Fact]
    public async Task A_feed_saved_again_live_or_saved_feeds_that_cannot_be_read_refuse_with_no_request()
    {
        ReadyToDelete(blobs: Proven(Ipv4));
        _respond = request => Service(request, HttpStatusCode.Accepted);
        _saved.Saved = new SavedFeedsRead(true, [Live("as13335", (Ipv4, Hash(Feed("1.1.1.0/24"))))]);

        BlobDeleteOutcome again = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.FeedSavedAgain, null, BlobLinkProblem.None), again);

        _saved.Saved = new SavedFeedsRead(false, []);
        BlobDeleteOutcome unreadable = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.SavedFeedsUnreadable, null, BlobLinkProblem.None), unreadable);
        Assert.Equal(0, _handler.Calls);
        Assert.Equal(0, _links.Reads);

        // Still saved but retired, as before its Remove committed: the delete goes on
        _saved.Saved = new SavedFeedsRead(true, [RetiredFeed()]);
        BlobDeleteOutcome retired = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal(new BlobDeleteOutcome(true, 1, 0, BlobUploadFailure.None, null, BlobLinkProblem.None) { Classified = true },
                     retired);
        Assert.Equal(Deletes([Ipv4]), Requests());
    }

    [Fact]
    public async Task Right_after_Set_link_the_delete_is_NotTestedPrivate_and_after_a_Test_finds_it_private_it_deletes()
    {
        BlobPublisher publisher = Publisher();
        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(DeleteLinkText)).Outcome);
        Assert.Equal(Container, _records.Record.Current?.Container);

        _records.Record = _records.Record.With(
            new BlobTarget(Container, BlobContainerAccess.Untested, null, Now, Blobs(Proven(AsnKeys)), []));
        BlobDeleteOutcome untested = await publisher.DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal((BlobUploadFailure.NotTestedPrivate, true, 6), (untested.Failure, untested.Classified, untested.Left));
        Assert.Equal(0, _handler.Calls);

        Assert.Equal(BlobTestState.Private, (await publisher.TestAsync(CancellationToken.None)).State);
        int tested = _handler.Calls;
        _records.Record = _records.Record.With(TargetNow with { Blobs = Blobs(Proven(AsnKeys)) });
        _respond = request => Service(request, HttpStatusCode.Accepted);
        BlobDeleteOutcome deleted = await publisher.DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal(new BlobDeleteOutcome(true, 6, 0, BlobUploadFailure.None, null, BlobLinkProblem.None) { Classified = true },
                     deleted);
        Assert.Equal(Deletes(AsnKeys), Requests().Skip(tested));
    }

    [Theory]
    [InlineData((int)BlobContainerAccess.Private, BlobUploadFailure.None)]
    [InlineData((int)BlobContainerAccess.Public, BlobUploadFailure.None)]
    [InlineData((int)BlobContainerAccess.Untested, BlobUploadFailure.NotTestedPrivate)]
    public async Task Only_a_container_a_Test_found_private_or_public_is_deleted_from(int access, BlobUploadFailure expected)
    {
        ReadyToDelete(access: (BlobContainerAccess)access, blobs: Proven(AsnKeys));
        _respond = request => Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(expected, outcome.Failure);
        Assert.Equal(expected == BlobUploadFailure.None ? AsnKeys.Length : 0, _handler.Calls);
    }

    [Fact]
    public async Task The_feeds_blobs_recorded_under_other_containers_are_counted_and_left_as_they_are()
    {
        const string Elsewhere = "https://pmfsentinel.blob.core.windows.net/other";
        ReadyToDelete(blobs: Proven(AsnKeys));
        var other = new BlobTarget(Elsewhere, BlobContainerAccess.Private, Now, Now,
                                   Blobs((Ipv4, Hash(Retired), Now), (ModIpv4, Hash(Retired), Now), (Other, Hash(Retired), Now)), []);
        _records.Record = _records.Record.With(other);
        _respond = request => Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 6, 0, BlobUploadFailure.None, null, BlobLinkProblem.None)
                     {
                         LeftElsewhere = 2,
                         Classified = true,
                     },
                     outcome);
        Assert.Equal(new[] { Ipv4, ModIpv4, Other }.Order(StringComparer.Ordinal),
                     _records.Record.Find(Elsewhere)!.Blobs.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(TargetNow.Blobs);

        _saved.Saved = new SavedFeedsRead(false, []);
        Assert.Equal(0, (await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None)).LeftElsewhere);
    }

    [Fact]
    public async Task A_name_with_neither_a_record_entry_nor_a_local_file_gets_no_request_no_count_and_no_write()
    {
        ReadyToDelete(blobs: Proven(Ipv4));
        _respond = request => Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 1, 0, BlobUploadFailure.None, null, BlobLinkProblem.None) { Classified = true },
                     outcome);
        Assert.Equal(Deletes([Ipv4]), Requests());
        Assert.Equal(1, _records.Writes);
        Assert.Empty(TargetNow.Blobs);
    }

    [Fact]
    public async Task A_locked_container_is_noted_and_the_run_goes_on()
    {
        ReadyToDelete(blobs: Proven(AsnKeys));
        _respond = request => IsDeleteOf(request, Ipv6) ? Coded(request, HttpStatusCode.Conflict, "ContainerBeingDeleted")
            : Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 5, 0, BlobUploadFailure.ContainerLocked, Ipv6, BlobLinkProblem.None)
                     {
                         Classified = true,
                         Left = 1,
                         Hold = BlobUploadFailure.ContainerLocked,
                         HeldFile = Ipv6,
                         Held = 1,
                     },
                     outcome);
        Assert.Equal(Deletes(AsnKeys), Requests());
    }

    [Fact]
    public async Task A_second_Busy_after_the_retry_stops_at_that_key()
    {
        ReadyToDelete(blobs: Proven(Ipv4, Ipv6));
        _respond = request => IsDeleteOf(request, Ipv6) ? Service(request, HttpStatusCode.ServiceUnavailable)
            : Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome outcome = await Advancing(Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None));

        Assert.Equal(new BlobDeleteOutcome(true, 1, 0, BlobUploadFailure.Busy, Ipv6, BlobLinkProblem.None)
                     {
                         Classified = true,
                         Left = 1,
                     },
                     outcome);
        Assert.Equal(Deletes([Ipv4, Ipv6, Ipv6]), Requests());
    }

    [Fact]
    public async Task The_callers_own_cancel_after_the_first_key_escapes_and_the_first_key_has_left_the_record()
    {
        ReadyToDelete(blobs: Proven(Ipv4, Ipv6));
        _respond = request => Service(request, HttpStatusCode.Accepted);
        BlobPublisher publisher = Publisher();
        using var cancel = new CancellationTokenSource();
        _holding.HoldNext(skip: 1);

        Task<BlobDeleteOutcome> run = publisher.DeleteRetiredFeedAsync(RetiredFeed(), cancel.Token);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal([Ipv6], TargetNow.Blobs.Keys);
        Assert.False(publisher.IsBusy);
    }

    [Fact]
    public async Task A_rolling_key_held_in_memory_alone_leaves_the_hold_when_its_blob_is_deleted()
    {
        // A pass finds the container public, can't record it and is stopped while emptying: only memory holds the keys
        Ready();
        _records.NextFailure = BlobRecordFailure.StorageError;
        string path = Write(Ipv4, Feed("1.1.1.0/24"));
        BlobPublisher publisher = Publisher();
        _respond = request => IsAnonymous(request) ? Service(request, HttpStatusCode.OK) : Default(request);
        _holding.HoldNext(skip: 2);
        Task<BlobUploadOutcome> pass = publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await publisher.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(TargetNow.ToEmpty);

        SaveLink(DeleteLinkText);
        _records.Record = _records.Record.With(TargetNow with { Blobs = Blobs(Proven([.. AbuseIpDbFeedWriter.RollingKeys])) });
        _respond = request => Service(request, HttpStatusCode.Accepted);
        BlobDeleteOutcome deleted = await publisher.DeleteRetiredFeedAsync(
            RetiredFeed(AbuseIpDbFeedWriter.FileStem, FeedKind.AbuseIpDbRolling), CancellationToken.None);
        Assert.Equal(BlobUploadFailure.None, deleted.Failure);

        // Nothing is left to empty, so the next pass sends no AbuseIPDB blob before it refuses the public container
        _respond = Default;
        int before = _handler.Calls;
        BlobUploadOutcome next = await publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("1.1.1.0/24")))], CancellationToken.None);
        Assert.Equal(BlobUploadFailure.ContainerPublic, next.Failure);
        Assert.Equal(before, _handler.Calls);
    }

    [Fact]
    public async Task An_expired_link_gives_its_problem_and_the_callers_own_cancel_escapes()
    {
        ReadyToDelete();
        SaveLink(Container + "?sv=2026-04-06&sr=c&sp=cwd&se=2026-12-01T00:00:00Z&sig=" + Signature);
        BlobDeleteOutcome expired = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal((BlobUploadFailure.LinkExpired, BlobLinkProblem.Expired, false),
                     (expired.Failure, expired.LinkProblem, expired.Classified));

        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        ReadyToDelete();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Publisher().DeleteRetiredFeedAsync(RetiredFeed(), cancel.Token));
        Assert.Equal(0, _handler.Calls);
    }

    [Theory]
    [InlineData("upload failed")]
    [InlineData("no local file")]
    [InlineData("no record entry")]
    [InlineData("live file uploaded")]
    [InlineData("unreadable file")]
    public async Task An_unproven_key_is_left_and_counted_NotEmptied_and_the_proven_keys_still_go(string unproven)
    {
        string live = Feed("1.1.1.0/24");
        (string, string, DateTimeOffset)[] entry = unproven switch
        {
            // The record still holds the live list's upload: the retire's own upload never landed
            "upload failed" => [(Ipv4, Hash(live), Now)],
            "no local file" => [(Ipv4, Hash(Retired), Now)],
            "live file uploaded" => [(Ipv4, Hash(live), Now)],
            _ => [],
        };
        if (unproven != "no local file")
        {
            Write(Ipv4, unproven switch
            {
                "live file uploaded" => live,
                "unreadable file" => Retired + "# Over the cap\n",
                _ => Retired,
            });
        }
        ReadyToDelete(blobs: [.. entry, .. Proven(ModIpv4)]);
        _respond = request => Service(request, HttpStatusCode.Accepted);
        BlobPublisher publisher = Publisher(unproven == "unreadable file" ? Retired.Length : FeedFileEntries.MaxBytes);

        BlobDeleteOutcome outcome = await publisher.DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 1, 0, BlobUploadFailure.None, null, BlobLinkProblem.None)
                     {
                         NotEmptied = 1,
                         Classified = true,
                     },
                     outcome);
        Assert.Equal(Deletes([ModIpv4]), Requests());
        Assert.Equal(entry.Length == 1, publisher.HasUploaded(Container, Ipv4));
        Assert.Equal(entry.Select(blob => blob.Item1), TargetNow.Blobs.Keys);
    }

    [Fact]
    public async Task NotEmptied_rides_on_a_later_failure_and_on_a_record_that_could_not_forget()
    {
        Write(Ipv4, Retired);
        ReadyToDelete(blobs: [(Ipv4, Hash(Feed("1.1.1.0/24")), Now), .. Proven(Ipv6)]);
        _respond = request => IsDeleteOf(request, Ipv6) ? throw new HttpRequestException("no route")
            : Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome offline = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.Offline, Ipv6, BlobLinkProblem.None)
                     {
                         NotEmptied = 1,
                         Classified = true,
                         Left = 1,
                     },
                     offline);
        Assert.Equal(Deletes([Ipv6]), Requests());

        _respond = request => Service(request, HttpStatusCode.Accepted);
        FailChange(1);
        BlobDeleteOutcome unsaved = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal(new BlobDeleteOutcome(true, 1, 0, BlobUploadFailure.RecordSaveFailed, null, BlobLinkProblem.None)
                     {
                         NotEmptied = 1,
                         Classified = true,
                     },
                     unsaved);
    }

    [Fact]
    public async Task With_no_proven_key_neither_missing_rights_nor_an_untested_container_refuses_and_nothing_is_sent()
    {
        Write(Ipv6, Retired);
        ReadyToDelete(LinkText, blobs: [(Ipv6, Hash(Feed("1.1.1.0/24")), Now)]);

        BlobDeleteOutcome rights = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.None, null, BlobLinkProblem.None)
                     {
                         NotEmptied = 1,
                         Classified = true,
                     },
                     rights);

        ReadyToDelete(access: BlobContainerAccess.Untested, blobs: [(Ipv6, Hash(Feed("1.1.1.0/24")), Now)]);
        BlobDeleteOutcome untested = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        Assert.Equal((BlobUploadFailure.None, 1, 0), (untested.Failure, untested.NotEmptied, untested.Left));
        Assert.Equal(0, _handler.Calls);
    }

    [Fact]
    public async Task A_failure_at_the_first_proven_key_counts_the_unproven_and_the_proven_keys_after_it()
    {
        Write(Ipv6, Retired);
        ReadyToDelete(blobs: [.. Proven(Ipv4), (Ipv6, Hash(Feed("1.1.1.0/24")), Now), .. Proven(Ipv4Combined, ModIpv4)]);
        _respond = _ => throw new HttpRequestException("no route");

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.Offline, Ipv4, BlobLinkProblem.None)
                     {
                         NotEmptied = 1,
                         Classified = true,
                         Left = 3,
                     },
                     outcome);
        Assert.Equal(Deletes([Ipv4]), Requests());
    }

    [Fact]
    public async Task With_every_key_skipped_nothing_is_sent_and_none_is_known()
    {
        ReadyToDelete(blobs: [(Other, Hash(Retired), Now)]);

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.None, null, BlobLinkProblem.None) { Classified = true },
                     outcome);
        Assert.Equal("None of its files was known to be in the upload link's container.", AppText.BlobDeleteSentence(outcome));
        Assert.Equal(0, _handler.Calls);
        Assert.Equal(0, _records.Writes);
    }

    [Fact]
    public async Task A_key_known_only_under_another_container_counts_there_alone_whatever_its_local_file()
    {
        const string Elsewhere = "https://pmfsentinel.blob.core.windows.net/other";
        Write(Ipv4, Retired);
        Write(ModIpv4, Retired);
        ReadyToDelete(blobs: [.. Proven(Ipv6), (ModIpv4, Hash(Feed("1.1.1.0/24")), Now)]);
        _records.Record = _records.Record.With(new BlobTarget(Elsewhere, BlobContainerAccess.Private, Now, Now,
                                                              Blobs((Ipv4, Hash(Retired), Now), (ModIpv4, Hash(Retired), Now)), []));
        _respond = request => Service(request, HttpStatusCode.Accepted);

        BlobDeleteOutcome outcome = await Publisher().DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);

        // ModIpv4 is two blobs, one here not shown empty and one in the other container
        Assert.Equal(new BlobDeleteOutcome(true, 1, 0, BlobUploadFailure.None, null, BlobLinkProblem.None)
                     {
                         LeftElsewhere = 2,
                         NotEmptied = 1,
                         Classified = true,
                     },
                     outcome);
        Assert.Equal(Deletes([Ipv6]), Requests());
    }

    [Fact]
    public async Task A_delete_waiting_behind_a_pass_reads_the_saved_feeds_once_it_holds_the_gate()
    {
        ReadyToDelete(blobs: Proven(Ipv4));
        string path = Write(Other, Feed("8.8.8.0/24"));
        _respond = request => request.Method == HttpMethod.Delete ? Service(request, HttpStatusCode.Accepted) : Default(request);
        BlobPublisher publisher = Publisher();
        _holding.HoldNext();
        Task<BlobUploadOutcome> pass = publisher.UploadFilesAsync([new FeedUploadFile(path, Hash(Feed("8.8.8.0/24")))],
                                                                  CancellationToken.None);
        await _holding.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        Task<BlobDeleteOutcome> delete = publisher.DeleteRetiredFeedAsync(RetiredFeed(), CancellationToken.None);
        // Time enough for a delete that didn't wait for the gate to have read the saved feeds and sent its request
        Assert.NotSame(delete, await Task.WhenAny(delete, Task.Delay(TimeSpan.FromMilliseconds(500))));
        // A page write of the feed saves it live, then waits for the gate to upload
        _saved.Saved = new SavedFeedsRead(true, [Live("AS13335", (Ipv4, Hash(Feed("1.1.1.0/24"))))]);
        _holding.Release();
        await pass.WaitAsync(TimeSpan.FromSeconds(10));
        BlobDeleteOutcome outcome = await delete.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new BlobDeleteOutcome(true, 0, 0, BlobUploadFailure.FeedSavedAgain, null, BlobLinkProblem.None), outcome);
        Assert.DoesNotContain(Requests(), request => request.StartsWith("DELETE", StringComparison.Ordinal));
        Assert.True(publisher.HasUploaded(Container, Ipv4));
    }

    private static BlobReadLink ReadLink(string text)
    {
        BlobLinkCheck<BlobReadLink> check = BlobLinks.CheckReadLink(text, Now);
        Assert.Equal(BlobLinkProblem.None, check.Problem);
        return check.Link!;
    }

    /// <summary>
    /// Holds the next request, or the one after <c>skip</c> more, before the stub sees it, until released or cancelled.
    /// </summary>
    private sealed class HoldingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private TaskCompletionSource? _gate;
        private TaskCompletionSource? _held;
        private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _skip;

        public Task Entered => _entered.Task;

        public void HoldNext(int skip = 0)
        {
            _skip = skip;
            _gate = _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Release() => _held?.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TaskCompletionSource? gate = Volatile.Read(ref _gate) is null || Interlocked.Decrement(ref _skip) >= 0
                ? null
                : Interlocked.Exchange(ref _gate, null);
            if (gate is not null)
            {
                _entered.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
