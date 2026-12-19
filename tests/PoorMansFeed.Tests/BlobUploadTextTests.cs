using PoorMansFeed.Core.History;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

public sealed class BlobUploadTextTests
{
    private const string FailedKey = "fortigate/AS13335_ipv4.txt";

    private const string HeldKey = "modsecurity/AS13335_ipv4.txt";

    internal static BlobUploadOutcome Outcome(BlobUploadFailure failure, int uploaded = 0, int upToDate = 0,
                                              string? file = null, bool probeUnknown = false, DateTimeOffset? expires = null,
                                              bool expiresSoon = false, BlobLinkProblem problem = BlobLinkProblem.None) =>
        new(true, uploaded, upToDate, failure, file, probeUnknown, expires, expiresSoon, problem);

    // Each clears without the user acting, so its sentence says the upload is tried again
    private static readonly BlobUploadFailure[] ClearsByItself =
    [
        BlobUploadFailure.LinkUnavailable, BlobUploadFailure.RecordSaveFailed, BlobUploadFailure.FileUnreadable,
        BlobUploadFailure.FileChanged, BlobUploadFailure.Busy, BlobUploadFailure.ServiceError, BlobUploadFailure.Offline,
        BlobUploadFailure.Stopped, BlobUploadFailure.AccessUnknown,
    ];

    // Only a delete ends with these, so the upload sentence never has to tell them apart
    private static readonly BlobUploadFailure[] DeleteOnly = [BlobUploadFailure.SavedFeedsUnreadable, BlobUploadFailure.FeedSavedAgain];

    public static TheoryData<int> Failures() => new(Enum.GetValues<BlobUploadFailure>().Select(value => (int)value));

    public static TheoryData<int> Problems() => new(Enum.GetValues<BlobLinkProblem>().Select(value => (int)value));

