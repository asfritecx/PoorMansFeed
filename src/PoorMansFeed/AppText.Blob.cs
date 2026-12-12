using System.Globalization;
using GraphiteUi;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.ModSecurity;

namespace PoorMansFeed;

/// <summary>
/// The note under the read link box: why it is refused, or when it expires. Text is empty when there is none, and
/// Nearness is null when refused or without expiry. RightsUnseen: a policy the app can't see sets its rights.
/// </summary>
public sealed record BlobReadLinkNote(string Text, bool IsRefused, SasExpiryNearness? Nearness, bool RightsUnseen = false);

public enum BlobResultTone { Info, Success, Warning, Error }

/// <summary>The Blob Storage card's result bar: a short title, whole sentences under it (may be empty), and its tone.</summary>
public sealed record BlobResultLine(string Title, string Detail, BlobResultTone Tone);

public static partial class AppText
{
    public const string CloseUploadTitle = "Stop the Blob Storage work?";
    public const string CloseUploadBody =
        "Blob Storage work is still under way. Closing " + AppInfo.Name + " stops it: a file whose upload didn't "
        + "finish is uploaded again the next time its feed is written or refreshed, and a link being saved or removed "
        + "is finished first. Then the application closes.";
    public const string CloseUploadButton = "Stop and close";

    public const string BlobUploading = "Uploading to Blob Storage" + Ellipsis;

    private const string BlobRetry = "It's tried again at the next write or Refresh all.";

    private const string BlobAbuseFeedsLeft =
        "The container's AbuseIPDB feeds couldn't all be emptied, so they may still be read without a link.";

    /// <summary>
    /// The write's line, then the upload's sentence; a success line is a fragment, so it gets its full stop first.
    /// </summary>
    public static string WithUpload(string writeLine, string? uploadSentence) =>
        string.IsNullOrEmpty(uploadSentence) ? writeLine
        : writeLine.EndsWith('.') ? writeLine + " " + uploadSentence : writeLine + ". " + uploadSentence;

    /// <summary>
    /// How an upload went, for the line after the write's; "" when nothing was tried. Never names the link.
    /// </summary>
    public static string BlobUploadSentence(BlobUploadOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!outcome.Attempted)
            return "";
        string text;
        if (outcome.Failure == BlobUploadFailure.None)
        {
            text = outcome.Uploaded == 0
                ? Count(outcome.UpToDate, "file was", "files were") + " already up to date in Blob Storage."
                : "Uploaded " + Count(outcome.Uploaded, "file", "files") + " to Blob Storage"
                  + (outcome.UpToDate > 0 ? ", " + Number(outcome.UpToDate) + " already up to date." : ".");
        }
        else
        {
            string first = outcome.Uploaded > 0
                ? "Uploaded " + Count(outcome.Uploaded, "file", "files") + " to Blob Storage first. " : "";
            text = first + BlobFailureSentence(outcome) + (ClearsByItself(outcome.Failure) ? " " + BlobRetry : "");
        }

        if (outcome.AbuseFeedsLeft)
            text += " " + BlobAbuseFeedsLeft;

