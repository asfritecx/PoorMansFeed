using System.Net;
using System.Security.Cryptography;
using System.Text;
using PoorMansFeed.Core;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

/// <summary>
/// Run only against a throwaway Azurite on 127.0.0.1, with the endpoint, account and key from the environment.
/// An assertion names an enum or a status, never a link, a SAS or the key.
/// </summary>
public sealed class AzuriteBlobClientTests : IDisposable
{
    private const string SkipReason = "Needs a running Azurite: set POORMANSFEED_AZURITE_TESTS=1 with the "
                                      + "POORMANSFEED_AZURITE_BLOB_ENDPOINT, POORMANSFEED_AZURITE_ACCOUNT and POORMANSFEED_AZURITE_KEY variables.";
    private const string BlobPath = "fortigate/AS13335_ipv4.txt";
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("# Feed\n1.1.1.0/24\n2.2.2.0/24\n");

    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });

    private static bool Enabled => Environment.GetEnvironmentVariable("POORMANSFEED_AZURITE_TESTS") == "1";

    public void Dispose() => _http.Dispose();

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

    private BlobClient Client() => new(_http, new CoreOptions { BlobRequestTimeoutSeconds = 30 });

    private static string NewContainerName() => ("pmf" + Guid.NewGuid().ToString("N")).ToLowerInvariant()[..35];

    private static Uri ContainerUri(Azurite azurite, string container) => new(azurite.Endpoint.AbsoluteUri + "/" + container);

    private async Task<string> CreateContainerAsync(Azurite azurite, bool isPublic = false)
    {
        string container = NewContainerName();
        var headers = new Dictionary<string, string>();
        if (isPublic)
            headers["x-ms-blob-public-access"] = "blob";
        using HttpRequestMessage request = AzuriteSigning.SharedKeyRequest(HttpMethod.Put,
            new Uri(ContainerUri(azurite, container).AbsoluteUri + "?restype=container"), azurite.Account, azurite.Key, headers);
        using HttpResponseMessage response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return container;
    }

    private static BlobUploadLink Judged(Azurite azurite, string container, string sas, DateTimeOffset now)
    {
        BlobLinkCheck<BlobUploadLink> check =
            BlobLinks.CheckUploadLink(ContainerUri(azurite, container).AbsoluteUri + "?" + sas, now, BlobEndpoint.Loopback);
        Assert.Equal(BlobLinkProblem.None, check.Problem);
        return check.Link!;
    }

    private static BlobUploadLink CwLink(Azurite azurite, string container, string? key = null) =>
        Judged(azurite, container,
            AzuriteSigning.ContainerSas(azurite.Account, container, key ?? azurite.Key, "cw", DateTimeOffset.UtcNow.AddHours(1)),
            DateTimeOffset.UtcNow);

    // The judge refuses a link that can't both create and write, so these rights are built past it
    private static BlobUploadLink UnjudgedLink(Azurite azurite, string container, string permissions)
    {
        DateTimeOffset expires = DateTimeOffset.UtcNow.AddHours(1);
        string sas = AzuriteSigning.ContainerSas(azurite.Account, container, azurite.Key, permissions, expires);
        return new BlobUploadLink(ContainerUri(azurite, container), azurite.Account, container, permissions,
            expires, expiryHasTime: true, namesPolicy: false, sas);
    }

    [Fact]
    public async Task A_new_blob_and_an_overwrite_with_create_and_write_upload()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite);
        BlobUploadLink link = CwLink(azurite, container);

        Assert.Equal(BlobRequestFailure.None, await Client().PutAsync(link, BlobPath, Body, CancellationToken.None));
        Assert.Equal(BlobRequestFailure.None, await Client().PutAsync(link, BlobPath, [.. Body, .. Body], CancellationToken.None));
    }

    [Fact]
    public async Task The_uploaded_blob_holds_the_body_and_its_MD5()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite);

        Assert.Equal(BlobRequestFailure.None,
            await Client().PutAsync(CwLink(azurite, container), BlobPath, Body, CancellationToken.None));

        using HttpRequestMessage get = AzuriteSigning.SharedKeyRequest(HttpMethod.Get,
            new Uri(ContainerUri(azurite, container).AbsoluteUri + "/" + BlobPath), azurite.Account, azurite.Key);
        using HttpResponseMessage response = await _http.SendAsync(get);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Body, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(MD5.HashData(Body), response.Content.Headers.ContentMD5);
        Assert.Equal("text/plain; charset=utf-8", response.Content.Headers.ContentType?.ToString());
    }

    [Fact]
    public async Task An_overwrite_with_create_alone_is_MissingRights()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite);
        Assert.Equal(BlobRequestFailure.None,
            await Client().PutAsync(CwLink(azurite, container), BlobPath, Body, CancellationToken.None));

        Assert.Equal(BlobRequestFailure.MissingRights,
            await Client().PutAsync(UnjudgedLink(azurite, container, "c"), BlobPath, Body, CancellationToken.None));
    }

    [Fact]
    public async Task A_read_only_link_is_MissingRights()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite);

        Assert.Equal(BlobRequestFailure.MissingRights,
            await Client().PutAsync(UnjudgedLink(azurite, container, "r"), BlobPath, Body, CancellationToken.None));
    }

    [Fact]
    public async Task An_expired_link_is_Refused()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite);
        // Judged while it is still valid, then used once its expiry a few seconds ahead has passed
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expires = now.AddSeconds(3);
        BlobUploadLink link = Judged(azurite, container,
            AzuriteSigning.ContainerSas(azurite.Account, container, azurite.Key, "cw", expires), now);
        while (DateTimeOffset.UtcNow < expires.AddSeconds(2))
            await Task.Delay(500);

        Assert.Equal(BlobRequestFailure.Refused, await Client().PutAsync(link, BlobPath, Body, CancellationToken.None));
    }

    [Fact]
    public async Task A_wrong_signature_is_Refused()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite);
        string otherKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

        Assert.Equal(BlobRequestFailure.Refused,
            await Client().PutAsync(CwLink(azurite, container, otherKey), BlobPath, Body, CancellationToken.None));
    }

    [Fact]
    public async Task A_missing_container_is_ContainerNotFound()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();

        Assert.Equal(BlobRequestFailure.ContainerNotFound,
            await Client().PutAsync(CwLink(azurite, NewContainerName()), BlobPath, Body, CancellationToken.None));
    }

    private static BlobUploadLink CwdLink(Azurite azurite, string container) =>
        Judged(azurite, container,
            AzuriteSigning.ContainerSas(azurite.Account, container, azurite.Key, "cwd", DateTimeOffset.UtcNow.AddHours(1)),
            DateTimeOffset.UtcNow);

    [Fact]
    public async Task A_delete_with_the_delete_right_is_None_and_again_NotFound()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite);
        BlobUploadLink link = CwdLink(azurite, container);
        Assert.Equal(BlobRequestFailure.None, await Client().PutAsync(link, BlobPath, Body, CancellationToken.None));

        Assert.Equal(BlobRequestFailure.None, await Client().DeleteAsync(link, BlobPath, CancellationToken.None));
        Assert.Equal(BlobRequestFailure.NotFound, await Client().DeleteAsync(link, BlobPath, CancellationToken.None));
        Assert.Equal(BlobRequestFailure.NotFound,
            await Client().DeleteAsync(CwdLink(azurite, NewContainerName()), BlobPath, CancellationToken.None));
    }

    [Fact]
    public async Task A_delete_with_create_and_write_alone_is_MissingRights()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite);
        BlobUploadLink link = CwLink(azurite, container);
        Assert.Equal(BlobRequestFailure.None, await Client().PutAsync(link, BlobPath, Body, CancellationToken.None));

        Assert.Equal(BlobRequestFailure.MissingRights, await Client().DeleteAsync(link, BlobPath, CancellationToken.None));
    }

    [Fact]
    public async Task A_private_containers_blob_is_NotReadable_anonymously()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite);
        BlobUploadLink link = CwLink(azurite, container);
        Assert.Equal(BlobRequestFailure.None, await Client().PutAsync(link, BlobPath, Body, CancellationToken.None));

        Assert.Equal(BlobAnonymousRead.NotReadable, await Client().ReadAnonymouslyAsync(link, BlobPath, CancellationToken.None));
    }

    [Fact]
    public async Task A_public_containers_blob_is_Readable_anonymously()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite, isPublic: true);
        BlobUploadLink link = CwLink(azurite, container);
        Assert.Equal(BlobRequestFailure.None, await Client().PutAsync(link, BlobPath, Body, CancellationToken.None));

        Assert.Equal(BlobAnonymousRead.Readable, await Client().ReadAnonymouslyAsync(link, BlobPath, CancellationToken.None));
    }

    [Fact]
    public async Task A_stored_policy_link_uploads()
    {
        if (!Enabled) { Assert.Skip(SkipReason); return; }
        Azurite azurite = Settings();
        string container = await CreateContainerAsync(azurite);
        const string policyId = "pmf-upload";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string acl = "<?xml version=\"1.0\" encoding=\"utf-8\"?><SignedIdentifiers><SignedIdentifier><Id>" + policyId
                     + "</Id><AccessPolicy><Start>" + AzuriteSigning.Time(now.AddMinutes(-15)) + "</Start><Expiry>"
                     + AzuriteSigning.Time(now.AddHours(1)) + "</Expiry><Permission>cw</Permission></AccessPolicy>"
                     + "</SignedIdentifier></SignedIdentifiers>";
        using (HttpRequestMessage request = AzuriteSigning.SharedKeyRequest(HttpMethod.Put,
                   new Uri(ContainerUri(azurite, container).AbsoluteUri + "?restype=container&comp=acl"),
                   azurite.Account, azurite.Key, body: Encoding.UTF8.GetBytes(acl), contentType: "application/xml"))
        using (HttpResponseMessage response = await _http.SendAsync(request))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        BlobUploadLink link = Judged(azurite, container,
            AzuriteSigning.ContainerSas(azurite.Account, container, azurite.Key, null, null, policyId), now);
        Assert.True(link.NamesPolicy);

        // A new policy can take up to 30 seconds to apply, and until then its link is refused
        BlobRequestFailure result = BlobRequestFailure.Refused;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            result = await Client().PutAsync(link, BlobPath, Body, CancellationToken.None);
            if (result is not (BlobRequestFailure.Refused or BlobRequestFailure.MissingRights))
                break;
            await Task.Delay(3000);
        }

        Assert.Equal(BlobRequestFailure.None, result);
    }
}
