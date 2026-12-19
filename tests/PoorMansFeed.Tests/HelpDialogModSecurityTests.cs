using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PoorMansFeed.Core.AbuseIpDb;

namespace PoorMansFeed.Tests;

/// <summary>Help's ModSecurity section, in a headless Help dialog.</summary>
public sealed class HelpDialogModSecurityTests
{
    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static TextBlock[] Paragraphs(HelpDialog dialog, string list = "HelpModSecurityList") =>
        dialog.FindControl<ItemsControl>(list)!.GetVisualDescendants().OfType<TextBlock>().ToArray();

    [Fact]
    public void The_section_follows_AbuseIPDB_and_its_paragraphs_carry_the_rules_dialog_notes()
    {
        Assert.Equal("5. AbuseIPDB", AppText.HelpAbuseHeading);
        Assert.Equal("6. ModSecurity", AppText.HelpModSecurityHeading);
        Assert.Equal("7. Cloud Address Lookup", AppText.HelpCloudSearchHeading);
        Assert.Equal("8. Saved feeds", AppText.HelpSavedFeedsHeading);

        IReadOnlyList<string> texts = AppText.HelpModSecurityTexts;
        Assert.Equal(12, texts.Count);
        Assert.StartsWith("Your web server reads the ModSecurity lists only when it starts and when it reloads", texts[0]);
        Assert.Contains("nginx -s reload, or apachectl graceful on Apache", texts[0]);
        Assert.Contains("by default a server won't start with a list that fails", texts[1]);
        Assert.Contains("https://", texts[2]);
        // The Settings page shows the location note in short; Help keeps the whole of it
        Assert.Equal(AppText.ModSecurityLocationWarning, texts[3]);
        Assert.Equal(AppText.ModSecurityRulesNoteIds, texts[4]);
        Assert.Equal(AppText.ModSecurityStartFreshRuleIds, texts[5]);
        // Retire feed empties an unticked type's files, so the paragraph before it names only the writes
        Assert.Equal("Unticking a feed type " + AppText.OnFeedsTab + " leaves its files as they were, and they stop "
            + "updating: Write feed and Export no longer write or delete them.", texts[6]);
        Assert.Equal("Retire feed, on " + AppText.AbuseIpDbTitle + ", empties the AbuseIPDB files in both the fortigate and "
            + "modsecurity folders, whatever is ticked. To retire the AbuseIPDB list of a type you unticked, press Retire "
            + "feed and then Write feed, which fills the ticked type's files again.", texts[7]);
        Assert.Contains("error_log at info", texts[8]);
        Assert.Contains("the audit log has it too while SecAuditEngine is On", texts[8]);
        Assert.Equal(AppText.ModSecurityRulesNoteClose, texts[9]);
        Assert.Equal(AppText.ModSecurityRulesNoteListen, texts[10]);
        Assert.StartsWith("Known limits: ", texts[11]);
        Assert.Contains(AbuseIpDbLimits.MaxFeedEntries.ToString("N0", CultureInfo.InvariantCulture) + " addresses a family",
            texts[11]);
        Assert.Contains(texts[4], AppText.ModSecurityRulesNotes);
        Assert.Contains(texts[5], AppText.ModSecurityRulesNotes);
        Assert.Contains(texts[9], AppText.ModSecurityRulesNotes);
        Assert.Contains(texts[10], AppText.ModSecurityRulesNotes);
    }

    // The proxy's own error is what a visitor behind one sees, so the paragraph names it with the logs
    [Fact]
    public void The_close_paragraph_says_nothing_is_sent_and_where_it_shows()
    {
        Assert.Equal("Close with no reply (444)", AppText.ModSecurityClose);
        Assert.StartsWith(AppText.ModSecurityClose + " sends nothing back", AppText.ModSecurityRulesNoteClose);
        Assert.Contains("nginx logs the request as 444; Apache logs it as 403", AppText.ModSecurityRulesNoteClose);
        Assert.Contains("the proxy answers the visitor with its own error, and may first try another server",
            AppText.ModSecurityRulesNoteClose);
    }

