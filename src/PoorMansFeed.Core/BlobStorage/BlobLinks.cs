using System.Globalization;
using System.Text.RegularExpressions;
using PoorMansFeed.Core.ModSecurity;

namespace PoorMansFeed.Core.BlobStorage;

public enum BlobLinkProblem
{
    None, Empty, Invalid, NotHttps, NotBlobStorage, NoSas, NotContainerScope, RightsUnknown,
    CannotUpload, CanRead, CannotRead, CanWrite, ExpiryUnknown, Expired,
}

public readonly record struct BlobLinkCheck<TLink>(BlobLinkProblem Problem, TLink? Link)
    where TLink : BlobContainerLink;

/// <summary>
/// Judges a pasted container link: the upload link may create, write and delete in one container but never read or
/// list it, and the read link, which firewalls fetch through, may only read or list it.
/// </summary>
public static partial class BlobLinks
{
    public const int ConnectorLinkMaxLength = 511;

    private const string AzureHostSuffix = ".blob.core.windows.net";
    private const string LoopbackHost = "127.0.0.1";

    [GeneratedRegex(@"^[a-z0-9]{3,24}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AccountPattern();

    [GeneratedRegex(@"^(?=.{3,63}\z)[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerPattern();

    [GeneratedRegex(@"^[1-9][0-9]{0,4}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PortPattern();

    public static BlobLinkCheck<BlobUploadLink> CheckUploadLink(string? text, DateTimeOffset now) =>
        CheckUploadLink(text, now, BlobEndpoint.Azure);

    internal static BlobLinkCheck<BlobUploadLink> CheckUploadLink(string? text, DateTimeOffset now,
        BlobEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (string.IsNullOrWhiteSpace(text))
        {
            return Refused<BlobUploadLink>(BlobLinkProblem.Empty);
        }

        BlobLinkProblem problem = ReadContainer(text, endpoint, out Place place);
        if (problem != BlobLinkProblem.None)
        {
            return Refused<BlobUploadLink>(problem);
        }

        if (!TryReadSas(text, out string query, out List<SasQuery.Parameter> parameters))
        {
            return Refused<BlobUploadLink>(BlobLinkProblem.NoSas);
        }

        if (!IsContainerScope(parameters))
        {
            return Refused<BlobUploadLink>(BlobLinkProblem.NotContainerScope);
        }

        bool policy = SasQuery.NamesPolicy(parameters);
        List<SasQuery.Parameter> rights = SasQuery.Named(parameters, "sp");
        if (!SasQuery.NamesArePlain(parameters) || rights.Count > 1 || (rights.Count == 0 && !policy)
            || (rights.Count == 1 && !IsRightsText(rights[0].WrittenValue)))
        {
            return Refused<BlobUploadLink>(BlobLinkProblem.RightsUnknown);
        }

        // An allow-list: f returns blob names and t reads tags, and a letter Azure adds later is refused until known
        string? permissions = rights.Count == 1 ? rights[0].WrittenValue : null;
        BlobLinkProblem rightsProblem = permissions switch
        {
            null => BlobLinkProblem.None,
            _ when !(permissions.Contains('c') && permissions.Contains('w')) => BlobLinkProblem.CannotUpload,
            _ when permissions.IndexOfAny(['r', 'l', 'f', 't']) >= 0 => BlobLinkProblem.CanRead,
            _ when permissions.Any(right => !"acdwxy".Contains(right)) => BlobLinkProblem.RightsUnknown,
            _ => BlobLinkProblem.None,
        };
        if (rightsProblem != BlobLinkProblem.None)
        {
            return Refused<BlobUploadLink>(rightsProblem);
        }

        return Judged(policy, parameters, now, (expires, hasTime) => new BlobUploadLink(place.ContainerUri,
            place.Account, place.Container, permissions, expires, hasTime, policy, query));
    }

    public static BlobLinkCheck<BlobReadLink> CheckReadLink(string? text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Refused<BlobReadLink>(BlobLinkProblem.Empty);
        }

        BlobLinkProblem located = Located(ModSecurityRules.CheckLocation(text, allowPolicy: true));
        if (located != BlobLinkProblem.None)
        {
            return Refused<BlobReadLink>(located);
        }

        // CheckLocation takes a server folder too, which no firewall can fetch
        if (!text.StartsWith("https://", StringComparison.Ordinal))
        {
            return Refused<BlobReadLink>(BlobLinkProblem.NotHttps);
        }

        BlobLinkProblem problem = ReadContainer(text, BlobEndpoint.Azure, out Place place);
        if (problem != BlobLinkProblem.None)
        {
            return Refused<BlobReadLink>(problem);
        }

        if (!TryReadSas(text, out string query, out List<SasQuery.Parameter> parameters))
        {
            return Refused<BlobReadLink>(BlobLinkProblem.NoSas);
        }

        if (!IsContainerScope(parameters))
        {
            return Refused<BlobReadLink>(BlobLinkProblem.NotContainerScope);
        }

        // CheckLocation reads sp decoded and takes it repeated, so the rights are read again as written
        List<SasQuery.Parameter> rights = SasQuery.Named(parameters, "sp");
        if (rights.Count > 1 || (rights.Count == 1 && !IsRightsText(rights[0].WrittenValue)))
        {
            return Refused<BlobReadLink>(BlobLinkProblem.RightsUnknown);
        }

        string? permissions = rights.Count == 1 ? rights[0].WrittenValue : null;
        if (permissions is not null && !permissions.Contains('r'))
        {
            return Refused<BlobReadLink>(BlobLinkProblem.CannotRead);
        }

        bool policy = SasQuery.NamesPolicy(parameters);
        return Judged(policy, parameters, now, (expires, hasTime) => new BlobReadLink(place.ContainerUri,
            place.Account, place.Container, permissions, expires, hasTime, policy, query));
    }

    public static string ConnectorLink(BlobReadLink readLink, string blobPath)
    {
        ArgumentNullException.ThrowIfNull(readLink);
        return readLink.BlobText(blobPath, withQuery: true);
    }

    public static bool ExpiresSoon(BlobContainerLink link, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(link);
        return link.ExpiresUtc is { } expires
               && expires - now < TimeSpan.FromDays(ModSecurityLimits.SasExpiryWarningDays);
    }

    private readonly record struct Place(Uri ContainerUri, string Account, string Container);

    private static BlobLinkCheck<TLink> Refused<TLink>(BlobLinkProblem problem) where TLink : BlobContainerLink =>
        new(problem, null);

    private static BlobLinkCheck<TLink> Judged<TLink>(bool policy, List<SasQuery.Parameter> parameters,
        DateTimeOffset now, Func<DateTimeOffset?, bool, TLink> make) where TLink : BlobContainerLink
    {
        DateTimeOffset? expires = null;
        bool hasTime = false;
        if (SasQuery.Named(parameters, "se").Count > 0 || !policy)
        {
            if (!SasQuery.TryReadExpiry(parameters, out DateTimeOffset read, out hasTime))
            {
                return Refused<TLink>(BlobLinkProblem.ExpiryUnknown);
            }

            expires = read;
        }

        if (expires <= now)
        {
            return Refused<TLink>(BlobLinkProblem.Expired);
        }

        return new BlobLinkCheck<TLink>(BlobLinkProblem.None, make(expires, hasTime));
    }

    private static BlobLinkProblem Located(ModSecurityRuleFailure failure) => failure switch
    {
        ModSecurityRuleFailure.None => BlobLinkProblem.None,
        ModSecurityRuleFailure.NoLocation => BlobLinkProblem.Empty,
        ModSecurityRuleFailure.NotHttps => BlobLinkProblem.NotHttps,
        ModSecurityRuleFailure.SasCanWrite => BlobLinkProblem.CanWrite,
        ModSecurityRuleFailure.SasScopeTooWide => BlobLinkProblem.NotContainerScope,
        ModSecurityRuleFailure.SasRightsUnknown => BlobLinkProblem.RightsUnknown,
        ModSecurityRuleFailure.SasExpiryUnknown => BlobLinkProblem.ExpiryUnknown,
        _ => BlobLinkProblem.Invalid,
    };

    private static BlobLinkProblem ReadContainer(string text, BlobEndpoint endpoint, out Place place)
    {
        place = default;
        int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        // Uri would trim white space and lower-case the scheme, so the scheme is read as written
        if (text.Length > ModSecurityLimits.MaxLocationLength || schemeEnd <= 0
            || !text[..schemeEnd].All(char.IsAsciiLetterLower)
            || !ModSecurityRules.UrlCharactersAllowed(text, schemeEnd + 3)
            || !Uri.TryCreate(text, UriKind.Absolute, out Uri? parsed)
            || parsed.UserInfo.Length > 0 || parsed.Fragment.Length > 0)
        {
            return BlobLinkProblem.Invalid;
        }

        string rest = text[(schemeEnd + 3)..];
        int authorityEnd = rest.IndexOfAny(['/', '?']);
        string authority = authorityEnd < 0 ? rest : rest[..authorityEnd];
        int mark = rest.IndexOf('?');
        string path = authorityEnd < 0 || authorityEnd == mark
            ? ""
            : rest[authorityEnd..(mark < 0 ? rest.Length : mark)];
        if (authority.Length == 0)
        {
            return BlobLinkProblem.Invalid;
        }

        return endpoint.IsLoopback
            ? ReadLoopback(parsed.Scheme, authority, path, out place)
            : ReadAzure(parsed.Scheme, authority, path, out place);
    }

    private static BlobLinkProblem ReadAzure(string scheme, string authority, string path, out Place place)
    {
        place = default;
        if (scheme != Uri.UriSchemeHttps)
        {
            return BlobLinkProblem.NotHttps;
        }

        string account = authority.EndsWith(AzureHostSuffix, StringComparison.Ordinal)
            ? authority[..^AzureHostSuffix.Length]
            : "";
        string[] segments = Segments(path);
        if (!AccountPattern().IsMatch(account) || segments.Length != 1 || !ContainerPattern().IsMatch(segments[0]))
        {
            return BlobLinkProblem.NotBlobStorage;
        }

        place = new Place(new Uri($"https://{authority}/{segments[0]}"), account, segments[0]);
        return BlobLinkProblem.None;
    }

    private static BlobLinkProblem ReadLoopback(string scheme, string authority, string path, out Place place)
    {
        place = default;
        string port = authority.StartsWith(LoopbackHost + ":", StringComparison.Ordinal)
            ? authority[(LoopbackHost.Length + 1)..]
            : "";
        string[] segments = Segments(path);
        if (scheme != Uri.UriSchemeHttp || !PortPattern().IsMatch(port)
            || int.Parse(port, CultureInfo.InvariantCulture) > 65_535 || segments.Length != 2
            || !AccountPattern().IsMatch(segments[0]) || !ContainerPattern().IsMatch(segments[1]))
        {
            return BlobLinkProblem.NotBlobStorage;
        }

        place = new Place(new Uri($"http://{authority}/{segments[0]}/{segments[1]}"), segments[0], segments[1]);
        return BlobLinkProblem.None;
    }

    // One trailing / is allowed; an empty segment anywhere else fails the name patterns
    private static string[] Segments(string path)
    {
        if (!path.StartsWith('/'))
        {
            return [];
        }

        string trimmed = path.Length > 1 && path.EndsWith('/') ? path[1..^1] : path[1..];
        return trimmed.Split('/');
    }

    private static bool TryReadSas(string text, out string query, out List<SasQuery.Parameter> parameters)
    {
        int mark = text.IndexOf('?');
        query = mark < 0 ? "" : text[(mark + 1)..];
        parameters = SasQuery.Parameters(query);
        return query.Length > 0 && SasQuery.Named(parameters, "sig") is [{ WrittenValue.Length: > 0 }]
               && SasQuery.Named(parameters, "sv") is [{ WrittenValue.Length: > 0 }];
    }

    private static bool IsContainerScope(List<SasQuery.Parameter> parameters) =>
        SasQuery.Values(parameters, "sr") is ["c"]
        && SasQuery.Named(parameters, "ss").Count == 0 && SasQuery.Named(parameters, "srt").Count == 0;

    private static bool IsRightsText(string written) => written.Length > 0 && written.All(char.IsAsciiLetterLower);
}
