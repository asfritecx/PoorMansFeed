namespace PoorMansFeed;

public static partial class AppText
{
    // Settings page: the tab strip, in the order of SettingsTab, and the place names that send the user to a tab
    public const string SettingsTabsName = "Settings sections";
    public const string SettingsTabGeneral = "General";
    public const string SettingsTabFeeds = "Feeds";
    public const string SettingsTabPublishing = "Publishing";
    public const string SettingsTabKeys = "API keys";
    public const string SettingsTabExceptions = "Exceptions";
    public const string OnGeneralTab = "on the " + SettingsTabGeneral + " tab of Settings";
    public const string OnFeedsTab = "on the " + SettingsTabFeeds + " tab of Settings";
    public const string OnPublishingTab = "on the " + SettingsTabPublishing + " tab of Settings";
    public const string OnKeysTab = "on the " + SettingsTabKeys + " tab of Settings";
    public const string OnExceptionsTab = "on the " + SettingsTabExceptions + " tab of Settings";

    /// <summary>The save bar's line for an option's problem: its sentence, then the tab that holds the box.</summary>
    public static string ProblemOnTab(string problem, SettingsTab tab)
    {
        ArgumentNullException.ThrowIfNull(problem);
        return (problem.EndsWith('.') ? problem[..^1] : problem) + " on the " + SettingsTabLabel(tab) + " tab.";
    }

    public static string SettingsTabLabel(SettingsTab tab) => tab switch
    {
        SettingsTab.Feeds => SettingsTabFeeds,
        SettingsTab.Publishing => SettingsTabPublishing,
        SettingsTab.Keys => SettingsTabKeys,
        SettingsTab.Exceptions => SettingsTabExceptions,
        _ => SettingsTabGeneral,
    };

    // Under the ModSecurity location; the whole warning is its tooltip, in Help and in the ModSecurity rules dialog
    public const string ModSecurityLocationWarningShort =
        "Kept and shown as plain text: use a read-only SAS, never the one that publishes the lists.";
}
