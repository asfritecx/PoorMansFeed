using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PoorMansFeed.Core.BlobStorage;

/// <summary>NotFound is a delete's 404 only: the blob, or its container, is not there.</summary>
public enum BlobRequestFailure
{
    None, Refused, MissingRights, SharedKeyDisabled, ContainerNotFound, ContainerLocked, BlobLocked, BodyRejected, TooLarge,
    Busy, ServiceError, Offline, NotFound,
}

public enum BlobAnonymousRead { NotReadable, Readable, Unknown }

public enum BlobLinkRead { CannotRead, CanRead, Unknown }

/// <summary>
/// The Blob Storage requests. Every answer maps to a value; no trace holds the link, its address or its SAS, and
/// a redirect is never followed (the publisher's handler has them off, and an answer from elsewhere is not read).
/// </summary>
internal sealed partial class BlobClient
{
    internal const string ServiceVersion = "2026-04-06";

    private const int MaxErrorBytes = 16 * 1024;

    private readonly HttpClient _http;
    private readonly CoreOptions _options;

    internal BlobClient(HttpClient http, CoreOptions options)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    [GeneratedRegex("<Code>([^<]*)</Code>", RegexOptions.CultureInvariant)]
    private static partial Regex CodeElement();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TraceableCode();

    /// <summary>Uploads <paramref name="body"/> as a block blob. Only the caller's own cancellation escapes.</summary>
    internal async Task<BlobRequestFailure> PutAsync(BlobUploadLink link, string blobPath, byte[] body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(body);
        Uri target = link.BlobUri(blobPath);
        ct.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.BlobRequestTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, target) { Content = new ByteArrayContent(body) };
            // The SAS in the query authorises the request, so there is no Authorization or x-ms-date header
            request.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");
            request.Headers.TryAddWithoutValidation("x-ms-version", ServiceVersion);
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/plain; charset=utf-8");
            request.Content.Headers.ContentMD5 = MD5.HashData(body);

