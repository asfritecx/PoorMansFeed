using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using PoorMansFeed.Core;
using PoorMansFeed.Core.AbuseIpDb;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.Config;
using PoorMansFeed.Core.FeedExceptions;
using PoorMansFeed.Core.History;

namespace PoorMansFeed.Tests;

/// <summary>Every store is disposed before a test reads or changes the file, as in ConfigStoreTests.</summary>
public sealed class ConfigStoreBlobUploadsTests : IDisposable
{
    private const string BlobUploadsKey = "blob_uploads";
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _temp = new();
    private readonly AppPaths _paths;
    private readonly InMemorySecretStore _secrets = new();
    private readonly ConfigKeyStore _keys;
    private readonly FakeTimeProvider _time = new(Now);

    public ConfigStoreBlobUploadsTests()
    {
        _paths = new AppPaths(_temp.Path, _temp.File("exports"));
        _keys = new ConfigKeyStore(_secrets);
    }

    public void Dispose() => _temp.Dispose();

    private string ConfigFile => _temp.File("config.db");

    private static BlobUploadRecord WithTarget(BlobUploadRecord record) =>
        record.With(BlobUploadRecordTests.Target()).WithCurrent(new BlobCurrentLink(BlobUploadRecordTests.Feeds, BlobUploadRecordTests.HashB, "p"));

    [Fact]
    public void A_new_file_has_no_value_and_an_empty_record()
    {
        using (ConfigStore store = Open())
        {
            Assert.Same(BlobUploadRecord.Empty, store.Snapshot.BlobUploads);
            Assert.Same(BlobUploadRecord.Empty, store.BlobUploads);
        }

        Assert.False(ConfigStoreTests.Metadata(ConfigFile).ContainsKey(BlobUploadsKey));
    }

    [Fact]
    public void A_change_is_sealed_as_text_and_read_back_after_a_reopen()
    {
        string json;
        using (ConfigStore store = Open())
        {
            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(WithTarget));
            json = Encoding.UTF8.GetString(store.BlobUploads.ToJson());
            Assert.Same(store.BlobUploads, store.Snapshot.BlobUploads);
        }

        Assert.Equal(["text"], ConfigStoreTests.Strings(ConfigFile, $"SELECT typeof(value) FROM metadata WHERE key = '{BlobUploadsKey}';"));
        using (ConfigSeal seal = TestSeal())
        {
            Assert.True(seal.TryOpen(ConfigSection.BlobUploads, ConfigStore.SchemaVersion,
                                     Convert.FromBase64String(ConfigStoreTests.Metadata(ConfigFile)[BlobUploadsKey]), out byte[]? plain));
            Assert.Equal(json, Encoding.UTF8.GetString(plain));
        }

