using System.Text;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

public sealed class BlobUploadRecordTests
{
    internal const string Feeds = "https://acct.blob.core.windows.net/feeds";
    internal static readonly string HashA = new('a', 64);
    internal static readonly string HashB = new('b', 64);
    internal static readonly DateTimeOffset Now = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

    internal static BlobTarget Target(string container = Feeds, DateTimeOffset? lastUsed = null,
        IReadOnlyDictionary<string, BlobUpload>? blobs = null, IReadOnlyList<string>? toEmpty = null) =>
        new(container, BlobContainerAccess.Private, Now, lastUsed ?? Now,
            blobs ?? new Dictionary<string, BlobUpload> { ["fortigate/AS13335_ipv4.txt"] = new(HashA, Now) },
            toEmpty ?? ["fortigate/AbuseIPDB_rolling_ipv4.txt"]);

    private static string Json(BlobUploadRecord record) => Encoding.UTF8.GetString(record.ToJson());

    private static BlobUploadRecord? Read(string json, out bool newer) =>
        BlobUploadRecord.TryRead(Encoding.UTF8.GetBytes(json), out newer);

    private static BlobUploadRecord? Read(string json) => Read(json, out _);

    private static string Container(int i) => $"https://acct{i}.blob.core.windows.net/feeds";

    // A version-1 value whose one target's parts the caller can swap
    private static string Doc(string current = "null", string container = "\"" + Feeds + "\"", string access = "\"private\"",
        string accessChecked = "1793520000", string lastUsed = "1793520000", string? blobs = null, string toEmpty = "[]",
        string extraRoot = "", string extraTarget = "")
    {
        blobs ??= "[{\"key\":\"fortigate/AS13335_ipv4.txt\",\"sha256\":\"" + HashA + "\",\"uploaded\":1793520000}]";
        return "{\"version\":1,\"current\":" + current + ",\"targets\":[{\"container\":" + container + ",\"access\":" + access
               + ",\"accessChecked\":" + accessChecked + ",\"lastUsed\":" + lastUsed + ",\"blobs\":" + blobs
               + ",\"toEmpty\":" + toEmpty + extraTarget + "}]" + extraRoot + "}";
    }

    [Fact]
    public void Empty_has_no_current_link_and_no_targets_and_writes_version_1()
    {
        Assert.False(BlobUploadRecord.Empty.IsNewer);
        Assert.Null(BlobUploadRecord.Empty.Current);
        Assert.Empty(BlobUploadRecord.Empty.Targets);
        Assert.Equal("""{"version":1,"current":null,"targets":[]}""", Json(BlobUploadRecord.Empty));
    }

    [Fact]
    public void A_record_round_trips_with_its_current_link_and_writes_the_documented_shape()
    {
        var current = new BlobCurrentLink(Feeds, HashB, "feed-policy");
        BlobUploadRecord record = BlobUploadRecord.Empty
            .With(Target(blobs: new Dictionary<string, BlobUpload>
            {
                ["modsecurity/AS13335_ipv4.txt"] = new(HashB, Now.AddMinutes(1)),
                ["fortigate/AS13335_ipv4.txt"] = new(HashA, Now),
            }, toEmpty: ["modsecurity/AbuseIPDB_rolling_ipv4.txt", "fortigate/AbuseIPDB_rolling_ipv4.txt"]))
            .WithCurrent(current);

        string json = Json(record);
        Assert.Equal(
            "{\"version\":1,\"current\":{\"container\":\"" + Feeds + "\",\"signatureHash\":\"" + HashB + "\",\"policyId\":\"feed-policy\"},"
            + "\"targets\":[{\"container\":\"" + Feeds + "\",\"access\":\"private\",\"accessChecked\":1793610000,\"lastUsed\":1793610000,"
            + "\"blobs\":[{\"key\":\"fortigate/AS13335_ipv4.txt\",\"sha256\":\"" + HashA + "\",\"uploaded\":1793610000},"
            + "{\"key\":\"modsecurity/AS13335_ipv4.txt\",\"sha256\":\"" + HashB + "\",\"uploaded\":1793610060}],"
            + "\"toEmpty\":[\"fortigate/AbuseIPDB_rolling_ipv4.txt\",\"modsecurity/AbuseIPDB_rolling_ipv4.txt\"]}]}",
            json);

        BlobUploadRecord? read = BlobUploadRecord.TryRead(record.ToJson(), out bool newer);
        Assert.NotNull(read);
        Assert.False(newer);
        Assert.Equal(current, read.Current);
        BlobTarget target = Assert.Single(read.Targets);
        Assert.Equal(Feeds, target.Container);
        Assert.Equal(BlobContainerAccess.Private, target.Access);
        Assert.Equal(Now, target.AccessCheckedUtc);
        Assert.Equal(Now, target.LastUsedUtc);
        Assert.Equal(new BlobUpload(HashB, Now.AddMinutes(1)), target.Blobs["modsecurity/AS13335_ipv4.txt"]);
        Assert.Equal(2, target.Blobs.Count);
        Assert.Equal(["fortigate/AbuseIPDB_rolling_ipv4.txt", "modsecurity/AbuseIPDB_rolling_ipv4.txt"], target.ToEmpty);
        Assert.Equal(json, Json(read));
    }

