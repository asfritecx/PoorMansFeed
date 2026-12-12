using System.Net.Http.Headers;

namespace PoorMansFeed.Tests;

/// <summary>
/// Answers HTTP requests with a function of (request, 1-based call number). Whatever the function throws
/// is thrown from SendAsync, so HttpClient surfaces it unchanged.
/// </summary>
internal sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _respond;
    private readonly List<Uri> _uris = new();
    private readonly List<string> _userAgents = new();
    private readonly List<HttpMethod> _methods = new();
    private readonly List<IReadOnlyDictionary<string, string>> _headers = new();
    private readonly List<byte[]?> _bodies = new();

    public StubHttpHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        _respond = respond ?? throw new ArgumentNullException(nameof(respond));
    }

    public int Calls { get; private set; }

    public IReadOnlyList<Uri> RequestedUris => _uris;

    public IReadOnlyList<string> UserAgents => _userAgents;

    public IReadOnlyList<HttpMethod> Methods => _methods;

    /// <summary>
    /// Each request's headers and content headers as sent, by name in any case; values joined with ", ".
    /// </summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> Headers => _headers;

    /// <summary>Each request's body, null when it had no content.</summary>
    public IReadOnlyList<byte[]?> Bodies => _bodies;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls++;
        _uris.Add(request.RequestUri!);
        _userAgents.Add(request.Headers.UserAgent.ToString());
        _methods.Add(request.Method);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, HeaderStringValues> header in request.Headers.NonValidated)
            headers[header.Key] = header.Value.ToString();
        if (request.Content is not null)
        {
            foreach (KeyValuePair<string, HeaderStringValues> header in request.Content.Headers.NonValidated)
                headers[header.Key] = header.Value.ToString();
        }

        _headers.Add(headers);
        // The tests send buffered content, which this reads without blocking
        _bodies.Add(request.Content?.ReadAsByteArrayAsync(cancellationToken).GetAwaiter().GetResult());
        return Task.FromResult(_respond(request, Calls));
    }
}
