using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace PoorMansFeed.Tests;

/// <summary>
/// The Azurite tests' own service SAS and Shared Key signing, with the key from the test's variables.
/// </summary>
internal static class AzuriteSigning
{
    internal const string Version = "2026-04-06";

    internal static string Time(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>
    /// A container SAS without its ?; a stored policy's fields are left out and signed as empty lines.
    /// </summary>
    internal static string ContainerSas(string account, string container, string key, string? permissions,
        DateTimeOffset? expires, string? policyId = null)
    {
        string expiry = expires is DateTimeOffset at ? Time(at) : "";
        string[] fields =
        [
            permissions ?? "", "", expiry, $"/blob/{account}/{container}", policyId ?? "", "", "", Version, "c",
            "", "", "", "", "", "", "",
        ];
        string signature = Sign(key, string.Join('\n', fields));
        var query = new List<string> { "sv=" + Version, "sr=c" };
        if (permissions is not null)
            query.Add("sp=" + Uri.EscapeDataString(permissions));
        if (expires is not null)
            query.Add("se=" + Uri.EscapeDataString(expiry));
        if (policyId is not null)
            query.Add("si=" + Uri.EscapeDataString(policyId));
        query.Add("sig=" + Uri.EscapeDataString(signature));
        return string.Join('&', query);
    }

    /// <summary>A request signed with Shared Key; on Azurite's path-style address the account is named twice.</summary>
    internal static HttpRequestMessage SharedKeyRequest(HttpMethod method, Uri url, string account, string key,
        IReadOnlyDictionary<string, string>? msHeaders = null, byte[]? body = null, string? contentType = null)
    {
        var request = new HttpRequestMessage(method, url);
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["x-ms-date"] = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture),
            ["x-ms-version"] = Version,
        };
        foreach ((string name, string value) in msHeaders ?? new Dictionary<string, string>())
            headers[name.ToLowerInvariant()] = value;
        foreach ((string name, string value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);

        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            if (contentType is not null)
                request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        string length = body is { Length: > 0 } ? body.Length.ToString(CultureInfo.InvariantCulture) : "";
        var text = new StringBuilder();
        text.Append(method.Method).Append('\n')
            .Append('\n').Append('\n')
            .Append(length).Append('\n')
            .Append('\n')
            .Append(contentType ?? "").Append('\n')
            .Append('\n', 6);
        foreach ((string name, string value) in headers)
            text.Append(name).Append(':').Append(value).Append('\n');
        text.Append('/').Append(account).Append(url.AbsolutePath);
        foreach (string pair in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                     .Select(pair => pair.Split('=', 2))
                     .Select(parts => parts[0].ToLowerInvariant() + ":" + Uri.UnescapeDataString(parts.Length > 1 ? parts[1] : ""))
                     .Order(StringComparer.Ordinal))
            text.Append('\n').Append(pair);

        request.Headers.Authorization = new AuthenticationHeaderValue("SharedKey", account + ":" + Sign(key, text.ToString()));
        return request;
    }

    private static string Sign(string key, string text) =>
        Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(key), Encoding.UTF8.GetBytes(text)));
}