    // The feed texts name a threat feed, never a Fortigate feed alone, as a ModSecurity copy can be written too
    [Fact]
    public void The_feed_texts_say_threat_feed_and_Help_names_Retire_feed_for_the_feed_types()
    {
        Assert.Equal("Build a threat feed from Google Cloud ranges", AppText.GoogleCloudCaption);
        Assert.Equal("Build a threat feed from Azure service tags", AppText.AzureCaption);
        Assert.Equal("Build a threat feed from AWS IP ranges", AppText.AwsCaption);
        Assert.Equal("Download AbuseIPDB's blacklist and write a threat feed from it", AppText.AbuseIpDbCaption);
        Assert.Equal("Write the ticked ranges to a threat feed of each type ticked " + AppText.OnFeedsTab,
            AppText.WriteFeedTooltip);
        Assert.Equal("Cut out of every feed before it's written; the ASN report still lists every network",
            AppText.ExceptionsMessage);
        Assert.Contains("it also writes a feed of each type ticked, FortiGate or ModSecurity.", AppText.HelpExportText);
        Assert.Contains("for one service and region. Tick all and Untick all tick or untick every range shown. Networks listed",
            AppText.HelpExportText);
        Assert.Contains("When the ticked feed types are set " + AppText.OnFeedsTab + " to be written with each ASN export,",
            AppText.HelpExportText);
        // The feed types caption is one line; the rest of what it said is in Help
        Assert.Contains("A type you untick keeps its files as they were. Retire feed empties a feed's files in both "
            + "folders, whatever is ticked.", AppText.HelpExportText);
        Assert.EndsWith("Networks listed " + AppText.OnExceptionsTab + " are cut out of every feed. The ASN report still "
            + "lists every network.", AppText.HelpExportText);
        Assert.Equal("Write feed and Export write one feed of each type ticked", AppText.FeedTypesCaption);
        string[] texts = [AppText.GoogleCloudCaption, AppText.AzureCaption, AppText.AwsCaption, AppText.AbuseIpDbCaption,
            AppText.WriteFeedTooltip, AppText.ExceptionsMessage, AppText.HelpExportText, AppText.HelpAbuseText(),
            AppText.WriteAbuseFeedTooltip(true), AppText.WriteAbuseFeedTooltip(false)];
        Assert.All(texts, text =>
        {
            Assert.DoesNotContain("Fortigate feed", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Fortigate threat feed", text, StringComparison.OrdinalIgnoreCase);
        });
    }

    // About 95 caption characters fit one line at the window's minimum width, fewer where a caption is indented
    [Fact]
    public void The_settings_captions_are_one_line_and_Help_keeps_what_they_left_out()
    {
        string[] captions = [AppText.IPv6Caption, AppText.AbuseIpDbKeepDaysCaption, AppText.RefreshAllTimerCaption,
            AppText.BlobReadLinkCaption, AppText.ExceptionsMessage, AppText.FeedTypesCaption,
            AppText.ModSecurityFirstRuleIdCaption, AppText.ModSecurityLocationWarningShort];
        Assert.All(captions, caption => Assert.InRange(caption.Length, 1, 90));
        Assert.Equal("When off, IPv6 is left out of searches and exports; turning it on needs a dataset update",
            AppText.IPv6Caption);
        Assert.Contains("When IPv6 is off " + AppText.OnGeneralTab + ", IPv6 networks are left out of the dataset, "
            + "searches and exports; turning it back on needs a dataset update.", AppText.HelpDatasetText());
        Assert.Equal("Runs one interval after the app opens, this setting is saved or the last refresh ends",
            AppText.RefreshAllTimerCaption);
        Assert.Contains("choose Always Allow", AppText.HelpSavedFeedsText);
        Assert.Equal("A read-only container link the firewalls fetch the feeds with, never the upload link",
            AppText.BlobReadLinkCaption);
        Assert.Contains("set under " + AppText.BlobHeader + " " + AppText.OnPublishingTab, AppText.HelpBlobStorageTexts[0]);
    }

    [AvaloniaFact]
    public void The_section_follows_AbuseIPDB_in_the_scroll_with_a_card_title_and_a_wrapped_paragraph_each()
    {
        var dialog = new HelpDialog();
        dialog.Show();
        try
        {
            Settle(dialog);
            ScrollViewer scroll = dialog.FindControl<ScrollViewer>("HelpScroll")!;
            TextBlock heading = dialog.FindControl<TextBlock>("ModSecurityHeading")!;
            Assert.Equal(AppText.HelpModSecurityHeading, heading.Text);
            Assert.Contains("card-title", heading.Classes);

            var section = (StackPanel)heading.Parent!;
            var sections = (StackPanel)section.Parent!;
            var abuseSection = (StackPanel)dialog.FindControl<TextBlock>("AbuseText")!.Parent!;
            Assert.Same(section, sections.Children[^4]);
            Assert.Equal(sections.Children.IndexOf(abuseSection) + 1, sections.Children.IndexOf(section));
            Assert.Contains(scroll, section.GetVisualAncestors());

            ItemsControl list = dialog.FindControl<ItemsControl>("HelpModSecurityList")!;
            TextBlock[] paragraphs = Paragraphs(dialog);
            Assert.Equal(AppText.HelpModSecurityTexts, paragraphs.Select(block => block.Text));
            Assert.All(paragraphs, block =>
            {
                Assert.Equal(TextWrapping.Wrap, block.TextWrapping);
                Assert.True(block.Bounds.Width <= list.Bounds.Width + 0.5,
                    $"A paragraph is {block.Bounds.Width} px wide in a {list.Bounds.Width} px list.");
            });
            Assert.True(paragraphs[0].Bounds.Height > paragraphs[2].Bounds.Height,
                $"The first paragraph is {paragraphs[0].Bounds.Height} px high and the third {paragraphs[2].Bounds.Height}, so they don't wrap.");
        }
        finally
        {
            dialog.Close();
        }
    }

    // Cloud Address Lookup is the seventh section, after ModSecurity
    [AvaloniaFact]
    public void The_cloud_search_section_follows_ModSecurity_with_a_card_title_and_each_of_its_paragraphs()
    {
        var dialog = new HelpDialog();
        dialog.Show();
        try
        {
            Settle(dialog);
            TextBlock heading = dialog.FindControl<TextBlock>("CloudSearchHeading")!;
            Assert.Equal("7. Cloud Address Lookup", heading.Text);
            Assert.Contains("card-title", heading.Classes);

            var section = (StackPanel)heading.Parent!;
            var sections = (StackPanel)section.Parent!;
            var modSecuritySection = (StackPanel)dialog.FindControl<TextBlock>("ModSecurityHeading")!.Parent!;
            Assert.Equal(sections.Children.IndexOf(modSecuritySection) + 1, sections.Children.IndexOf(section));

            TextBlock[] paragraphs = Paragraphs(dialog, "HelpCloudSearchList");
            Assert.Equal(4, AppText.HelpCloudSearchTexts.Count);
            Assert.Equal(AppText.HelpCloudSearchTexts, paragraphs.Select(block => block.Text));
            Assert.All(paragraphs, block => Assert.Equal(TextWrapping.Wrap, block.TextWrapping));
        }
        finally
        {
            dialog.Close();
        }
    }

    // Saved feeds is the eighth section, after Cloud Address Lookup
    [AvaloniaFact]
    public void The_saved_feeds_section_follows_cloud_search_with_a_card_title_and_its_text()
    {
        var dialog = new HelpDialog();
        dialog.Show();
        try
        {
            Settle(dialog);
            TextBlock heading = dialog.FindControl<TextBlock>("SavedFeedsHeading")!;
            Assert.Equal("8. Saved feeds", heading.Text);
            Assert.Contains("card-title", heading.Classes);

            var section = (StackPanel)heading.Parent!;
            var sections = (StackPanel)section.Parent!;
            var cloudSection = (StackPanel)dialog.FindControl<TextBlock>("CloudSearchHeading")!.Parent!;
            Assert.Same(section, sections.Children[^2]);
            Assert.Equal(sections.Children.IndexOf(cloudSection) + 1, sections.Children.IndexOf(section));

            TextBlock text = dialog.FindControl<TextBlock>("SavedFeedsText")!;
            Assert.Same(section, text.Parent);
            Assert.Equal(AppText.HelpSavedFeedsText, text.Text);
            Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
        }
        finally
        {
            dialog.Close();
        }
    }

    // Blob Storage is the ninth section and the last, after Saved feeds
    [AvaloniaFact]
    public void The_blob_storage_section_is_the_last_with_a_card_title_and_each_of_its_paragraphs()
    {
        var dialog = new HelpDialog();
        dialog.Show();
        try
        {
            Settle(dialog);
            TextBlock heading = dialog.FindControl<TextBlock>("BlobStorageHeading")!;
            Assert.Equal("9. Blob Storage", heading.Text);
            Assert.Contains("card-title", heading.Classes);

            var section = (StackPanel)heading.Parent!;
            var sections = (StackPanel)section.Parent!;
            var savedSection = (StackPanel)dialog.FindControl<TextBlock>("SavedFeedsHeading")!.Parent!;
            Assert.Same(section, sections.Children[^1]);
            Assert.Equal(sections.Children.IndexOf(savedSection) + 1, sections.Children.IndexOf(section));

            TextBlock[] paragraphs = Paragraphs(dialog, "HelpBlobStorageList");
            Assert.Equal(AppText.HelpBlobStorageTexts, paragraphs.Select(block => block.Text));
            Assert.All(paragraphs, block => Assert.Equal(TextWrapping.Wrap, block.TextWrapping));
        }
        finally
        {
            dialog.Close();
        }
    }

    [Fact]
    public void The_blob_storage_paragraphs_say_the_seven_points_as_the_app_does_them()
    {
        IReadOnlyList<string> texts = AppText.HelpBlobStorageTexts;
        Assert.Equal(7, texts.Count);
        Assert.Contains("an upload link that can create and write, and may also delete so that Remove can delete a "
                        + "retired feed's files, but can't read or list", texts[0]);
        Assert.Contains("or that upload is more than a day old", texts[1]);
        Assert.Contains("Refresh all uploads every saved feed's files the same way", texts[1]);
        Assert.Contains("It first empties any AbuseIPDB files still waiting to be emptied", texts[2]);
        Assert.Contains("uploads a small test file twice, reads it back with the upload link, with a caution", texts[2]);
        Assert.Contains("Saving the upload link forgets what was uploaded to its container", texts[2]);
        Assert.Contains("only to a container a test has found private", texts[2]);
        Assert.StartsWith("Copy links, on Saved feeds, lists a feed's FortiGate files, each with its own Copy", texts[3]);
        Assert.Contains("PoorMansFeed shows the SAS only in Settings", texts[3]);
        Assert.Contains("at most 511 characters", texts[3]);
        Assert.StartsWith("Retire a feed before you remove it.", texts[4]);
        Assert.Contains("Removing a retired feed deletes its empty files from the container, when the upload link can "
                        + "delete. A file PoorMansFeed can't show to be empty there stays, and the result line says so.",
                        texts[4]);
        Assert.Contains("After the upload link is set again, no file can be shown to be empty until a Refresh all has "
                        + "uploaded the feed's files again, so run one first.", texts[4]);
        Assert.DoesNotContain("write the feed again", texts[4]);
        Assert.Contains("Removing a live feed leaves its files there, and a firewall keeps using the last list.", texts[4]);
        Assert.Contains("remove a retired feed only once your firewalls have fetched its empty files", texts[4]);
        Assert.Contains("take out any ModSecurity rule that reads one of its lists: a missing list stops the web server's "
                        + "next reload.", texts[4]);
        Assert.Contains("deleted in the Azure portal, or in Azure Storage Explorer with a link that can delete.", texts[4]);
        Assert.EndsWith("Open each one first: if it still lists addresses, a firewall that fetched it keeps blocking them "
                        + "after the delete, so take it out of every firewall and ModSecurity rule that reads it before you "
                        + "delete it.", texts[4]);
        Assert.Contains("Shared Key access", texts[5]);
        Assert.Contains("A file whose upload is more than a day old is uploaded again", texts[5]);
        Assert.Equal(TimeSpan.FromDays(1), PoorMansFeed.Core.BlobStorage.BlobPublisher.MaxBlobAge);
        Assert.Contains("The app can't see the rights or expiry the policy holds", texts[6]);
        Assert.All(texts, text => Assert.DoesNotContain("sig=", text, StringComparison.Ordinal));
    }

    // Close keeps the focus, so End must bring the last paragraph whole into view
    [AvaloniaFact]
    public void End_scrolls_the_last_paragraph_into_view_above_Close()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var dialog = new HelpDialog();
            Task shown = dialog.ShowDialog(owner);
            Settle(dialog);
            ScrollViewer scroll = dialog.FindControl<ScrollViewer>("HelpScroll")!;
            Button close = dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Content is string text && text == AppText.Close);
            close.Focus();
            Settle(dialog);

            TextBlock last = Paragraphs(dialog, "HelpBlobStorageList")[^1];
            Point before = last.TranslatePoint(new Point(0, last.Bounds.Height), scroll)!.Value;
            Assert.True(before.Y > scroll.Viewport.Height, $"The last paragraph ends at {before.Y} in a {scroll.Viewport.Height} px view.");

            dialog.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
            Settle(dialog);

            Point top = last.TranslatePoint(new Point(0, 0), scroll)!.Value;
            Point end = last.TranslatePoint(new Point(0, last.Bounds.Height), scroll)!.Value;
            Assert.True(top.Y >= 0 && end.Y <= scroll.Viewport.Height + 0.5,
                $"After End the last paragraph runs from {top.Y} to {end.Y} in a {scroll.Viewport.Height} px view.");
            Assert.True(close.IsFocused);
            Assert.False(shown.IsCompleted);
            dialog.Close();
        }
        finally
        {
            owner.Close();
        }
    }
}
