using System.Reflection;
using Microsoft.Extensions.Time.Testing;
using PoorMansFeed.Core;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.History;
using static PoorMansFeed.Tests.SavedFeedsTextTests;

namespace PoorMansFeed.Tests;

/// <summary>
/// Copy links on a saved feed's row: the read link's SAS goes to the clipboard and into no line or row.
/// </summary>
public sealed class SavedFeedsCopyLinksTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
    private const string Container = "https://acct.blob.core.windows.net/feeds";
    private const string ReadLink = Container + "?sv=2026-04-06&sr=c&sp=r&se=2099-01-01&sig=SENTINEL";
    private const string Hash = "0000000000000000000000000000000000000000000000000000000000000000";

    private readonly FakeSavedFeedsService _feeds = new();
    private readonly FakeUi _ui = new();
    private readonly WorkGate _gate = new();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly ExportTempFolder _folder = new();
    private readonly FakeBlobPublisher _blob = new() { CurrentContainer = ContainerUri(), Uploaded = true };
    private string _readLink = ReadLink;

    public SavedFeedsCopyLinksTests() => _gate.SetStarted(true);

    public void Dispose() => _folder.Dispose();

    private static string ContainerUri() => BlobLinks.CheckReadLink(ReadLink, Now).Link!.ContainerUri.AbsoluteUri;

    private static SavedFeedWriteProof Proof(params string[] keys) =>
        new("render=1", keys.ToDictionary(key => key, _ => Hash, StringComparer.Ordinal));

    private static SavedFeed Live(string key = "AS64500", params string[] files) =>
        Feed(key, FeedKind.Asn, Pick(asn: key)) with
        {
            Proof = Proof(files.Length > 0 ? files : [$"fortigate/{key}_ipv6.txt", $"fortigate/{key}_ipv4.txt",
                                                       $"modsecurity/{key}_ipv4.txt"]),
        };

    private async Task<(SavedFeedsViewModel Vm, SavedFeedRow Row)> ActiveAsync(SavedFeed feed, bool withBlob = true)
    {
        _feeds.Saved = new SavedFeedsRead(true, [feed]);
        var vm = new SavedFeedsViewModel(_feeds, _ui, _gate, _time, blob: withBlob ? _blob : null,
            settings: () => new UserSettings { BlobReadLink = _readLink, ExportFolder = _folder.Folder },
            defaultExportFolder: _folder.Folder);
        await vm.ActivateAsync();
        return (vm, vm.Feeds.Single());
    }

    private async Task<SavedFeedsViewModel> PressAsync(SavedFeed feed, bool withBlob = true)
    {
        (SavedFeedsViewModel vm, SavedFeedRow row) = await ActiveAsync(feed, withBlob);
        await vm.CopyLinksCommand.ExecuteAsync(row);
        AssertNoSas(vm);
        return vm;
    }

    // Every text the page and its rows show, read by reflection, so a new property is swept too
    private static void AssertNoSas(SavedFeedsViewModel vm)
    {
        IEnumerable<object> shown = [vm, .. vm.Feeds];
        foreach (object item in shown)
        {
            foreach (PropertyInfo property in item.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                         .Where(property => property.PropertyType == typeof(string)))
            {
                string text = (string?)property.GetValue(item) ?? "";
                Assert.False(text.Contains("SENTINEL", StringComparison.Ordinal) || text.Contains("sig=", StringComparison.Ordinal),
                    $"{item.GetType().Name}.{property.Name} holds the read link's signature.");
            }
        }
    }

    private void WriteFile(string key)
    {
        string path = Path.Combine(_folder.Folder, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "# header\n");
    }

    // ---- refusals ----

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_read_link_is_refused_and_points_at_Settings(string text)
    {
        _readLink = text;
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal(AppText.CopyLinksNoReadLink, vm.ActionText);
        Assert.Contains(AppText.SetReadLink + " under Blob Storage on the Publishing tab of Settings", vm.ActionText);
        Assert.True(vm.IsActionWarning);
        Assert.Null(_ui.ClipboardText);
        Assert.Equal(0, _blob.CompareCalls);
    }

    [Fact]
    public async Task A_read_link_the_judge_refuses_gives_its_problem()
    {
        _readLink = "http://acct.blob.core.windows.net/feeds?sv=2026-04-06&sr=c&sp=r&se=2099-01-01&sig=SENTINEL";
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal(AppText.CopyLinksReadLinkRefused(BlobLinks.CheckReadLink(_readLink, Now).Problem), vm.ActionText);
        Assert.StartsWith("The links couldn't be copied. The saved read link can't be used: it", vm.ActionText);
        Assert.True(vm.IsActionWarning);
        Assert.Null(_ui.ClipboardText);
        Assert.Equal(0, _blob.CompareCalls);
    }

    [Fact]
    public async Task The_upload_link_saved_as_the_read_link_is_refused_and_nothing_is_copied()
    {
        _blob.SameAsUploadLink = true;
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal(AppText.CopyLinksSameAsUploadLink, vm.ActionText);
        Assert.True(vm.IsActionWarning);
        Assert.Null(_ui.ClipboardText);
        Assert.Equal(1, _blob.CompareCalls);
    }

    [Fact]
    public async Task A_read_link_untested_against_the_upload_link_is_refused_and_nothing_is_copied()
    {
        _blob.ReadLinkMatch = BlobReadLinkMatch.Untested;
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal(AppText.CopyLinksUntested, vm.ActionText);
        Assert.Contains("press Test under Blob Storage on the Publishing tab of Settings first", vm.ActionText);
        Assert.True(vm.IsActionWarning);
        Assert.Null(_ui.ClipboardText);
    }

    [Fact]
    public async Task A_feed_with_no_FortiGate_file_is_refused()
    {
        SavedFeedsViewModel vm = await PressAsync(Live("AS64500", "modsecurity/AS64500_ipv4.txt"));

        Assert.Equal(AppText.CopyLinksNoFortiGateFile("AS64500"), vm.ActionText);
        Assert.True(vm.IsActionWarning);
        Assert.Null(_ui.ClipboardText);
    }

    [Fact]
    public async Task A_live_feed_with_no_proof_and_a_retired_feed_with_no_file_are_refused()
    {
        SavedFeedsViewModel vm = await PressAsync(Feed("AS64500", FeedKind.Asn, Pick(asn: "AS64500")));
        Assert.Equal(AppText.CopyLinksNoFortiGateFile("AS64500"), vm.ActionText);

        WriteFile("modsecurity/AS64501_ipv4.txt");
        vm = await PressAsync(Feed("AS64501", FeedKind.Asn, Pick(asn: "AS64501"), retired: true));
        Assert.Equal(AppText.CopyLinksNoFortiGateFile("AS64501"), vm.ActionText);
        Assert.Null(_ui.ClipboardText);
    }

    [Fact]
    public async Task A_copy_that_throws_gives_the_failure_line()
    {
        _ui.FailClipboard = true;
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal(AppText.CopyLinksFailed, vm.ActionText);
        Assert.True(vm.IsActionWarning);
    }

    // ---- the links ----

    [Fact]
    public async Task A_live_feed_copies_its_FortiGate_proof_files_sorted_one_per_line_with_LF()
    {
        SavedFeedsViewModel vm = await PressAsync(Live());

        BlobReadLink link = BlobLinks.CheckReadLink(ReadLink, Now).Link!;
        Assert.Equal(BlobLinks.ConnectorLink(link, "fortigate/AS64500_ipv4.txt") + "\n"
                     + BlobLinks.ConnectorLink(link, "fortigate/AS64500_ipv6.txt"), _ui.ClipboardText);
        Assert.DoesNotContain("\r", _ui.ClipboardText);
        Assert.Contains("sig=SENTINEL", _ui.ClipboardText);
        Assert.Equal("Copied 2 links for AS64500", vm.ActionText);
        Assert.False(vm.IsActionWarning);
    }

    [Fact]
    public async Task A_retired_feed_copies_only_its_FortiGate_files_that_exist()
    {
        WriteFile("fortigate/AS64500_ipv4.txt");
        WriteFile("fortigate/AS64500.txt");
        WriteFile("modsecurity/AS64500_ipv6.txt");
        SavedFeed retired = Feed("AS64500", FeedKind.Asn, Pick(asn: "AS64500"), retired: true);
        SavedFeedsViewModel vm = await PressAsync(retired);

        BlobReadLink link = BlobLinks.CheckReadLink(ReadLink, Now).Link!;
        Assert.Equal(BlobLinks.ConnectorLink(link, "fortigate/AS64500_ipv4.txt") + "\n"
                     + BlobLinks.ConnectorLink(link, "fortigate/AS64500.txt"), _ui.ClipboardText);
        Assert.Equal("Copied 2 links for AS64500", vm.ActionText);
    }

    [Fact]
    public async Task One_file_copies_one_link()
    {
        SavedFeedsViewModel vm = await PressAsync(Live("AS64500", "fortigate/AS64500.txt"));

        Assert.DoesNotContain("\n", _ui.ClipboardText);
        Assert.Equal("Copied 1 link for AS64500", vm.ActionText);
    }

    // ---- cautions, one at a time ----

    [Fact]
    public async Task A_link_over_the_FortiGate_limit_is_a_caution()
    {
        _readLink = Container + "?sv=2026-04-06&sr=c&sp=r&se=2099-01-01&rscd=" + new string('a', 420) + "&sig=SENTINEL";
        Assert.NotNull(BlobLinks.CheckReadLink(_readLink, Now).Link);
        SavedFeedsViewModel vm = await PressAsync(Live("AS64500", "fortigate/AS64500.txt"));

        Assert.True(_ui.ClipboardText!.Length > BlobLinks.ConnectorLinkMaxLength);
        Assert.Equal("Copied 1 link for AS64500. 1 link is longer than the 511 characters a FortiGate accepts.",
            vm.ActionText);
        Assert.True(vm.IsActionWarning);
    }

    [Fact]
    public async Task A_read_link_on_another_container_than_the_upload_links_is_a_caution()
    {
        _blob.CurrentContainer = "https://acct.blob.core.windows.net/other";
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal("Copied 2 links for AS64500. The read link is for another container than the upload link's.",
            vm.ActionText);
        Assert.True(vm.IsActionWarning);
        Assert.NotNull(_ui.ClipboardText);
    }

    [Fact]
    public async Task No_upload_link_saved_is_a_caution()
    {
        _blob.HasUploadLink = false;
        _blob.CurrentContainer = null;
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal("Copied 2 links for AS64500. No upload link is saved.", vm.ActionText);
        Assert.True(vm.IsActionWarning);
    }

    [Fact]
    public async Task A_saved_upload_link_the_record_has_not_taken_is_a_caution_of_its_own()
    {
        _blob.CurrentContainer = null;
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal("Copied 2 links for AS64500. The upload link hasn't passed a Test, so nothing is uploaded yet.",
            vm.ActionText);
        Assert.True(vm.IsActionWarning);
    }

    [Fact]
    public async Task The_not_uploaded_caution_asks_about_the_read_links_container_and_each_files_key()
    {
        _blob.UploadedKeys = [(Container, "fortigate/AS64500_ipv4.txt"), (Container + "x", "fortigate/AS64500_ipv6.txt")];
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal("Copied 2 links for AS64500. 1 file hasn't been uploaded to that container yet.", vm.ActionText);
    }

    [Fact]
    public async Task The_not_uploaded_caution_asks_the_read_links_container_not_the_upload_links()
    {
        _blob.CurrentContainer = "https://acct.blob.core.windows.net/other";
        _blob.UploadedKeys = [(Container, "fortigate/AS64500_ipv4.txt"), (Container, "fortigate/AS64500_ipv6.txt")];
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal("Copied 2 links for AS64500. The read link is for another container than the upload link's.",
            vm.ActionText);
    }

    [Fact]
    public async Task A_file_with_no_recorded_upload_there_is_a_caution()
    {
        _blob.Uploaded = false;
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal("Copied 2 links for AS64500. 2 files haven't been uploaded to that container yet.", vm.ActionText);
        Assert.True(vm.IsActionWarning);
    }

    [Fact]
    public async Task Every_caution_at_once_keeps_the_count_first()
    {
        _readLink = Container + "?sv=2026-04-06&sr=c&sp=r&se=2099-01-01&rscd=" + new string('a', 420) + "&sig=SENTINEL";
        _blob.CurrentContainer = "https://acct.blob.core.windows.net/other";
        _blob.Uploaded = false;
        SavedFeedsViewModel vm = await PressAsync(Live());

        Assert.Equal("Copied 2 links for AS64500. 2 links are longer than the 511 characters a FortiGate accepts. The "
                     + "read link is for another container than the upload link's. 2 files haven't been uploaded to that "
                     + "container yet.", vm.ActionText);
        Assert.True(vm.IsActionWarning);
    }

    [Fact]
    public async Task With_no_publisher_nothing_is_compared_and_the_container_is_a_caution()
    {
        SavedFeedsViewModel vm = await PressAsync(Live(), withBlob: false);

        Assert.Equal("Copied 2 links for AS64500. No upload link is saved.", vm.ActionText);
        Assert.NotNull(_ui.ClipboardText);
    }

    // ---- gating ----

    [Fact]
    public async Task A_press_while_the_gate_is_held_gives_the_busy_line_and_copies_nothing()
    {
        (SavedFeedsViewModel vm, SavedFeedRow row) = await ActiveAsync(Live());
        using (_gate.Hold())
            await vm.CopyLinksCommand.ExecuteAsync(row);

        Assert.Equal(AppText.CopyLinksBusy, vm.ActionText);
        Assert.Null(_ui.ClipboardText);
    }

    [Fact]
    public async Task Copy_links_is_off_while_Refresh_all_runs_and_after_dispose_and_names_the_feed()
    {
        (SavedFeedsViewModel vm, SavedFeedRow row) = await ActiveAsync(Live());
        Assert.True(vm.CopyLinksCommand.CanExecute(row));
        Assert.False(vm.CopyLinksCommand.CanExecute(null));
        Assert.Equal("Copy links for AS64500", row.CopyLinksName);

        _gate.SetRefreshing(true);
        Assert.False(vm.CopyLinksCommand.CanExecute(row));
        _gate.SetRefreshing(false);
        Assert.True(vm.CopyLinksCommand.CanExecute(row));

        vm.Dispose();
        Assert.False(vm.CopyLinksCommand.CanExecute(row));
    }

    // ---- the files match the Core's own picks ----

    [Theory]
    [InlineData(FeedKind.Asn, "AS64500")]
    [InlineData(FeedKind.GoogleCloud, "GoogleCloud_us-east1")]
    [InlineData(FeedKind.Azure, "Azure_AzureCloud_westeurope")]
    [InlineData(FeedKind.Aws, "AWS_EC2_all")]
    [InlineData(FeedKind.AbuseIpDbRolling, "AbuseIPDB_rolling")]
    public void A_retired_feeds_files_are_the_retire_writers_FortiGate_files(FeedKind kind, string key)
    {
        foreach (string file in RetiredFeedWriter.RetiredFileKeys(kind, key))
            WriteFile(file);

        Assert.Equal(RetiredFeedWriter.RetiredFileKeys(kind, key).Where(file => file.StartsWith("fortigate/", StringComparison.Ordinal)),
            SavedFeedsViewModel.FortiGateFileKeys(Feed(key, kind, retired: true), _folder.Folder));
    }

    public static IEnumerable<object?[]> Proofs() => new SavedFeedWriteProof?[]
    {
        null,
        Proof("fortigate/AS64500_ipv4.txt"),
        new SavedFeedWriteProof("render=1", new Dictionary<string, string> { ["fortigate/AS64500.txt"] = "ABC" }),
        new SavedFeedWriteProof("render=1\n", new Dictionary<string, string> { ["fortigate/AS64500.txt"] = Hash }),
        Proof("fortigate/../AS64500.txt"),
        Proof("other/AS64500.txt"),
        Proof([.. Enumerable.Range(0, 17).Select(index => $"fortigate/AS{index}.txt")]),
        new SavedFeedWriteProof("render=1", new Dictionary<string, string>()),
    }.Select(proof => new object?[] { proof });

    [Theory]
    [MemberData(nameof(Proofs))]
    public void A_live_feed_has_files_only_when_the_Core_takes_its_proof(SavedFeedWriteProof? proof)
    {
        SavedFeed feed = Feed("AS64500", FeedKind.Asn, Pick(asn: "AS64500")) with { Proof = proof };

        Assert.Equal(SavedFeedWriteProof.IsValid(proof), SavedFeedsViewModel.FortiGateFileKeys(feed, _folder.Folder).Count > 0);
    }
}