        using (ConfigStore store = Open())
        {
            Assert.Equal(json, Encoding.UTF8.GetString(store.BlobUploads.ToJson()));
            Assert.Equal(new BlobCurrentLink(BlobUploadRecordTests.Feeds, BlobUploadRecordTests.HashB, "p"), store.BlobUploads.Current);
            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(record => record.Without(BlobUploadRecordTests.Feeds)));
        }

        using (ConfigStore store = Open())
            Assert.Empty(store.BlobUploads.Targets);
    }

    [Fact]
    public void A_record_past_eight_targets_is_read_back_the_same_after_a_reopen()
    {
        static string Container(int i) => $"https://acct{i}.blob.core.windows.net/feeds";
        static BlobUploadRecord PastTheCap(BlobUploadRecord record)
        {
            record = record.WithCurrent(new BlobCurrentLink(Container(0), BlobUploadRecordTests.HashB, "p"));
            for (int i = 0; i < BlobUploadRecord.MaxTargets + 3; i++)
                record = record.With(BlobUploadRecordTests.Target(Container(i), lastUsed: Now.AddHours(i)));
            return record;
        }

        byte[] json;
        using (ConfigStore store = Open())
        {
            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(PastTheCap));
            Assert.Equal(BlobUploadRecord.MaxTargets + 3, store.BlobUploads.Targets.Count);
            Assert.Contains(store.BlobUploads.Targets, target => target.Blobs.Count == 0);
            json = store.BlobUploads.ToJson();
        }

        using (ConfigStore store = Open())
        {
            Assert.NotSame(BlobUploadRecord.Empty, store.BlobUploads);
            Assert.Equal(BlobUploadRecord.MaxTargets + 3, store.BlobUploads.Targets.Count);
            Assert.Equal(json, store.BlobUploads.ToJson());
        }
    }

    [Fact]
    public void A_change_that_gives_the_same_record_writes_nothing()
    {
        using (ConfigStore store = Open())
        {
            ConfigSnapshot snapshot = store.Snapshot;
            store.BeforeCommit = () => throw new SqliteException("disk I/O error", 10);
            int calls = 0;

            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(record =>
            {
                calls++;
                return record.Without(BlobUploadRecordTests.Feeds);
            }));

            Assert.Equal(1, calls);
            Assert.Same(snapshot, store.Snapshot);
        }
        Assert.False(ConfigStoreTests.Metadata(ConfigFile).ContainsKey(BlobUploadsKey));
    }

    [Fact]
    public void A_failed_commit_is_a_storage_error_and_keeps_the_snapshot_and_the_file()
    {
        using (ConfigStore store = Open())
            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(WithTarget));
        string value = ConfigStoreTests.Metadata(ConfigFile)[BlobUploadsKey];

        using (ConfigStore store = Open())
        {
            ConfigSnapshot snapshot = store.Snapshot;
            store.BeforeCommit = () => throw new SqliteException("disk I/O error", 10);

            Assert.Equal(BlobRecordFailure.StorageError, store.ChangeBlobUploads(record => record.Without(BlobUploadRecordTests.Feeds)));
            Assert.Same(snapshot, store.Snapshot);
        }

        Assert.Equal(value, ConfigStoreTests.Metadata(ConfigFile)[BlobUploadsKey]);
        using (ConfigStore store = Open())
            Assert.Single(store.BlobUploads.Targets);
    }

    [Fact]
    public void A_closed_store_gives_a_storage_error_and_calls_nothing()
    {
        ConfigStore store = Open();
        store.Dispose();

        Assert.Equal(BlobRecordFailure.StorageError, store.ChangeBlobUploads(_ => throw new InvalidOperationException("not called")));
    }

    [Fact]
    public void Saves_of_the_rest_leave_the_record_and_a_change_leaves_the_rest()
    {
        using (ConfigStore store = Open())
        {
            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(WithTarget));
            Assert.Equal(SavedFeedsFailure.None, store.ApplySavedFeed("AS15169", FeedKind.Asn,
                                                                      new SavedFeedIntent.Written(SavedFeedListTests.AsnPick()), Now));
            Assert.Equal([10], store.AssignRuleIds(["a.txt"], 10).RuleIds);
        }
        string value = ConfigStoreTests.Metadata(ConfigFile)[BlobUploadsKey];

        using (ConfigStore store = Open())
        {
            Assert.True(store.SaveSettings(new UserSettings { IPv6Enabled = false, BlobReadLink = "https://acct.blob.core.windows.net/feeds?sig=x" }));
            Assert.True(store.SaveExceptions(ExceptionList.Create([ExceptionEntryTests.Entry("192.0.2.0/24", "Office")])));
            Assert.True(store.TryRecordAnswer(new AbuseRateLimit(5, 4, null), Now, countDownload: true));
            Assert.Equal([11], store.AssignRuleIds(["b.txt"], 10).RuleIds);
            Assert.Equal(SavedFeedsFailure.None, store.RemoveSavedFeed("AS15169"));
        }
        Assert.Equal(value, ConfigStoreTests.Metadata(ConfigFile)[BlobUploadsKey]);
        Dictionary<string, byte[]> rows = ConfigStoreTests.Blobs(ConfigFile);
        Dictionary<string, string> metadata = ConfigStoreTests.Metadata(ConfigFile);

        using (ConfigStore store = Open())
            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(record => record.Without(BlobUploadRecordTests.Feeds)));

        Dictionary<string, byte[]> after = ConfigStoreTests.Blobs(ConfigFile);
        Assert.Equal(rows.Keys.Order(), after.Keys.Order());
        foreach (string name in rows.Keys)
            Assert.Equal(rows[name], after[name]);
        Dictionary<string, string> afterMetadata = ConfigStoreTests.Metadata(ConfigFile);
        Assert.NotEqual(value, afterMetadata[BlobUploadsKey]);
        Assert.Equal(metadata["modsecurity_rule_ids"], afterMetadata["modsecurity_rule_ids"]);
        Assert.Equal(metadata["saved_feeds"], afterMetadata["saved_feeds"]);
    }

    [Fact]
    public void A_later_version_is_newer_kept_and_refuses_every_change()
    {
        Open().Dispose();
        string value;
        using (ConfigSeal seal = TestSeal())
            value = Convert.ToBase64String(seal.Seal(ConfigSection.BlobUploads, ConfigStore.SchemaVersion, """{"version":2,"anything":1}"""u8));
        SetValue(value);

        using (ConfigStore store = Open())
        {
            Assert.Same(BlobUploadRecord.Newer, store.BlobUploads);
            Assert.Equal(BlobRecordFailure.Newer, store.ChangeBlobUploads(_ => throw new InvalidOperationException("not called")));
            Assert.True(store.SaveSettings(new UserSettings { AbuseIpDbKeepDays = 46 }));
            Assert.Equal(SavedFeedsFailure.None, store.ApplySavedFeed("AS15169", FeedKind.Asn,
                                                                      new SavedFeedIntent.Written(SavedFeedListTests.AsnPick()), Now));
        }

        Assert.Equal(value, ConfigStoreTests.Metadata(ConfigFile)[BlobUploadsKey]);
        using (ConfigStore store = Open())
            Assert.Same(BlobUploadRecord.Newer, store.BlobUploads);
    }

    [Theory]
    [InlineData("another file")]
    [InlineData("the saved feeds' seal")]
    [InlineData("not base64")]
    [InlineData("one byte changed")]
    [InlineData("unreadable json")]
    [InlineData("version 0")]
    [InlineData("an unknown property")]
    [InlineData("empty")]
    public void Any_other_value_this_build_cant_read_is_empty_and_the_next_change_replaces_it(string change)
    {
        using (ConfigStore store = Open())
            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(WithTarget));
        string unusable = Unusable(change);
        SetValue(unusable);

        using (ConfigStore store = Open())
        {
            Assert.Same(BlobUploadRecord.Empty, store.BlobUploads);
            // An unchanged record writes nothing, so the value stays until a change gives a new one
            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(record => record));
        }
        Assert.Equal(unusable, ConfigStoreTests.Metadata(ConfigFile)[BlobUploadsKey]);

        using (ConfigStore store = Open())
            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(WithTarget));

        using (ConfigStore store = Open())
            Assert.Equal(BlobUploadRecordTests.Feeds, Assert.Single(store.BlobUploads.Targets).Container);
    }

    [Fact]
    public void Start_fresh_forgets_the_record()
    {
        using (ConfigStore first = Open())
            Assert.Equal(BlobRecordFailure.None, first.ChangeBlobUploads(WithTarget));
        byte[] blob = ConfigStoreTests.Blobs(ConfigFile)["settings"];
        blob[^1] ^= 0x01;
        ConfigStoreTests.SetBlob(ConfigFile, "settings", blob);
        Assert.Equal(ConfigOpenState.KeyMismatch, ConfigStore.TryOpen(_paths, _keys, _time, false, out ConfigStore? failed));
        Assert.Null(failed);

        Assert.Equal(ConfigOpenState.Opened,
                     ConfigStore.StartFresh(_paths, _keys, _time, ConfigOpenState.KeyMismatch, out ConfigStore? store));
        using (store)
            Assert.Same(BlobUploadRecord.Empty, store!.BlobUploads);

        Assert.False(ConfigStoreTests.Metadata(ConfigFile).ContainsKey(BlobUploadsKey));
        Assert.True(ConfigStoreTests.Metadata(_temp.File("config.unreadable.db")).ContainsKey(BlobUploadsKey));
    }

    [Fact]
    public void A_file_with_a_record_is_still_current_to_this_builds_checks()
    {
        using (ConfigStore store = Open())
            Assert.Equal(BlobRecordFailure.None, store.ChangeBlobUploads(WithTarget));

        Assert.Equal("1", ConfigStoreTests.Metadata(ConfigFile)["schema_version"]);
        Assert.Equal(["accounting", "exceptions", "settings"],
                     ConfigStoreTests.Strings(ConfigFile, "SELECT name FROM sections ORDER BY name;"));
    }

    [Fact]
    public void The_section_name_is_fixed() =>
        Assert.Equal("blob_uploads", ConfigSeal.SectionName(ConfigSection.BlobUploads));

    private ConfigStore Open()
    {
        Assert.Equal(ConfigOpenState.Opened, ConfigStore.TryOpen(_paths, _keys, _time, false, out ConfigStore? store));
        Assert.NotNull(store);
        return store;
    }

    private ConfigSeal TestSeal() => new([.. _secrets.Secret!], ConfigStoreTests.Metadata(ConfigFile)["file_id"]);

    private string Unusable(string change)
    {
        string value = ConfigStoreTests.Metadata(ConfigFile)[BlobUploadsKey];
        switch (change)
        {
            case "another file":
                using (var other = new ConfigSeal([.. _secrets.Secret!], "fedcba9876543210fedcba9876543210"))
                    return Convert.ToBase64String(other.Seal(ConfigSection.BlobUploads, ConfigStore.SchemaVersion,
                                                             """{"version":1,"current":null,"targets":[]}"""u8));
            case "the saved feeds' seal":
                using (ConfigSeal seal = TestSeal())
                    return Convert.ToBase64String(seal.Seal(ConfigSection.SavedFeeds, ConfigStore.SchemaVersion,
                                                            """{"version":1,"current":null,"targets":[]}"""u8));
            case "not base64":
                return "not base64!";
            case "one byte changed":
                byte[] blob = Convert.FromBase64String(value);
                blob[^1] ^= 0x01;
                return Convert.ToBase64String(blob);
            case "unreadable json":
                using (ConfigSeal seal = TestSeal())
                    return Convert.ToBase64String(seal.Seal(ConfigSection.BlobUploads, ConfigStore.SchemaVersion, "{\"version\":1,"u8));
            case "version 0":
                using (ConfigSeal seal = TestSeal())
                    return Convert.ToBase64String(seal.Seal(ConfigSection.BlobUploads, ConfigStore.SchemaVersion,
                                                            """{"version":0,"current":null,"targets":[]}"""u8));
            case "an unknown property":
                using (ConfigSeal seal = TestSeal())
                    return Convert.ToBase64String(seal.Seal(ConfigSection.BlobUploads, ConfigStore.SchemaVersion,
                                                            """{"version":1,"current":null,"targets":[],"x":1}"""u8));
            default:
                return "";
        }
    }

    private void SetValue(string value)
    {
        using SqliteConnection conn = ConfigStoreTests.OpenRaw(ConfigFile);
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO metadata (key, value) VALUES ($key, $value);";
        cmd.Parameters.Add("$value", SqliteType.Text).Value = value;
        cmd.Parameters.Add("$key", SqliteType.Text).Value = BlobUploadsKey;
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }
}
