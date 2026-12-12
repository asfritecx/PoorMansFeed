using System.Security.Cryptography;
using System.Text;

namespace PoorMansFeed.Core.BlobStorage;

/// <summary>A judged container link. Only the two judges make one, and its type says which judge passed it.</summary>
public abstract class BlobContainerLink
{
    private protected BlobContainerLink(Uri containerUri, string account, string container, string? permissions,
        DateTimeOffset? expiresUtc, bool expiryHasTime, bool namesPolicy, string sasQuery)
    {
        ContainerUri = containerUri;
        Account = account;
        Container = container;
        Permissions = permissions;
        ExpiresUtc = expiresUtc;
        ExpiryHasTime = expiryHasTime;
        NamesPolicy = namesPolicy;
        SasQuery = sasQuery;
    }

    public Uri ContainerUri { get; }

    public string Account { get; }

    public string Container { get; }

    // null when a stored access policy holds the rights
    public string? Permissions { get; }

    // null when a stored access policy holds the expiry
    public DateTimeOffset? ExpiresUtc { get; }

    // false for a date-only expiry, and when a stored access policy holds the expiry
    public bool ExpiryHasTime { get; }

    public bool NamesPolicy { get; }

    // As written, without its ?: ConnectorLink returns it unchanged, while BlobUri goes through Uri, which unescapes
    // percent-encoded unreserved characters (Azure decodes the query before it checks the signature)
    internal string SasQuery { get; }

    // A policy link shows no rights, so the same upload link passes the read judge too; these let the saved upload
    // link be recognised in the read link's place without keeping its signature
    internal string SignatureHash =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            Core.SasQuery.Values(Core.SasQuery.Parameters(SasQuery), "sig").Single())));

    internal string? PolicyId =>
        NamesPolicy ? Core.SasQuery.Values(Core.SasQuery.Parameters(SasQuery), "si").Single() : null;

    internal string BlobText(string blobPath, bool withQuery)
    {
        ArgumentException.ThrowIfNullOrEmpty(blobPath);
        string[] segments = blobPath.Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
        {
            throw new ArgumentException("A blob path has an empty or dot segment.", nameof(blobPath));
        }

        string path = string.Join('/', segments.Select(Uri.EscapeDataString));
        string text = ContainerUri.AbsoluteUri + "/" + path;
        return withQuery ? text + "?" + SasQuery : text;
    }

    // Sealed so neither link can print its SAS
    public sealed override string ToString() => ContainerUri.AbsoluteUri;
}