        // An access that couldn't be checked already says the probe didn't answer
        if (outcome.ProbeUnknown && outcome.Failure != BlobUploadFailure.AccessUnknown)
            text += " Whether the container is public couldn't be checked.";
        if (outcome.LinkExpiresSoon && outcome.LinkExpiresUtc is { } expires)
            text += " The upload link expires on "
                    + expires.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".";
        return text;
    }

    // The rest need the user to act first: a new link, Test in Settings, or a change in the storage account
    private static bool ClearsByItself(BlobUploadFailure failure) => failure is BlobUploadFailure.LinkUnavailable
        or BlobUploadFailure.RecordSaveFailed or BlobUploadFailure.FileUnreadable or BlobUploadFailure.FileChanged
        or BlobUploadFailure.Busy or BlobUploadFailure.ServiceError or BlobUploadFailure.Offline
        or BlobUploadFailure.Stopped or BlobUploadFailure.AccessUnknown;

    /// <summary>Why a Test couldn't run, in the upload's words.</summary>
    internal static string BlobTestFailureSentence(BlobTestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return BlobFailureSentence(new BlobUploadOutcome(true, 0, 0, result.Failure, null, false, null, false,
            result.LinkProblem));
    }

    private static string BlobFailureSentence(BlobUploadOutcome outcome)
    {
        string file = outcome.FailedFile is { Length: > 0 } key ? key : "A feed file";
        return outcome.Failure switch
        {
            BlobUploadFailure.NoLink => "Nothing was uploaded to Blob Storage, because no upload link is saved.",
            BlobUploadFailure.LinkUnavailable =>
                "The upload link couldn't be read from the system's store just now, so nothing was uploaded to Blob Storage.",
            BlobUploadFailure.LinkUnusable => "The saved upload link can't be used: " + BlobLinkProblemText(outcome.LinkProblem)
                                              + ". Please set it again " + OnPublishingTab + ".",
            BlobUploadFailure.LinkExpired =>
                "The upload link has expired, so nothing was uploaded to Blob Storage. Please set a new one " + OnPublishingTab + ".",
            BlobUploadFailure.RecordNewer =>
                "A newer version of " + AppInfo.Name + " keeps the upload record, so nothing was uploaded to Blob Storage.",
            BlobUploadFailure.RecordSaveFailed => "The upload record couldn't be saved, so the upload to Blob Storage stopped.",
            BlobUploadFailure.NotTestedPrivate =>
                "Nothing is uploaded to Blob Storage until Test " + OnPublishingTab + " finds the container private.",
            BlobUploadFailure.ContainerPublic => "The container can be read without the upload link, so uploads to it "
                                                 + "stopped until it's private and tested again " + OnPublishingTab + ".",
            BlobUploadFailure.FileUnreadable => file + " couldn't be read, so it wasn't uploaded to Blob Storage.",
            BlobUploadFailure.FileChanged => file + " changed after it was written, so it wasn't uploaded to Blob Storage.",
            BlobUploadFailure.BodyRejected => file + " couldn't be uploaded: Blob Storage didn't accept its content.",
            BlobUploadFailure.TooLarge => file + " couldn't be uploaded: it's too large for Blob Storage.",
            BlobUploadFailure.BlobLocked => file + " couldn't be replaced in Blob Storage: a lease or a legal hold keeps it.",
            BlobUploadFailure.ContainerLocked =>
                "The container's immutability policy doesn't let its files be replaced, so the upload stopped.",
            BlobUploadFailure.ContainerNotFound => "The container the upload link names wasn't found in Blob Storage.",
            BlobUploadFailure.Refused => "Blob Storage refused the upload: the upload link may have expired or been revoked, "
                                         + "or the storage account's firewall doesn't allow this address.",
            BlobUploadFailure.MissingRights => "The upload link doesn't give create and write, so nothing was uploaded.",
            BlobUploadFailure.SharedKeyDisabled =>
                "The storage account doesn't allow Shared Key access, which an upload link needs, so nothing was uploaded.",
            BlobUploadFailure.Busy => "Blob Storage was busy and couldn't take the upload.",
            BlobUploadFailure.ServiceError => "Blob Storage couldn't take the upload.",
            BlobUploadFailure.Offline => "Blob Storage couldn't be reached.",
            BlobUploadFailure.Stopped => "The upload to Blob Storage was stopped, as the application was closing.",
            BlobUploadFailure.AccessUnknown => "Whether the container is private couldn't be checked, so the "
                                               + (outcome.Uploaded > 0 ? "rest of the " : "") + "AbuseIPDB feed wasn't uploaded.",
            _ => "The feed files couldn't be uploaded to Blob Storage.",
        };
    }

    /// <summary>The Refreshed cell's upload part; "" when nothing was tried.</summary>
    public static string SavedFeedUploadCell(BlobUploadOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!outcome.Attempted)
            return "";
        return outcome.Failure switch
        {
            BlobUploadFailure.None => outcome.Uploaded > 0 ? "Uploaded" : "Already uploaded",
            BlobUploadFailure.Stopped => "Upload stopped",
            _ => "Upload failed",
        };
    }

    public static bool BlobUploadIsWarning(BlobUploadOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return outcome.Attempted && outcome.Failure != BlobUploadFailure.None
               || outcome.Failure == BlobUploadFailure.ContainerPublic || outcome.AbuseFeedsLeft;
    }

    /// <summary>Why a saved link can't be used, as a clause after a colon.</summary>
    public static string BlobLinkProblemText(BlobLinkProblem problem) => problem switch
    {
        BlobLinkProblem.Empty => "it's empty",
        BlobLinkProblem.Invalid => "it isn't a valid link",
        BlobLinkProblem.NotHttps => "it doesn't use https",
        BlobLinkProblem.NotBlobStorage => "it isn't a Blob Storage link",
        BlobLinkProblem.NoSas => "it carries no shared access signature",
        BlobLinkProblem.NotContainerScope => "it isn't for a whole container",
        BlobLinkProblem.RightsUnknown => "its rights couldn't be read",
        BlobLinkProblem.CannotUpload => "it doesn't allow uploads",
        BlobLinkProblem.CanRead => "it also allows reading the container",
        BlobLinkProblem.CannotRead => "it doesn't allow reading",
        BlobLinkProblem.CanWrite => "it also allows writing",
        BlobLinkProblem.ExpiryUnknown => "its expiry date couldn't be read",
        BlobLinkProblem.Expired => "it has expired",
        _ => "it can't be read as an upload link",
    };

    // Settings page: the Blob Storage section
    public const string BlobHeader = "Blob Storage";
    public const string BlobCaption = "Uploads the feeds you write to an Azure Blob Storage container, for the firewalls to fetch";
    public const string BlobLinkSavedStatus = "An upload link is saved on this computer";
    public const string NoBlobLinkStatus = "No upload link is saved";
    public const string BlobUnavailable = "Blob Storage can't be used, because the app data folder couldn't be created";
    public const string SetBlobLink = "Set link" + Ellipsis;
    public const string RemoveBlobLink = "Remove link";
    public const string TestBlobLink = "Test";
    public const string TestingBlobLink = "Testing" + Ellipsis;
    public const string BlobTestCaption = "Test uploads a test file and checks that the container can't be read without a link";
    public const string BlobQueueElsewhere =
        "Another container still has AbuseIPDB feeds to empty. Set its upload link again to empty them.";
    // With no current container the queue may be the saved link's own, which Test empties
    public const string BlobQueueUntested =
        "A container still has AbuseIPDB feeds to empty. Press Test, or set its upload link again.";
    public const string BlobTesting = "Testing the container" + Ellipsis;
    public const string BlobBusy = "Wait until the current Blob Storage work ends, then try again.";
    public const string BlobGateBusy = "Wait until the current task ends, then try again.";
    public const string BlobLinkSaveFailed = "The upload link couldn't be saved. Please try again or contact the Infra Team.";
    public const string BlobLinkSaveFailedUntested =
        "The upload link couldn't be saved, and nothing is uploaded until Test finds the container private. Press Test "
        + "or try again.";
    public const string BlobLinkRemoved = "Upload link removed";
    public const string BlobLinkNotSaved = "Upload link not saved";
    public const string BlobLinkNotRemoved = "Upload link not removed";
    public const string BlobSetLinkDetail = "Set an upload link to upload the feeds you write.";
    public const string BlobTestFailedTitle = "Test failed";
    public const string BlobLinkRemoveFailed =
        "The upload link couldn't be removed. Please try again or contact the Infra Team.";

    // Settings page: the Set link prompt and the Remove link confirmation
    public const string BlobLinkSetTitle = "Enter upload link";
    public const string BlobLinkSetBody =
        "Paste a container link whose shared access signature allows create and write. It replaces any saved one, is "
        + "kept in this computer's key store for your account and is never shown again. Once it's saved, the "
        + "container is tested.";
    public const string BlobLinkBoxName = "Upload link";
    public const string ShowBlobLink = "Show link";
    public const string SaveBlobLink = "Save link";
    public const string BlobLinkRemoveTitle = "Remove upload link?";
    public const string BlobLinkRemoveButton = "Remove link";
    public const string BlobLinkRemoveBody =
        "The saved upload link is removed from this computer, and feeds are no longer uploaded to Blob Storage. The "
        + "files already in the container and the read link are kept. This cannot be undone.";

    /// <summary>A pasted link the save refused, by its problem; never by its text.</summary>
    public static string BlobLinkNotALink(BlobLinkProblem problem) =>
        "The upload link couldn't be saved: " + BlobLinkProblemText(problem) + ".";

    public static readonly BlobResultLine BlobTestingResult = new(BlobTesting, "", BlobResultTone.Info);

    /// <summary>What the bar shows with no action's result: the state that lasts, read from the upload record.</summary>
    public static BlobResultLine BlobLastingResult(bool available, bool hasUploadLink, BlobContainerStatus? status)
    {
        if (!available)
            return new BlobResultLine("Blob Storage unavailable", BlobUnavailable + ".", BlobResultTone.Error);
        if (!hasUploadLink)
            return new BlobResultLine("No upload link", BlobSetLinkDetail, BlobResultTone.Info);
        return status?.Access switch
        {
            // The record keeps no expiry, so the lasting line claims only what was found
            BlobAccessState.Private => new BlobResultLine("Container private", status.CheckedUtc is { } at
                ? "Found private on " + BlobDateTime(at) + "." : "Found private by the last test.", BlobResultTone.Success),
            BlobAccessState.RecordNewer => new BlobResultLine("Upload record from a newer version",
                "A newer version of " + AppInfo.Name + " keeps the upload record, so this version uploads nothing.",
                BlobResultTone.Warning),
            BlobAccessState.Public => new BlobResultLine("Container public",
                "Nothing is uploaded until it's private and tested again.", BlobResultTone.Error),
            _ => new BlobResultLine("Not tested", "Nothing is uploaded until Test finds the container private.",
                BlobResultTone.Warning),
        };
    }

    /// <summary>Set link's result: the save and its expiry, then what the Test found, or that it didn't run.</summary>
    public static BlobResultLine BlobLinkSavedResult(BlobLinkSaveResult save, BlobTestResult? test)
    {
        ArgumentNullException.ThrowIfNull(save);
        string expiry = save.ExpiresUtc is { } expires ? "It expires on " + BlobDate(expires) + ". "
            : save.NamesPolicy ? "Its access policy sets the expiry. " : "";
        if (test is null)
            return new BlobResultLine("Upload link saved",
                expiry + "The container couldn't be tested: press Test to try again.", BlobResultTone.Warning);
        BlobResultLine found = BlobTestResultLine(test);
        // The Test's title isn't shown here, so a failed or private one names the container before its detail
        string subject = test.State switch
        {
            BlobTestState.Failed => "The container couldn't be tested. ",
            BlobTestState.Private => "The container is private. ",
            _ => "",
        };
        return new BlobResultLine("Upload link saved", expiry + subject + found.Detail, found.Tone);
    }

    /// <summary>What a Test found, with its cautions after the state's sentence. Never names the link.</summary>
    public static BlobResultLine BlobTestResultLine(BlobTestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        (string title, string state) = result.State switch
        {
            BlobTestState.Private => ("Container private", "Feeds are uploaded to it."),
            BlobTestState.Public => ("Container public",
                "The container can be read without a link: nothing is uploaded until it's private and tested again."),
            BlobTestState.Unknown => ("Couldn't check access", "Whether the container is private couldn't be checked, "
                                                               + "so nothing is uploaded yet. Please test again."),
            BlobTestState.Busy => ("Test didn't run",
                "The container wasn't tested: Blob Storage work is under way. Please try again."),
            _ => (BlobTestFailedTitle, BlobTestFailureSentence(result)),
        };
        string detail = state + (result.AbuseFeedsLeft ? " " + BlobAbuseFeedsLeft : "") + BlobTestCautions(result);
        BlobResultTone tone = BlobTestIsError(result) ? BlobResultTone.Error
            : BlobTestIsCaution(result) ? BlobResultTone.Warning
            : BlobResultTone.Success;
        return new BlobResultLine(title, detail, tone);
    }

    /// <summary>The cautions a Test adds after its state's sentence, each with a leading space; "" when none.</summary>
    public static string BlobTestCautions(BlobTestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        string text = "";
        if (result.UploadLinkCanRead)
            text += " The upload link can also read; one with create and write only is safer.";
        if (result.LinkExpiresSoon && result.LinkExpiresUtc is { } expires)
            text += " The upload link expires on " + BlobDate(expires) + ".";
        return text;
    }

    public static BlobResultLine BlobLinkNotSavedResult(string detail) => new(BlobLinkNotSaved, detail, BlobResultTone.Error);

    public static BlobResultLine BlobLinkNotRemovedResult(string detail) => new(BlobLinkNotRemoved, detail, BlobResultTone.Error);

    /// <summary>
    /// A Test that found a public container or failed, or left AbuseIPDB feeds readable, is an error; one with a
    /// caution, a caution.
    /// </summary>
    public static bool BlobTestIsError(BlobTestResult result) =>
        result is { State: BlobTestState.Public or BlobTestState.Failed } or { AbuseFeedsLeft: true };

    public static bool BlobTestIsCaution(BlobTestResult result) => !BlobTestIsError(result)
        && (result.State != BlobTestState.Private || result.UploadLinkCanRead || result.LinkExpiresSoon);

    private static string BlobDate(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string BlobDateTime(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd 'at' HH:mm 'UTC'", CultureInfo.InvariantCulture);

    // Settings page: the read link box in the options
    public const string BlobReadLinkHeader = "Blob Storage read link";
    public const string BlobReadLinkName = "Blob Storage read link";
    public const string BlobReadLinkPlaceholder = "https://\u2026.blob.core.windows.net/\u2026?\u2026&sp=r&\u2026";
    public const string BlobReadLinkCaption = "A read-only container link the firewalls fetch the feeds with, never the upload link";
    public const string SetReadLink = "Set read link\u2026";
    public const string NoReadLinkSaved = "No read link is saved";
    private const string BlobReadLinkSaved = "Read link saved";
    private const string BlobReadLinkCleared = "Read link cleared";
    public const string BlobReadLinkSaveFailed =
        "The read link couldn't be saved. Please try again or contact the Infra Team.";
    private const string BlobReadLinkSavedDetail = CopyLinksButton + " on " + SavedFeedsTitle + " gives it to your firewalls.";
    private const string BlobReadLinkClearedDetail = CopyLinksButton + " needs a read link to give to your firewalls.";
    public const string BlobReadLinkSavedLine = BlobReadLinkSaved + ". " + BlobReadLinkSavedDetail;
    public const string BlobReadLinkClearedLine = BlobReadLinkCleared + ". " + BlobReadLinkClearedDetail;
    public static string BlobReadLinkRefused(BlobLinkProblem problem) =>
        "The read link couldn't be saved: " + BlobLinkProblemText(problem) + ".";
    public const string BlobReadLinkIsUploadLinkNote =
        "This is the saved upload link, which can write. The firewalls need a separate link that can only read.";
    public const string BlobReadLinkPolicyNote =
        "This read link's rights and expiry are in an access policy the app can't see. It should grant only read, or "
        + "read and list, and no warning comes before the link expires.";
    public const string BlobReadLinkPolicyExpiryNote =
        "This read link's expiry is in an access policy the app can't see, so no warning comes before the link expires.";
    public const string BlobReadLinkPolicyRightsNote =
        "Its access policy, which the app can't see, should grant only read, or read and list.";
    public const string BlobReadLinkSameRefused =
        "The read link couldn't be saved: it's the saved upload link, which can write.";
    public const string BlobReadLinkUntestedRefused =
        "The read link couldn't be saved: press Test first, so it can be told apart from the upload link.";

    /// <summary>
    /// The note under the read link box, judged as it will be saved: trimmed, and empty gives none. The record's
    /// answer that it is the upload link refuses it too.
    /// </summary>
    public static BlobReadLinkNote BlobReadLinkNoteFor(string? text, DateTimeOffset now, Func<BlobReadLink, bool>? isUploadLink)
    {
        string trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
            return new BlobReadLinkNote("", IsRefused: false, null);
        BlobLinkCheck<BlobReadLink> check = BlobLinks.CheckReadLink(trimmed, now);
        if (check.Link is not { } link)
            return new BlobReadLinkNote("This read link can't be used: " + BlobLinkProblemText(check.Problem) + ".",
                IsRefused: true, null);
        if (isUploadLink is not null && isUploadLink(link))
            return new BlobReadLinkNote(BlobReadLinkIsUploadLinkNote, IsRefused: true, null);
        // A policy's rights could include write, so a link that leaves them to it is a caution, never a refusal
        bool rightsUnseen = link.NamesPolicy && link.Permissions is null;
        if (link.ExpiresUtc is not { } expires)
        {
            string policyNote = !link.NamesPolicy ? "" : rightsUnseen ? BlobReadLinkPolicyNote : BlobReadLinkPolicyExpiryNote;
            return new BlobReadLinkNote(policyNote, IsRefused: false, null, rightsUnseen);
        }

        SasExpiryNearness nearness = ModSecuritySasExpiryNearness(expires, now) ?? SasExpiryNearness.Later;
        DateTime utc = expires.UtcDateTime;
        string date = utc.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        string when = link.ExpiryHasTime
            ? "on " + date + " at " + utc.ToString("HH:mm", CultureInfo.InvariantCulture) + " UTC"
            : "at the start of " + date + " (UTC)";
        string note = nearness switch
        {
            SasExpiryNearness.Passed => "This read link expired " + when + ". Make a new one: the firewalls can't "
                                        + "fetch the feeds with it.",
            SasExpiryNearness.Soon => "This read link expires " + when + ", in less than "
                                      + ModSecurityLimits.SasExpiryWarningDays.ToString(CultureInfo.InvariantCulture)
                                      + " days. " + (rightsUnseen ? BlobReadLinkPolicyRightsNote
                                          : "Make a new one before then: once it expires, the firewalls can't fetch the feeds."),
            _ => "This read link expires " + when + "." + (rightsUnseen ? " " + BlobReadLinkPolicyRightsNote : ""),
        };
        return new BlobReadLinkNote(note, IsRefused: false, nearness, rightsUnseen);
    }

    // Saved feeds page: Copy links, which puts the read link's SAS on the clipboard and nowhere else
    public const string CopyLinksButton = "Copy links";
    public static string CopyLinksName(string name) => "Copy links for " + name;
    public const string CopyLinksBusy = "No links were copied" + Dash + "press Copy links again when the current task ends";
    public const string CopyLinksNoReadLink =
        "The links couldn't be copied: no read link is saved. Set one with " + SetReadLink + " under " + BlobHeader
        + " " + OnPublishingTab + ".";
    public static string CopyLinksReadLinkRefused(BlobLinkProblem problem) =>
        "The links couldn't be copied. The saved read link can't be used: " + BlobLinkProblemText(problem) + ".";
    public const string CopyLinksSameAsUploadLink =
        "The links couldn't be copied: the saved read link is the saved upload link, which can write.";
    public const string CopyLinksUntested =
        "The links couldn't be copied: press Test under " + BlobHeader + " " + OnPublishingTab + " first, so the read link can be "
        + "told apart from the upload link.";
    public static string CopyLinksNoFortiGateFile(string name) =>
        "The links couldn't be copied: " + name + " has no FortiGate file to link to.";
    public const string CopyLinksFailed = "The links couldn't be copied.";

    /// <summary>The copied count, then a caution sentence for each that applies; never a link.</summary>
    public static string CopyLinksLine(string name, int links, int tooLong, bool otherContainer, bool noUploadLink,
                                       bool untested, int notUploaded)
    {
        string line = "Copied " + Count(links, "link", "links") + " for " + name;
        var cautions = new List<string>();
        if (tooLong > 0)
            cautions.Add(Count(tooLong, "link is", "links are") + " longer than the "
                         + Number(BlobLinks.ConnectorLinkMaxLength) + " characters a FortiGate accepts.");
        if (noUploadLink)
            cautions.Add("No upload link is saved.");
        else if (untested)
            cautions.Add("The upload link hasn't passed a Test, so nothing is uploaded yet.");
        else if (otherContainer)
            cautions.Add("The read link is for another container than the upload link's.");
        if (notUploaded > 0)
            cautions.Add(Count(notUploaded, "file hasn't", "files haven't") + " been uploaded to that container yet.");
        return cautions.Count == 0 ? line : line + ". " + string.Join(" ", cautions);
    }

    public static bool CopyLinksIsWarning(int tooLong, bool otherContainer, bool noUploadLink, bool untested,
                                          int notUploaded) =>
        tooLong > 0 || otherContainer || noUploadLink || untested || notUploaded > 0;

    // Help
    public const string HelpBlobStorageHeading = "9. " + BlobHeader;

    public static IReadOnlyList<string> HelpBlobStorageTexts { get; } =
    [
        "Feeds can be uploaded to a container in Azure Blob Storage, and your firewalls fetch them from there. Make two "
            + "links to the container with a shared access signature (SAS): an upload link that can create and write but "
            + "not read or list, set under " + BlobHeader + " " + OnPublishingTab + ", and a read link that can read, set with "
            + SetReadLink + " in the same place and given to your firewalls.",
        "After a feed is written or retired, its files are uploaded if they've changed since their last upload or that "
            + "upload is more than a day old. Refresh all uploads every saved feed's files the same way, so an upload "
            + "that failed is tried again.",
        "Press Test after setting the upload link. It first empties any AbuseIPDB files still waiting to be emptied, "
            + "uploads a small test file twice, reads it back with the upload link, with a caution when that link can "
            + "read, and checks that it can't be read without a link. Saving the upload link forgets what was uploaded "
            + "to its container, and feeds are uploaded only to a container a test has found private. If a file there "
            + "can later be read without a link, the AbuseIPDB feed is emptied there and every upload to the container "
            + "stops until a test finds it private again.",
        "Copy links, on " + SavedFeedsTitle + ", copies the links to a feed's FortiGate files, one per line, with the read "
            + "link's SAS. It's the only place " + GraphiteUi.AppInfo.Name + " shows those links, and it refuses the "
            + "upload link. A FortiGate accepts a link of at most " + Number(BlobLinks.ConnectorLinkMaxLength)
            + " characters. Paste a link in the FortiGate's web interface, because its command line drops a pasted "
            + "question mark.",
        "Retire a feed before you remove it: Remove leaves its files in the container, and a firewall keeps using the "
            + "last list.",
        "The storage account must allow Shared Key access, because these links are signed with the account's key. Use "
            + "a storage account with blob versioning and blob soft delete turned off, or prune old versions with a "
            + "lifecycle rule: otherwise every upload keeps a copy of the old file. A file whose upload is more than a "
            + "day old is uploaded again at the next write or Refresh all, so a file deleted from the container comes "
            + "back; saving the upload link again uploads everything after the next Test.",
        "A link that names a stored access policy can be revoked without changing the account's keys. The app can't see "
            + "the rights or expiry the policy holds, as the note under the read link says: Test checks that the upload "
            + "link can upload and cautions when it can read, but nothing checks the read link's rights or either "
            + "policy's expiry.",
    ];
}