    [Theory]
    [InlineData("Untested", "untested")]
    [InlineData("Private", "private")]
    [InlineData("Public", "public")]
    public void Each_access_and_a_null_check_time_and_policy_round_trip(string name, string text)
    {
        BlobContainerAccess access = Enum.Parse<BlobContainerAccess>(name);
        BlobUploadRecord record = BlobUploadRecord.Empty
            .With(Target() with { Access = access, AccessCheckedUtc = null })
            .WithCurrent(new BlobCurrentLink(Feeds, HashA, null));

        string json = Json(record);
        Assert.Contains("\"access\":\"" + text + "\",\"accessChecked\":null", json, StringComparison.Ordinal);
        Assert.Contains("\"policyId\":null", json, StringComparison.Ordinal);
        BlobUploadRecord? read = Read(json);
        Assert.NotNull(read);
        Assert.Equal(access, read.Targets[0].Access);
        Assert.Null(read.Targets[0].AccessCheckedUtc);
        Assert.Null(read.Current!.PolicyId);
    }

    [Fact]
    public void Times_are_kept_in_whole_seconds_in_UTC()
    {
        var local = new DateTimeOffset(2026, 11, 2, 10, 0, 0, 500, TimeSpan.FromHours(1));
        BlobTarget target = BlobUploadRecord.Empty.With(Target(lastUsed: local)).Targets[0];

        Assert.Equal(Now, target.LastUsedUtc);
        Assert.Equal(TimeSpan.Zero, target.LastUsedUtc.Offset);
    }

    [Fact]
    public void Targets_are_ordinal_by_container_and_Find_is_ordinal()
    {
        string upper = "https://acct.blob.core.windows.net/Feeds";
        BlobUploadRecord record = BlobUploadRecord.Empty.With(Target(Feeds)).With(Target(upper)).With(Target(Container(2)));

        Assert.Equal([upper, Feeds, Container(2)], record.Targets.Select(target => target.Container));
        Assert.Equal(upper, record.Find(upper)!.Container);
        Assert.Null(record.Find("https://acct.blob.core.windows.net/FEEDS"));
    }

    [Fact]
    public void With_replaces_the_target_with_the_same_container_and_leaves_the_original_as_it_was()
    {
        BlobUploadRecord first = BlobUploadRecord.Empty.With(Target());
        BlobUploadRecord second = first.With(Target() with { Access = BlobContainerAccess.Public });

        Assert.NotSame(first, second);
        Assert.Equal(BlobContainerAccess.Private, Assert.Single(first.Targets).Access);
        Assert.Equal(BlobContainerAccess.Public, Assert.Single(second.Targets).Access);
    }

    [Fact]
    public void A_target_is_copied_so_a_later_change_to_the_callers_collections_changes_nothing()
    {
        var blobs = new Dictionary<string, BlobUpload> { ["fortigate/a.txt"] = new(HashA, Now) };
        var toEmpty = new List<string> { "fortigate/b.txt" };
        BlobUploadRecord record = BlobUploadRecord.Empty.With(Target(blobs: blobs, toEmpty: toEmpty));

        blobs["fortigate/c.txt"] = new(HashA, Now);
        toEmpty.Add("fortigate/d.txt");

        Assert.Single(record.Targets[0].Blobs);
        Assert.Single(record.Targets[0].ToEmpty);
    }

    [Fact]
    public void Without_removes_a_target_and_gives_the_same_record_when_it_isnt_there()
    {
        BlobUploadRecord record = BlobUploadRecord.Empty.With(Target()).With(Target(Container(1)));

        Assert.Same(record, record.Without(Container(2)));
        BlobUploadRecord without = record.Without(Feeds);
        Assert.Equal([Container(1)], without.Targets.Select(target => target.Container));
        Assert.Equal(2, record.Targets.Count);
    }

