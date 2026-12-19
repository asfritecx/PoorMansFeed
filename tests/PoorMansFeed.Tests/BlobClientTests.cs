using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using PoorMansFeed.Core;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

public sealed class BlobClientTests : IDisposable
{
    private const string Signature = "c2VudGluZWwtc2lnbmF0dXJl%2Bx%3D";
    private const string LinkText = "https://pmfsentinel.blob.core.windows.net/feeds"
                                    + "?sv=2026-04-06&sr=c&sp=cw&se=2027-06-01T00:00:00Z&sig=" + Signature;
    private const string BlobPath = "fortigate/AS13335_ipv4.txt";
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("# Feed\n1.1.1.0/24\n");

    private readonly StubHttpHandler _handler;
    private readonly HttpClient _http;
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = request => Service(request, HttpStatusCode.Created);

    public BlobClientTests()
    {
        _handler = new StubHttpHandler((request, _) => _respond(request));
        _http = new HttpClient(_handler);
    }

    public void Dispose() => _http.Dispose();

    private static BlobUploadLink Link()
    {
        BlobLinkCheck<BlobUploadLink> check = BlobLinks.CheckUploadLink(LinkText, Now);
        Assert.Equal(BlobLinkProblem.None, check.Problem);
        return check.Link!;
    }

    private BlobClient Client() =>
        new(_http, new CoreOptions { BlobRequestTimeoutSeconds = 300, BlobProbeTimeoutSeconds = 300, UserAgent = "pmf-test/1.0" });

    /// <summary>An answer with no storage service header, as a proxy or another server would send.</summary>
    private static HttpResponseMessage Answer(HttpRequestMessage request, HttpStatusCode status, string? body = null) =>
        new(status) { Content = new StringContent(body ?? ""), RequestMessage = request };

    /// <summary>An answer carrying the storage service's request id.</summary>
    private static HttpResponseMessage Service(HttpRequestMessage request, HttpStatusCode status, string? body = null) =>
        Marked(Answer(request, status, body));

    private static HttpResponseMessage Marked(HttpResponseMessage response)
    {
        response.Headers.TryAddWithoutValidation("x-ms-request-id", "4f1c2b3a-0001-0002-0003-000000000000");
        return response;
    }

    private static HttpResponseMessage Coded(HttpRequestMessage request, HttpStatusCode status, string code)
    {
        HttpResponseMessage response = Answer(request, status);
        response.Headers.TryAddWithoutValidation("x-ms-error-code", code);
        return response;
    }

    private static string ErrorXml(string code) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><Error><Code>" + code + "</Code><Message>No.</Message></Error>";

