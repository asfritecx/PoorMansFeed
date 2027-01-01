using System.Globalization;
using System.Reflection;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.ModSecurity;

namespace PoorMansFeed.Tests;

/// <summary>The upload link may only create, write and delete in one container, and the read link only read.</summary>
public sealed class BlobLinksTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private const string Container = "https://pmfacct.blob.core.windows.net/feeds";
    private const string Signature = "sig=abc%2Fdef%3D";
    private const string Expiry = "se=2027-01-31T00:00:00Z";
    private const string Upload = "sv=2026-04-06&sr=c&sp=cw&" + Expiry + "&" + Signature;
    private const string Read = "sv=2026-04-06&sr=c&sp=r&" + Expiry + "&" + Signature;

    private static BlobLinkProblem UploadProblem(string link) => BlobLinks.CheckUploadLink(link, Now).Problem;

    private static BlobLinkProblem ReadProblem(string link) => BlobLinks.CheckReadLink(link, Now).Problem;

    // The upload link, one rule at a time in the order the judge applies them

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_upload_link_is_Empty(string? link) =>
        Assert.Equal(BlobLinkProblem.Empty, UploadProblem(link!));

    [Theory]
    [InlineData("pmfacct.blob.core.windows.net/feeds?" + Upload)]
    [InlineData("https://user@pmfacct.blob.core.windows.net/feeds?" + Upload)]
    [InlineData(Container + "?" + Upload + "#part")]
    [InlineData(Container + "?" + Upload + "&x=a b")]
    [InlineData(Container + "?" + Upload + "&x=%zz")]
    [InlineData("https:///feeds?" + Upload)]
    [InlineData(" " + Container + "?" + Upload)]
    [InlineData("\t\n" + Container + "?" + Upload)]
    [InlineData("HTTPS://pmfacct.blob.core.windows.net/feeds?" + Upload)]
    [InlineData("Https://pmfacct.blob.core.windows.net/feeds?" + Upload)]
    public void An_upload_link_that_isnt_a_plain_url_is_Invalid(string link) =>
        Assert.Equal(BlobLinkProblem.Invalid, UploadProblem(link));

    [Fact]
    public void An_upload_link_over_the_length_limit_is_Invalid()
    {
        string link = Container + "?" + Upload + "&x=";
        link += new string('a', ModSecurityLimits.MaxLocationLength + 1 - link.Length);

        Assert.Equal(BlobLinkProblem.Invalid, UploadProblem(link));
        Assert.Equal(BlobLinkProblem.None, UploadProblem(link[..^1]));
    }

    [Theory]
    [InlineData("http://pmfacct.blob.core.windows.net/feeds?" + Upload)]
    [InlineData("ftp://pmfacct.blob.core.windows.net/feeds?" + Upload)]
    public void An_upload_link_not_over_https_is_NotHttps(string link) =>
        Assert.Equal(BlobLinkProblem.NotHttps, UploadProblem(link));

    [Theory]
    [InlineData("https://pmfacct.blob.core.windows.net.example.com/feeds?" + Upload)]
    [InlineData("https://pmfacct.file.core.windows.net/feeds?" + Upload)]
    [InlineData("https://example.com/feeds?" + Upload)]
    [InlineData("https://ab.blob.core.windows.net/feeds?" + Upload)]
    [InlineData("https://abcdefghijklmnopqrstuvwxy.blob.core.windows.net/feeds?" + Upload)]
    [InlineData("https://PMFACCT.blob.core.windows.net/feeds?" + Upload)]
    [InlineData("https://pmf-acct.blob.core.windows.net/feeds?" + Upload)]
    [InlineData("https://pmfacct.blob.core.windows.net:443/feeds?" + Upload)]
    [InlineData("https://pmfacct.blob.core.windows.net?" + Upload)]
    [InlineData("https://pmfacct.blob.core.windows.net/?" + Upload)]
    [InlineData(Container + "/fortigate?" + Upload)]
    [InlineData(Container + "//?" + Upload)]
    [InlineData("https://pmfacct.blob.core.windows.net/Feeds?" + Upload)]
    [InlineData("https://pmfacct.blob.core.windows.net/fe?" + Upload)]
    [InlineData("https://pmfacct.blob.core.windows.net/-feeds?" + Upload)]
    [InlineData("https://pmfacct.blob.core.windows.net/feeds-?" + Upload)]
    [InlineData("https://pmfacct.blob.core.windows.net/fe--eds?" + Upload)]
    [InlineData("https://pmfacct.blob.core.windows.net/f%65eds?" + Upload)]
    public void An_upload_link_that_isnt_one_Azure_container_is_NotBlobStorage(string link) =>
        Assert.Equal(BlobLinkProblem.NotBlobStorage, UploadProblem(link));

    [Fact]
    public void Container_and_account_names_at_their_limits_pass()
    {
        string account = new('a', 24);
        string container = "a" + new string('b', 61) + "9";

        Assert.Equal(BlobLinkProblem.None,
            UploadProblem($"https://{account}.blob.core.windows.net/{container}?{Upload}"));
        Assert.Equal(BlobLinkProblem.None, UploadProblem($"https://abc.blob.core.windows.net/a-b?{Upload}"));
    }

    [Theory]
    [InlineData(Container)]
    [InlineData(Container + "?")]
    [InlineData(Container + "?sv=2026-04-06&sr=c&sp=cw&" + Expiry)]
    [InlineData(Container + "?sr=c&sp=cw&" + Expiry + "&" + Signature)]
    [InlineData(Container + "?sv=2026-04-06&sr=c&sp=cw&" + Expiry + "&sig=")]
    [InlineData(Container + "?sv=&sr=c&sp=cw&" + Expiry + "&" + Signature)]
    [InlineData(Container + "?sv=2026-04-06&sr=c&sp=cw&" + Expiry + "&" + Signature + "&sig=xyz")]
    [InlineData(Container + "?sv=2026-04-06&sv=2026-04-06&sr=c&sp=cw&" + Expiry + "&" + Signature)]
    [InlineData(Container + "?sv=2026-04-06&sr=c&sp=cw&" + Expiry + "&SIG=abc")]
    public void An_upload_link_without_a_SAS_is_NoSas(string link) =>
        Assert.Equal(BlobLinkProblem.NoSas, UploadProblem(link));

    [Theory]
    [InlineData("sv=2026-04-06&sp=cw&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=b&sp=cw&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=d&sp=cw&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sr=c&sp=cw&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&ss=b&sr=c&sp=cw&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&srt=co&sr=c&sp=cw&" + Expiry + "&" + Signature)]
    public void An_upload_link_not_for_one_container_is_NotContainerScope(string query) =>
        Assert.Equal(BlobLinkProblem.NotContainerScope, UploadProblem(Container + "?" + query));

    [Theory]
    [InlineData("sv=2026-04-06&sr=c&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cw&sp=cw&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=c%2Cw&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cw&Sp=r&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cw&" + Expiry + "&" + Signature + "&")]
    [InlineData("sv=2026-04-06&sr=c&si=&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&si=p&si=q&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&si=%20&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cwp&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cwe&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cwm&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cwo&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cwi&" + Expiry + "&" + Signature)]
    public void An_upload_link_whose_rights_cant_be_read_is_RightsUnknown(string query) =>
        Assert.Equal(BlobLinkProblem.RightsUnknown, UploadProblem(Container + "?" + query));

    [Theory]
    [InlineData("c")]
    [InlineData("w")]
    [InlineData("d")]
    public void An_upload_link_that_cant_create_and_write_is_CannotUpload(string rights) =>
        Assert.Equal(BlobLinkProblem.CannotUpload,
            UploadProblem($"{Container}?sv=2026-04-06&sr=c&sp={rights}&{Expiry}&{Signature}"));

    [Theory]
    [InlineData("rcw")]
    [InlineData("cwl")]
    [InlineData("racwdl")]
    [InlineData("cwf")]
    [InlineData("cwt")]
    [InlineData("acwdtx")]
    public void An_upload_link_that_can_read_or_list_is_CanRead(string rights) =>
        Assert.Equal(BlobLinkProblem.CanRead,
            UploadProblem($"{Container}?sv=2026-04-06&sr=c&sp={rights}&{Expiry}&{Signature}"));

    [Theory]
    [InlineData("sv=2026-04-06&sr=c&sp=cw&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cw&se=tomorrow&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cw&se=2027-01-31T00:00:00+01:00&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cw&" + Expiry + "&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=cw&" + Expiry + "&skoid=x&" + Signature)]
    public void An_upload_link_whose_expiry_cant_be_read_is_ExpiryUnknown(string query) =>
        Assert.Equal(BlobLinkProblem.ExpiryUnknown, UploadProblem(Container + "?" + query));

    [Theory]
    [InlineData("se=2026-12-08T12:00:00Z")]
    [InlineData("se=2026-12-08")]
    [InlineData("se=2025-01-01T00:00:00Z")]
    public void An_upload_link_at_or_past_its_expiry_is_Expired(string expiry) =>
        Assert.Equal(BlobLinkProblem.Expired,
            UploadProblem($"{Container}?sv=2026-04-06&sr=c&sp=cw&{expiry}&{Signature}"));

    [Fact]
    public void A_create_and_write_upload_link_passes_with_its_parts()
    {
        BlobLinkCheck<BlobUploadLink> check = BlobLinks.CheckUploadLink(Container + "/?" + Upload, Now);

        Assert.Equal(BlobLinkProblem.None, check.Problem);
        BlobUploadLink link = Assert.IsType<BlobUploadLink>(check.Link);
        Assert.Equal(Container, link.ContainerUri.AbsoluteUri);
        Assert.Equal("", link.ContainerUri.Query);
        Assert.Equal("pmfacct", link.Account);
        Assert.Equal("feeds", link.Container);
        Assert.Equal("cw", link.Permissions);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero), link.ExpiresUtc);
        Assert.True(link.ExpiryHasTime);
        Assert.False(link.NamesPolicy);
        Assert.Equal(Upload, link.SasQuery);
    }

    [Theory]
    [InlineData("cw")]
    [InlineData("cwd")]
    [InlineData("acdwxy")]
    public void Other_rights_beside_create_and_write_pass(string rights) =>
        Assert.Equal(BlobLinkProblem.None,
            UploadProblem($"{Container}?sv=2026-04-06&sr=c&sp={rights}&{Expiry}&{Signature}"));

    [Fact]
    public void An_upload_link_naming_a_stored_policy_passes_without_rights_or_expiry()
    {
        BlobLinkCheck<BlobUploadLink> check =
            BlobLinks.CheckUploadLink($"{Container}?sv=2026-04-06&sr=c&si=upload&{Signature}", Now);

        Assert.Equal(BlobLinkProblem.None, check.Problem);
        Assert.True(check.Link!.NamesPolicy);
        Assert.Null(check.Link.Permissions);
        Assert.Null(check.Link.ExpiresUtc);
        Assert.False(check.Link.ExpiryHasTime);
    }

    [Theory]
    [InlineData("se=2026-12-31T00:00:00Z", true)]
    [InlineData("se=2026-12-31", false)]
    public void ExpiryHasTime_says_whether_the_expiry_gives_a_time(string expiry, bool hasTime)
    {
        BlobLinkCheck<BlobUploadLink> upload =
            BlobLinks.CheckUploadLink($"{Container}?sv=2026-04-06&sr=c&sp=cw&{expiry}&{Signature}", Now);
        BlobLinkCheck<BlobReadLink> read =
            BlobLinks.CheckReadLink($"{Container}?sv=2026-04-06&sr=c&sp=r&{expiry}&{Signature}", Now);

        Assert.Equal(hasTime, upload.Link!.ExpiryHasTime);
        Assert.Equal(hasTime, read.Link!.ExpiryHasTime);
    }

    [Fact]
    public void The_loopback_endpoint_takes_a_path_style_http_link_that_Azure_refuses()
    {
        const string link = "http://127.0.0.1:10000/pmftest/feeds?" + Upload;

        BlobLinkCheck<BlobUploadLink> check = BlobLinks.CheckUploadLink(link, Now, BlobEndpoint.Loopback);

        Assert.Equal(BlobLinkProblem.None, check.Problem);
        Assert.Equal("http://127.0.0.1:10000/pmftest/feeds", check.Link!.ContainerUri.AbsoluteUri);
        Assert.Equal("pmftest", check.Link.Account);
        Assert.Equal("feeds", check.Link.Container);
        Assert.Equal(BlobLinkProblem.NotHttps, UploadProblem(link));
    }

    [Theory]
    [InlineData("http://127.0.0.1/pmftest/feeds?" + Upload)]
    [InlineData("http://127.0.0.1:0/pmftest/feeds?" + Upload)]
    [InlineData("http://localhost:10000/pmftest/feeds?" + Upload)]
    [InlineData("http://127.0.0.1:10000/feeds?" + Upload)]
    [InlineData("https://127.0.0.1:10000/pmftest/feeds?" + Upload)]
    [InlineData("https://pmfacct.blob.core.windows.net/feeds?" + Upload)]
    public void The_loopback_endpoint_takes_only_its_own_form(string link) =>
        Assert.Equal(BlobLinkProblem.NotBlobStorage,
            BlobLinks.CheckUploadLink(link, Now, BlobEndpoint.Loopback).Problem);

    // The read link: CheckLocation first, then the container, the SAS and its rights

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void An_empty_read_link_is_Empty(string? link) => Assert.Equal(BlobLinkProblem.Empty, ReadProblem(link!));

    [Theory]
    [InlineData("ftp://pmfacct.blob.core.windows.net/feeds?" + Read)]
    [InlineData(Container + "?" + Read + "&x=a b")]
    [InlineData(Container + "/../other?" + Read)]
    [InlineData(" " + Container + "?" + Read)]
    [InlineData("\t\n" + Container + "?" + Read)]
    [InlineData("HTTPS://pmfacct.blob.core.windows.net/feeds?" + Read)]
    public void A_read_link_CheckLocation_refuses_is_Invalid(string link) =>
        Assert.Equal(BlobLinkProblem.Invalid, ReadProblem(link));

    [Theory]
    [InlineData("http://pmfacct.blob.core.windows.net/feeds?" + Read)]
    [InlineData("/srv/feeds")]
    public void A_read_link_not_over_https_is_NotHttps(string link) =>
        Assert.Equal(BlobLinkProblem.NotHttps, ReadProblem(link));

    [Theory]
    [InlineData("sv=2026-04-06&sr=c&sp=rw&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=rlw&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=rc&" + Expiry + "&" + Signature)]
    public void A_read_link_that_can_write_is_CanWrite(string query) =>
        Assert.Equal(BlobLinkProblem.CanWrite, ReadProblem(Container + "?" + query));

    [Theory]
    [InlineData("sv=2026-04-06&sr=d&sp=r&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=b&sp=r&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sp=r&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&ss=b&sr=c&sp=r&" + Expiry + "&" + Signature)]
    public void A_read_link_not_for_one_container_is_NotContainerScope(string query) =>
        Assert.Equal(BlobLinkProblem.NotContainerScope, ReadProblem(Container + "?" + query));

    [Theory]
    [InlineData("sv=2026-04-06&sr=c&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=r&Sp=rw&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&si=&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&si=p&si=q&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=r&sp=r&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=r%6C&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&si=%20&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&si=p&SP=rw&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&si=p&sP=w&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&si=p&%73p=w&" + Signature)]
    public void A_read_link_whose_rights_cant_be_read_is_RightsUnknown(string query) =>
        Assert.Equal(BlobLinkProblem.RightsUnknown, ReadProblem(Container + "?" + query));

    [Theory]
    [InlineData("sv=2026-04-06&sr=c&sp=r&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&sp=r&se=soon&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&si=p&se=soon&" + Signature)]
    public void A_read_link_whose_expiry_cant_be_read_is_ExpiryUnknown(string query) =>
        Assert.Equal(BlobLinkProblem.ExpiryUnknown, ReadProblem(Container + "?" + query));

    [Theory]
    [InlineData("https://example.com/feeds?" + Read)]
    [InlineData("https://pmfacct.blob.core.windows.net:8443/feeds?" + Read)]
    [InlineData(Container + "/fortigate?" + Read)]
    [InlineData("https://pmfacct.blob.core.windows.net/x?" + Read)]
    public void A_read_link_that_isnt_one_Azure_container_is_NotBlobStorage(string link) =>
        Assert.Equal(BlobLinkProblem.NotBlobStorage, ReadProblem(link));

    [Theory]
    [InlineData(Container)]
    [InlineData(Container + "?sv=2026-04-06&sr=c&sp=r&" + Expiry)]
    [InlineData(Container + "?sr=c&sp=r&" + Expiry + "&" + Signature)]
    [InlineData(Container + "?sv=2026-04-06&sr=c&sp=r&" + Expiry + "&sig=")]
    [InlineData(Container + "?sv=&sr=c&sp=r&" + Expiry + "&" + Signature)]
    [InlineData(Container + "?sv=2026-04-06&sr=c&sp=r&" + Expiry + "&" + Signature + "&sig=xyz")]
    [InlineData(Container + "?sv=2026-04-06&sv=2026-04-06&sr=c&sp=r&" + Expiry + "&" + Signature)]
    public void A_read_link_without_a_SAS_is_NoSas(string link) =>
        Assert.Equal(BlobLinkProblem.NoSas, ReadProblem(link));

    [Theory]
    [InlineData("sv=2026-04-06&sr=c&sp=l&" + Expiry + "&" + Signature)]
    [InlineData("sv=2026-04-06&sr=c&si=p&sp=l&" + Signature)]
    public void A_read_link_that_cant_read_is_CannotRead(string query) =>
        Assert.Equal(BlobLinkProblem.CannotRead, ReadProblem(Container + "?" + query));

    [Fact]
    public void A_read_link_at_its_expiry_is_Expired() =>
        Assert.Equal(BlobLinkProblem.Expired,
            ReadProblem($"{Container}?sv=2026-04-06&sr=c&sp=r&se=2026-12-08T12:00:00Z&{Signature}"));

    [Theory]
    [InlineData("r")]
    [InlineData("rl")]
    public void A_read_or_read_and_list_link_passes(string rights)
    {
        BlobLinkCheck<BlobReadLink> check = BlobLinks.CheckReadLink(
            $"{Container}?sv=2026-04-06&sr=c&sp={rights}&{Expiry}&{Signature}", Now);

        Assert.Equal(BlobLinkProblem.None, check.Problem);
        Assert.Equal(rights, check.Link!.Permissions);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero), check.Link.ExpiresUtc);
        Assert.False(check.Link.NamesPolicy);
    }

    [Fact]
    public void A_read_link_naming_a_stored_policy_passes_without_rights_or_expiry()
    {
        const string link = Container + "?sv=2026-04-06&sr=c&si=p&" + Signature;

        BlobLinkCheck<BlobReadLink> check = BlobLinks.CheckReadLink(link, Now);

        Assert.Equal(BlobLinkProblem.None, check.Problem);
        Assert.True(check.Link!.NamesPolicy);
        Assert.Null(check.Link.Permissions);
        Assert.Null(check.Link.ExpiresUtc);
        Assert.False(check.Link.ExpiryHasTime);
        Assert.Equal(BlobLinkProblem.None, ReadProblem(Container + "?sv=2026-04-06&sr=c&si=p&sp=r&" + Signature));
        // The ModSecurity location still needs its rights in the link
        Assert.Equal(ModSecurityRuleFailure.SasRightsUnknown, ModSecurityRules.CheckLocation(link));
        Assert.Equal(ModSecurityRuleFailure.SasRightsUnknown, ModSecurityRules.CheckLocation(link, allowPolicy: false));
        Assert.Equal(ModSecurityRuleFailure.None, ModSecurityRules.CheckLocation(link, allowPolicy: true));
    }

    [Fact]
    public void A_policy_read_link_that_shows_a_write_right_is_CanWrite() =>
        Assert.Equal(BlobLinkProblem.CanWrite, ReadProblem(Container + "?sv=2026-04-06&sr=c&si=p&sp=rw&" + Signature));

    [Fact]
    public void A_policy_with_a_blank_name_names_no_policy()
    {
        const string query = "sv=2026-04-06&sr=c&si=%20&" + Signature;

        Assert.Equal(ModSecurityRuleFailure.SasRightsUnknown,
            ModSecurityRules.CheckLocation(Container + "?" + query, allowPolicy: true));
        Assert.Equal(BlobLinkProblem.RightsUnknown, ReadProblem(Container + "?" + query));
        Assert.Equal(BlobLinkProblem.RightsUnknown, UploadProblem(Container + "?" + query));
    }

    [Theory]
    [InlineData("&skoid=o&ske=2025-01-01T00:00:00Z")]
    [InlineData("&skoid=o&ske=2027-01-01T00:00:00Z")]
    [InlineData("&ske=2027-01-01T00:00:00Z")]
    public void A_user_delegation_link_names_no_policy(string delegation)
    {
        // A user delegation SAS can't use a stored policy, so its rights and expiry must be in the link
        string noRights = $"{Container}?sv=2026-04-06&sr=c&si=p{delegation}&{Expiry}&{Signature}";
        string noExpiry = $"{Container}?sv=2026-04-06&sr=c&si=p&sp=cw{delegation}&{Signature}";

        Assert.Equal(BlobLinkProblem.RightsUnknown, UploadProblem(noRights));
        Assert.Equal(BlobLinkProblem.RightsUnknown, ReadProblem(noRights));
        Assert.Equal(BlobLinkProblem.ExpiryUnknown, UploadProblem(noExpiry));
        Assert.Equal(BlobLinkProblem.ExpiryUnknown, ReadProblem(noExpiry.Replace("sp=cw", "sp=r")));
    }

    [Fact]
    public void A_policy_upload_link_passes_the_read_judge_too_and_is_known_by_its_signature_and_policy()
    {
        // The types can't tell this pair apart, so the saved upload link's signature hash and policy name are compared
        const string link = Container + "?sv=2026-04-06&sr=c&si=upload&" + Signature;
        BlobUploadLink upload = BlobLinks.CheckUploadLink(link, Now).Link!;
        BlobReadLink read = BlobLinks.CheckReadLink(link, Now).Link!;
        BlobReadLink other = BlobLinks.CheckReadLink(Container + "?sv=2026-04-06&sr=c&si=read&sig=xyz", Now).Link!;

        Assert.Equal(upload.SignatureHash, read.SignatureHash);
        Assert.Equal("upload", upload.PolicyId);
        Assert.Equal(upload.PolicyId, read.PolicyId);
        Assert.NotEqual(upload.SignatureHash, other.SignatureHash);
        Assert.Equal("read", other.PolicyId);
        Assert.Matches("^[0-9a-f]{64}$", upload.SignatureHash);
        Assert.DoesNotContain("abc", upload.SignatureHash, StringComparison.Ordinal);
        Assert.Null(BlobLinks.CheckReadLink(Container + "?" + Read, Now).Link!.PolicyId);
    }

    [Fact]
    public void A_read_and_list_link_passes_the_location_rule_and_the_read_judge_alike()
    {
        // The read link takes its no-write rule from the location's, so a narrower location rule shows up here
        const string link = Container + "?sv=2026-04-06&sr=c&sp=rl&" + Expiry + "&" + Signature;

        Assert.Equal(ModSecurityRuleFailure.None, ModSecurityRules.CheckLocation(link));
        Assert.Equal(BlobLinkProblem.None, ReadProblem(link));
    }

    // The link a firewall is given, and what the text forms show

    [Fact]
    public void The_connector_link_keeps_the_SAS_as_written()
    {
        const string query = "sv=2026-04-06&sr=c&sp=r&se=2027-01-31T00%3A00%3A00Z&sig=a%2Bb%2Fc%3D";
        const string uploadQuery = "sv=2026-04-06&sr=c&sp=cw&se=2027-01-31T00%3A00%3A00Z&sig=a%2Bb%2Fc%3D";
        BlobReadLink read = BlobLinks.CheckReadLink(Container + "?" + query, Now).Link!;
        BlobUploadLink upload = BlobLinks.CheckUploadLink(Container + "?" + uploadQuery, Now).Link!;

        string link = BlobLinks.ConnectorLink(read, "fortigate/AS13335_ipv4.txt");

        Assert.Equal(Container + "/fortigate/AS13335_ipv4.txt?" + query, link);
        Assert.Equal(Container + "/fortigate/AS13335_ipv4.txt?" + uploadQuery,
            upload.BlobUri("fortigate/AS13335_ipv4.txt").AbsoluteUri);
        Assert.Equal(Container + "/fortigate/AS13335_ipv4.txt",
            upload.AnonymousBlobUri("fortigate/AS13335_ipv4.txt").AbsoluteUri);
        Assert.True(link.Length <= BlobLinks.ConnectorLinkMaxLength);
    }

    [Fact]
    public void A_blob_path_is_escaped_segment_by_segment()
    {
        BlobReadLink read = BlobLinks.CheckReadLink(Container + "?" + Read, Now).Link!;

        Assert.Equal(Container + "/modsecurity/a%20b%23c.txt?" + Read,
            BlobLinks.ConnectorLink(read, "modsecurity/a b#c.txt"));
        Assert.Throws<ArgumentException>(() => BlobLinks.ConnectorLink(read, "fortigate//x.txt"));
        Assert.Throws<ArgumentException>(() => BlobLinks.ConnectorLink(read, "../x.txt"));
        Assert.Throws<ArgumentException>(() => BlobLinks.ConnectorLink(read, ""));
    }

    [Fact]
    public void The_text_forms_show_no_SAS()
    {
        BlobLinkCheck<BlobReadLink> check = BlobLinks.CheckReadLink(Container + "?" + Read, Now);
        BlobLinkCheck<BlobUploadLink> upload = BlobLinks.CheckUploadLink(Container + "?" + Upload, Now);

        foreach (string text in new[] { check.Link!.ToString(), $"{check}", $"{upload}", upload.Link!.ToString() })
        {
            Assert.DoesNotContain("?", text, StringComparison.Ordinal);
            Assert.DoesNotContain("sig", text, StringComparison.Ordinal);
        }

        Assert.Equal(Container, check.Link.ToString());
    }

    [Fact]
    public void A_link_expires_soon_within_the_warning_days()
    {
        static string LinkExpiring(DateTimeOffset at) => string.Create(CultureInfo.InvariantCulture,
            $"{Container}?sv=2026-04-06&sr=c&sp=r&se={at.UtcDateTime:yyyy-MM-ddTHH:mm:ss}Z&{Signature}");
        BlobReadLink soon = BlobLinks.CheckReadLink(LinkExpiring(Now.AddDays(13)), Now).Link!;
        BlobReadLink later = BlobLinks.CheckReadLink(LinkExpiring(Now.AddDays(15)), Now).Link!;
        BlobReadLink policy =
            BlobLinks.CheckReadLink(Container + "?sv=2026-04-06&sr=c&si=p&" + Signature, Now).Link!;

        Assert.True(BlobLinks.ExpiresSoon(soon, Now));
        Assert.False(BlobLinks.ExpiresSoon(later, Now));
        Assert.False(BlobLinks.ExpiresSoon(policy, Now));
        Assert.True(BlobLinks.ExpiresSoon(later, Now.AddDays(2)));
    }

    // Only a read link can become a firewall's link, and only an upload link can reach the upload client

    [Fact]
    public void The_connector_link_takes_only_a_read_link() =>
        Assert.Equal(typeof(BlobReadLink),
            typeof(BlobLinks).GetMethod(nameof(BlobLinks.ConnectorLink))!.GetParameters()[0].ParameterType);

    [Fact]
    public void An_upload_link_gives_no_public_text_but_its_names_and_rights()
    {
        const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
        IEnumerable<string> properties = typeof(BlobUploadLink).GetProperties(Public)
            .Where(property => property.PropertyType == typeof(string)).Select(property => property.Name);
        IEnumerable<string> methods = typeof(BlobUploadLink).GetMethods(Public)
            .Where(method => !method.IsSpecialName && method.ReturnType == typeof(string))
            .Select(method => method.Name);

        Assert.Equal(["Account", "Container", "Permissions", "ToString"],
            properties.Concat(methods).Distinct().Order());
    }
}
