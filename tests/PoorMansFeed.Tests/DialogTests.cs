using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PoorMansFeed.Core;
using PoorMansFeed.Core.AbuseIpDb;
using PoorMansFeed.Core.FeedExceptions;

namespace PoorMansFeed.Tests;

/// <summary>
/// Behaviour of the token, large-range, new addresses and About dialogs in a headless window: what each control shows, what Save,
/// Copy and Escape do, and that Enter alone never saves or exports. Each dialog runs modally under a shown owner, as in production.
/// </summary>
public sealed class DialogTests
{
    // ----- helpers -----

    private static Window ShownOwner()
    {
        var owner = new Window();
        owner.Show();
        return owner;
    }

    private static void PressEnter(Window window) => window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);

    private static void PressEscape(Window window) => window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);

    // The buttons close their dialog from a Click handler, which RaiseEvent runs (a bound command would not run)
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static CheckBox CheckBoxForAccessibleName(Window window, string name) =>
        window.GetLogicalDescendants().OfType<CheckBox>()
            .Single(box => box.GetValue(AutomationProperties.NameProperty) == name);

    private static LargeRangePrompt SamplePrompt() => new(
        "Export AS15169?",
        "3 networks are larger than the limits on the General tab of Settings (IPv4 /16, IPv6 /32).",
        [
            new LargeRangeChoice("10.0.0.0/8", "16,777,216 addresses"),
            new LargeRangeChoice("172.16.0.0/12", "1,048,576 addresses"),
            new LargeRangeChoice("2001:db8::/32", "79,228,162,514,264,337,593,543,950,336 addresses"),
        ]);

    // A row as the view model makes it, its pages built from a judged address. PublicAddress refuses the
    // documentation ranges, so the rows use public addresses
    private static NewAddressRow AddressRow(string text, string score, string reported)
    {
        Assert.True(IpAddressText.TryParse(text, out IPAddress? parsed));
        Assert.True(PublicAddress.TryCreate(parsed.GetAddressBytes(), out PublicAddress? address));
        return new NewAddressRow(address.Text, score, reported, WebPage.IpInfoAddress(address), WebPage.AbuseIpDbCheck(address));
    }

    private static Task NoPage(WebPage page) => Task.CompletedTask;

    private static NewAddressesPrompt SampleNewAddresses() => new(
        "New addresses",
        "These addresses weren't in the list before the last download.",
        "3 new addresses",
        [
            AddressRow("8.8.8.8", "100", "2026-10-19"),
            AddressRow("9.9.9.9", "45", "Unknown"),
            AddressRow("2001:4860::8888", "12", "2026-10-18"),
        ],
        "8.8.8.8\n9.9.9.9\n2001:4860::8888",
        "Copied 3 addresses");

    // ----- token dialog -----

    [AvaloniaFact]
    public void TokenSaveIsDisabledWhileTheBoxIsBlank()
    {
        Window owner = ShownOwner();
        var dialog = new TokenDialog(TokenPromptReason.FirstRun);
        Task<string?> result = dialog.ShowDialog<string?>(owner);
        var save = dialog.FindControl<Button>("SaveButton")!;

        Assert.False(save.IsEnabled);
        dialog.FindControl<TextBox>("TokenBox")!.Focus();
        dialog.KeyTextInput("   ");
        Assert.False(save.IsEnabled);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void TypingATokenEnablesSave()
    {
        Window owner = ShownOwner();
        var dialog = new TokenDialog(TokenPromptReason.FirstRun);
        Task<string?> result = dialog.ShowDialog<string?>(owner);
        var save = dialog.FindControl<Button>("SaveButton")!;

        dialog.FindControl<TextBox>("TokenBox")!.Focus();
        dialog.KeyTextInput("abc");
        Assert.True(save.IsEnabled);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void EnterSavesTheTrimmedToken()
    {
        Window owner = ShownOwner();
        var dialog = new TokenDialog(TokenPromptReason.FirstRun);
        Task<string?> result = dialog.ShowDialog<string?>(owner);

        dialog.FindControl<TextBox>("TokenBox")!.Focus();
        dialog.KeyTextInput("  abc  ");
        PressEnter(dialog);

        Assert.True(result.IsCompleted);
        Assert.Equal("abc", result.Result);
        owner.Close();
    }

    [AvaloniaFact]
    public void EscapeReturnsNullFromTheTokenDialog()
    {
        Window owner = ShownOwner();
        var dialog = new TokenDialog(TokenPromptReason.Reset);
        Task<string?> result = dialog.ShowDialog<string?>(owner);

        PressEscape(dialog);

        Assert.True(result.IsCompleted);
        Assert.Null(result.Result);
        owner.Close();
    }

    [AvaloniaFact]
    public void ShowTokenTogglesTheMask()
    {
        Window owner = ShownOwner();
        var dialog = new TokenDialog(TokenPromptReason.FirstRun);
        Task<string?> result = dialog.ShowDialog<string?>(owner);
        var box = dialog.FindControl<TextBox>("TokenBox")!;
        var show = dialog.FindControl<CheckBox>("ShowToken")!;

        show.IsChecked = true;
        Assert.True(box.RevealPassword);
        show.IsChecked = false;
        Assert.False(box.RevealPassword);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void TokenTitleDiffersBetweenFirstRunAndReset()
    {
        var firstRun = new TokenDialog(TokenPromptReason.FirstRun);
        var reset = new TokenDialog(TokenPromptReason.Reset);

        Assert.Equal(AppText.TokenFirstTitle, firstRun.FindControl<TextBlock>("TitleText")!.Text);
        Assert.Equal(AppText.TokenResetTitle, reset.FindControl<TextBlock>("TitleText")!.Text);
        Assert.NotEqual(firstRun.Title, reset.Title);
    }

    [AvaloniaFact]
    public void TokenBodyIsTheFirstRunTextAndTheResetBodyIsItsSharedSentences()
    {
        var firstRun = new TokenDialog(TokenPromptReason.FirstRun);
        var reset = new TokenDialog(TokenPromptReason.Reset);

        Assert.Equal("PoorMansFeed downloads the IPinfo Lite dataset with your IPinfo API token. "
                     + "The token is in your IPinfo account under API token. It's saved on this computer for your account.",
            firstRun.FindControl<TextBlock>("BodyText")!.Text);
        Assert.Equal("The token is in your IPinfo account under API token. It's saved on this computer for your account.",
            reset.FindControl<TextBlock>("BodyText")!.Text);
        Assert.Equal("API token", firstRun.FindControl<TextBox>("TokenBox")!.PlaceholderText);
        Assert.Equal("API token", AutomationProperties.GetName(firstRun.FindControl<TextBox>("TokenBox")!));
    }

    // ----- AbuseIPDB key dialog: the token dialog with the key's texts -----

    // A made-up key: the dialog must return it exactly, and nothing else may hold it
    private const string SentinelKey = "abuseipdb-sentinel-key-0123456789";

    [AvaloniaTheory]
    [InlineData(AbuseKeyAsk.Missing, "Enter AbuseIPDB key",
        "Check AbuseIPDB sends the searched address to AbuseIPDB with your API key. "
        + "The key is in your AbuseIPDB account under API. It's saved on this computer for your account.")]
    [InlineData(AbuseKeyAsk.Rejected, "Enter a new AbuseIPDB key",
        "AbuseIPDB didn't accept the saved key. "
        + "The key is in your AbuseIPDB account under API. It's saved on this computer for your account.")]
    [InlineData(AbuseKeyAsk.Replace, "Enter AbuseIPDB key",
        "The new key replaces any saved one. Nothing is sent to AbuseIPDB when you save it. "
        + "The key is in your AbuseIPDB account under API. It's saved on this computer for your account.")]
    public void AbuseKeyDialogShowsTheKeyTexts(AbuseKeyAsk why, string title, string body)
    {
        var dialog = new TokenDialog(SecretPrompt.ForAbuseIpDb(why));
        var box = dialog.FindControl<TextBox>("TokenBox")!;

        Assert.Equal(title, dialog.Title);
        Assert.Equal(title, dialog.FindControl<TextBlock>("TitleText")!.Text);
        Assert.Equal(body, dialog.FindControl<TextBlock>("BodyText")!.Text);
        Assert.Equal("AbuseIPDB key", box.PlaceholderText);
        Assert.Equal("AbuseIPDB key", AutomationProperties.GetName(box));
        Assert.Equal("Show key", dialog.FindControl<CheckBox>("ShowToken")!.Content);
        Assert.Equal("Save key", dialog.FindControl<Button>("SaveButton")!.Content);
        Assert.Equal(AppText.Cancel, dialog.FindControl<Button>("CancelButton")!.Content);
    }

    [AvaloniaTheory]
    [InlineData(AbuseKeyAsk.Missing)]
    [InlineData(AbuseKeyAsk.Rejected)]
    [InlineData(AbuseKeyAsk.Replace)]
    public void EnterSavesTheTrimmedAbuseKey(AbuseKeyAsk why)
    {
        Window owner = ShownOwner();
        var dialog = new TokenDialog(SecretPrompt.ForAbuseIpDb(why));
        Task<string?> result = dialog.ShowDialog<string?>(owner);
        var save = dialog.FindControl<Button>("SaveButton")!;

        Assert.False(save.IsEnabled);
        dialog.FindControl<TextBox>("TokenBox")!.Focus();
        dialog.KeyTextInput("   ");
        Assert.False(save.IsEnabled);
        dialog.KeyTextInput(SentinelKey + "  ");
        Assert.True(save.IsEnabled);
        PressEnter(dialog);

        Assert.True(result.IsCompleted);
        Assert.Equal(SentinelKey, result.Result);
        owner.Close();
    }

    [AvaloniaTheory]
    [InlineData(AbuseKeyAsk.Missing)]
    [InlineData(AbuseKeyAsk.Rejected)]
    [InlineData(AbuseKeyAsk.Replace)]
    public void EscapeReturnsNullFromTheAbuseKeyDialog(AbuseKeyAsk why)
    {
        Window owner = ShownOwner();
        var dialog = new TokenDialog(SecretPrompt.ForAbuseIpDb(why));
        Task<string?> result = dialog.ShowDialog<string?>(owner);

        dialog.FindControl<TextBox>("TokenBox")!.Focus();
        dialog.KeyTextInput(SentinelKey);
        PressEscape(dialog);

        Assert.True(result.IsCompleted);
        Assert.Null(result.Result);
        owner.Close();
    }

    [AvaloniaTheory]
    [InlineData(AbuseKeyAsk.Missing)]
    [InlineData(AbuseKeyAsk.Rejected)]
    [InlineData(AbuseKeyAsk.Replace)]
    public void TheAbuseKeyIsMaskedUntilShowKeyIsTicked(AbuseKeyAsk why)
    {
        Window owner = ShownOwner();
        var dialog = new TokenDialog(SecretPrompt.ForAbuseIpDb(why));
        Task<string?> result = dialog.ShowDialog<string?>(owner);
        var box = dialog.FindControl<TextBox>("TokenBox")!;
        var show = dialog.FindControl<CheckBox>("ShowToken")!;

        Assert.Equal('\u2022', box.PasswordChar);
        Assert.False(box.RevealPassword);
        show.IsChecked = true;
        Assert.True(box.RevealPassword);
        show.IsChecked = false;
        Assert.False(box.RevealPassword);

        PressEscape(dialog);
        owner.Close();
    }

    // ----- large ranges dialog -----

    [AvaloniaFact]
    public void RangesWhoseChoicesAreUntickedStartUnticked()
    {
        Window owner = ShownOwner();
        LargeRangePrompt prompt = SamplePrompt();
        var dialog = new LargeRangesDialog(prompt);
        Task<IReadOnlyList<string>?> result = dialog.ShowDialog<IReadOnlyList<string>?>(owner);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        Assert.All(prompt.Choices, choice => Assert.False(choice.IsIncluded));
        Assert.All(dialog.GetLogicalDescendants().OfType<CheckBox>(), box => Assert.NotEqual(true, box.IsChecked));

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void ARangeThatStartsTickedIsShownCountedAndExportedWithNoClick()
    {
        Window owner = ShownOwner();
        LargeRangePrompt prompt = SamplePrompt();
        prompt.Choices[1].IsIncluded = true;
        var dialog = new LargeRangesDialog(prompt);
        Task<IReadOnlyList<string>?> result = dialog.ShowDialog<IReadOnlyList<string>?>(owner);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        Assert.Equal(true, CheckBoxForAccessibleName(dialog, prompt.Choices[1].AccessibleText).IsChecked);
        Assert.NotEqual(true, CheckBoxForAccessibleName(dialog, prompt.Choices[0].AccessibleText).IsChecked);
        Assert.Equal("1 of 3 ticked", dialog.FindControl<TextBlock>("CountText")!.Text);

        Click(dialog.FindControl<Button>("ExportButton")!);

        Assert.True(result.IsCompleted);
        Assert.Equal(new[] { "172.16.0.0/12" }, result.Result!);
        owner.Close();
    }

    [AvaloniaFact]
    public void CountStartsAtZeroOfAll()
    {
        Window owner = ShownOwner();
        var dialog = new LargeRangesDialog(SamplePrompt());
        Task<IReadOnlyList<string>?> result = dialog.ShowDialog<IReadOnlyList<string>?>(owner);

        Assert.Equal("0 of 3 ticked", dialog.FindControl<TextBlock>("CountText")!.Text);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void EnterAloneDoesNotExportLargeRanges()
    {
        Window owner = ShownOwner();
        var dialog = new LargeRangesDialog(SamplePrompt());
        Task<IReadOnlyList<string>?> result = dialog.ShowDialog<IReadOnlyList<string>?>(owner);

        dialog.GetLogicalDescendants().OfType<CheckBox>().First().Focus();
        PressEnter(dialog);

        Assert.False(result.IsCompleted);
        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void TickingOneRangeAndExportingReturnsOnlyThatNetwork()
    {
        Window owner = ShownOwner();
        LargeRangePrompt prompt = SamplePrompt();
        var dialog = new LargeRangesDialog(prompt);
        Task<IReadOnlyList<string>?> result = dialog.ShowDialog<IReadOnlyList<string>?>(owner);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        CheckBoxForAccessibleName(dialog, prompt.Choices[1].AccessibleText).IsChecked = true;
        Assert.True(prompt.Choices[1].IsIncluded);
        Assert.Equal("1 of 3 ticked", dialog.FindControl<TextBlock>("CountText")!.Text);

        Click(dialog.FindControl<Button>("ExportButton")!);

        Assert.True(result.IsCompleted);
        Assert.Equal(new[] { "172.16.0.0/12" }, result.Result!);
        owner.Close();
    }

    [AvaloniaFact]
    public void ExportWithNothingTickedReturnsAnEmptyList()
    {
        Window owner = ShownOwner();
        var dialog = new LargeRangesDialog(SamplePrompt());
        Task<IReadOnlyList<string>?> result = dialog.ShowDialog<IReadOnlyList<string>?>(owner);

        Click(dialog.FindControl<Button>("ExportButton")!);

        Assert.True(result.IsCompleted);
        Assert.NotNull(result.Result);
        Assert.Empty(result.Result);
        owner.Close();
    }

    [AvaloniaFact]
    public void EscapeReturnsNullFromTheLargeRangesDialog()
    {
        Window owner = ShownOwner();
        var dialog = new LargeRangesDialog(SamplePrompt());
        Task<IReadOnlyList<string>?> result = dialog.ShowDialog<IReadOnlyList<string>?>(owner);

        PressEscape(dialog);

        Assert.True(result.IsCompleted);
        Assert.Null(result.Result);
        owner.Close();
    }

    // ----- new addresses dialog -----

    [AvaloniaFact]
    public void TheNewAddressesDialogShowsThePromptsTexts()
    {
        Window owner = ShownOwner();
        NewAddressesPrompt prompt = SampleNewAddresses();
        var dialog = new NewAddressesDialog(prompt, _ => Task.CompletedTask, NoPage);
        Task result = dialog.ShowDialog(owner);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        Assert.Equal(prompt.Title, dialog.Title);
        Assert.Equal(prompt.Title, dialog.FindControl<TextBlock>("TitleText")!.Text);
        Assert.Equal(prompt.Message, dialog.FindControl<TextBlock>("MessageText")!.Text);
        TextBlock count = dialog.FindControl<TextBlock>("CountText")!;
        Assert.Equal(prompt.CountText, count.Text);
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(count));
        Assert.Same(prompt.Rows, dialog.FindControl<ItemsControl>("AddressList")!.ItemsSource);
        Assert.Equal(AppText.NewAddressesCopy, dialog.FindControl<Button>("CopyButton")!.Content);
        Assert.Equal(AppText.Close, dialog.FindControl<Button>("CloseButton")!.Content);

        // Each row shows its address in mono, its score and its last report
        List<string?> shown = dialog.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToList();
        Assert.All(prompt.Rows, row =>
        {
            Assert.Contains(row.Address, shown);
            Assert.Contains(row.Score, shown);
            Assert.Contains(row.LastReported, shown);
        });
        TextBlock address = dialog.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == "9.9.9.9");
        Assert.Contains("mono", address.Classes);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void ANewAddressRowLeavesTheAddressTheWidthAndRightAlignsTheScore()
    {
        Window owner = ShownOwner();
        var dialog = new NewAddressesDialog(SampleNewAddresses(), _ => Task.CompletedTask, NoPage);
        Task result = dialog.ShowDialog(owner);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        // Stub text metrics can't show trimming, so the structure is pinned and the real widths are measured apart
        TextBlock address = dialog.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == "2001:4860::8888");
        Grid row = address.GetVisualAncestors().OfType<Grid>().First();
        Assert.Equal(3, row.ColumnDefinitions.Count);
        Assert.Equal(new GridLength(1, GridUnitType.Star), row.ColumnDefinitions[0].Width);
        Assert.Equal(new GridLength(32), row.ColumnDefinitions[1].Width);
        Assert.Equal(new GridLength(80), row.ColumnDefinitions[2].Width);
        Assert.Equal(12, row.ColumnSpacing);

        TextBlock score = row.Children.OfType<TextBlock>().Single(text => Grid.GetColumn(text) == 1);
        Assert.Equal("12", score.Text);
        Assert.Equal(Avalonia.Media.TextAlignment.Right, score.TextAlignment);
        Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, address.TextTrimming);
        Assert.Equal("2001:4860::8888", ToolTip.GetTip(address));

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void TheNewAddressesListIsVirtualisedInACardThatKeeps216()
    {
        Window owner = ShownOwner();
        NewAddressRow[] rows = Enumerable.Range(1, 300)
            .Select(i => AddressRow($"8.8.{i / 256}.{i % 256}", "50", "2026-10-19")).ToArray();
        NewAddressesPrompt prompt = SampleNewAddresses() with { Rows = rows, CountText = "Showing 300 of 1,000 new addresses" };
        var dialog = new NewAddressesDialog(prompt, _ => Task.CompletedTask, NoPage);
        Task result = dialog.ShowDialog(owner);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        ItemsControl list = dialog.FindControl<ItemsControl>("AddressList")!;
        Assert.IsType<VirtualizingStackPanel>(list.ItemsPanelRoot);
        Assert.InRange(list.ItemsPanelRoot!.Children.Count, 1, 20);
        Assert.Equal(216, dialog.FindControl<Border>("AddressCard")!.Bounds.Height);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void EscapeClosesTheNewAddressesDialogAndEnterDoesNothing()
    {
        Window owner = ShownOwner();
        int copies = 0;
        var dialog = new NewAddressesDialog(SampleNewAddresses(), _ =>
        {
            copies++;
            return Task.CompletedTask;
        }, NoPage);
        Task result = dialog.ShowDialog(owner);

        // No button is the default, so Enter on the dialog neither copies nor closes
        Assert.False(dialog.FindControl<Button>("CopyButton")!.IsDefault);
        Assert.False(dialog.FindControl<Button>("CloseButton")!.IsDefault);
        Assert.True(dialog.FindControl<Button>("CloseButton")!.IsCancel);
        PressEnter(dialog);
        Dispatcher.UIThread.RunJobs();
        Assert.False(result.IsCompleted);
        Assert.Equal(0, copies);

        PressEscape(dialog);
        Assert.True(result.IsCompleted);
        owner.Close();
    }

    [AvaloniaFact]
    public void CloseClosesTheNewAddressesDialog()
    {
        Window owner = ShownOwner();
        var dialog = new NewAddressesDialog(SampleNewAddresses(), _ => Task.CompletedTask, NoPage);
        Task result = dialog.ShowDialog(owner);

        Click(dialog.FindControl<Button>("CloseButton")!);

        Assert.True(result.IsCompleted);
        owner.Close();
    }

    [AvaloniaFact]
    public void CopyCopiesEveryAddressShowsTheCopiedLineAndKeepsTheDialogOpen()
    {
        Window owner = ShownOwner();
        NewAddressesPrompt prompt = SampleNewAddresses();
        var copied = new List<string>();
        var dialog = new NewAddressesDialog(prompt, text =>
        {
            copied.Add(text);
            return Task.CompletedTask;
        }, NoPage);
        Task result = dialog.ShowDialog(owner);
        TextBlock status = dialog.FindControl<TextBlock>("CopyStatusText")!;

        Click(dialog.FindControl<Button>("CopyButton")!);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal([prompt.CopyText], copied);
        Assert.Equal(prompt.CopiedText, status.Text);
        Assert.DoesNotContain("placeholder", status.Classes);
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(status));
        Assert.False(result.IsCompleted);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void CopyRunsOneCopyAtATime()
    {
        Window owner = ShownOwner();
        int copies = 0;
        var held = new TaskCompletionSource();
        var dialog = new NewAddressesDialog(SampleNewAddresses(), _ =>
        {
            copies++;
            return held.Task;
        }, NoPage);
        Task result = dialog.ShowDialog(owner);
        Button copy = dialog.FindControl<Button>("CopyButton")!;

        // A second press while the first copy is out starts nothing
        Click(copy);
        Click(copy);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, copies);

        held.SetResult();
        Dispatcher.UIThread.RunJobs();
        Click(copy);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, copies);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void ACopyThatThrowsShowsTheCopyFailedLine()
    {
        Window owner = ShownOwner();
        var dialog = new NewAddressesDialog(SampleNewAddresses(),
            _ => Task.FromException(new InvalidOperationException("clipboard unavailable")), NoPage);
        Task result = dialog.ShowDialog(owner);
        TextBlock status = dialog.FindControl<TextBlock>("CopyStatusText")!;

        Click(dialog.FindControl<Button>("CopyButton")!);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(AppText.AbuseNewAddressesCopyFailed, status.Text);
        Assert.DoesNotContain("placeholder", status.Classes);
        Assert.False(result.IsCompleted);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void TheCopyStatusLineKeepsItsHeightWhileEmpty()
    {
        Window owner = ShownOwner();
        var dialog = new NewAddressesDialog(SampleNewAddresses(), _ => Task.CompletedTask, NoPage);
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        TextBlock status = dialog.FindControl<TextBlock>("CopyStatusText")!;
        var content = (Control)dialog.Content!;
        double emptyHeight = content.Bounds.Height;

        Assert.True(string.IsNullOrEmpty(status.Text));
        Assert.Contains("placeholder", status.Classes);
        Assert.True(status.IsVisible);
        Assert.Equal(18, status.Bounds.Height);

        Click(dialog.FindControl<Button>("CopyButton")!);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        Assert.Equal(18, status.Bounds.Height);
        Assert.Equal(emptyHeight, content.Bounds.Height);

        PressEscape(dialog);
        owner.Close();
    }

    // ----- the Copy links dialog -----

    private const string LinkContainer = "https://acct.blob.core.windows.net/feeds";
    private const string LinkSas = "?sv=2026-04-06&sr=c&sp=r&se=2099-01-01&sig=SENTINEL";
    private const string LinkIpv4Key = "fortigate/AS64500_ipv4.txt";
    private const string LinkIpv6Key = "fortigate/AS64500_ipv6.txt";

    private static CopyLinksDialog LinksDialog(Func<string, Task> copyText, string caution = "", bool warning = false) =>
        new(new CopyLinksModel(new CopyLinksPrompt("AS64500",
            [(LinkIpv4Key, LinkContainer + "/" + LinkIpv4Key + LinkSas), (LinkIpv6Key, LinkContainer + "/" + LinkIpv6Key + LinkSas)],
            caution, warning), copyText));

    private static List<Button> RowCopyButtons(Window dialog) =>
        dialog.FindControl<ItemsControl>("LinksList")!.GetVisualDescendants().OfType<Button>().ToList();

    // A row's Copy runs a bound command, which RaiseEvent wouldn't, so the button's own command and parameter are run
    private static void PressRowCopy(Button button)
    {
        Assert.True(button.Command!.CanExecute(button.CommandParameter));
        button.Command.Execute(button.CommandParameter);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void TheCopyLinksDialogShowsARowPerLinkAndNeverTheSas()
    {
        Window owner = ShownOwner();
        CopyLinksDialog dialog = LinksDialog(_ => Task.CompletedTask);
        Task result = dialog.ShowDialog(owner);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        Assert.Equal(AppText.CopyLinksTitle("AS64500"), dialog.Title);
        Assert.Equal(AppText.CopyLinksTitle("AS64500"), dialog.FindControl<TextBlock>("TitleText")!.Text);
        Assert.Equal(AppText.CopyLinksMessage, dialog.FindControl<TextBlock>("MessageText")!.Text);
        Assert.Equal(AppText.Close, dialog.FindControl<Button>("CloseButton")!.Content);

        List<Border> rows = dialog.FindControl<ItemsControl>("LinksList")!.GetVisualDescendants().OfType<Border>()
            .Where(border => border.Classes.Contains("row")).ToList();
        Assert.Equal(2, rows.Count);
        TextBlock ipv4 = dialog.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == LinkIpv4Key);
        Assert.Contains("mono", ipv4.Classes);
        Assert.Equal(LinkContainer + "/" + LinkIpv4Key, ToolTip.GetTip(ipv4));
        Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == LinkIpv6Key);

        List<Button> copies = RowCopyButtons(dialog);
        Assert.Equal(2, copies.Count);
        Assert.All(copies, button => Assert.Equal(AppText.CopyLinkButton, button.Content));
        Assert.Equal([AppText.CopyLinkName(LinkIpv4Key), AppText.CopyLinkName(LinkIpv6Key)],
            copies.Select(button => AutomationProperties.GetName(button)));
        Assert.Equal([AppText.CopyLinkName(LinkIpv4Key), AppText.CopyLinkName(LinkIpv6Key)],
            copies.Select(button => ToolTip.GetTip(button) as string));

        // No text, tooltip or accessible name in the dialog carries the read link's SAS
        foreach (Control control in dialog.GetVisualDescendants().OfType<Control>())
        {
            string[] shown = [(control as TextBlock)?.Text ?? "", ToolTip.GetTip(control) as string ?? "",
                AutomationProperties.GetName(control) ?? ""];
            Assert.All(shown, text => Assert.DoesNotContain("sig=", text, StringComparison.Ordinal));
        }

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void ARowsCopyCopiesThatRowsWholeLinkAndKeepsTheDialogOpen()
    {
        Window owner = ShownOwner();
        var copied = new List<string>();
        CopyLinksDialog dialog = LinksDialog(text =>
        {
            copied.Add(text);
            return Task.CompletedTask;
        });
        Task result = dialog.ShowDialog(owner);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        TextBlock status = dialog.FindControl<TextBlock>("CopyStatusText")!;

        PressRowCopy(RowCopyButtons(dialog)[1]);

        Assert.Equal([LinkContainer + "/" + LinkIpv6Key + LinkSas], copied);
        Assert.Equal(AppText.CopyLinkCopied(LinkIpv6Key), status.Text);
        Assert.DoesNotContain("placeholder", status.Classes);
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(status));
        Assert.False(result.IsCompleted);

        PressRowCopy(RowCopyButtons(dialog)[0]);
        Assert.Equal(LinkContainer + "/" + LinkIpv4Key + LinkSas, copied[1]);
        Assert.Equal(AppText.CopyLinkCopied(LinkIpv4Key), status.Text);
        Assert.DoesNotContain("sig=", status.Text, StringComparison.Ordinal);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void ACopyLinkThatThrowsShowsTheCopyFailedLineAndKeepsTheDialogOpen()
    {
        Window owner = ShownOwner();
        CopyLinksDialog dialog = LinksDialog(_ => Task.FromException(new InvalidOperationException("clipboard unavailable")));
        Task result = dialog.ShowDialog(owner);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        TextBlock status = dialog.FindControl<TextBlock>("CopyStatusText")!;

        PressRowCopy(RowCopyButtons(dialog)[0]);

        Assert.Equal(AppText.CopyLinkCopyFailed, status.Text);
        Assert.DoesNotContain("placeholder", status.Classes);
        Assert.False(result.IsCompleted);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void EscapeClosesTheCopyLinksDialogAndEnterDoesNothing()
    {
        Window owner = ShownOwner();
        int copies = 0;
        CopyLinksDialog dialog = LinksDialog(_ =>
        {
            copies++;
            return Task.CompletedTask;
        });
        Task result = dialog.ShowDialog(owner);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        Assert.All(dialog.GetVisualDescendants().OfType<Button>(), button => Assert.False(button.IsDefault));
        Assert.True(dialog.FindControl<Button>("CloseButton")!.IsCancel);
        PressEnter(dialog);
        Dispatcher.UIThread.RunJobs();
        Assert.False(result.IsCompleted);
        Assert.Equal(0, copies);

        PressEscape(dialog);
        Assert.True(result.IsCompleted);
        owner.Close();
    }

    [AvaloniaFact]
    public void CloseClosesTheCopyLinksDialog()
    {
        Window owner = ShownOwner();
        CopyLinksDialog dialog = LinksDialog(_ => Task.CompletedTask);
        Task result = dialog.ShowDialog(owner);

        Click(dialog.FindControl<Button>("CloseButton")!);

        Assert.True(result.IsCompleted);
        owner.Close();
    }

    [AvaloniaFact]
    public void TheCopyLinksCautionAndStatusLinesKeepTheirHeightWhileEmpty()
    {
        Window owner = ShownOwner();
        CopyLinksDialog dialog = LinksDialog(_ => Task.CompletedTask);
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        TextBlock caution = dialog.FindControl<TextBlock>("CautionText")!;
        TextBlock status = dialog.FindControl<TextBlock>("CopyStatusText")!;
        var content = (Control)dialog.Content!;
        double emptyHeight = content.Bounds.Height;

        Assert.Contains("placeholder", caution.Classes);
        Assert.True(caution.IsVisible);
        Assert.Equal(54, caution.Bounds.Height);
        Assert.Contains("placeholder", status.Classes);
        Assert.True(status.IsVisible);
        Assert.Equal(36, status.Bounds.Height);
        Assert.Equal(170, dialog.FindControl<Border>("LinksCard")!.Bounds.Height);

        PressRowCopy(RowCopyButtons(dialog)[0]);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Assert.Equal(36, status.Bounds.Height);
        Assert.Equal(emptyHeight, content.Bounds.Height);

        PressEscape(dialog);

        // A dialog with a warning shows it in the caution tone, in the same height
        CopyLinksDialog warned = LinksDialog(_ => Task.CompletedTask, "1 file hasn't been uploaded to that container yet.", warning: true);
        Task warnedResult = warned.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        TextBlock warning = warned.FindControl<TextBlock>("CautionText")!;
        Assert.DoesNotContain("placeholder", warning.Classes);
        Assert.Contains("caution", warning.Classes);
        Assert.Equal(54, warning.Bounds.Height);
        Assert.Equal(emptyHeight, ((Control)warned.Content!).Bounds.Height);

        PressEscape(warned);
        owner.Close();
    }

    // ----- the new addresses menu -----

    // A right-click in the gap between a row's address and score columns, where no text is: the row's own
    // background is all that can take it there
    private static (ContextMenu Menu, MenuItem Ipinfo, MenuItem AbuseIpDb, MenuItem Copy) RightClickRowGap(NewAddressesDialog dialog, int index)
    {
        ItemsControl list = dialog.FindControl<ItemsControl>("AddressList")!;
        Border row = list.GetVisualDescendants().OfType<Border>().Where(border => border.Classes.Contains("row"))
            .ElementAt(index);
        TextBlock address = row.GetVisualDescendants().OfType<TextBlock>().First();
        Point gap = address.TranslatePoint(new Point(address.Bounds.Width + 6, address.Bounds.Height / 2), dialog)!.Value;
        Assert.Same(row, dialog.InputHitTest(gap));
        // Headless drawing hit-tests a border's whole rectangle, with or without a fill, so the fill that makes the
        // gap hit-testable on a real renderer is pinned here
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(row.Background).Color);

        dialog.MouseDown(gap, MouseButton.Right);
        dialog.MouseUp(gap, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();

        ContextMenu menu = list.ContextMenu!;
        Assert.True(menu.IsOpen);
        List<MenuItem> items = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal([AppText.OpenInIpinfo, AppText.OpenInAbuseIpDb, AppText.CopyAddress],
            items.Select(item => item.Header as string));
        return (menu, items[0], items[1], items[2]);
    }

    [AvaloniaFact]
    public void ARightClickOnANewAddressRowOpensItsMenuAndEachItemOpensThatRowsPage()
    {
        Window owner = ShownOwner();
        NewAddressesPrompt prompt = SampleNewAddresses();
        var opened = new List<string>();
        var dialog = new NewAddressesDialog(prompt, _ => Task.CompletedTask, page =>
        {
            opened.Add(page.Uri.AbsoluteUri);
            return Task.CompletedTask;
        });
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        // The second row, so the first row's pages can't pass by accident
        (ContextMenu menu, MenuItem ipinfo, MenuItem abuse, _) = RightClickRowGap(dialog, 1);
        Assert.True(ipinfo.IsEffectivelyEnabled);
        Assert.True(abuse.IsEffectivelyEnabled);
        ipinfo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["https://ipinfo.io/9.9.9.9"], opened);

        abuse.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["https://ipinfo.io/9.9.9.9", "https://www.abuseipdb.com/check/9.9.9.9"], opened);

        // A success shows nothing: a launched browser proves nothing
        TextBlock status = dialog.FindControl<TextBlock>("CopyStatusText")!;
        Assert.True(string.IsNullOrEmpty(status.Text));
        Assert.Contains("placeholder", status.Classes);
        Assert.False(result.IsCompleted);

        menu.Close();
        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void AMenuRequestThatIsntOnARowOpensNothing()
    {
        Window owner = ShownOwner();
        int opens = 0;
        var dialog = new NewAddressesDialog(SampleNewAddresses(), _ => Task.CompletedTask, _ =>
        {
            opens++;
            return Task.CompletedTask;
        });
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        ItemsControl list = dialog.FindControl<ItemsControl>("AddressList")!;

        // A row's menu first, so a row recorded earlier can't carry over to a request from no row
        (ContextMenu menu, _, _, _) = RightClickRowGap(dialog, 0);
        menu.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.False(menu.IsOpen);

        list.RaiseEvent(new ContextRequestedEventArgs());
        Dispatcher.UIThread.RunJobs();

        Assert.False(menu.IsOpen);
        Assert.Equal(0, opens);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void CopyAddressPutsThatRowsAddressOnTheClipboardAndShowsNoLine()
    {
        Window owner = ShownOwner();
        var copied = new List<string>();
        var dialog = new NewAddressesDialog(SampleNewAddresses(), text =>
        {
            copied.Add(text);
            return Task.CompletedTask;
        }, NoPage);
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        TextBlock status = dialog.FindControl<TextBlock>("CopyStatusText")!;

        // The second row, so the first row's address can't pass by accident
        (ContextMenu menu, _, _, MenuItem copy) = RightClickRowGap(dialog, 1);
        Assert.True(copy.IsEffectivelyEnabled);
        copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(["9.9.9.9"], copied);
        Assert.True(string.IsNullOrEmpty(status.Text));
        Assert.Contains("placeholder", status.Classes);
        Assert.False(result.IsCompleted);

        menu.Close();
        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void ACopyAddressThatFailsShowsItsLine()
    {
        Window owner = ShownOwner();
        bool fail = true;
        string? copied = null;
        var dialog = new NewAddressesDialog(SampleNewAddresses(),
            text =>
            {
                if (fail)
                    return Task.FromException(new InvalidOperationException("clipboard unavailable"));
                copied = text;
                return Task.CompletedTask;
            }, NoPage);
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        TextBlock status = dialog.FindControl<TextBlock>("CopyStatusText")!;

        (ContextMenu menu, _, _, MenuItem copy) = RightClickRowGap(dialog, 0);
        copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(AppText.AddressCopyFailed, status.Text);
        Assert.DoesNotContain("placeholder", status.Classes);
        Assert.False(result.IsCompleted);

        // A copy that works afterwards clears the failure it would otherwise leave standing
        fail = false;
        copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(copied);
        Assert.Equal("", status.Text);
        Assert.Contains("placeholder", status.Classes);

        menu.Close();
        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void APageThatWontOpenShowsItsLine()
    {
        Window owner = ShownOwner();
        var dialog = new NewAddressesDialog(SampleNewAddresses(), _ => Task.CompletedTask,
            _ => Task.FromException(new InvalidOperationException("no browser")));
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        TextBlock status = dialog.FindControl<TextBlock>("CopyStatusText")!;

        (ContextMenu menu, MenuItem ipinfo, _, _) = RightClickRowGap(dialog, 0);
        ipinfo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(AppText.WebPageOpenFailed, status.Text);
        Assert.DoesNotContain("placeholder", status.Classes);
        Assert.False(result.IsCompleted);

        menu.Close();
        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void TheAboutBoxShowsWhereToReportAProblemAndWhatToLeaveOut()
    {
        Window owner = ShownOwner();
        var dialog = new AboutAppDialog(NoPage);
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("To report a problem, open an issue on GitHub:", dialog.FindControl<TextBlock>("ReportText")!.Text);
        // Selectable, so it can be copied where no browser opens
        Assert.Equal("github.com/asfritecx/PoorMansFeed/issues", dialog.FindControl<SelectableTextBlock>("IssuesAddress")!.Text);
        Assert.Equal(
            "Issues are public, so leave out your API token, your API key, Blob Storage links, screenshots of the Settings page "
                + "and anything else you wouldn't publish.",
            dialog.FindControl<TextBlock>("CautionText")!.Text);
        Assert.Contains("placeholder", dialog.FindControl<TextBlock>("StatusText")!.Classes);

        PressEscape(dialog);
        Assert.True(result.IsCompleted);
        owner.Close();
    }

    [AvaloniaFact]
    public void OpenInBrowserOpensTheAddressTheAboutBoxShows()
    {
        Window owner = ShownOwner();
        var opened = new List<WebPage>();
        var dialog = new AboutAppDialog(page =>
        {
            opened.Add(page);
            return Task.CompletedTask;
        });
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();

        Click(dialog.FindControl<Button>("OpenButton")!);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("https://" + dialog.FindControl<SelectableTextBlock>("IssuesAddress")!.Text, Assert.Single(opened).Uri.AbsoluteUri);
        // A launched browser proves nothing, so the box says nothing and stays open
        Assert.Contains("placeholder", dialog.FindControl<TextBlock>("StatusText")!.Classes);
        Assert.False(result.IsCompleted);

        PressEscape(dialog);
        owner.Close();
    }

    [AvaloniaFact]
    public void AnIssuesPageThatWontOpenShowsItsLineAndMovesNothing()
    {
        Window owner = ShownOwner();
        bool fail = true;
        var dialog = new AboutAppDialog(_ =>
            fail ? Task.FromException(new InvalidOperationException("no browser")) : Task.CompletedTask);
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        TextBlock status = dialog.FindControl<TextBlock>("StatusText")!;
        Button open = dialog.FindControl<Button>("OpenButton")!;
        double height = dialog.Bounds.Height;
        Rect button = open.Bounds;

        Click(open);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        Assert.Equal(AppText.WebPageOpenFailed, status.Text);
        Assert.DoesNotContain("placeholder", status.Classes);
        Assert.False(result.IsCompleted);
        Assert.Equal(height, dialog.Bounds.Height);
        Assert.Equal(button, open.Bounds);

        // A page that opens afterwards clears the failure it would otherwise leave standing
        fail = false;
        Click(open);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("", status.Text);
        Assert.Contains("placeholder", status.Classes);

        PressEscape(dialog);
        owner.Close();
    }

    // Close is the default button, yet a focused Open in browser takes Enter for itself
    [AvaloniaFact]
    public void EnterClosesTheAboutBoxUnlessOpenInBrowserHasTheFocus()
    {
        Window owner = ShownOwner();
        int opened = 0;
        var dialog = new AboutAppDialog(_ =>
        {
            opened++;
            return Task.CompletedTask;
        });
        Task result = dialog.ShowDialog(owner);
        Dispatcher.UIThread.RunJobs();

        Assert.True(dialog.FindControl<Button>("OpenButton")!.Focus());
        PressEnter(dialog);
        Assert.Equal(1, opened);
        Assert.False(result.IsCompleted);

        Assert.True(dialog.FindControl<SelectableTextBlock>("IssuesAddress")!.Focus());
        PressEnter(dialog);
        Assert.Equal(1, opened);
        Assert.True(result.IsCompleted);
        owner.Close();
    }

    // A Retire or Remove title carries the feed's name, which can be far wider than the dialog
    [AvaloniaFact]
    public void AConfirmationTitleWrapsSoALongFeedNameIsWhole()
    {
        var shortTitle = new GraphiteUi.ConfirmationDialog("Retire the feed?", "Body", AppText.RetireSavedFeedButton);
        var longTitle = new GraphiteUi.ConfirmationDialog(
            AppText.RetireSavedFeedTitle("Azure AzureArcInfrastructure.GermanyWestCentral AzureFrontDoor.FirstParty"),
            "Body", AppText.RetireSavedFeedButton);
        shortTitle.Show();
        longTitle.Show();
        try
        {
            TextBlock shortText = shortTitle.FindControl<TextBlock>("TitleText")!;
            TextBlock longText = longTitle.FindControl<TextBlock>("TitleText")!;
            Assert.Equal(TextWrapping.Wrap, longText.TextWrapping);
            Assert.True(longText.Bounds.Height > shortText.Bounds.Height * 1.5,
                $"The long title is {longText.Bounds.Height} high, the short one {shortText.Bounds.Height}");
        }
        finally
        {
            shortTitle.Close();
            longTitle.Close();
        }
    }
}
