using System.Globalization;
using PoorMansFeed.Core.ModSecurity;

namespace PoorMansFeed;

public static partial class AppText
{
    public const string SettingsCaption = "Export folder, feeds, API keys and the networks no feed blocks";
    public const string AsnExportHeader = "ASN export";
    public const string AsnExportWritesFeeds = "Write the ticked feed types with each ASN export";
    public const string IncludeIPv4 = "Include IPv4 networks";
    public const string IncludeIPv6 = "Include IPv6 networks";
    public const string SplitByFamily = "Write IPv4 and IPv6 to separate files";
    public const string EnterFirstRuleId = "Enter the first rule id for new lists.";
    public const string FixModSecurityLocation = "Correct the ModSecurity location or clear it.";

    public const string FeedTypesHeader = "Write feed";

    public const string FeedTypesCaption = "Write feed and Export write one feed of each type ticked";

    public const string WriteFortigateFeedsLabel = "Fortigate threat feeds, in the fortigate folder";
    public const string WriteModSecurityListsLabel = "ModSecurity IP lists, in the modsecurity folder";
    public const string ModSecurityLocationName = "ModSecurity list location";
    public const string ModSecurityFirstRuleIdLabel = "First rule id for new lists";
    public const string ModSecurityFirstRuleIdName = "First rule id for new lists";

    // Not a const: the highest rule id is formatted from its constant
    public static readonly string ModSecurityFirstRuleIdCaption =
        "A new list takes this id, or the next one above every id kept, up to "
        + ModSecurityLimits.RuleIdMax.ToString("N0", CultureInfo.InvariantCulture);
}
