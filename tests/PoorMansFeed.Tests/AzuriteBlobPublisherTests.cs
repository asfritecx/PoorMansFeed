using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using PoorMansFeed.Core;
using PoorMansFeed.Core.AbuseIpDb;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.History;

namespace PoorMansFeed.Tests;

/// <summary>
/// The publisher against a throwaway Azurite on 127.0.0.1, with the endpoint, account and key from the environment.
/// An assertion names an enum, a count or a key, never a link, a SAS or the key.
/// </summary>
public sealed class AzuriteBlobPublisherTests : IDisposable
{
    private const string SkipReason = "Needs a running Azurite: set POORMANSFEED_AZURITE_TESTS=1 with the "
                                      + "POORMANSFEED_AZURITE_BLOB_ENDPOINT, POORMANSFEED_AZURITE_ACCOUNT and POORMANSFEED_AZURITE_KEY variables.";
    private static readonly SavedFeedPick Pick = new("13335", null, false, null, null, null, [], [], [], [], null, null, null);

    private readonly Recording _recording = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
    private readonly HttpClient _http;
    private readonly TempFolder _temp = new();

    public AzuriteBlobPublisherTests() => _http = new HttpClient(_recording) { Timeout = Timeout.InfiniteTimeSpan };

    private static bool Enabled => Environment.GetEnvironmentVariable("POORMANSFEED_AZURITE_TESTS") == "1";

    public void Dispose()
    {
        _http.Dispose();
        _temp.Dispose();
    }

    private sealed record Azurite(Uri Endpoint, string Account, string Key);