            using HttpResponseMessage response =
                await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!IsSameEndpoint(response.RequestMessage?.RequestUri, target))
            {
                Trace.TraceWarning("The Blob Storage upload was answered by another host, so the answer was not read.");
                return BlobRequestFailure.ServiceError;
            }

            int status = (int)response.StatusCode;
            // A redirect or a busy answer means the same from a proxy as from the service
            if (status is >= 300 and < 400 or 429 or 500 or 503)
            {
                Trace.TraceWarning($"The Blob Storage upload failed with HTTP {status}.");
                return status >= 400 ? BlobRequestFailure.Busy : BlobRequestFailure.ServiceError;
            }

            if (!IsFromTheService(response))
            {
                Trace.TraceWarning($"The Blob Storage upload's answer had no storage service request id (HTTP {status}).");
                return BlobRequestFailure.ServiceError;
            }

            if (status == 201)
                return BlobRequestFailure.None;

            // Azurite and Azure send different codes for the same status, so the code only refines it
            string? code = status is 400 or 403 or 409 ? await ErrorCodeAsync(response, ct, linked.Token) : null;
            if (code is not null && TraceableCode().IsMatch(code))
                Trace.TraceWarning($"The Blob Storage upload failed with HTTP {status} ({code}).");
            else
                Trace.TraceWarning($"The Blob Storage upload failed with HTTP {status}.");

            return ByAnswer(status, code);
        }
        catch (HttpRequestException)
        {
            Trace.TraceWarning("The Blob Storage upload could not reach the service.");
            return BlobRequestFailure.Offline;
        }
        catch (IOException)
        {
            Trace.TraceWarning("The Blob Storage upload's connection failed.");
            return BlobRequestFailure.Offline;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Trace.TraceWarning("The Blob Storage upload timed out.");
            return BlobRequestFailure.Offline;
        }
    }

    /// <summary>
    /// Deletes the blob and its snapshots; any 404 is NotFound. Only the caller's own cancellation escapes.
    /// </summary>
    internal async Task<BlobRequestFailure> DeleteAsync(BlobUploadLink link, string blobPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        Uri target = link.BlobUri(blobPath);
        ct.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.BlobRequestTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, target);
            // Without it a blob that has snapshots is refused with 409 SnapshotsPresent
            request.Headers.TryAddWithoutValidation("x-ms-delete-snapshots", "include");
            request.Headers.TryAddWithoutValidation("x-ms-version", ServiceVersion);
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);

            using HttpResponseMessage response =
                await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!IsSameEndpoint(response.RequestMessage?.RequestUri, target))
            {
                Trace.TraceWarning("The Blob Storage delete was answered by another host, so the answer was not read.");
                return BlobRequestFailure.ServiceError;
            }

            int status = (int)response.StatusCode;
            if (status is >= 300 and < 400 or 429 or 500 or 503)
            {
                Trace.TraceWarning($"The Blob Storage delete failed with HTTP {status}.");
                return status >= 400 ? BlobRequestFailure.Busy : BlobRequestFailure.ServiceError;
            }

            if (!IsFromTheService(response))
            {
                Trace.TraceWarning($"The Blob Storage delete's answer had no storage service request id (HTTP {status}).");
                return BlobRequestFailure.ServiceError;
            }

            if (status == 202)
                return BlobRequestFailure.None;
            if (status == 404)
                return BlobRequestFailure.NotFound;

            // The code refines the answer but isn't traced: the upload's trace is the one place a code may be written
            string? code = status is 400 or 403 or 409 ? await ErrorCodeAsync(response, ct, linked.Token) : null;
            Trace.TraceWarning($"The Blob Storage delete failed with HTTP {status}.");
            return ByAnswer(status, code);
        }
        catch (HttpRequestException)
        {
            Trace.TraceWarning("The Blob Storage delete could not reach the service.");
            return BlobRequestFailure.Offline;
        }
        catch (IOException)
        {
            Trace.TraceWarning("The Blob Storage delete's connection failed.");
            return BlobRequestFailure.Offline;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Trace.TraceWarning("The Blob Storage delete timed out.");
            return BlobRequestFailure.Offline;
        }
    }

    /// <summary>
    /// Asks for the blob with no SAS; only the storage service's own 200 means anyone can read it.
    /// The body is never read.
    /// </summary>
    internal async Task<BlobAnonymousRead> ReadAnonymouslyAsync(BlobUploadLink link, string blobPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        Uri target = link.AnonymousBlobUri(blobPath);
        ct.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.BlobProbeTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            // Without a version the service answers as its oldest one, whose failures differ
            request.Headers.TryAddWithoutValidation("x-ms-version", ServiceVersion);
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);

            using HttpResponseMessage response =
                await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!IsSameEndpoint(response.RequestMessage?.RequestUri, target))
            {
                Trace.TraceWarning("The Blob Storage public-access check was answered by another host.");
                return BlobAnonymousRead.Unknown;
            }

            int status = (int)response.StatusCode;
            switch (status)
            {
                case 200 when IsFromTheService(response):
                    Trace.TraceWarning("The Blob Storage public-access check could read the blob without the link.");
                    return BlobAnonymousRead.Readable;
                // A proxy or captive portal can answer 200 too, so only the storage service's own 200 means public
                case 200:
                    Trace.TraceWarning("The Blob Storage public-access check's 200 had no storage service request id.");
                    return BlobAnonymousRead.Unknown;
                // Azure answers 401 or 403 by its version and account settings, Azurite 403, older versions 404 or 409
                case 401 or 403 or 404 or 409 when IsFromTheService(response):
                    return BlobAnonymousRead.NotReadable;
                case 401 or 403 or 404 or 409:
                    Trace.TraceWarning(
                        $"The Blob Storage public-access check's answer had no storage service request id (HTTP {status}).");
                    return BlobAnonymousRead.Unknown;
                default:
                    Trace.TraceWarning($"The Blob Storage public-access check got HTTP {status}.");
                    return BlobAnonymousRead.Unknown;
            }
        }
        catch (HttpRequestException)
        {
            Trace.TraceWarning("The Blob Storage public-access check could not reach the service.");
            return BlobAnonymousRead.Unknown;
        }
        catch (IOException)
        {
            Trace.TraceWarning("The Blob Storage public-access check's connection failed.");
            return BlobAnonymousRead.Unknown;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Trace.TraceWarning("The Blob Storage public-access check timed out.");
            return BlobAnonymousRead.Unknown;
        }
    }

    /// <summary>
    /// Asks for the blob with the upload link's own SAS, which should not be able to read it. The body is never read.
    /// </summary>
    internal async Task<BlobLinkRead> ReadWithLinkAsync(BlobUploadLink link, string blobPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        Uri target = link.BlobUri(blobPath);
        ct.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.BlobProbeTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.TryAddWithoutValidation("x-ms-version", ServiceVersion);
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);

            using HttpResponseMessage response =
                await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!IsSameEndpoint(response.RequestMessage?.RequestUri, target))
            {
                Trace.TraceWarning("The Blob Storage read with the upload link was answered by another host.");
                return BlobLinkRead.Unknown;
            }

            int status = (int)response.StatusCode;
            switch (status)
            {
                case 200:
                    return BlobLinkRead.CanRead;
                case 401 or 403 when IsFromTheService(response):
                    return BlobLinkRead.CannotRead;
                default:
                    Trace.TraceWarning($"The Blob Storage read with the upload link got HTTP {status}.");
                    return BlobLinkRead.Unknown;
            }
        }
        catch (HttpRequestException)
        {
            Trace.TraceWarning("The Blob Storage read with the upload link could not reach the service.");
            return BlobLinkRead.Unknown;
        }
        catch (IOException)
        {
            Trace.TraceWarning("The Blob Storage read with the upload link's connection failed.");
            return BlobLinkRead.Unknown;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Trace.TraceWarning("The Blob Storage read with the upload link timed out.");
            return BlobLinkRead.Unknown;
        }
    }

    /// <summary>A service answer by its status; the code only refines a 400, a 403 or a 409.</summary>
    private static BlobRequestFailure ByAnswer(int status, string? code) => status switch
    {
        // Only Md5Mismatch is about the body; the other 400s are about the request, and the query is the SAS
        400 => code switch
        {
            "Md5Mismatch" => BlobRequestFailure.BodyRejected,
            "InvalidQueryParameterValue" => BlobRequestFailure.Refused,
            _ => BlobRequestFailure.ServiceError,
        },
        401 => BlobRequestFailure.Refused,
        403 => code switch
        {
            "KeyBasedAuthenticationNotPermitted" => BlobRequestFailure.SharedKeyDisabled,
            "AuthorizationPermissionMismatch" or "UnauthorizedBlobOverwrite" => BlobRequestFailure.MissingRights,
            _ => BlobRequestFailure.Refused,
        },
        404 => BlobRequestFailure.ContainerNotFound,
        409 when code is not null && code.StartsWith("Container", StringComparison.Ordinal) => BlobRequestFailure.ContainerLocked,
        409 or 412 => BlobRequestFailure.BlobLocked,
        413 => BlobRequestFailure.TooLarge,
        _ => BlobRequestFailure.ServiceError,
    };

    /// <summary>The storage service sends a request id on every answer, and an error code on every failure.</summary>
    private static bool IsFromTheService(HttpResponseMessage response) =>
        HasValue(response, "x-ms-request-id") || HasValue(response, "x-ms-error-code");

    private static bool HasValue(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out IEnumerable<string>? values)
        && values.Any(value => !string.IsNullOrWhiteSpace(value));

    /// <summary>The <c>x-ms-error-code</c> header, else the error body's code; null when neither can be read.</summary>
    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken ct,
                                                      CancellationToken budget)
    {
        if (response.Headers.TryGetValues("x-ms-error-code", out IEnumerable<string>? values)
            && values.FirstOrDefault() is { Length: > 0 } header)
        {
            return header;
        }

        try
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(budget);
            byte[] buffer = new byte[MaxErrorBytes];
            int filled = 0;
            while (filled < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(filled), budget);
                if (read == 0)
                    break;
                filled += read;
            }

            Match match = CodeElement().Match(Encoding.UTF8.GetString(buffer, 0, filled));
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>Same scheme, host and port as the request (a default port written out counts as the same).</summary>
    private static bool IsSameEndpoint(Uri? answeredBy, Uri sent) =>
        answeredBy is { IsAbsoluteUri: true }
        && Uri.Compare(answeredBy, sent, UriComponents.SchemeAndServer, UriFormat.Unescaped,
                       StringComparison.OrdinalIgnoreCase) == 0;
}