    [Fact]
    public void WithCurrent_of_an_equal_link_gives_the_same_record()
    {
        BlobUploadRecord record = BlobUploadRecord.Empty.WithCurrent(new BlobCurrentLink(Feeds, HashA, "p"));

        Assert.Same(record, record.WithCurrent(new BlobCurrentLink(Feeds, HashA, "p")));
        Assert.Same(BlobUploadRecord.Empty, BlobUploadRecord.Empty.WithCurrent(null));
        Assert.Null(record.WithCurrent(null).Current);
        Assert.NotSame(record, record.WithCurrent(new BlobCurrentLink(Feeds, HashA, null)));
    }

    [Fact]
    public void Past_eight_targets_With_drops_the_least_recently_used_but_never_the_new_or_the_current_one()
    {
        BlobUploadRecord record = BlobUploadRecord.Empty;
        for (int i = 0; i < BlobUploadRecord.MaxTargets; i++)
            record = record.With(Target(Container(i), lastUsed: Now.AddHours(i), toEmpty: []));
        record = record.WithCurrent(new BlobCurrentLink(Container(0), HashA, null));

        // Container(0) is the oldest but current, so Container(1) goes
        BlobUploadRecord ninth = record.With(Target(Container(8), lastUsed: Now.AddHours(-5), toEmpty: []));

        Assert.Equal(BlobUploadRecord.MaxTargets, ninth.Targets.Count);
        Assert.NotNull(ninth.Find(Container(0)));
        Assert.Null(ninth.Find(Container(1)));
        Assert.NotNull(ninth.Find(Container(8)));
    }

    [Fact]
    public void Past_eight_targets_a_tie_on_last_use_drops_the_ordinally_first_container()
    {
        BlobUploadRecord record = BlobUploadRecord.Empty;
        for (int i = 0; i < BlobUploadRecord.MaxTargets; i++)
            record = record.With(Target(Container(7 - i), toEmpty: []));

        BlobUploadRecord ninth = record.With(Target(Container(8), toEmpty: []));

        Assert.Null(ninth.Find(Container(0)));
        Assert.NotNull(ninth.Find(Container(1)));
        Assert.NotNull(ninth.Find(Container(8)));
    }

    [Fact]
    public void Past_eight_targets_With_never_drops_a_target_with_blobs_still_to_empty()
    {
        BlobUploadRecord record = BlobUploadRecord.Empty;
        for (int i = 0; i < BlobUploadRecord.MaxTargets; i++)
            record = record.With(Target(Container(i), lastUsed: Now.AddHours(i), toEmpty: i is 1 or 2 ? null : []));
        record = record.WithCurrent(new BlobCurrentLink(Container(0), HashA, null));

        // Container(1) and Container(2) are older but still have blobs to empty, so Container(3) goes
        BlobUploadRecord ninth = record.With(Target(Container(8), lastUsed: Now.AddHours(-5), toEmpty: []));

        Assert.Equal(BlobUploadRecord.MaxTargets, ninth.Targets.Count);
        Assert.NotNull(ninth.Find(Container(0)));
        Assert.Equal(["fortigate/AbuseIPDB_rolling_ipv4.txt"], ninth.Find(Container(1))?.ToEmpty);
        Assert.Equal(["fortigate/AbuseIPDB_rolling_ipv4.txt"], ninth.Find(Container(2))?.ToEmpty);
        Assert.Null(ninth.Find(Container(3)));
        Assert.NotNull(ninth.Find(Container(8)));
    }

