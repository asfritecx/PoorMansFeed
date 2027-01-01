namespace PoorMansFeed.Core.BlobStorage;

/// <summary>
/// A container link that passed the upload judge: it can create and write, may delete, and shows no read or list.
/// </summary>
public sealed class BlobUploadLink : BlobContainerLink
{
    internal BlobUploadLink(Uri containerUri, string account, string container, string? permissions,
        DateTimeOffset? expiresUtc, bool expiryHasTime, bool namesPolicy, string sasQuery)
        : base(containerUri, account, container, permissions, expiresUtc, expiryHasTime, namesPolicy, sasQuery)
    {
    }

    internal Uri BlobUri(string blobPath) => new(BlobText(blobPath, withQuery: true));

    internal Uri AnonymousBlobUri(string blobPath) => new(BlobText(blobPath, withQuery: false));
}
