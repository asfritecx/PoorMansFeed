namespace PoorMansFeed.Core.BlobStorage;

/// <summary>A container link that passed the read judge: the link firewalls fetch through.</summary>
public sealed class BlobReadLink : BlobContainerLink
{
    internal BlobReadLink(Uri containerUri, string account, string container, string? permissions,
        DateTimeOffset? expiresUtc, bool expiryHasTime, bool namesPolicy, string sasQuery)
        : base(containerUri, account, container, permissions, expiresUtc, expiryHasTime, namesPolicy, sasQuery)
    {
    }
}