    [Fact]
    public void Past_eight_targets_With_keeps_every_queued_target_and_clears_its_uploads_when_none_can_go()
    {
        BlobUploadRecord record = BlobUploadRecord.Empty.WithCurrent(new BlobCurrentLink(Feeds, HashA, null));
        for (int i = 0; i < BlobUploadRecord.MaxTargets; i++)
            record = record.With(Target(Container(i), lastUsed: Now.AddHours(i)) with { Access = BlobContainerAccess.Public });
        BlobTarget[] queued = [.. record.Targets];
        BlobTarget current = Target(Feeds, lastUsed: Now.AddHours(-9), toEmpty: []);
        BlobTarget given = Target(Container(8), lastUsed: Now.AddHours(-5), toEmpty: []);

        BlobUploadRecord ninth = record.With(current);
        BlobUploadRecord tenth = ninth.With(given);

        Assert.Equal(BlobUploadRecord.MaxTargets + 2, tenth.Targets.Count);
        Assert.Equal(current, tenth.Find(Feeds)! with { Blobs = current.Blobs, ToEmpty = current.ToEmpty });
        Assert.Equal(current.Blobs, tenth.Find(Feeds)!.Blobs);
        Assert.Equal(given.Blobs, tenth.Find(Container(8))!.Blobs);
        Assert.All(queued, before =>
        {
            BlobTarget after = tenth.Find(before.Container)!;
            Assert.Empty(after.Blobs);
            Assert.Equal(before.ToEmpty, after.ToEmpty);
            Assert.Equal((before.Access, before.AccessCheckedUtc, before.LastUsedUtc),
                         (after.Access, after.AccessCheckedUtc, after.LastUsedUtc));
        });
        BlobUploadRecord? read = Read(Json(tenth));
        Assert.NotNull(read);
        Assert.Equal(Json(tenth), Json(read));
    }

    private static readonly string[] RollingKeys =
    [
        "fortigate/AbuseIPDB_rolling_ipv4.txt", "fortigate/AbuseIPDB_rolling_ipv6.txt",
        "modsecurity/AbuseIPDB_rolling_ipv4.txt", "modsecurity/AbuseIPDB_rolling_ipv6.txt",
    ];

    private static BlobUploadRecord AssertReadsBack(BlobUploadRecord record)
    {
        byte[] json = record.ToJson();
        BlobUploadRecord? read = BlobUploadRecord.TryRead(json, out bool newer);
        Assert.NotNull(read);
        Assert.False(newer);
        Assert.Equal(json, read.ToJson());
        return record;
    }

    // The publisher's forget of a container that answered 404: kept, but holding nothing
    private static BlobUploadRecord Forgotten(BlobUploadRecord record, string container) =>
        record.With(record.Find(container)! with
        {
            Access = BlobContainerAccess.Untested, AccessCheckedUtc = null,
            Blobs = new Dictionary<string, BlobUpload>(), ToEmpty = [],
        });

    [Fact]
    public void Every_record_With_WithCurrent_Without_and_a_forget_give_past_the_cap_reads_back_the_same()
    {
        BlobUploadRecord record = AssertReadsBack(BlobUploadRecord.Empty.WithCurrent(new BlobCurrentLink(Container(0), HashA, null)));
        for (int i = 0; i < 10; i++)
            record = AssertReadsBack(record.With(Target(Container(i), lastUsed: Now.AddHours(i))));
        Assert.Equal(10, record.Targets.Count);
        Assert.Equal([Container(0), Container(9)],
                     record.Targets.Where(target => target.Blobs.Count > 0).Select(target => target.Container).Order(StringComparer.Ordinal));

        record = AssertReadsBack(record.With(Target(Container(10), lastUsed: Now.AddHours(10), toEmpty: [])));
        record = AssertReadsBack(record.WithCurrent(new BlobCurrentLink(Container(10), HashB, "p")));
        Assert.NotEmpty(record.Find(Container(0))!.Blobs);

        // The old current link's target, still queued, loses its uploads once another target is added
        record = AssertReadsBack(record.With(Target(Container(11), lastUsed: Now.AddHours(11), toEmpty: [])));
        Assert.Empty(record.Find(Container(0))!.Blobs);
        Assert.Equal([RollingKeys[0]], record.Find(Container(0))!.ToEmpty);

        // Current moved to a target already stripped; the old current one has no queue, so it can go
        record = AssertReadsBack(record.WithCurrent(new BlobCurrentLink(Container(5), HashA, null)));
        record = AssertReadsBack(record.With(Target(Container(12), lastUsed: Now.AddHours(12), toEmpty: [])));
        Assert.Null(record.Find(Container(10)));
        Assert.Null(record.Find(Container(11)));
        Assert.NotEmpty(record.Find(Container(12))!.Blobs);
        Assert.Equal(11, record.Targets.Count);

        record = AssertReadsBack(Forgotten(record, Container(3)));
        Assert.Null(record.Find(Container(12)));
        BlobTarget forgotten = record.Find(Container(3))!;
        Assert.Equal((BlobContainerAccess.Untested, 0, 0), (forgotten.Access, forgotten.Blobs.Count, forgotten.ToEmpty.Count));

        record = AssertReadsBack(Forgotten(record, Container(5)));
        record = AssertReadsBack(record.With(Target(Container(13), toEmpty: [])));
        record = AssertReadsBack(record.Without(Container(5)));
        record = AssertReadsBack(record.Without(Container(4)));
        record = AssertReadsBack(record.With(Target(Container(4), lastUsed: Now.AddHours(20))));
        record = AssertReadsBack(record.WithCurrent(null));
        AssertReadsBack(record.With(Target(Container(14), toEmpty: [])));
    }

