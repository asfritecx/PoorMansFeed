using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Microsoft.Extensions.Time.Testing;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed.Tests;

/// <summary>
/// The read link prompt: it opens with the saved link shown plainly, saves the trimmed text, clears with an empty box,
/// refuses a changed link the format rule refuses, and shows the link's note in its tone.
/// </summary>
public sealed class ReadLinkDialogTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private const string Container = "https://pmfacct.blob.core.windows.net/feeds";
    private const string Signature = "sig=abc%2Fdef%3D";
    private const string GoodLink = Container + "?sv=2026-04-06&sr=c&sp=r&se=2027-01-31T00:00:00Z&" + Signature;
    private const string OtherGoodLink = Container + "?sv=2026-04-06&sr=c&sp=rl&se=2027-01-31T00:00:00Z&" + Signature;
    private const string SoonLink = Container + "?sv=2026-04-06&sr=c&sp=r&se=2026-12-12T00:00:00Z&" + Signature;
    private const string WritingLink = Container + "?sv=2026-04-06&sr=c&sp=rw&se=2027-01-31T00:00:00Z&" + Signature;

    private static Window ShownOwner()
    {
        var owner = new Window();
        owner.Show();
        return owner;
    }

    private static ReadLinkDialog Dialog(string saved, Func<BlobReadLink, bool>? isUploadLink = null) =>
        new(saved, isUploadLink, new FakeTimeProvider(Now));

    private static TextBox Box(Window dialog) => dialog.FindControl<TextBox>("ReadLinkBox")!;

    private static Button Save(Window dialog) => dialog.FindControl<Button>("SaveButton")!;

    private static TextBlock Note(Window dialog) => dialog.FindControl<TextBlock>("ReadLinkNote")!;

    private static void PressEnter(Window window) => window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);

    private static void PressEscape(Window window) => window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public void TheBoxOpensFilledWithTheSavedLinkAndUnmasked()
    {
        Window owner = ShownOwner();
        ReadLinkDialog dialog = Dialog(GoodLink);
        Task<string?> result = dialog.ShowDialog<string?>(owner);

        TextBox box = Box(dialog);
        Assert.Equal(GoodLink, box.Text);
        Assert.Equal('\0', box.PasswordChar);
        Assert.Contains("mono", box.Classes);
        Assert.Equal(4096, box.MaxLength);
        Assert.Equal(AppText.BlobReadLinkName, box.GetValue(AutomationProperties.NameProperty));
        Assert.Equal(AppText.ReadLinkDialogTitle, dialog.Title);
        Assert.Equal(AppText.ReadLinkDialogTitle, dialog.FindControl<TextBlock>("TitleText")!.Text);
        Assert.Equal(AppText.ReadLinkDialogBody, dialog.FindControl<TextBlock>("BodyText")!.Text);
        Assert.Equal(AppText.ReadLinkDialogSave, Save(dialog).Content);
        Assert.True(Save(dialog).IsEnabled);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void SaveReturnsTheTrimmedText()
    {
        Window owner = ShownOwner();
        ReadLinkDialog dialog = Dialog(GoodLink);
        Task<string?> result = dialog.ShowDialog<string?>(owner);

        Box(dialog).Text = "  " + OtherGoodLink + "  ";
        Click(Save(dialog));

        Assert.True(result.IsCompleted);
        Assert.Equal(OtherGoodLink, result.Result);
        owner.Close();
    }

    [AvaloniaFact]
    public void AnEmptiedBoxReturnsAnEmptyLink()
    {
        Window owner = ShownOwner();
        ReadLinkDialog dialog = Dialog(GoodLink);
        Task<string?> result = dialog.ShowDialog<string?>(owner);

        Box(dialog).Text = "   ";
        Assert.True(Save(dialog).IsEnabled);
        Click(Save(dialog));

        Assert.True(result.IsCompleted);
        Assert.Equal("", result.Result);
        owner.Close();
    }

    [AvaloniaFact]
    public void CancelAndEscapeReturnNull()
    {
        Window owner = ShownOwner();
        ReadLinkDialog cancelled = Dialog(GoodLink);
        Task<string?> cancelResult = cancelled.ShowDialog<string?>(owner);
        Click(cancelled.FindControl<Button>("CancelButton")!);
        Assert.True(cancelResult.IsCompleted);
        Assert.Null(cancelResult.Result);

        ReadLinkDialog escaped = Dialog(GoodLink);
        Task<string?> escapeResult = escaped.ShowDialog<string?>(owner);
        Box(escaped).Focus();
        PressEscape(escaped);
        Assert.True(escapeResult.IsCompleted);
        Assert.Null(escapeResult.Result);
        owner.Close();
    }

    [AvaloniaFact]
    public void SaveIsOffForARefusedChangeAndOnForTheUnchangedSavedValue()
    {
        Window owner = ShownOwner();
        ReadLinkDialog dialog = Dialog(WritingLink);
        Task<string?> result = dialog.ShowDialog<string?>(owner);

        // The saved value opens as it is, even when the rule would refuse it now
        Assert.True(Save(dialog).IsEnabled);
        Box(dialog).Text = WritingLink + "&x=1";
        Assert.False(Save(dialog).IsEnabled);
        Box(dialog).Text = "  " + WritingLink + " ";
        Assert.True(Save(dialog).IsEnabled);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void TheUploadLinkIsRefusedAsAChange()
    {
        Window owner = ShownOwner();
        ReadLinkDialog dialog = Dialog("", link => link.ToString() is not null);
        Task<string?> result = dialog.ShowDialog<string?>(owner);

        Box(dialog).Text = GoodLink;
        Assert.False(Save(dialog).IsEnabled);
        Assert.Equal(AppText.BlobReadLinkIsUploadLinkNote, Note(dialog).Text);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void TheNoteShowsItsToneAndItsWholeTextInATooltip()
    {
        Window owner = ShownOwner();
        ReadLinkDialog dialog = Dialog(GoodLink);
        Task<string?> result = dialog.ShowDialog<string?>(owner);
        TextBlock note = Note(dialog);

        Assert.StartsWith("This read link expires", note.Text);
        Assert.DoesNotContain("critical", note.Classes);
        Assert.DoesNotContain("caution", note.Classes);
        Assert.DoesNotContain("placeholder", note.Classes);
        Assert.Equal(note.Text, ToolTip.GetTip(note));
        Assert.Equal(2, note.MaxLines);

        Box(dialog).Text = SoonLink;
        Assert.Contains("caution", note.Classes);
        Assert.DoesNotContain("critical", note.Classes);
        Assert.Equal(note.Text, ToolTip.GetTip(note));

        Box(dialog).Text = WritingLink;
        Assert.StartsWith("This read link can't be used", note.Text);
        Assert.Contains("critical", note.Classes);
        Assert.DoesNotContain("caution", note.Classes);
        Assert.Equal(note.Text, ToolTip.GetTip(note));

        Box(dialog).Text = "";
        Assert.Contains("placeholder", note.Classes);
        Assert.Null(ToolTip.GetTip(note));

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void EnterSavesOnlyWhenSaveIsEnabled()
    {
        Window owner = ShownOwner();
        ReadLinkDialog dialog = Dialog(GoodLink);
        Task<string?> result = dialog.ShowDialog<string?>(owner);
        TextBox box = Box(dialog);
        box.Focus();

        box.Text = WritingLink;
        PressEnter(dialog);
        Assert.False(result.IsCompleted);

        box.Text = OtherGoodLink + " ";
        PressEnter(dialog);
        Assert.True(result.IsCompleted);
        Assert.Equal(OtherGoodLink, result.Result);
        owner.Close();
    }

    [Fact]
    public void ThePromptModelJudgesAsTheSettingsRuleDoes()
    {
        var model = new ReadLinkPromptModel(" " + WritingLink + " ", null, new FakeTimeProvider(Now));

        Assert.True(model.Judge(WritingLink).CanSave);
        Assert.False(model.Judge("not a link").CanSave);
        Assert.True(model.Judge("").CanSave);
        Assert.Equal("", model.Judge("").NoteText);
        Assert.True(model.Judge(SoonLink).IsCaution);
        Assert.True(model.Judge("not a link").IsError);
    }
}