    private static Azurite Settings()
    {
        string endpoint = Environment.GetEnvironmentVariable("POORMANSFEED_AZURITE_BLOB_ENDPOINT") ?? "";
        string account = Environment.GetEnvironmentVariable("POORMANSFEED_AZURITE_ACCOUNT") ?? "";
        string key = Environment.GetEnvironmentVariable("POORMANSFEED_AZURITE_KEY") ?? "";
        if (!Uri.TryCreate(endpoint.TrimEnd('/'), UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttp
            || uri.Host != "127.0.0.1" || account.Length == 0 || key.Length == 0)
        {
            Assert.Fail("The Azurite endpoint must be http on 127.0.0.1, with an account and a key set.");
        }

        return new Azurite(uri!, account, key);
    }

    private string ExportFolder => Path.Combine(_temp.Path, "exports");

    private string Write(string key, string text)
    {
        string path = Path.Combine(ExportFolder, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
        return SavedFeedWriteProof.HashOf(text);
    }

    private static SavedFeed Live(string key, FeedKind kind, IReadOnlyDictionary<string, string> files) =>
        new(key, kind, Pick, DateTimeOffset.UtcNow, null, false, new SavedFeedWriteProof("render=1", files));

    private async Task<byte[]> ReadBackAsync(Azurite azurite, Uri container, string key)
    {
        using HttpRequestMessage get = AzuriteSigning.SharedKeyRequest(HttpMethod.Get,
            new Uri(container.AbsoluteUri + "/" + key), azurite.Account, azurite.Key);
        using HttpResponseMessage response = await _http.SendAsync(get);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }

    /// <summary>A new container, a publisher with a saved link to it, and that link's Test passed private.</summary>
    private async Task<(Azurite Azurite, Uri Container, BlobPublisher Publisher)> TestedPrivateAsync()
    {
        Azurite azurite = Settings();
        string name = ("pmf" + Guid.NewGuid().ToString("N")).ToLowerInvariant()[..35];
        var container = new Uri(azurite.Endpoint.AbsoluteUri + "/" + name);
        using (HttpRequestMessage create = AzuriteSigning.SharedKeyRequest(HttpMethod.Put,
                   new Uri(container.AbsoluteUri + "?restype=container"), azurite.Account, azurite.Key))
        using (HttpResponseMessage created = await _http.SendAsync(create))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var ipinfo = new FakeIpInfoService { Settings = new UserSettings { ExportFolder = ExportFolder, WriteFortigateFeeds = true } };
        var publisher = new BlobPublisher(_http, ipinfo, new CoreOptions { BlobRequestTimeoutSeconds = 30, BlobProbeTimeoutSeconds = 30 },
                                          time, new InMemorySecretStore(), new FakeBlobUploadRecords(), BlobEndpoint.Loopback,
                                          Path.Combine(_temp.Path, "default"));
        string sas = AzuriteSigning.ContainerSas(azurite.Account, name, azurite.Key, "cw", DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(BlobLinkSave.Saved, (await publisher.SaveUploadLinkAsync(container.AbsoluteUri + "?" + sas)).Outcome);
        BlobTestResult test = await publisher.TestAsync(CancellationToken.None);
        Assert.Equal((BlobTestState.Private, BlobUploadFailure.None, false), (test.State, test.Failure, test.UploadLinkCanRead));
        _recording.Clear();
        return (azurite, container, publisher);
    }

    [Fact]
    public async Task A_saved_link_tests_private_uploads_two_feeds_and_then_only_the_changed_file()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        (Azurite azurite, Uri container, BlobPublisher publisher) = await TestedPrivateAsync();

        string asn4 = "# PoorMansFeed - Fortigate Threat Feed\n1.1.1.0/24\n";
        string asn6 = "# PoorMansFeed - Fortigate Threat Feed\n2606:4700::/32\n";
        string rolling4 = "# PoorMansFeed - Fortigate Threat Feed\n8.8.8.8\n";
        string rolling6 = "# PoorMansFeed - Fortigate Threat Feed\n2001:4860::8888\n";
        var asnFiles = new Dictionary<string, string>
        {
            ["fortigate/AS13335_ipv4.txt"] = Write("fortigate/AS13335_ipv4.txt", asn4),
            ["fortigate/AS13335_ipv6.txt"] = Write("fortigate/AS13335_ipv6.txt", asn6),
        };
        var rollingFiles = new Dictionary<string, string>
        {
            [AbuseIpDbFeedWriter.RollingKeys[0]] = Write(AbuseIpDbFeedWriter.RollingKeys[0], rolling4),
            [AbuseIpDbFeedWriter.RollingKeys[1]] = Write(AbuseIpDbFeedWriter.RollingKeys[1], rolling6),
        };

        IReadOnlyDictionary<string, BlobUploadOutcome> first = await publisher.UploadSavedFeedsAsync(
            [Live("AS13335", FeedKind.Asn, asnFiles), Live(AbuseIpDbFeedWriter.FileStem, FeedKind.AbuseIpDbRolling, rollingFiles)],
            CancellationToken.None);

        Assert.All(first.Values, outcome => Assert.Equal((BlobUploadFailure.None, 2, false), (outcome.Failure, outcome.Uploaded, outcome.ProbeUnknown)));
        // The rolling feed waited for the test blob to be put and refused to an anonymous read
        string[] rollingPart = [.. _recording.Seen.SkipWhile(seen => !seen.StartsWith("PUT " + BlobPublisher.TestBlobPath, StringComparison.Ordinal))];
        Assert.Equal(
        [
            "PUT " + BlobPublisher.TestBlobPath + "? 201", "GET " + BlobPublisher.TestBlobPath + " 403",
            "PUT " + AbuseIpDbFeedWriter.RollingKeys[0] + "? 201", "GET " + AbuseIpDbFeedWriter.RollingKeys[0] + " 403",
            "PUT " + AbuseIpDbFeedWriter.RollingKeys[1] + "? 201", "GET " + AbuseIpDbFeedWriter.RollingKeys[1] + " 403",
        ], rollingPart);
        Assert.Equal(4, _recording.Seen.Count(seen => seen.StartsWith("PUT fortigate/AS13335", StringComparison.Ordinal)
                                                   || seen.StartsWith("GET fortigate/AS13335", StringComparison.Ordinal)));
        foreach ((string key, string text) in new[]
                 {
                     ("fortigate/AS13335_ipv4.txt", asn4), ("fortigate/AS13335_ipv6.txt", asn6),
                     (AbuseIpDbFeedWriter.RollingKeys[0], rolling4), (AbuseIpDbFeedWriter.RollingKeys[1], rolling6),
                 })
        {
            Assert.Equal(Encoding.UTF8.GetBytes(text), await ReadBackAsync(azurite, container, key));
            Assert.True(publisher.HasUploaded(container.AbsoluteUri, key), key);
        }

        string changed = "# PoorMansFeed - Fortigate Threat Feed\n1.0.0.0/24\n1.1.1.0/24\n";
        asnFiles["fortigate/AS13335_ipv4.txt"] = Write("fortigate/AS13335_ipv4.txt", changed);
        IReadOnlyDictionary<string, BlobUploadOutcome> second = await publisher.UploadSavedFeedsAsync(
            [Live("AS13335", FeedKind.Asn, asnFiles), Live(AbuseIpDbFeedWriter.FileStem, FeedKind.AbuseIpDbRolling, rollingFiles)],
            CancellationToken.None);

        Assert.All(second.Values, outcome => Assert.Equal(BlobUploadFailure.None, outcome.Failure));
        Assert.Equal((1, 3), (second.Values.Sum(outcome => outcome.Uploaded), second.Values.Sum(outcome => outcome.UpToDate)));
        Assert.Equal(Encoding.UTF8.GetBytes(changed), await ReadBackAsync(azurite, container, "fortigate/AS13335_ipv4.txt"));
    }

    [Fact]
    public async Task A_container_made_public_after_Test_gets_no_AbuseIPDB_entry_and_its_rolling_blobs_are_left_header_only()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        (Azurite azurite, Uri container, BlobPublisher publisher) = await TestedPrivateAsync();
        using (HttpRequestMessage acl = AzuriteSigning.SharedKeyRequest(HttpMethod.Put,
                   new Uri(container.AbsoluteUri + "?restype=container&comp=acl"), azurite.Account, azurite.Key,
                   new Dictionary<string, string> { ["x-ms-blob-public-access"] = "blob" }))
        using (HttpResponseMessage set = await _http.SendAsync(acl))
        {
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        }
        _recording.Clear();

        var rollingFiles = new Dictionary<string, string>
        {
            [AbuseIpDbFeedWriter.RollingKeys[0]] = Write(AbuseIpDbFeedWriter.RollingKeys[0], "# PoorMansFeed - Fortigate Threat Feed\n8.8.8.8\n"),
            [AbuseIpDbFeedWriter.RollingKeys[1]] = Write(AbuseIpDbFeedWriter.RollingKeys[1], "# PoorMansFeed - Fortigate Threat Feed\n2001:4860::8888\n"),
        };
        IReadOnlyDictionary<string, BlobUploadOutcome> outcomes = await publisher.UploadSavedFeedsAsync(
            [Live(AbuseIpDbFeedWriter.FileStem, FeedKind.AbuseIpDbRolling, rollingFiles)], CancellationToken.None);

        BlobUploadOutcome outcome = outcomes[AbuseIpDbFeedWriter.FileStem];
        // No AbuseIPDB blob was read, and each was put header-only, by its key under its type folder
        Assert.DoesNotContain(_recording.Seen, seen => AbuseIpDbFeedWriter.RollingKeys.Any(key =>
            seen.StartsWith("GET " + key, StringComparison.Ordinal)));
        (string Key, byte[] Body)[] rollingPuts =
            [.. _recording.Puts.Where(put => AbuseIpDbFeedWriter.RollingKeys.Contains(put.Key, StringComparer.Ordinal))];
        Assert.Equal(4, rollingPuts.Length);
        Assert.All(rollingPuts, put => Assert.All(Encoding.UTF8.GetString(put.Body).Split('\n')[..^1],
            line => Assert.StartsWith("#", line, StringComparison.Ordinal)));
        Assert.Equal((BlobUploadFailure.ContainerPublic, 0), (outcome.Failure, outcome.Uploaded));
        Assert.Equal(["PUT " + BlobPublisher.TestBlobPath + "? 201", "GET " + BlobPublisher.TestBlobPath + " 200"], _recording.Seen.Take(2));
        int existing = 0;
        foreach (string key in AbuseIpDbFeedWriter.RollingKeys)
        {
            using HttpRequestMessage get = AzuriteSigning.SharedKeyRequest(HttpMethod.Get, new Uri(container.AbsoluteUri + "/" + key),
                                                                           azurite.Account, azurite.Key);
            using HttpResponseMessage response = await _http.SendAsync(get);
            if (response.StatusCode == HttpStatusCode.NotFound)
                continue;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            existing++;
            string text = await response.Content.ReadAsStringAsync();
            Assert.EndsWith("\n", text, StringComparison.Ordinal);
            Assert.All(text.Split('\n')[..^1], line => Assert.StartsWith("#", line, StringComparison.Ordinal));
        }
        Assert.Equal(4, existing);
        Assert.False(publisher.HasUploaded(container.AbsoluteUri, BlobPublisher.TestBlobPath));
    }

    /// <summary>
    /// Each request as its method, its path under the container, "?" when it carried a query, and the status; and each
    /// put's path and body.
    /// </summary>
    private sealed class Recording(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public List<string> Seen { get; } = [];

        public List<(string Key, byte[] Body)> Puts { get; } = [];

        public void Clear()
        {
            lock (Seen)
            {
                Seen.Clear();
                Puts.Clear();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is { } content ? await content.ReadAsByteArrayAsync(cancellationToken) : [];
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            string path = request.RequestUri!.AbsolutePath;
            string underContainer = path.Count(c => c == '/') >= 3 ? path[(path.IndexOf('/', path.IndexOf('/', 1) + 1) + 1)..] : path;
            lock (Seen)
            {
                Seen.Add($"{request.Method.Method} {underContainer}{(request.RequestUri.Query.Length > 0 ? "?" : "")} {(int)response.StatusCode}");
                if (request.Method == HttpMethod.Put)
                    Puts.Add((underContainer, body));
            }
            return response;
        }
    }
}