    [Fact]
    public void A_seeded_walk_of_record_changes_always_reads_back_and_With_loses_no_other_targets_queue()
    {
        var random = new Random(20261209);
        string[] blobKeys = ["fortigate/AS13335_ipv4.txt", "modsecurity/AS13335_ipv4.txt", "fortigate/AWS_ipv4.txt"];
        BlobUploadRecord record = BlobUploadRecord.Empty;
        int most = 0;
        for (int step = 0; step < 4_000; step++)
        {
            string container = Container(random.Next(12));
            BlobUploadRecord before = record;
            switch (random.Next(10))
            {
                case < 6:
                    var blobs = blobKeys.Where(_ => random.Next(2) == 0)
                        .ToDictionary(key => key, _ => new BlobUpload(random.Next(2) == 0 ? HashA : HashB, Now.AddMinutes(random.Next(600))));
                    string[] toEmpty = [.. RollingKeys.Where(_ => random.Next(3) == 0)];
                    var target = new BlobTarget(container, (BlobContainerAccess)random.Next(3), random.Next(2) == 0 ? null : Now,
                                                Now.AddMinutes(random.Next(600)), blobs, toEmpty);
                    record = record.With(target);
                    foreach (BlobTarget other in before.Targets.Where(other => other.Container != container))
                        Assert.Empty(other.ToEmpty.Except(record.Find(other.Container)?.ToEmpty ?? [], StringComparer.Ordinal));
                    break;
                case 6:
                    record = record.WithCurrent(random.Next(4) == 0 ? null : new BlobCurrentLink(container, HashA, null));
                    break;
                case 7:
                    record = record.Without(container);
                    break;
                default:
                    if (record.Find(container) is not null)
                        record = Forgotten(record, container);
                    break;
            }
            AssertReadsBack(record);
            most = Math.Max(most, record.Targets.Count);
        }
        Assert.True(most > BlobUploadRecord.MaxTargets + 2);
    }

    [Fact]
    public void Newer_is_kept_but_never_written_or_changed()
    {
        BlobUploadRecord newer = BlobUploadRecord.Newer;

        Assert.True(newer.IsNewer);
        Assert.Empty(newer.Targets);
        Assert.Null(newer.Find(Feeds));
        Assert.Throws<InvalidOperationException>(() => newer.ToJson());
        Assert.Throws<InvalidOperationException>(() => newer.With(Target()));
        Assert.Throws<InvalidOperationException>(() => newer.WithCurrent(null));
        Assert.Throws<InvalidOperationException>(() => newer.Without(Feeds));
    }

    public static TheoryData<string> BadContainers => new()
    {
        "",
        "feeds",
        "/feeds",
        "ftp://acct.blob.core.windows.net/feeds",
        "file:///tmp/feeds",
        "https://acct.blob.core.windows.net/feeds?sig=x",
        "https://acct.blob.core.windows.net/feeds?",
        "https://acct.blob.core.windows.net/feeds#x",
        "HTTPS://acct.blob.core.windows.net/feeds",
        "https://ACCT.blob.core.windows.net/feeds",
        " https://acct.blob.core.windows.net/feeds",
        "https://acct.blob.core.windows.net/a b",
        "https://acct.blob.core.windows.net/" + new string('x', 2_048),
    };