    [Fact]
    public async Task A_put_sends_the_body_to_the_blob_url_with_exactly_the_upload_headers()
    {
        BlobUploadLink link = Link();

        BlobRequestFailure result = await Client().PutAsync(link, BlobPath, Body, CancellationToken.None);

        Assert.Equal(BlobRequestFailure.None, result);
        Assert.Equal(1, _handler.Calls);
        Assert.Equal(HttpMethod.Put, _handler.Methods[0]);
        Assert.Equal(link.BlobUri(BlobPath).AbsoluteUri, _handler.RequestedUris[0].AbsoluteUri);
        Assert.StartsWith("https://pmfsentinel.blob.core.windows.net/feeds/fortigate/AS13335_ipv4.txt?",
            _handler.RequestedUris[0].AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal(Body, _handler.Bodies[0]);
        IReadOnlyDictionary<string, string> headers = _handler.Headers[0];
        Assert.Equal("BlockBlob", headers["x-ms-blob-type"]);
        Assert.Equal("2026-04-06", headers["x-ms-version"]);
        Assert.Equal("2026-04-06", BlobClient.ServiceVersion);
        Assert.Equal("text/plain; charset=utf-8", headers["Content-Type"]);
        Assert.Equal(Convert.ToBase64String(MD5.HashData(Body)), headers["Content-MD5"]);
        Assert.Equal("pmf-test/1.0", _handler.UserAgents[0]);
        Assert.False(headers.ContainsKey("Authorization"));
        Assert.False(headers.ContainsKey("x-ms-date"));
        Assert.Equal(
            new[] { "Content-MD5", "Content-Type", "User-Agent", "x-ms-blob-type", "x-ms-version" },
            headers.Keys.Where(name => !name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    [Fact]
    public async Task An_anonymous_read_sends_a_get_with_no_query_and_no_authorization()
    {
        _respond = request => Service(request, HttpStatusCode.OK);
        BlobUploadLink link = Link();

        BlobAnonymousRead result = await Client().ReadAnonymouslyAsync(link, BlobPath, CancellationToken.None);

        Assert.Equal(BlobAnonymousRead.Readable, result);
        Assert.Equal(HttpMethod.Get, _handler.Methods[0]);
        Uri sent = _handler.RequestedUris[0];
        Assert.Equal("https://pmfsentinel.blob.core.windows.net/feeds/fortigate/AS13335_ipv4.txt", sent.AbsoluteUri);
        Assert.Equal("", sent.Query);
        Assert.Equal("2026-04-06", _handler.Headers[0]["x-ms-version"]);
        Assert.Equal("pmf-test/1.0", _handler.UserAgents[0]);
        Assert.False(_handler.Headers[0].ContainsKey("Authorization"));
        Assert.Null(_handler.Bodies[0]);
    }

    [Theory]
    [InlineData(201, true, BlobRequestFailure.None)]
    [InlineData(200, true, BlobRequestFailure.ServiceError)]
    [InlineData(202, true, BlobRequestFailure.ServiceError)]
    [InlineData(400, true, BlobRequestFailure.ServiceError)]
    [InlineData(401, true, BlobRequestFailure.Refused)]
    [InlineData(403, true, BlobRequestFailure.Refused)]
    [InlineData(404, true, BlobRequestFailure.ContainerNotFound)]
    [InlineData(409, true, BlobRequestFailure.BlobLocked)]
    [InlineData(412, true, BlobRequestFailure.BlobLocked)]
    [InlineData(413, true, BlobRequestFailure.TooLarge)]
    [InlineData(418, true, BlobRequestFailure.ServiceError)]
    [InlineData(502, true, BlobRequestFailure.ServiceError)]
    [InlineData(201, false, BlobRequestFailure.ServiceError)]
    [InlineData(400, false, BlobRequestFailure.ServiceError)]
    [InlineData(401, false, BlobRequestFailure.ServiceError)]
    [InlineData(403, false, BlobRequestFailure.ServiceError)]
    [InlineData(404, false, BlobRequestFailure.ServiceError)]
    [InlineData(409, false, BlobRequestFailure.ServiceError)]
    [InlineData(412, false, BlobRequestFailure.ServiceError)]
    [InlineData(413, false, BlobRequestFailure.ServiceError)]
    [InlineData(502, false, BlobRequestFailure.ServiceError)]
    [InlineData(301, false, BlobRequestFailure.ServiceError)]
    [InlineData(304, false, BlobRequestFailure.ServiceError)]
    [InlineData(307, false, BlobRequestFailure.ServiceError)]
    [InlineData(307, true, BlobRequestFailure.ServiceError)]
    [InlineData(429, false, BlobRequestFailure.Busy)]
    [InlineData(500, false, BlobRequestFailure.Busy)]
    [InlineData(503, false, BlobRequestFailure.Busy)]
    [InlineData(429, true, BlobRequestFailure.Busy)]
    [InlineData(500, true, BlobRequestFailure.Busy)]
    [InlineData(503, true, BlobRequestFailure.Busy)]
    public async Task A_put_maps_each_status_and_needs_the_service_header_outside_busy_and_redirects(
        int status, bool marked, BlobRequestFailure expected)
    {
        _respond = request => marked ? Service(request, (HttpStatusCode)status) : Answer(request, (HttpStatusCode)status);

        Assert.Equal(expected, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task An_empty_request_id_is_not_the_service_header(string requestId)
    {
        _respond = request =>
        {
            HttpResponseMessage response = Answer(request, HttpStatusCode.NotFound);
            response.Headers.TryAddWithoutValidation("x-ms-request-id", requestId);
            return response;
        };

        Assert.Equal(BlobRequestFailure.ServiceError, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
    }

    [Theory]
    [InlineData(400, "Md5Mismatch", BlobRequestFailure.BodyRejected)]
    [InlineData(400, "InvalidQueryParameterValue", BlobRequestFailure.Refused)]
    [InlineData(400, "InvalidHeaderValue", BlobRequestFailure.ServiceError)]
    [InlineData(400, "InvalidMd5", BlobRequestFailure.ServiceError)]
    [InlineData(400, "MissingRequiredHeader", BlobRequestFailure.ServiceError)]
    [InlineData(400, "md5mismatch", BlobRequestFailure.ServiceError)]
    [InlineData(409, "ContainerBeingDeleted", BlobRequestFailure.ContainerLocked)]
    [InlineData(409, "ContainerDisabled", BlobRequestFailure.ContainerLocked)]
    [InlineData(409, "ContainerHasLegalHold", BlobRequestFailure.ContainerLocked)]
    [InlineData(409, "ContainerImmutabilityPolicyLocked", BlobRequestFailure.ContainerLocked)]
    [InlineData(409, "BlobImmutableDueToPolicy", BlobRequestFailure.BlobLocked)]
    [InlineData(409, "BlobImmutableDueToLegalHold", BlobRequestFailure.BlobLocked)]
    [InlineData(409, "BlobArchived", BlobRequestFailure.BlobLocked)]
    [InlineData(409, "SystemInUse", BlobRequestFailure.BlobLocked)]
    [InlineData(409, "LeaseIdMissing", BlobRequestFailure.BlobLocked)]
    [InlineData(409, "containerBeingDeleted", BlobRequestFailure.BlobLocked)]
    [InlineData(412, "LeaseIdMissing", BlobRequestFailure.BlobLocked)]
    [InlineData(412, "ConditionNotMet", BlobRequestFailure.BlobLocked)]
    [InlineData(412, "ContainerBeingDeleted", BlobRequestFailure.BlobLocked)]
    [InlineData(404, "ContainerNotFound", BlobRequestFailure.ContainerNotFound)]
    [InlineData(404, "BlobNotFound", BlobRequestFailure.ContainerNotFound)]
    public async Task A_code_refines_a_400_and_a_409_and_never_another_status(int status, string code, BlobRequestFailure expected)
    {
        _respond = request => Coded(request, (HttpStatusCode)status, code);

        Assert.Equal(expected, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
    }

    [Theory]
    [InlineData(400, "Md5Mismatch", BlobRequestFailure.BodyRejected)]
    [InlineData(400, "InvalidQueryParameterValue", BlobRequestFailure.Refused)]
    [InlineData(409, "ContainerBeingDeleted", BlobRequestFailure.ContainerLocked)]
    [InlineData(409, "BlobImmutableDueToPolicy", BlobRequestFailure.BlobLocked)]
    public async Task A_400_or_409_with_the_code_only_in_the_body_is_refined_by_it(int status, string code, BlobRequestFailure expected)
    {
        _respond = request => Service(request, (HttpStatusCode)status, ErrorXml(code));

        Assert.Equal(expected, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
    }

    [Theory]
    [InlineData("KeyBasedAuthenticationNotPermitted", BlobRequestFailure.SharedKeyDisabled)]
    [InlineData("AuthorizationPermissionMismatch", BlobRequestFailure.MissingRights)]
    [InlineData("UnauthorizedBlobOverwrite", BlobRequestFailure.MissingRights)]
    [InlineData("AuthenticationFailed", BlobRequestFailure.Refused)]
    [InlineData("AuthorizationFailure", BlobRequestFailure.Refused)]
    [InlineData("keybasedauthenticationnotpermitted", BlobRequestFailure.Refused)]
    public async Task A_403_is_refined_by_the_error_code_header(string code, BlobRequestFailure expected)
    {
        _respond = request => Coded(request, HttpStatusCode.Forbidden, code);

        Assert.Equal(expected, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
    }

    [Theory]
    [InlineData("KeyBasedAuthenticationNotPermitted", BlobRequestFailure.SharedKeyDisabled)]
    [InlineData("AuthorizationPermissionMismatch", BlobRequestFailure.MissingRights)]
    [InlineData("UnauthorizedBlobOverwrite", BlobRequestFailure.MissingRights)]
    [InlineData("AuthenticationFailed", BlobRequestFailure.Refused)]
    public async Task A_403_with_the_code_only_in_the_body_is_refined_by_it(string code, BlobRequestFailure expected)
    {
        _respond = request => Service(request, HttpStatusCode.Forbidden, ErrorXml(code));

        Assert.Equal(expected, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
    }

    [Fact]
    public async Task The_header_code_wins_over_the_body_code()
    {
        _respond = request =>
        {
            HttpResponseMessage response = Service(request, HttpStatusCode.Forbidden, ErrorXml("UnauthorizedBlobOverwrite"));
            response.Headers.TryAddWithoutValidation("x-ms-error-code", "AuthenticationFailed");
            return response;
        };

        Assert.Equal(BlobRequestFailure.Refused, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
    }

    [Fact]
    public async Task A_code_past_the_first_16_KiB_of_the_body_is_not_read()
    {
        string body = "<Error><Message>" + new string('x', 16 * 1024) + "</Message><Code>AuthorizationPermissionMismatch</Code></Error>";
        _respond = request => Service(request, HttpStatusCode.Forbidden, body);

        Assert.Equal(BlobRequestFailure.Refused, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
    }

    [Fact]
    public async Task A_403_whose_body_cannot_be_read_is_Refused()
    {
        _respond = request => Marked(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new WatchedContent(fails: true), RequestMessage = request,
        });

        Assert.Equal(BlobRequestFailure.Refused, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
    }

    [Theory]
    [InlineData(302, true)]
    [InlineData(401, true)]
    [InlineData(404, true)]
    [InlineData(412, true)]
    [InlineData(413, true)]
    [InlineData(500, true)]
    [InlineData(400, false)]
    [InlineData(403, false)]
    [InlineData(409, false)]
    public async Task Only_the_body_of_a_service_400_403_or_409_is_read(int status, bool marked)
    {
        var content = new WatchedContent(fails: false);
        _respond = request =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content, RequestMessage = request };
            response.Headers.Location = new Uri("https://elsewhere.example.net/feeds/x");
            return marked ? Marked(response) : response;
        };

        await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None);

        Assert.False(content.WasRead);
        Assert.Equal(1, _handler.Calls);
    }

    [Fact]
    public async Task A_302_is_not_followed_and_is_a_ServiceError()
    {
        _respond = request =>
        {
            HttpResponseMessage response = Answer(request, HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://elsewhere.example.net/feeds/x");
            return response;
        };

        Assert.Equal(BlobRequestFailure.ServiceError, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
        Assert.Equal(1, _handler.Calls);
    }

    [Theory]
    [InlineData("https://pmfsentinel.blob.core.windows.net:8443/feeds/x")]
    [InlineData("http://pmfsentinel.blob.core.windows.net/feeds/x")]
    [InlineData("https://other.blob.core.windows.net/feeds/x")]
    public async Task An_answer_from_another_scheme_host_or_port_is_not_read(string answeredBy)
    {
        var content = new WatchedContent(fails: false);
        _respond = _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = content, RequestMessage = new HttpRequestMessage(HttpMethod.Put, answeredBy),
            };
            response.Headers.TryAddWithoutValidation("x-ms-error-code", "UnauthorizedBlobOverwrite");
            return response;
        };

        Assert.Equal(BlobRequestFailure.ServiceError, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
        Assert.False(content.WasRead);

        _respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(""), RequestMessage = new HttpRequestMessage(HttpMethod.Get, answeredBy),
        };
        Assert.Equal(BlobAnonymousRead.Unknown, await Client().ReadAnonymouslyAsync(Link(), BlobPath, CancellationToken.None));
    }

    public static TheoryData<Exception> NetworkFailures() => new()
    {
        new HttpRequestException("no route"),
        new IOException("reset"),
        new TaskCanceledException("timed out"),
    };

    [Theory]
    [MemberData(nameof(NetworkFailures))]
    public async Task A_network_failure_or_a_timeout_is_Offline_or_Unknown(Exception failure)
    {
        _respond = _ => throw failure;

        Assert.Equal(BlobRequestFailure.Offline, await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None));
        Assert.Equal(BlobAnonymousRead.Unknown, await Client().ReadAnonymouslyAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Fact]
    public async Task The_request_budget_ends_an_upload_that_never_answers()
    {
        using var http = new HttpClient(new HangingHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new BlobClient(http, new CoreOptions { BlobRequestTimeoutSeconds = 1 });

        // Without the budget the request never ends, so the bound fails the test rather than letting it pass slowly
        Assert.Equal(BlobRequestFailure.Offline,
            await client.PutAsync(Link(), BlobPath, Body, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task The_probe_has_its_own_budget()
    {
        using var http = new HttpClient(new HangingHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new BlobClient(http, new CoreOptions { BlobRequestTimeoutSeconds = 300, BlobProbeTimeoutSeconds = 1 });

        Assert.Equal(BlobAnonymousRead.Unknown,
            await client.ReadAnonymouslyAsync(Link(), BlobPath, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(30, new CoreOptions().BlobProbeTimeoutSeconds);
        Assert.Equal(300, new CoreOptions().BlobRequestTimeoutSeconds);
    }

    [Fact]
    public async Task The_callers_cancel_throws()
    {
        using var cancel = new CancellationTokenSource();
        _respond = _ =>
        {
            cancel.Cancel();
            throw new TaskCanceledException("cancelled");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Client().PutAsync(Link(), BlobPath, Body, cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Client().ReadAnonymouslyAsync(Link(), BlobPath, cancel.Token));
        Assert.Equal(1, _handler.Calls);
    }

    [Fact]
    public async Task The_callers_cancel_while_a_403_body_is_read_throws()
    {
        using var cancel = new CancellationTokenSource();
        _respond = request => Marked(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StreamContent(new CancellingStream(cancel)), RequestMessage = request,
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Client().PutAsync(Link(), BlobPath, Body, cancel.Token).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal(1, _handler.Calls);
    }

    [Fact]
    public async Task The_callers_cancel_during_the_anonymous_read_throws()
    {
        using var cancel = new CancellationTokenSource();
        _respond = _ =>
        {
            cancel.Cancel();
            throw new TaskCanceledException("cancelled");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Client().ReadAnonymouslyAsync(Link(), BlobPath, cancel.Token));
        Assert.Equal(1, _handler.Calls);
        Assert.Equal(HttpMethod.Get, _handler.Methods[0]);
    }

    [Theory]
    [InlineData(200, true, BlobAnonymousRead.Readable)]
    [InlineData(200, false, BlobAnonymousRead.Unknown)]
    [InlineData(206, true, BlobAnonymousRead.Unknown)]
    [InlineData(301, true, BlobAnonymousRead.Unknown)]
    [InlineData(302, true, BlobAnonymousRead.Unknown)]
    [InlineData(304, true, BlobAnonymousRead.Unknown)]
    [InlineData(400, true, BlobAnonymousRead.Unknown)]
    [InlineData(401, true, BlobAnonymousRead.NotReadable)]
    [InlineData(403, true, BlobAnonymousRead.NotReadable)]
    [InlineData(404, true, BlobAnonymousRead.NotReadable)]
    [InlineData(409, true, BlobAnonymousRead.NotReadable)]
    [InlineData(401, false, BlobAnonymousRead.Unknown)]
    [InlineData(403, false, BlobAnonymousRead.Unknown)]
    [InlineData(404, false, BlobAnonymousRead.Unknown)]
    [InlineData(409, false, BlobAnonymousRead.Unknown)]
    [InlineData(429, true, BlobAnonymousRead.Unknown)]
    [InlineData(500, true, BlobAnonymousRead.Unknown)]
    [InlineData(503, true, BlobAnonymousRead.Unknown)]
    public async Task An_anonymous_read_maps_each_status_and_never_reads_the_body(
        int status, bool marked, BlobAnonymousRead expected)
    {
        var content = new WatchedContent(fails: false);
        _respond = request =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content, RequestMessage = request };
            return marked ? Marked(response) : response;
        };

        Assert.Equal(expected, await Client().ReadAnonymouslyAsync(Link(), BlobPath, CancellationToken.None));
        Assert.False(content.WasRead);
        Assert.Equal(1, _handler.Calls);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(409)]
    public async Task An_anonymous_refusal_with_only_the_error_code_header_is_NotReadable(int status)
    {
        _respond = request => Coded(request, (HttpStatusCode)status, "ResourceNotFound");

        Assert.Equal(BlobAnonymousRead.NotReadable, await Client().ReadAnonymouslyAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Fact]
    public async Task An_anonymous_200_with_only_the_error_code_header_is_Readable()
    {
        _respond = request => Coded(request, HttpStatusCode.OK, "Unexpected");

        Assert.Equal(BlobAnonymousRead.Readable, await Client().ReadAnonymouslyAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task An_anonymous_200_with_an_empty_request_id_and_no_code_is_Unknown(string requestId)
    {
        _respond = request =>
        {
            HttpResponseMessage response = Answer(request, HttpStatusCode.OK);
            response.Headers.TryAddWithoutValidation("x-ms-request-id", requestId);
            return response;
        };

        Assert.Equal(BlobAnonymousRead.Unknown, await Client().ReadAnonymouslyAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Theory]
    [InlineData(401, "")]
    [InlineData(403, " ")]
    [InlineData(404, "")]
    [InlineData(409, " ")]
    public async Task An_anonymous_refusal_with_an_empty_request_id_and_no_code_is_Unknown(int status, string requestId)
    {
        _respond = request =>
        {
            HttpResponseMessage response = Answer(request, (HttpStatusCode)status);
            response.Headers.TryAddWithoutValidation("x-ms-request-id", requestId);
            return response;
        };

        Assert.Equal(BlobAnonymousRead.Unknown, await Client().ReadAnonymouslyAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Fact]
    public async Task A_read_with_the_link_sends_a_get_of_the_blob_with_its_sas_and_never_reads_the_body()
    {
        var content = new WatchedContent(fails: false);
        _respond = request => Marked(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        BlobUploadLink link = Link();

        BlobLinkRead result = await Client().ReadWithLinkAsync(link, BlobPath, CancellationToken.None);

        Assert.Equal(BlobLinkRead.CanRead, result);
        Assert.Equal(HttpMethod.Get, _handler.Methods[0]);
        Assert.Equal(link.BlobUri(BlobPath).AbsoluteUri, _handler.RequestedUris[0].AbsoluteUri);
        Assert.Contains("sig=", _handler.RequestedUris[0].Query, StringComparison.Ordinal);
        Assert.Equal("2026-04-06", _handler.Headers[0]["x-ms-version"]);
        Assert.Equal("pmf-test/1.0", _handler.UserAgents[0]);
        Assert.False(_handler.Headers[0].ContainsKey("Authorization"));
        Assert.Null(_handler.Bodies[0]);
        Assert.False(content.WasRead);
    }

    [Theory]
    [InlineData(200, true, "CanRead")]
    [InlineData(200, false, "CanRead")]
    [InlineData(401, true, "CannotRead")]
    [InlineData(403, true, "CannotRead")]
    [InlineData(401, false, "Unknown")]
    [InlineData(403, false, "Unknown")]
    [InlineData(206, true, "Unknown")]
    [InlineData(302, true, "Unknown")]
    [InlineData(404, true, "Unknown")]
    [InlineData(409, true, "Unknown")]
    [InlineData(429, true, "Unknown")]
    [InlineData(500, true, "Unknown")]
    [InlineData(503, true, "Unknown")]
    public async Task A_read_with_the_link_maps_each_status(int status, bool marked, string expected)
    {
        _respond = request =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(""), RequestMessage = request };
            return marked ? Marked(response) : response;
        };

        Assert.Equal(Enum.Parse<BlobLinkRead>(expected),
            await Client().ReadWithLinkAsync(Link(), BlobPath, CancellationToken.None));
        Assert.Equal(1, _handler.Calls);
    }

    [Fact]
    public async Task A_403_read_with_only_the_error_code_header_is_CannotRead()
    {
        _respond = request => Coded(request, HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch");

        Assert.Equal(BlobLinkRead.CannotRead, await Client().ReadWithLinkAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(NetworkFailures))]
    public async Task A_read_with_the_link_that_fails_on_the_network_is_Unknown(Exception failure)
    {
        _respond = _ => throw failure;

        Assert.Equal(BlobLinkRead.Unknown, await Client().ReadWithLinkAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Fact]
    public async Task A_read_with_the_link_answered_from_another_host_is_Unknown()
    {
        _respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(""),
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://other.blob.core.windows.net/feeds/x"),
        };

        Assert.Equal(BlobLinkRead.Unknown, await Client().ReadWithLinkAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Fact]
    public async Task A_read_with_the_link_has_the_probe_budget_and_the_callers_cancel_throws()
    {
        using (var http = new HttpClient(new HangingHandler()) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var client = new BlobClient(http, new CoreOptions { BlobRequestTimeoutSeconds = 300, BlobProbeTimeoutSeconds = 1 });
            Assert.Equal(BlobLinkRead.Unknown,
                await client.ReadWithLinkAsync(Link(), BlobPath, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        }

        using var cancel = new CancellationTokenSource();
        _respond = _ =>
        {
            cancel.Cancel();
            throw new TaskCanceledException("cancelled");
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Client().ReadWithLinkAsync(Link(), BlobPath, cancel.Token));
    }

    [Fact]
    public async Task A_read_with_the_link_never_traces_the_url_or_the_sas()
    {
        var listener = new RecordingTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            foreach (Func<HttpRequestMessage, HttpResponseMessage> respond in new Func<HttpRequestMessage, HttpResponseMessage>[]
            {
                request => Answer(request, HttpStatusCode.Forbidden),
                request => Service(request, HttpStatusCode.NotFound),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://other.blob.core.windows.net/feeds/x?sig=1"),
                },
                _ => throw new HttpRequestException("failed for " + LinkText),
                _ => throw new IOException("failed for " + LinkText),
                _ => throw new TaskCanceledException("failed for " + LinkText),
            })
            {
                _respond = respond;
                await Client().ReadWithLinkAsync(Link(), BlobPath, CancellationToken.None);
            }
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        string[] ours = listener.Text.Split('\n').Where(line => line.Contains("Blob Storage", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(ours);
        Assert.All(ours, line =>
        {
            Assert.DoesNotContain("?", line, StringComparison.Ordinal);
            Assert.DoesNotContain("pmfsentinel", line, StringComparison.Ordinal);
            Assert.DoesNotContain("AS13335", line, StringComparison.Ordinal);
            Assert.DoesNotContain("c2VudGluZWwtc2lnbmF0dXJl", line, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Failures_never_trace_the_url_the_path_or_the_sas()
    {
        var listener = new RecordingTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            foreach (Func<HttpRequestMessage, HttpResponseMessage> respond in new Func<HttpRequestMessage, HttpResponseMessage>[]
            {
                request => Coded(request, HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch"),
                request => Service(request, HttpStatusCode.Forbidden, ErrorXml("UnauthorizedBlobOverwrite")),
                request => Service(request, HttpStatusCode.Forbidden, ErrorXml("sig=" + Signature + "?x")),
                request => Service(request, HttpStatusCode.BadRequest, ErrorXml("sig=" + Signature + "?x")),
                request => Service(request, HttpStatusCode.Conflict, ErrorXml(LinkText)),
                request => Coded(request, HttpStatusCode.Forbidden, new string('A', 65)),
                request => Coded(request, HttpStatusCode.Conflict, "ContainerBeingDeleted"),
                request => Coded(request, HttpStatusCode.BadRequest, "Md5Mismatch"),
                request => Coded(request, HttpStatusCode.BadRequest, "InvalidQueryParameterValue"),
                request => Answer(request, HttpStatusCode.Forbidden, ErrorXml("UnauthorizedBlobOverwrite")),
                request => Answer(request, HttpStatusCode.Found),
                request => Service(request, HttpStatusCode.NotFound),
                request => Service(request, HttpStatusCode.PreconditionFailed),
                request => Answer(request, HttpStatusCode.ServiceUnavailable),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Put, "https://other.blob.core.windows.net/feeds/x?sig=1"),
                },
                _ => throw new HttpRequestException("failed for " + LinkText),
                _ => throw new IOException("failed for " + LinkText),
                _ => throw new TaskCanceledException("failed for " + LinkText),
            })
            {
                _respond = respond;
                await Client().PutAsync(Link(), BlobPath, Body, CancellationToken.None);
                await Client().ReadAnonymouslyAsync(Link(), BlobPath, CancellationToken.None);
            }
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        string traced = listener.Text;
        Assert.Contains("The Blob Storage upload failed with HTTP 403 (AuthorizationPermissionMismatch).", traced, StringComparison.Ordinal);
        Assert.Contains("The Blob Storage upload failed with HTTP 403 (UnauthorizedBlobOverwrite).", traced, StringComparison.Ordinal);
        Assert.Contains("The Blob Storage upload failed with HTTP 409 (ContainerBeingDeleted).", traced, StringComparison.Ordinal);
        Assert.Contains("The Blob Storage upload failed with HTTP 400 (InvalidQueryParameterValue).", traced, StringComparison.Ordinal);
        Assert.Contains("The Blob Storage upload failed with HTTP 400 (Md5Mismatch).", traced, StringComparison.Ordinal);
        Assert.Contains("The Blob Storage upload failed with HTTP 412.", traced, StringComparison.Ordinal);
        Assert.Contains("The Blob Storage upload's answer had no storage service request id (HTTP 403).", traced,
            StringComparison.Ordinal);
        Assert.Contains("The Blob Storage public-access check's answer had no storage service request id (HTTP 403).", traced,
            StringComparison.Ordinal);
        Assert.DoesNotContain("sig=", traced, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("c2VudGluZWwtc2lnbmF0dXJl", traced, StringComparison.Ordinal);
        Assert.DoesNotContain("pmfsentinel", traced, StringComparison.Ordinal);
        Assert.DoesNotContain("AS13335", traced, StringComparison.Ordinal);
        Assert.DoesNotContain("AAAAAAAAAAAAAAAA", traced, StringComparison.Ordinal);
        // Other classes trace in parallel, so the question mark is looked for only in this client's lines
        string[] ours = traced.Split('\n').Where(line => line.Contains("Blob Storage", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(ours);
        Assert.All(ours, line => Assert.DoesNotContain("?", line, StringComparison.Ordinal));
    }

    // ---------- Delete ----------

    [Fact]
    public async Task A_delete_sends_no_body_to_the_blob_url_with_exactly_the_delete_headers()
    {
        _respond = request => Service(request, HttpStatusCode.Accepted);
        BlobUploadLink link = Link();

        BlobRequestFailure result = await Client().DeleteAsync(link, BlobPath, CancellationToken.None);

        Assert.Equal(BlobRequestFailure.None, result);
        Assert.Equal(1, _handler.Calls);
        Assert.Equal(HttpMethod.Delete, _handler.Methods[0]);
        Assert.Equal(link.BlobUri(BlobPath).AbsoluteUri, _handler.RequestedUris[0].AbsoluteUri);
        Assert.StartsWith("https://pmfsentinel.blob.core.windows.net/feeds/fortigate/AS13335_ipv4.txt?",
            _handler.RequestedUris[0].AbsoluteUri, StringComparison.Ordinal);
        Assert.Null(_handler.Bodies[0]);
        IReadOnlyDictionary<string, string> headers = _handler.Headers[0];
        Assert.Equal("include", headers["x-ms-delete-snapshots"]);
        Assert.Equal("2026-04-06", headers["x-ms-version"]);
        Assert.Equal("pmf-test/1.0", _handler.UserAgents[0]);
        Assert.Equal(
            new[] { "User-Agent", "x-ms-delete-snapshots", "x-ms-version" },
            headers.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        Assert.All(headers.Values, value => Assert.DoesNotContain("c2VudGluZWwtc2lnbmF0dXJl", value, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(202, true, BlobRequestFailure.None)]
    [InlineData(200, true, BlobRequestFailure.ServiceError)]
    [InlineData(201, true, BlobRequestFailure.ServiceError)]
    [InlineData(204, true, BlobRequestFailure.ServiceError)]
    [InlineData(400, true, BlobRequestFailure.ServiceError)]
    [InlineData(401, true, BlobRequestFailure.Refused)]
    [InlineData(403, true, BlobRequestFailure.Refused)]
    [InlineData(404, true, BlobRequestFailure.NotFound)]
    [InlineData(409, true, BlobRequestFailure.BlobLocked)]
    [InlineData(412, true, BlobRequestFailure.BlobLocked)]
    [InlineData(502, true, BlobRequestFailure.ServiceError)]
    [InlineData(202, false, BlobRequestFailure.ServiceError)]
    [InlineData(403, false, BlobRequestFailure.ServiceError)]
    [InlineData(404, false, BlobRequestFailure.ServiceError)]
    [InlineData(409, false, BlobRequestFailure.ServiceError)]
    [InlineData(307, true, BlobRequestFailure.ServiceError)]
    [InlineData(307, false, BlobRequestFailure.ServiceError)]
    [InlineData(429, false, BlobRequestFailure.Busy)]
    [InlineData(500, false, BlobRequestFailure.Busy)]
    [InlineData(503, true, BlobRequestFailure.Busy)]
    public async Task A_delete_maps_each_status_and_needs_the_service_header_outside_busy_and_redirects(
        int status, bool marked, BlobRequestFailure expected)
    {
        _respond = request => marked ? Service(request, (HttpStatusCode)status) : Answer(request, (HttpStatusCode)status);

        Assert.Equal(expected, await Client().DeleteAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Theory]
    [InlineData(404, "BlobNotFound", BlobRequestFailure.NotFound)]
    [InlineData(404, "ContainerNotFound", BlobRequestFailure.NotFound)]
    [InlineData(403, "AuthorizationPermissionMismatch", BlobRequestFailure.MissingRights)]
    [InlineData(403, "AuthenticationFailed", BlobRequestFailure.Refused)]
    [InlineData(403, "AuthorizationFailure", BlobRequestFailure.Refused)]
    [InlineData(403, "KeyBasedAuthenticationNotPermitted", BlobRequestFailure.SharedKeyDisabled)]
    [InlineData(409, "ContainerHasLegalHold", BlobRequestFailure.ContainerLocked)]
    [InlineData(409, "ContainerImmutabilityPolicyLocked", BlobRequestFailure.ContainerLocked)]
    [InlineData(409, "BlobImmutableDueToPolicy", BlobRequestFailure.BlobLocked)]
    [InlineData(409, "BlobImmutableDueToLegalHold", BlobRequestFailure.BlobLocked)]
    [InlineData(409, "SnapshotsPresent", BlobRequestFailure.BlobLocked)]
    [InlineData(412, "LeaseIdMissing", BlobRequestFailure.BlobLocked)]
    [InlineData(412, "LeaseIdMismatchWithBlobOperation", BlobRequestFailure.BlobLocked)]
    public async Task A_delete_code_refines_its_answer_and_any_404_is_NotFound(int status, string code, BlobRequestFailure expected)
    {
        _respond = request => Coded(request, (HttpStatusCode)status, code);
        Assert.Equal(expected, await Client().DeleteAsync(Link(), BlobPath, CancellationToken.None));

        _respond = request => Service(request, (HttpStatusCode)status, ErrorXml(code));
        Assert.Equal(expected, await Client().DeleteAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(NetworkFailures))]
    public async Task A_delete_that_fails_on_the_network_or_times_out_is_Offline(Exception failure)
    {
        _respond = _ => throw failure;

        Assert.Equal(BlobRequestFailure.Offline, await Client().DeleteAsync(Link(), BlobPath, CancellationToken.None));
    }

    [Fact]
    public async Task A_delete_ends_on_its_request_budget_and_lets_only_the_callers_cancel_escape()
    {
        using var http = new HttpClient(new HangingHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new BlobClient(http, new CoreOptions { BlobRequestTimeoutSeconds = 1 });
        Assert.Equal(BlobRequestFailure.Offline,
            await client.DeleteAsync(Link(), BlobPath, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));

        using var cancel = new CancellationTokenSource();
        cancel.CancelAfter(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.DeleteAsync(Link(), BlobPath, cancel.Token).WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task A_delete_never_traces_the_url_the_path_or_the_sas()
    {
        var listener = new RecordingTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            foreach (Func<HttpRequestMessage, HttpResponseMessage> respond in new Func<HttpRequestMessage, HttpResponseMessage>[]
            {
                request => Coded(request, HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch"),
                request => Service(request, HttpStatusCode.Forbidden, ErrorXml("sig=" + Signature + "?x")),
                request => Service(request, HttpStatusCode.Conflict, ErrorXml(LinkText)),
                request => Coded(request, HttpStatusCode.PreconditionFailed, "LeaseIdMissing"),
                request => Answer(request, HttpStatusCode.Forbidden),
                request => Answer(request, HttpStatusCode.Found),
                request => Service(request, HttpStatusCode.NotFound),
                _ => new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Delete, "https://other.blob.core.windows.net/feeds/x?sig=1"),
                },
                _ => throw new HttpRequestException("failed for " + LinkText),
                _ => throw new IOException("failed for " + LinkText),
                _ => throw new TaskCanceledException("failed for " + LinkText),
            })
            {
                _respond = respond;
                await Client().DeleteAsync(Link(), BlobPath, CancellationToken.None);
            }
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        string traced = listener.Text;
        Assert.Contains("The Blob Storage delete failed with HTTP 403.", traced, StringComparison.Ordinal);
        Assert.Contains("The Blob Storage delete failed with HTTP 412.", traced, StringComparison.Ordinal);
        Assert.Contains("The Blob Storage delete's answer had no storage service request id (HTTP 403).", traced, StringComparison.Ordinal);
        Assert.Contains("The Blob Storage delete was answered by another host, so the answer was not read.", traced, StringComparison.Ordinal);
        Assert.DoesNotContain("sig=", traced, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("c2VudGluZWwtc2lnbmF0dXJl", traced, StringComparison.Ordinal);
        Assert.DoesNotContain("pmfsentinel", traced, StringComparison.Ordinal);
        Assert.DoesNotContain("AS13335", traced, StringComparison.Ordinal);
        string[] ours = traced.Split('\n').Where(line => line.Contains("Blob Storage delete", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(ours);
        Assert.All(ours, line =>
        {
            Assert.DoesNotContain("?", line, StringComparison.Ordinal);
            Assert.DoesNotContain("AuthorizationPermissionMismatch", line, StringComparison.Ordinal);
        });
    }

    /// <summary>Records whether anything asked for the body; with fails set, the read throws.</summary>
    private sealed class WatchedContent(bool fails) : HttpContent
    {
        public bool WasRead { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            WasRead = true;
            if (fails)
                throw new IOException("cut short");
            return stream.WriteAsync(Encoding.UTF8.GetBytes(ErrorXml("UnauthorizedBlobOverwrite"))).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>Cancels the caller's token at its first read, then waits on the token it is given.</summary>
    private sealed class CancellingStream(CancellationTokenSource caller) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            caller.Cancel();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Created) { RequestMessage = request };
        }
    }

    private sealed class RecordingTraceListener : TraceListener
    {
        private readonly StringBuilder _text = new();

        public string Text
        {
            get
            {
                lock (_text)
                    return _text.ToString();
            }
        }

        public override void Write(string? message)
        {
            lock (_text)
                _text.Append(message);
        }

        public override void WriteLine(string? message)
        {
            lock (_text)
                _text.Append(message).Append('\n');
        }
    }
}
