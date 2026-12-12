namespace PoorMansFeed.Core.BlobStorage;

/// <summary>Where a container link may point: Azure's own hosts, or a loopback emulator only tests reach.</summary>
public sealed class BlobEndpoint
{
    private BlobEndpoint(bool isLoopback) => IsLoopback = isLoopback;

    public static BlobEndpoint Azure { get; } = new(isLoopback: false);

    // Azurite speaks plain http and names the account in the path
    internal static BlobEndpoint Loopback { get; } = new(isLoopback: true);

    internal bool IsLoopback { get; }
}