    [Theory]
    [MemberData(nameof(BadContainers))]
    public void A_bad_container_is_refused_by_With_WithCurrent_and_TryRead(string container)
    {
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target(container)));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.WithCurrent(new BlobCurrentLink(container, HashA, null)));
        string quoted = System.Text.Json.JsonSerializer.Serialize(container);
        Assert.Null(Read(Doc(container: quoted)));
        Assert.Null(Read(Doc(current: "{\"container\":" + quoted + ",\"signatureHash\":\"" + HashA + "\",\"policyId\":null}")));
    }

    [Fact]
    public void A_container_at_2048_characters_is_kept_and_one_over_is_refused()
    {
        string root = "https://acct.blob.core.windows.net/";
        string longest = root + new string('x', 2_048 - root.Length);

        Assert.Equal(longest, BlobUploadRecord.Empty.With(Target(longest)).Targets[0].Container);
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target(longest + "x")));
    }

    [Theory]
    [InlineData("AS13335_ipv4.txt")]
    [InlineData("other/AS13335_ipv4.txt")]
    [InlineData("fortigate/AS13335 ipv4.txt")]
    [InlineData("fortigate/AS13335_ipv4.csv")]
    [InlineData("fortigate/../AS13335_ipv4.txt")]
    [InlineData("Fortigate/AS13335_ipv4.txt")]
    [InlineData("fortigate/.txt")]
    public void A_key_that_KeyOf_wouldnt_give_is_refused(string key)
    {
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(
            Target(blobs: new Dictionary<string, BlobUpload> { [key] = new(HashA, Now) })));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target(toEmpty: [key])));
        string quoted = System.Text.Json.JsonSerializer.Serialize(key);
        Assert.Null(Read(Doc(blobs: "[{\"key\":" + quoted + ",\"sha256\":\"" + HashA + "\",\"uploaded\":1}]")));
        Assert.Null(Read(Doc(toEmpty: "[" + quoted + "]")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("gaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void A_hash_that_isnt_64_lower_case_hex_characters_is_refused(string hash)
    {
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(
            Target(blobs: new Dictionary<string, BlobUpload> { ["fortigate/a.txt"] = new(hash, Now) })));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.WithCurrent(new BlobCurrentLink(Feeds, hash, null)));
        Assert.Null(Read(Doc(blobs: "[{\"key\":\"fortigate/a.txt\",\"sha256\":\"" + hash + "\",\"uploaded\":1}]")));
        Assert.Null(Read(Doc(current: "{\"container\":\"" + Feeds + "\",\"signatureHash\":\"" + hash + "\",\"policyId\":null}")));
    }

    [Fact]
    public void A_time_before_1970_is_refused()
    {
        DateTimeOffset early = DateTimeOffset.UnixEpoch.AddSeconds(-1);

        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target(lastUsed: early)));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target() with { AccessCheckedUtc = early }));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(
            Target(blobs: new Dictionary<string, BlobUpload> { ["fortigate/a.txt"] = new(HashA, early) })));
        Assert.NotNull(BlobUploadRecord.Empty.With(Target(lastUsed: DateTimeOffset.UnixEpoch)));
        Assert.NotNull(BlobUploadRecord.Empty.With(Target(lastUsed: DateTimeOffset.MaxValue)));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("253402300800")]
    [InlineData("1.5")]
    [InlineData("\"1793520000\"")]
    public void A_bad_time_is_refused_by_TryRead(string time)
    {
        Assert.Null(Read(Doc(lastUsed: time)));
        Assert.Null(Read(Doc(accessChecked: time)));
        Assert.Null(Read(Doc(blobs: "[{\"key\":\"fortigate/a.txt\",\"sha256\":\"" + HashA + "\",\"uploaded\":" + time + "}]")));
        Assert.NotNull(Read(Doc(lastUsed: "253402300799")));
        Assert.NotNull(Read(Doc(lastUsed: "0")));
    }

    [Fact]
    public void A_duplicate_ToEmpty_key_is_refused()
    {
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target(toEmpty: ["fortigate/a.txt", "fortigate/a.txt"])));
        Assert.Null(Read(Doc(toEmpty: "[\"fortigate/a.txt\",\"fortigate/a.txt\"]")));
    }

    [Fact]
    public void More_than_4096_blobs_or_ToEmpty_keys_are_refused()
    {
        Dictionary<string, BlobUpload> Blobs(int count) =>
            Enumerable.Range(0, count).ToDictionary(i => $"fortigate/f{i}.txt", _ => new BlobUpload(HashA, Now));
        List<string> Keys(int count) => [.. Enumerable.Range(0, count).Select(i => $"fortigate/f{i}.txt")];

        BlobUploadRecord full = BlobUploadRecord.Empty.With(
            Target(blobs: Blobs(BlobUploadRecord.MaxBlobsPerTarget), toEmpty: Keys(BlobUploadRecord.MaxBlobsPerTarget)));
        Assert.NotNull(BlobUploadRecord.TryRead(full.ToJson(), out _));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target(blobs: Blobs(BlobUploadRecord.MaxBlobsPerTarget + 1))));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target(toEmpty: Keys(BlobUploadRecord.MaxBlobsPerTarget + 1))));

        string blobs = "[" + string.Join(",", Enumerable.Range(0, BlobUploadRecord.MaxBlobsPerTarget + 1)
            .Select(i => "{\"key\":\"fortigate/f" + i + ".txt\",\"sha256\":\"" + HashA + "\",\"uploaded\":1}")) + "]";
        Assert.Null(Read(Doc(blobs: blobs)));
        string toEmpty = "[" + string.Join(",", Keys(BlobUploadRecord.MaxBlobsPerTarget + 1).Select(key => "\"" + key + "\"")) + "]";
        Assert.Null(Read(Doc(toEmpty: toEmpty)));
    }

    [Fact]
    public void A_policy_id_that_is_empty_or_isnt_text_is_refused()
    {
        // Built here, because a theory's data would turn the lone surrogate into a replacement character
        foreach (string policy in new[] { "", "p" + (char)0xD800, (char)0xDC00 + "p", "p" + (char)0xD800 + "p" })
            Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.WithCurrent(new BlobCurrentLink(Feeds, HashA, policy)));
        Assert.NotNull(BlobUploadRecord.Empty.WithCurrent(new BlobCurrentLink(Feeds, HashA, "p" + (char)0xD83D + (char)0xDE00)).Current);
    }

    [Fact]
    public void A_policy_id_of_any_characters_up_to_2048_is_kept_and_one_over_is_refused()
    {
        string policy = "\u00e9 \"/\\" + new string('p', 2_048 - 5);
        BlobUploadRecord record = BlobUploadRecord.Empty.WithCurrent(new BlobCurrentLink(Feeds, HashA, policy));

        Assert.Equal(policy, BlobUploadRecord.TryRead(record.ToJson(), out _)!.Current!.PolicyId);
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.WithCurrent(new BlobCurrentLink(Feeds, HashA, policy + "p")));
        Assert.Null(Read("{\"version\":1,\"current\":{\"container\":\"" + Feeds + "\",\"signatureHash\":\"" + HashA
                         + "\",\"policyId\":\"\"},\"targets\":[]}"));
        Assert.Null(Read("{\"version\":1,\"current\":{\"container\":\"" + Feeds + "\",\"signatureHash\":\"" + HashA
                         + "\",\"policyId\":\"" + new string('p', 2_049) + "\"},\"targets\":[]}"));
    }

    [Fact]
    public void A_null_target_or_part_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => BlobUploadRecord.Empty.With(null!));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target() with { Blobs = null! }));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target() with { ToEmpty = null! }));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target(toEmpty: [null!])));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(
            Target(blobs: new Dictionary<string, BlobUpload> { ["fortigate/a.txt"] = null! })));
        Assert.Throws<ArgumentException>(() => BlobUploadRecord.Empty.With(Target() with { Access = (BlobContainerAccess)7 }));
    }

    [Fact]
    public void A_later_version_is_newer_and_nothing_else_is_read()
    {
        Assert.Null(Read("""{"version":2,"anything":[1,2,3]}""", out bool newer));
        Assert.True(newer);
        Assert.Null(Read("""{"anything":true,"version":7}""", out newer));
        Assert.True(newer);
    }

    [Theory]
    [InlineData("""{"version":0,"current":null,"targets":[]}""")]
    [InlineData("""{"version":-1,"current":null,"targets":[]}""")]
    [InlineData("""{"version":"1","current":null,"targets":[]}""")]
    [InlineData("""{"version":1.5,"current":null,"targets":[]}""")]
    [InlineData("""{"current":null,"targets":[]}""")]
    [InlineData("""{"version":1,"version":1,"current":null,"targets":[]}""")]
    [InlineData("""[1]""")]
    [InlineData("""null""")]
    [InlineData("""{"version":1,""")]
    [InlineData("")]
    public void A_value_that_isnt_a_versioned_object_or_is_below_1_is_refused_and_not_newer(string json)
    {
        Assert.Null(Read(json, out bool newer));
        Assert.False(newer);
    }

    [Theory]
    [InlineData("""{"version":1,"current":null,"targets":[],"extra":1}""")]
    [InlineData("""{"version":1,"targets":[]}""")]
    [InlineData("""{"version":1,"current":null}""")]
    [InlineData("""{"version":1,"current":null,"targets":{}}""")]
    [InlineData("""{"version":1,"current":[],"targets":[]}""")]
    [InlineData("""{"version":1,"current":null,"targets":[null]}""")]
    public void At_version_1_an_unknown_missing_or_mistyped_root_property_is_refused(string json)
    {
        Assert.Null(Read(json, out bool newer));
        Assert.False(newer);
    }

    [Fact]
    public void At_version_1_an_unknown_missing_or_mistyped_inner_property_is_refused()
    {
        Assert.NotNull(Read(Doc()));
        Assert.Null(Read(Doc(extraTarget: ",\"extra\":1")));
        Assert.Null(Read(Doc(access: "\"Private\"")));
        Assert.Null(Read(Doc(access: "1")));
        Assert.Null(Read(Doc(access: "\"hidden\"")));
        Assert.Null(Read(Doc(toEmpty: "null")));
        Assert.Null(Read(Doc(toEmpty: "[1]")));
        Assert.Null(Read(Doc(blobs: "{}")));
        Assert.Null(Read(Doc(blobs: "[{\"key\":\"fortigate/a.txt\",\"sha256\":\"" + HashA + "\"}]")));
        Assert.Null(Read(Doc(blobs: "[{\"key\":\"fortigate/a.txt\",\"sha256\":\"" + HashA + "\",\"uploaded\":1,\"size\":1}]")));
        Assert.Null(Read(Doc(current: "{\"container\":\"" + Feeds + "\",\"signatureHash\":\"" + HashA + "\"}")));
        Assert.Null(Read(Doc(current: "{\"container\":\"" + Feeds + "\",\"signatureHash\":\"" + HashA + "\",\"policyId\":1}")));
        Assert.Null(Read(Doc(current: "{\"container\":\"" + Feeds + "\",\"signatureHash\":\"" + HashA + "\",\"policyId\":null,\"sig\":\"x\"}")));
        Assert.Null(Read(Doc(lastUsed: "null")));
    }

    [Fact]
    public void A_duplicate_container_or_blob_key_is_refused()
    {
        string target = Doc()[("{\"version\":1,\"current\":null,\"targets\":[".Length)..^2];
        Assert.Null(Read("{\"version\":1,\"current\":null,\"targets\":[" + target + "," + target + "]}"));

        string blob = "{\"key\":\"fortigate/a.txt\",\"sha256\":\"" + HashA + "\",\"uploaded\":1}";
        Assert.Null(Read(Doc(blobs: "[" + blob + "," + blob + "]")));
    }

    [Fact]
    public void More_than_eight_targets_are_read_only_while_the_extras_are_queued_and_hold_no_uploads()
    {
        BlobUploadRecord record = BlobUploadRecord.Empty;
        for (int i = 0; i < BlobUploadRecord.MaxTargets; i++)
            record = record.With(Target(Container(i), toEmpty: []));
        string json = Json(record);
        var noBlobs = new Dictionary<string, BlobUpload>();
        string Extra(BlobTarget target) =>
            Json(BlobUploadRecord.Empty.With(target))["{\"version\":1,\"current\":null,\"targets\":[".Length..^2];

        Assert.NotNull(Read(json[..^2] + "," + Extra(Target(Container(8), blobs: noBlobs)) + "]}"));
        Assert.Null(Read(json[..^2] + "," + Extra(Target(Container(8), blobs: noBlobs, toEmpty: [])) + "]}"));
    }

    [Fact]
    public void More_than_eight_targets_are_refused()
    {
        BlobUploadRecord record = BlobUploadRecord.Empty;
        for (int i = 0; i < BlobUploadRecord.MaxTargets; i++)
            record = record.With(Target(Container(i)));
        string json = Json(record);
        Assert.NotNull(Read(json));

        string ninth = Json(BlobUploadRecord.Empty.With(Target(Container(8))));
        string ninthTarget = ninth["{\"version\":1,\"current\":null,\"targets\":[".Length..^2];
        Assert.Null(Read(json[..^2] + "," + ninthTarget + "]}"));
    }

    [Fact]
    public void A_value_over_the_size_limit_is_refused_before_it_is_parsed()
    {
        byte[] json = new byte[BlobUploadRecord.MaxJsonBytes + 1];
        Encoding.UTF8.GetBytes("""{"version":2}""").CopyTo(json, 0);
        Array.Fill(json, (byte)' ', 13, json.Length - 13);

        Assert.Null(BlobUploadRecord.TryRead(json, out bool newer));
        Assert.False(newer);
    }
}
