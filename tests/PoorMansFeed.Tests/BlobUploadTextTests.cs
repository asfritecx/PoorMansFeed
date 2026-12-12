using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

public sealed class BlobUploadTextTests
{
    private const string FailedKey = "fortigate/AS13335_ipv4.txt";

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
        string sentence = AppText.BlobUploadSentence(Outcome(failure));

        foreach (BlobUploadFailure other in Enum.GetValues<BlobUploadFailure>().Where(other => other != failure))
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
        Assert.Contains("can also read", sentence);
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
        Assert.Equal("Stop and close", AppText.CloseUploadButton);
    }
}