    [Theory]
    [MemberData(nameof(Failures))]
    public void Every_outcome_gives_a_sentence_that_names_no_link_host_or_container(int value)
    {
        var failure = (BlobUploadFailure)value;
        BlobUploadOutcome outcome = Outcome(failure, uploaded: failure == BlobUploadFailure.None ? 2 : 0,
                                            problem: BlobLinkProblem.NotContainerScope) with { FailedFile = FailedKey };

        string sentence = AppText.BlobUploadSentence(outcome);

        Assert.False(string.IsNullOrWhiteSpace(sentence), failure.ToString());
        foreach (string banned in new[] { "http", "?", "sig=", "sv=", "blob.core.windows.net", "feedcontainer" })
            Assert.DoesNotContain(banned, sentence, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".", sentence);
        Assert.DoesNotContain("...", sentence);
        if (failure != BlobUploadFailure.None)
            Assert.Equal(ClearsByItself.Contains(failure), sentence.Contains("next write or Refresh all"));
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public void Every_sentence_differs_from_the_others(int value)
    {
        var failure = (BlobUploadFailure)value;
        if (DeleteOnly.Contains(failure))
            return;
        string sentence = AppText.BlobUploadSentence(Outcome(failure));

        foreach (BlobUploadFailure other in Enum.GetValues<BlobUploadFailure>().Where(other => other != failure && !DeleteOnly.Contains(other)))
            Assert.NotEqual(AppText.BlobUploadSentence(Outcome(other)), sentence);
    }

    [Theory]
    [MemberData(nameof(Problems))]
    public void Every_link_problem_has_its_own_text(int value)
    {
        var problem = (BlobLinkProblem)value;
        string text = AppText.BlobLinkProblemText(problem);

        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.Equal(Enum.GetValues<BlobLinkProblem>().Length,
                     Enum.GetValues<BlobLinkProblem>().Select(AppText.BlobLinkProblemText).Distinct().Count());
    }

    [Fact]
    public void An_unusable_link_says_why_and_to_set_it_again_on_the_Publishing_tab()
    {
        string sentence = AppText.BlobUploadSentence(Outcome(BlobUploadFailure.LinkUnusable, problem: BlobLinkProblem.NotHttps));

        Assert.Contains(AppText.BlobLinkProblemText(BlobLinkProblem.NotHttps), sentence);
        Assert.EndsWith(". Please set it again " + AppText.OnPublishingTab + ".", sentence);
    }

    // Each failure the user fixes in Settings names the tab it is on
    [Theory]
    [InlineData((int)BlobUploadFailure.LinkExpired)]
    [InlineData((int)BlobUploadFailure.NotTestedPrivate)]
    [InlineData((int)BlobUploadFailure.ContainerPublic)]
    public void A_failure_fixed_in_Settings_names_the_Publishing_tab(int failure)
    {
        Assert.Contains(AppText.OnPublishingTab, AppText.BlobUploadSentence(Outcome((BlobUploadFailure)failure)));
    }

    [Fact]
    public void NotSet_gives_no_sentence_and_no_cell()
    {
        Assert.Equal("", AppText.BlobUploadSentence(BlobUploadOutcome.NotSet));
        Assert.Equal("", AppText.SavedFeedUploadCell(BlobUploadOutcome.NotSet));
        Assert.False(AppText.BlobUploadIsWarning(BlobUploadOutcome.NotSet));
    }

    [Fact]
    public void A_success_counts_the_files_uploaded_and_those_already_up_to_date()
    {
        Assert.Equal("Uploaded 1 file to Blob Storage.", AppText.BlobUploadSentence(Outcome(BlobUploadFailure.None, uploaded: 1)));
        string both = AppText.BlobUploadSentence(Outcome(BlobUploadFailure.None, uploaded: 1234, upToDate: 2));
        Assert.Contains("1,234 files", both);
        Assert.Contains("2 already up to date", both);
        Assert.Contains("2 files", AppText.BlobUploadSentence(Outcome(BlobUploadFailure.None, upToDate: 2)));
    }

    [Fact]
    public void A_failure_after_some_files_went_counts_them_first()
    {
        string sentence = AppText.BlobUploadSentence(Outcome(BlobUploadFailure.Offline, uploaded: 3));

        Assert.StartsWith("Uploaded 3 files to Blob Storage first.", sentence);
        Assert.Contains(AppText.BlobUploadSentence(Outcome(BlobUploadFailure.Offline)), sentence);
    }

    [Theory]
    [InlineData((int)BlobUploadFailure.FileUnreadable)]
    [InlineData((int)BlobUploadFailure.FileChanged)]
    [InlineData((int)BlobUploadFailure.BodyRejected)]
    [InlineData((int)BlobUploadFailure.TooLarge)]
    [InlineData((int)BlobUploadFailure.BlobLocked)]
    public void A_file_failure_names_the_file_when_it_is_known(int value)
    {
        var failure = (BlobUploadFailure)value;

        Assert.Contains(FailedKey, AppText.BlobUploadSentence(Outcome(failure, file: FailedKey)));
        Assert.DoesNotContain("fortigate/", AppText.BlobUploadSentence(Outcome(failure)));
    }

    [Fact]
    public void The_probe_and_the_link_expiry_follow_the_outcome()
    {
        var expires = new DateTimeOffset(2026, 12, 20, 23, 30, 0, TimeSpan.FromHours(-5));
        string sentence = AppText.BlobUploadSentence(Outcome(BlobUploadFailure.None, uploaded: 2, probeUnknown: true,
                                                             expires: expires, expiresSoon: true));

        Assert.Contains("public couldn't be checked", sentence);
        Assert.Contains("2026-12-21", sentence);
        Assert.DoesNotContain("2026-12-21",
            AppText.BlobUploadSentence(Outcome(BlobUploadFailure.None, uploaded: 2, expires: expires, expiresSoon: false)));
        Assert.DoesNotContain("public couldn't be checked", AppText.BlobUploadSentence(Outcome(BlobUploadFailure.None, uploaded: 2)));
    }

    [Fact]
    public void Access_unknown_says_so_once_and_after_a_first_upload_names_the_rest()
    {
        string none = AppText.BlobUploadSentence(Outcome(BlobUploadFailure.AccessUnknown, probeUnknown: true));
        string after = AppText.BlobUploadSentence(Outcome(BlobUploadFailure.AccessUnknown, uploaded: 1, probeUnknown: true));

        Assert.DoesNotContain("public couldn't be checked", none);
        Assert.Contains("so the AbuseIPDB feed wasn't uploaded", none);
        Assert.DoesNotContain("public couldn't be checked", after);
        Assert.StartsWith("Uploaded 1 file to Blob Storage first.", after);
        Assert.Contains("so the rest of the AbuseIPDB feed wasn't uploaded", after);
    }

    [Fact]
    public void The_refusal_names_the_link_its_expiry_and_the_firewall()
    {
        string sentence = AppText.BlobUploadSentence(Outcome(BlobUploadFailure.Refused));

        Assert.Contains("upload link", sentence);
        Assert.Contains("revoked", sentence);
        Assert.Contains("firewall", sentence);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void With_no_sentence_the_write_line_stays_as_it_is(string? sentence)
    {
        Assert.Equal("Exported 3 networks.", AppText.WithUpload("Exported 3 networks.", sentence));
    }

    [Fact]
    public void With_a_sentence_the_line_carries_it_after_a_space()
    {
        Assert.Equal("Exported 3 networks. " + AppText.BlobUploading,
                     AppText.WithUpload("Exported 3 networks.", AppText.BlobUploading));
        // A success line is a fragment with no full stop
        Assert.Equal("Exported 3 networks to 2 files. " + AppText.BlobUploading,
                     AppText.WithUpload("Exported 3 networks to 2 files", AppText.BlobUploading));
    }

    [Fact]
    public void The_cell_and_its_warning()
    {
        Assert.Equal("Uploaded", AppText.SavedFeedUploadCell(Outcome(BlobUploadFailure.None, uploaded: 2)));
        Assert.Equal("Already uploaded", AppText.SavedFeedUploadCell(Outcome(BlobUploadFailure.None, upToDate: 2)));
        Assert.Equal("Upload stopped", AppText.SavedFeedUploadCell(Outcome(BlobUploadFailure.Stopped)));
        Assert.Equal("Upload failed", AppText.SavedFeedUploadCell(Outcome(BlobUploadFailure.Offline, uploaded: 1)));
        Assert.False(AppText.BlobUploadIsWarning(Outcome(BlobUploadFailure.None, uploaded: 2, probeUnknown: true)));
        Assert.True(AppText.BlobUploadIsWarning(Outcome(BlobUploadFailure.Offline)));
        Assert.True(AppText.BlobUploadIsWarning(Outcome(BlobUploadFailure.ContainerPublic)));
        Assert.True(AppText.BlobUploadIsWarning(Outcome(BlobUploadFailure.Stopped)));
    }

    // ----- the Settings page's Blob Storage lines and the read link's note -----

    private const string ReadContainer = "https://pmfacct.blob.core.windows.net/feeds";
    private const string ReadSignature = "sig=abc%2Fdef%3D";
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static string ReadLink(string expiry) => ReadContainer + "?sv=2026-04-06&sr=c&sp=r&se=" + expiry + "&" + ReadSignature;

    private static BlobTestResult Test(BlobTestState state, BlobUploadFailure failure = BlobUploadFailure.None,
                                       bool canRead = false, bool soon = false) =>
        new(state, failure, soon ? Now.AddDays(3) : null, soon, false, canRead, BlobLinkProblem.NotContainerScope);

    private static void NamesNoLink(string text)
    {
        foreach (string banned in new[] { "://", "?", "sig=", "sv=", "blob.core.windows.net", "pmfacct", "feeds?" })
            Assert.DoesNotContain(banned, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("...", text);
    }

    public static TheoryData<int> TestStates() => new(Enum.GetValues<BlobTestState>().Select(value => (int)value));

    [Theory]
    [MemberData(nameof(TestStates))]
    public void Every_test_state_gives_a_sentence_that_names_no_link(int value)
    {
        var state = (BlobTestState)value;
        foreach (BlobUploadFailure failure in Enum.GetValues<BlobUploadFailure>())
        {
            BlobResultLine line = AppText.BlobTestResultLine(Test(state, failure));
            NamesNoLink(line.Title + " " + line.Detail);
            Assert.EndsWith(".", line.Detail);
            Assert.False(line.Title.EndsWith('.'));
        }
    }

    [Fact]
    public void Each_test_state_says_what_it_means_for_the_uploads_and_carries_its_tone()
    {
        Assert.Equal(new BlobResultLine("Container private", "Feeds are uploaded to it.", BlobResultTone.Success),
            AppText.BlobTestResultLine(Test(BlobTestState.Private)));
        Assert.StartsWith("The container can be read without a link: nothing is uploaded until it's private and tested again.",
            AppText.BlobTestResultLine(Test(BlobTestState.Public)).Detail, StringComparison.Ordinal);
        Assert.Equal(new BlobResultLine("Test failed", "Blob Storage couldn't be reached.", BlobResultTone.Error),
            AppText.BlobTestResultLine(Test(BlobTestState.Failed, BlobUploadFailure.Offline)));
        Assert.False(AppText.BlobTestIsError(Test(BlobTestState.Private)) || AppText.BlobTestIsCaution(Test(BlobTestState.Private)));
        Assert.True(AppText.BlobTestIsError(Test(BlobTestState.Public)));
        Assert.True(AppText.BlobTestIsError(Test(BlobTestState.Failed, BlobUploadFailure.Refused)));
        Assert.True(AppText.BlobTestIsCaution(Test(BlobTestState.Unknown)));
        Assert.True(AppText.BlobTestIsCaution(Test(BlobTestState.Busy)));
        Assert.True(AppText.BlobTestIsCaution(Test(BlobTestState.Private, canRead: true)));
        Assert.True(AppText.BlobTestIsCaution(Test(BlobTestState.Private, soon: true)));
    }

    private const string AbuseFeedsLeftSentence =
        "The container's AbuseIPDB feeds couldn't all be emptied, so they may still be read without a link.";

    [Theory]
    [InlineData((int)BlobUploadFailure.ContainerPublic)]
    [InlineData((int)BlobUploadFailure.NotTestedPrivate)]
    [InlineData((int)BlobUploadFailure.AccessUnknown)]
    [InlineData((int)BlobUploadFailure.Offline)]
    public void An_upload_that_left_AbuseIPDB_feeds_readable_says_so_before_the_expiry_and_warns(int value)
    {
        var failure = (BlobUploadFailure)value;
        DateTimeOffset expires = new(2027, 1, 4, 0, 0, 0, TimeSpan.Zero);
        BlobUploadOutcome plain = Outcome(failure, expires: expires, expiresSoon: true);
        BlobUploadOutcome left = plain with { AbuseFeedsLeft = true };

        string sentence = AppText.BlobUploadSentence(left);

        Assert.DoesNotContain(AbuseFeedsLeftSentence, AppText.BlobUploadSentence(plain));
        Assert.Contains(AbuseFeedsLeftSentence + " The upload link expires on 2027-01-04.", sentence);
        Assert.Equal(AppText.BlobUploadSentence(plain).Replace(" The upload link expires", " " + AbuseFeedsLeftSentence
            + " The upload link expires", StringComparison.Ordinal), sentence);
        NamesNoLink(sentence);
        Assert.True(AppText.BlobUploadIsWarning(left));
        Assert.True(AppText.BlobUploadIsWarning(Outcome(BlobUploadFailure.None, uploaded: 1) with { AbuseFeedsLeft = true }));
        Assert.False(AppText.BlobUploadIsWarning(Outcome(BlobUploadFailure.None, uploaded: 1)));
    }

    [Theory]
    [MemberData(nameof(TestStates))]
    public void A_test_that_left_AbuseIPDB_feeds_readable_says_so_before_the_expiry_and_is_an_error(int value)
    {
        var state = (BlobTestState)value;
        BlobTestResult plain = Test(state, BlobUploadFailure.Offline, canRead: true, soon: true);
        BlobTestResult left = plain with { AbuseFeedsLeft = true };

        string sentence = AppText.BlobTestResultLine(left).Detail;

        Assert.DoesNotContain(AbuseFeedsLeftSentence, AppText.BlobTestResultLine(plain).Detail);
        Assert.Equal(BlobResultTone.Error, AppText.BlobTestResultLine(left).Tone);
        Assert.Contains(AbuseFeedsLeftSentence + " The upload link can also read", sentence);
        Assert.EndsWith("The upload link expires on 2027-01-04.", sentence);
        NamesNoLink(sentence);
        Assert.True(AppText.BlobTestIsError(left));
        Assert.False(AppText.BlobTestIsCaution(left));
        Assert.Equal(state is BlobTestState.Public or BlobTestState.Failed, AppText.BlobTestIsError(plain));
    }

    [Fact]
    public void A_test_adds_its_cautions_for_a_link_that_reads_and_one_that_expires_soon()
    {
        BlobTestResult result = Test(BlobTestState.Private, canRead: true, soon: true);
        string sentence = AppText.BlobTestResultLine(result).Detail;

        Assert.Equal("Feeds are uploaded to it." + AppText.BlobTestCautions(result), sentence);
        Assert.Equal(BlobResultTone.Warning, AppText.BlobTestResultLine(result).Tone);
        Assert.Contains(" The upload link can also read; one that can't read is safer.", sentence);
        Assert.DoesNotContain("create and write only", sentence);
        Assert.EndsWith("The upload link expires on 2027-01-04.", sentence);
    }

    [Fact]
    public void The_saved_line_gives_the_expiry_or_the_policy_then_the_test()
    {
        var dated = new BlobLinkSaveResult(BlobLinkSave.Saved, BlobLinkProblem.None, new DateTimeOffset(2027, 1, 31, 23, 30, 0, TimeSpan.FromHours(-2)), false);
        var policy = new BlobLinkSaveResult(BlobLinkSave.Saved, BlobLinkProblem.None, null, true);

        Assert.Equal(new BlobResultLine("Upload link saved", "It expires on 2027-02-01. The container is private. Feeds are uploaded to it.",
            BlobResultTone.Success), AppText.BlobLinkSavedResult(dated, Test(BlobTestState.Private)));
        Assert.StartsWith("Its access policy sets the expiry. ",
            AppText.BlobLinkSavedResult(policy, Test(BlobTestState.Private)).Detail);
        Assert.Equal(new BlobResultLine("Upload link saved", "Its access policy sets the expiry. The container couldn't be "
            + "tested: press Test to try again.", BlobResultTone.Warning), AppText.BlobLinkSavedResult(policy, null));
        Assert.Equal(new BlobResultLine("Upload link saved", "It expires on 2027-02-01. The container couldn't be tested. "
            + "Blob Storage couldn't be reached.", BlobResultTone.Error),
            AppText.BlobLinkSavedResult(dated, Test(BlobTestState.Failed, BlobUploadFailure.Offline)));
        Assert.Equal("It expires on 2027-02-01. The container wasn't tested: Blob Storage work is under way. Please try again.",
            AppText.BlobLinkSavedResult(dated, Test(BlobTestState.Busy)).Detail);
        Assert.Equal("It expires on 2027-02-01. The container can be read without a link: nothing is uploaded until "
            + "it's private and tested again.", AppText.BlobLinkSavedResult(dated, Test(BlobTestState.Public)).Detail);
    }

    [Theory]
    [MemberData(nameof(Problems))]
    public void A_refused_upload_link_says_why_and_names_no_link(int value)
    {
        string line = AppText.BlobLinkNotALink((BlobLinkProblem)value);

        Assert.StartsWith("The upload link couldn't be saved: ", line);
        NamesNoLink(line);
    }

    [Fact]
    public void An_empty_read_link_has_no_note_and_a_refused_one_says_why_without_echoing_it()
    {
        Assert.Equal(new BlobReadLinkNote("", false, null), AppText.BlobReadLinkNoteFor("  ", Now, null));

        foreach (string refused in new[] { "http://pmfacct.blob.core.windows.net/feeds?sv=1&sr=c&sp=r&sig=x", ReadContainer,
                     ReadContainer + "?sv=2026-04-06&sr=c&sp=rw&se=2027-03-01T00:00:00Z&" + ReadSignature,
                     ReadLink("2026-12-01T00:00:00Z") })
        {
            BlobReadLinkNote note = AppText.BlobReadLinkNoteFor(refused, Now, null);
            Assert.True(note.IsRefused);
            Assert.StartsWith("This read link can't be used: ", note.Text);
            NamesNoLink(note.Text);
        }
    }

    [Fact]
    public void A_read_link_the_record_calls_the_upload_link_is_refused_with_its_own_words()
    {
        int asked = 0;
        BlobReadLinkNote note = AppText.BlobReadLinkNoteFor(" " + ReadLink("2027-03-01T00:00:00Z") + " ", Now, _ => ++asked > 0);

        Assert.Equal(new BlobReadLinkNote(AppText.BlobReadLinkIsUploadLinkNote, true, null), note);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void A_read_link_gives_its_expiry_a_caution_within_the_warning_days_or_its_policy()
    {
        BlobReadLinkNote later = AppText.BlobReadLinkNoteFor(ReadLink("2027-03-01T08:15:00Z"), Now, _ => false);
        BlobReadLinkNote soon = AppText.BlobReadLinkNoteFor(ReadLink("2027-01-05"), Now, _ => false);
        BlobReadLinkNote policy = AppText.BlobReadLinkNoteFor(ReadContainer + "?sv=2026-04-06&sr=c&si=readers&" + ReadSignature, Now, _ => false);

        Assert.Equal(new BlobReadLinkNote("This read link expires on 1 March 2027 at 08:15 UTC.", false, SasExpiryNearness.Later), later);
        Assert.Equal(SasExpiryNearness.Soon, soon.Nearness);
        Assert.StartsWith("This read link expires at the start of 5 January 2027 (UTC), in less than 14 days.", soon.Text);
        Assert.Equal(new BlobReadLinkNote(AppText.BlobReadLinkPolicyNote, false, null, RightsUnseen: true), policy);
    }

    private static string PolicyLink(string query) =>
        ReadContainer + "?sv=2026-04-06&sr=c&si=readers" + query + "&" + ReadSignature;

    [Fact]
    public void A_policy_that_sets_the_rights_or_the_expiry_is_named_as_unseen_and_what_to_check()
    {
        BlobReadLinkNote both = AppText.BlobReadLinkNoteFor(PolicyLink(""), Now, _ => false);
        BlobReadLinkNote expiryOnly = AppText.BlobReadLinkNoteFor(PolicyLink("&sp=r"), Now, _ => false);
        BlobReadLinkNote rightsFar = AppText.BlobReadLinkNoteFor(PolicyLink("&se=2027-03-01T08:15:00Z"), Now, _ => false);
        BlobReadLinkNote rightsSoon = AppText.BlobReadLinkNoteFor(PolicyLink("&se=2027-01-05"), Now, _ => false);
        BlobReadLinkNote noPolicy = AppText.BlobReadLinkNoteFor(ReadLink("2027-03-01T08:15:00Z"), Now, _ => false);

        Assert.Equal(new BlobReadLinkNote(AppText.BlobReadLinkPolicyNote, false, null, RightsUnseen: true), both);
        Assert.Contains("can't see", both.Text);
        Assert.Contains("only read, or read and list", both.Text);
        Assert.Contains("no warning comes before the link expires", both.Text);

        Assert.Equal(new BlobReadLinkNote(AppText.BlobReadLinkPolicyExpiryNote, false, null), expiryOnly);
        Assert.Contains("can't see", expiryOnly.Text);

        Assert.Equal(new BlobReadLinkNote("This read link expires on 1 March 2027 at 08:15 UTC. "
            + AppText.BlobReadLinkPolicyRightsNote, false, SasExpiryNearness.Later, RightsUnseen: true), rightsFar);
        Assert.Contains("only read, or read and list", AppText.BlobReadLinkPolicyRightsNote);

        Assert.Equal(SasExpiryNearness.Soon, rightsSoon.Nearness);
        Assert.True(rightsSoon.RightsUnseen);
        Assert.Equal("This read link expires at the start of 5 January 2027 (UTC), in less than 14 days. "
            + AppText.BlobReadLinkPolicyRightsNote, rightsSoon.Text);

        Assert.Equal(new BlobReadLinkNote("This read link expires on 1 March 2027 at 08:15 UTC.", false,
            SasExpiryNearness.Later), noPolicy);
    }

    [Fact]
    public void The_close_question_covers_any_Blob_Storage_work()
    {
        Assert.Equal("Stop the Blob Storage work?", AppText.CloseUploadTitle);
        Assert.Contains("Blob Storage work is still under way", AppText.CloseUploadBody);
        Assert.Contains("uploaded again the next time its feed is written or refreshed", AppText.CloseUploadBody);
        Assert.Contains("a link being saved or removed is finished first", AppText.CloseUploadBody);
        Assert.Contains("a removed feed's file whose delete didn't finish stays in the container", AppText.CloseUploadBody);
        Assert.Equal("Stop and close", AppText.CloseUploadButton);
    }
    // ---- the delete after Remove ----

    private static BlobDeleteOutcome Deleted(BlobUploadFailure failure, int deleted = 0, int notThere = 0,
                                             string? file = null, BlobLinkProblem problem = BlobLinkProblem.None,
                                             bool classified = true, int left = 0) =>
        new(true, deleted, notThere, failure, file, problem) { Classified = classified, Left = left };

    private const string SeeHelp = ", so nothing was deleted: see Help before you delete its files in the Azure portal.";

    private const string NoneKnown = "None of its files was known to be in the upload link's container.";

    // A feed saved again keeps its files on purpose, and a record that couldn't be saved still deleted them
    private static readonly BlobUploadFailure[] NoPortalStep =
        [BlobUploadFailure.None, BlobUploadFailure.FeedSavedAgain, BlobUploadFailure.RecordSaveFailed];

    public static TheoryData<int, int, bool, int, int, bool> DeleteCombinations()
    {
        var data = new TheoryData<int, int, bool, int, int, bool>();
        foreach (BlobUploadFailure failure in Enum.GetValues<BlobUploadFailure>())
        {
            data.Add((int)failure, 0, false, 0, 0, false);
            foreach (int notEmptied in new[] { 0, 2 })
            {
                foreach (int left in new[] { 0, 3 })
                {
                    data.Add((int)failure, notEmptied, true, left, 0, false);
                    data.Add((int)failure, notEmptied, true, left, 1, false);
                    // A hold is only noted, so the run ends with it or with a later failure, never with success
                    if (!NoPortalStep.Contains(failure))
                        data.Add((int)failure, notEmptied, true, left, 0, true);
                }
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(DeleteCombinations))]
    public void Every_delete_sentence_names_no_link_and_sends_to_the_portal_only_for_proven_files_left(
        int value, int notEmptied, bool classified, int left, int notThere, bool hold)
    {
        var failure = (BlobUploadFailure)value;
        BlobDeleteOutcome outcome = Deleted(failure, deleted: classified ? 2 : 0, notThere: notThere, file: FailedKey,
                                            problem: BlobLinkProblem.NotContainerScope, classified: classified, left: left)
            with { NotEmptied = notEmptied };
        if (hold)
            outcome = outcome with { Hold = BlobUploadFailure.BlobLocked, HeldFile = HeldKey, Held = 1 };

        string sentence = AppText.BlobDeleteSentence(outcome);

        Assert.False(string.IsNullOrWhiteSpace(sentence), failure.ToString());
        foreach (string banned in new[] { "http", "?", "sig=", "sv=", "blob.core.windows.net", "feedcontainer", "Please" })
            Assert.DoesNotContain(banned, sentence, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".", sentence);
        Assert.DoesNotContain("tried again", sentence);
        Assert.DoesNotContain("upload", sentence.Replace("upload link", "", StringComparison.Ordinal)
                                               .Replace("upload record", "", StringComparison.Ordinal));
        bool endedByHold = failure is BlobUploadFailure.BlobLocked or BlobUploadFailure.ContainerLocked;
        bool held = endedByHold || hold;
        bool heldBefore = hold && !endedByHold;
        bool portalStep = classified && left > 0 && !NoPortalStep.Contains(failure) && !held;
        // The hold keeps one of the files left, and the portal is named only for the others
        bool othersStep = heldBefore && left > 1;
        Assert.Equal(classified && left > 0 && held, sentence.Contains(" empty files stay.", StringComparison.Ordinal));
        Assert.Equal(heldBefore,
                     sentence.Contains(". " + HeldKey + " is kept by a lease or a legal hold", StringComparison.Ordinal));
        Assert.Equal(othersStep, sentence.EndsWith(" is kept by a lease or a legal hold: delete the other "
                                                   + (left - 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                                                   + " in the Azure portal.", StringComparison.Ordinal));
        Assert.Equal(portalStep, sentence.Contains(" empty files stay: delete them in the Azure portal.", StringComparison.Ordinal));
        Assert.Equal(portalStep || othersStep || !classified && !NoPortalStep.Contains(failure),
                     sentence.Contains("Azure portal", StringComparison.Ordinal));
        Assert.Equal(!classified && !NoPortalStep.Contains(failure), sentence.EndsWith(SeeHelp, StringComparison.Ordinal));
        if (sentence.Contains("already gone", StringComparison.Ordinal))
            Assert.True(notThere > 0);
        if (notEmptied > 0 && failure != BlobUploadFailure.FeedSavedAgain)
        {
            Assert.Contains("Deleted 2 files from Blob Storage, but not 2 that couldn't be shown to be empty there", sentence);
            Assert.DoesNotContain("already gone", sentence);
        }
        Assert.Equal(failure != BlobUploadFailure.None || notEmptied > 0, AppText.BlobDeleteIsWarning(outcome));
    }

    [Fact]
    public void NotSet_gives_no_delete_sentence_and_no_warning()
    {
        Assert.Equal("", AppText.BlobDeleteSentence(BlobDeleteOutcome.NotSet));
        Assert.False(AppText.BlobDeleteIsWarning(BlobDeleteOutcome.NotSet));
        Assert.False(AppText.BlobDeleteIsWarning(BlobDeleteOutcome.NotSet with { Failure = BlobUploadFailure.Offline }));
        Assert.False(AppText.BlobDeleteIsWarning(BlobDeleteOutcome.NotSet with { LeftElsewhere = 2 }));
        Assert.Equal("Deleting from Blob Storage\u2026", AppText.BlobDeleting);
    }

    [Fact]
    public void A_delete_success_counts_the_files_deleted_those_already_gone_or_says_none_was_known()
    {
        Assert.Equal("Deleted 1 file from Blob Storage.", AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.None, 1)));
        Assert.Equal("Deleted 4 files from Blob Storage, 2 already gone.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.None, 4, 2)));
        Assert.Equal("Its files were already gone from the upload link's container.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.None, 0, 6)));

        BlobDeleteOutcome nothing = Deleted(BlobUploadFailure.None);
        Assert.Equal(NoneKnown, AppText.BlobDeleteSentence(nothing));
        Assert.False(AppText.BlobDeleteIsWarning(nothing));
        Assert.DoesNotContain("gone", AppText.BlobDeleteSentence(nothing));
    }

    [Fact]
    public void A_refusal_before_the_files_were_counted_claims_nothing_and_points_at_Help()
    {
        Assert.Equal("Test hasn't found the container private" + SeeHelp,
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.NotTestedPrivate, classified: false)));
        Assert.Equal("The delete stopped as the application closed" + SeeHelp,
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.Stopped, classified: false)));
        Assert.Equal("The saved upload link can't be used (" + AppText.BlobLinkProblemText(BlobLinkProblem.NotHttps) + ")"
                     + SeeHelp,
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.LinkUnusable, problem: BlobLinkProblem.NotHttps,
                                                        classified: false)));
        Assert.Equal("The saved feeds couldn't be read" + SeeHelp,
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.SavedFeedsUnreadable, classified: false)));
        Assert.True(AppText.BlobDeleteIsWarning(Deleted(BlobUploadFailure.RecordNewer, classified: false)));
    }

    [Fact]
    public void A_failure_after_the_count_names_the_proven_files_left_and_only_those_go_to_the_portal()
    {
        Assert.Equal("Deleted 4 files. " + FailedKey + " is kept by a lease or a legal hold, so 1 empty file stays.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.BlobLocked, 4, file: FailedKey, left: 1)));
        Assert.Equal("Blob Storage couldn't be reached, so 3 empty files stay: delete them in the Azure portal.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.Offline, left: 3)));
        Assert.Equal("Deleted 1 file. Blob Storage couldn't be reached, so 2 empty files stay: delete them in the Azure portal.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.Offline, 1, left: 2)));
        Assert.Equal("The upload link can't delete (it needs the d right), so 2 empty files stay: delete them in the Azure "
                     + "portal.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.MissingRights, left: 2)));
        Assert.Equal("Deleted 6 files. Blob Storage couldn't take the delete.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.ServiceError, 6)));
        Assert.Equal("Blob Storage was busy.", AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.Busy, notThere: 1)));
        Assert.Equal("The delete from Blob Storage couldn't be finished, so 1 empty file stays: delete it in the Azure portal.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.FileChanged, left: 1)));
    }

    [Fact]
    public void A_hold_noted_before_a_later_failure_is_named_and_sends_nothing_to_the_portal()
    {
        Assert.Equal("Blob Storage couldn't be reached, so 2 empty files stay. " + HeldKey
                     + " is kept by a lease or a legal hold: delete the other one in the Azure portal.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.Offline, file: FailedKey, left: 2)
                                                with { Hold = BlobUploadFailure.BlobLocked, HeldFile = HeldKey, Held = 1 }));
        Assert.Equal("Blob Storage couldn't be reached, so 6 empty files stay. " + HeldKey
                     + " and 1 more are kept by a lease or a legal hold: delete the other 4 in the Azure portal.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.Offline, file: FailedKey, left: 6)
                                                with { Hold = BlobUploadFailure.BlobLocked, HeldFile = HeldKey, Held = 2 }));
        // A container's immutability policy keeps every file in it, so nothing goes to the portal
        Assert.Equal("Deleted 1 file. The delete stopped as the application closed, so 3 empty files stay. The container's "
                     + "immutability policy doesn't allow deletes.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.Stopped, 1, left: 3)
                                                with { Hold = BlobUploadFailure.ContainerLocked, HeldFile = HeldKey, Held = 1 }));
        Assert.Equal("Blob Storage couldn't be reached, so 4 empty files stay. The container's immutability policy doesn't "
                     + "allow deletes.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.Offline, file: FailedKey, left: 4)
                                                with { Hold = BlobUploadFailure.ContainerLocked, HeldFile = HeldKey, Held = 2 }));
        // The hold that ended the run is already its failure, so it isn't named twice
        Assert.Equal("Deleted 4 files. " + FailedKey + " is kept by a lease or a legal hold, so 1 empty file stays.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.BlobLocked, 4, file: FailedKey, left: 1)
                                                with { Hold = BlobUploadFailure.BlobLocked, HeldFile = FailedKey, Held = 1 }));
    }

    [Fact]
    public void A_feed_saved_again_keeps_its_files_and_says_so()
    {
        string again = AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.FeedSavedAgain, classified: false));
        Assert.Equal("Its files weren't deleted from Blob Storage, because the feed was saved again.", again);
        Assert.DoesNotContain("portal", again);
        Assert.True(AppText.BlobDeleteIsWarning(Deleted(BlobUploadFailure.FeedSavedAgain, classified: false)));
    }

    [Fact]
    public void Files_not_shown_empty_are_counted_as_not_deleted_and_never_sent_to_the_portal()
    {
        BlobDeleteOutcome alone = Deleted(BlobUploadFailure.None, 0, 4) with { NotEmptied = 2 };
        Assert.Equal("2 files weren't deleted from Blob Storage, as they couldn't be shown to be empty there: see Help "
                     + "before you delete them.",
                     AppText.BlobDeleteSentence(alone));
        Assert.True(AppText.BlobDeleteIsWarning(alone));
        Assert.Equal("1 file wasn't deleted from Blob Storage, as it couldn't be shown to be empty there: see Help before "
                     + "you delete it.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.None) with { NotEmptied = 1 }));

        BlobDeleteOutcome both = Deleted(BlobUploadFailure.None, 4, 1) with { NotEmptied = 2 };
        Assert.Equal("Deleted 4 files from Blob Storage, but not 2 that couldn't be shown to be empty there: see Help before "
                     + "you delete them.",
                     AppText.BlobDeleteSentence(both));
        Assert.True(AppText.BlobDeleteIsWarning(both));
        Assert.Equal("Deleted 1 file from Blob Storage, but not 1 that couldn't be shown to be empty there: see Help before "
                     + "you delete it.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.None, 1) with { NotEmptied = 1 }));

        Assert.Equal("2 files weren't deleted from Blob Storage, as they couldn't be shown to be empty there. Blob Storage "
                     + "couldn't be reached, so 3 empty files stay: delete them in the Azure portal.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.Offline, left: 3) with { NotEmptied = 2 }));
        Assert.Equal("Deleted 1 file from Blob Storage, but not 2 that couldn't be shown to be empty there. The upload link "
                     + "can't delete (it needs the d right).",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.MissingRights, 1) with { NotEmptied = 2 }));
        Assert.Equal("Deleted 3 files from Blob Storage, but not 2 that couldn't be shown to be empty there. The upload "
                     + "record couldn't be saved.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.RecordSaveFailed, 3) with { NotEmptied = 2 }));
    }

    [Fact]
    public void A_record_that_couldnt_be_saved_still_counts_the_deleted_files()
    {
        string sentence = AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.RecordSaveFailed, 3));
        Assert.Equal("Deleted 3 files from Blob Storage, but the upload record couldn't be saved.", sentence);
        Assert.DoesNotContain("stay", sentence);
        Assert.True(AppText.BlobDeleteIsWarning(Deleted(BlobUploadFailure.RecordSaveFailed, 3)));
        Assert.Equal("Its files were already gone from the upload link's container, but the upload record couldn't be saved.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.RecordSaveFailed, 0, 2)));
        Assert.Equal("Deleted 3 files from Blob Storage, 1 already gone, but the upload record couldn't be saved.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.RecordSaveFailed, 3, 1)));
    }

    [Fact]
    public void Files_left_under_another_container_are_counted_neutrally_and_warn_even_after_a_clean_delete()
    {
        BlobDeleteOutcome two = Deleted(BlobUploadFailure.None, 4) with { LeftElsewhere = 2 };
        Assert.Equal("Deleted 4 files from Blob Storage. 2 of its files are in a container the upload link named before.",
                     AppText.BlobDeleteSentence(two));
        Assert.True(AppText.BlobDeleteIsWarning(two));
        Assert.Equal(NoneKnown + " 1 of its files is in a container the upload link named before.",
                     AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.None) with { LeftElsewhere = 1 }));
        Assert.EndsWith(" 1 of its files is in a container the upload link named before.",
                        AppText.BlobDeleteSentence(Deleted(BlobUploadFailure.Offline, left: 1) with { LeftElsewhere = 1 }));
        Assert.DoesNotContain("there.", AppText.BlobDeleteSentence(two));
        Assert.False(AppText.BlobDeleteIsWarning(Deleted(BlobUploadFailure.None, 4)));
    }

    [Fact]
    public void The_remove_body_tells_the_truth_about_the_blobs()
    {
        string plain = AppText.RemoveSavedFeedBody(FeedKind.Aws);
        Assert.Equal(plain, AppText.RemoveSavedFeedBody(FeedKind.Aws, retired: true, hasUploadLink: false));
        Assert.DoesNotContain("Blob Storage", plain);

        string retired = AppText.RemoveSavedFeedBody(FeedKind.Aws, retired: true, hasUploadLink: true);
        Assert.StartsWith("Its files whose empty versions reached the Blob Storage container are deleted from it, the "
                          + "FortiGate and ModSecurity copies alike.", retired);
        Assert.Contains("The files on this computer stay as they are and its change history is kept.", retired);
        Assert.Contains(" saves it again. ", retired);
        Assert.Contains("remove it only once your firewalls have fetched its empty files.", retired);
        Assert.EndsWith("First take out any ModSecurity rule that reads one of its lists: a missing list stops the web "
                        + "server's next reload.", retired);

        string live = AppText.RemoveSavedFeedBody(FeedKind.Aws, retired: false, hasUploadLink: true);
        Assert.Contains("on this computer and in the Blob Storage container, where a firewall keeps reading the last list",
                        live);
        Assert.Contains("retire it first; Remove then deletes them from the container.", live);
        Assert.Contains("Its change history is kept.", live);
        Assert.Equal("Nothing was removed \u2014 the AS1 feed changed since the list was read", AppText.SavedFeedRemoveChanged("AS1"));
    }
}
