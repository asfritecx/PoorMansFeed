using System.Reflection;
using Microsoft.Extensions.Time.Testing;
using PoorMansFeed.Core;
using PoorMansFeed.Core.AbuseIpDb;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.FeedExceptions;

namespace PoorMansFeed.Tests;

/// <summary>The Settings page's view model, driven through fakes on a started gate. No window, no Avalonia.</summary>
public sealed class SettingsPageViewModelTests
{
    private const string DefaultFolder = "/exports/default";

    // A made-up key: never a real one, and never in an assertion message
    private const string SentinelKey = "abuseipdb-sentinel-key-0123456789";

    private sealed class Page
    {
        public required FakeIpInfoService Service { get; init; }
        public required FakeUi Ui { get; init; }
        public required FakeAbuseIpDbService Abuse { get; init; }
        public required WorkGate Gate { get; init; }
        public required AbuseKeyPrompt Keys { get; init; }
        public required FakeBlobPublisher Blob { get; init; }
        public required BlobLinkPrompt Links { get; init; }
        public required SettingsPageViewModel Vm { get; init; }
        public List<SettingsSavedEventArgs> Saved { get; } = [];
        public Queue<TokenResetOutcome> Resets { get; } = new();
        public int ResetCalls { get; set; }
    }

    private static Page NewPage(FakeIpInfoService? service = null, bool withAbuse = true, bool started = true,
        TimeProvider? time = null, bool withBlob = true)
    {
        service ??= new FakeIpInfoService();
        var ui = new FakeUi();
        var abuse = new FakeAbuseIpDbService();
        var gate = new WorkGate();
        gate.SetStarted(started);
        var keys = new AbuseKeyPrompt(ui, abuse, gate);
        var blob = new FakeBlobPublisher { HasUploadLink = false };
        var links = new BlobLinkPrompt(ui, blob, gate);
        Page? page = null;
        var vm = new SettingsPageViewModel(service, ui, DefaultFolder, gate, () =>
            {
                page!.ResetCalls++;
                return Task.FromResult(page.Resets.TryDequeue(out TokenResetOutcome outcome) ? outcome : TokenResetOutcome.Saved);
            },
            withAbuse ? abuse : null, withAbuse ? keys : null, time, withBlob ? blob : null, withBlob ? links : null);
        page = new Page { Service = service, Ui = ui, Abuse = abuse, Gate = gate, Keys = keys, Blob = blob, Links = links, Vm = vm };
        vm.SettingsSaved += (_, e) => page.Saved.Add(e);
        return page;
    }

    private static ExceptionList OneException() => ExceptionList.Create([ExceptionEntryTests.Entry("192.0.2.0/24", "Head office")]);

    // ----- tabs -----

    private static readonly string[] TabProperties =
        ["SelectedTab", "SelectedTabIndex", "IsGeneralTab", "IsFeedsTab", "IsPublishingTab", "IsKeysTab", "IsExceptionsTab"];

    private static void AssertOnTab(SettingsPageViewModel vm, SettingsTab tab)
    {
        Assert.Equal(tab, vm.SelectedTab);
        Assert.Equal((int)tab, vm.SelectedTabIndex);
        Assert.Equal(tab == SettingsTab.General, vm.IsGeneralTab);
        Assert.Equal(tab == SettingsTab.Feeds, vm.IsFeedsTab);
        Assert.Equal(tab == SettingsTab.Publishing, vm.IsPublishingTab);
        Assert.Equal(tab == SettingsTab.Keys, vm.IsKeysTab);
        Assert.Equal(tab == SettingsTab.Exceptions, vm.IsExceptionsTab);
    }

    [Fact]
    public void ThePageStartsOnTheGeneralTab() => AssertOnTab(NewPage().Vm, SettingsTab.General);

    [Theory]
    [InlineData(SettingsTab.Feeds)]
    [InlineData(SettingsTab.Publishing)]
    [InlineData(SettingsTab.Keys)]
    [InlineData(SettingsTab.Exceptions)]
    public void SettingTheTabMovesTheIndexAndRaisesEveryTabProperty(SettingsTab tab)
    {
        var vm = NewPage().Vm;
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.SelectedTab = tab;

        AssertOnTab(vm, tab);
        Assert.Equal(TabProperties.Order(), raised.Order());
    }

    [Theory]
    [InlineData(1, SettingsTab.Feeds)]
    [InlineData(2, SettingsTab.Publishing)]
    [InlineData(3, SettingsTab.Keys)]
    [InlineData(4, SettingsTab.Exceptions)]
    public void SettingTheIndexMovesTheTabAndRaisesEveryTabProperty(int index, SettingsTab tab)
    {
        var vm = NewPage().Vm;
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.SelectedTabIndex = index;

        AssertOnTab(vm, tab);
        Assert.Equal(TabProperties.Order(), raised.Order());

        vm.SelectedTabIndex = 0;
        AssertOnTab(vm, SettingsTab.General);
    }

    [Fact]
    public void AnIndexOutsideTheStripOrAnUndefinedTabIsIgnored()
    {
        var vm = NewPage().Vm;
        vm.SelectedTab = SettingsTab.Keys;
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.SelectedTabIndex = -1;
        vm.SelectedTabIndex = 5;
        vm.SelectedTab = (SettingsTab)99;
        vm.SelectedTab = (SettingsTab)(-1);
        vm.SelectedTab = SettingsTab.Keys;

        AssertOnTab(vm, SettingsTab.Keys);
        Assert.Empty(raised);
    }

    [Fact]
    public void SwitchingTabsIsNotAnEditAndLeavesTheLinesAndCommandsAlone()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 60;
        System.Windows.Input.ICommand[] commands =
        [
            vm.SaveCommand, vm.RevertCommand, vm.ChooseFolderCommand, vm.UseDefaultFolderCommand,
            vm.AddExceptionCommand, vm.ResetTokenCommand,
            vm.SetAbuseKeyCommand, vm.RemoveAbuseKeyCommand, vm.SetBlobLinkCommand, vm.RemoveBlobLinkCommand,
            vm.TestBlobLinkCommand, vm.SetReadLinkCommand,
        ];
        bool[] canExecute = [.. commands.Select(c => c.CanExecute(null))];
        string[] lines = [vm.SettingsStatusText, vm.KeysStatusText, vm.BlobResultTitle, vm.BlobResultDetail];
        int changes = 0;
        foreach (System.Windows.Input.ICommand command in commands)
        {
            command.CanExecuteChanged += (_, _) => changes++;
        }

        foreach (SettingsTab tab in Enum.GetValues<SettingsTab>().Reverse())
        {
            vm.SelectedTab = tab;
        }

        Assert.True(vm.HasUnsavedChanges);
        Assert.Equal(60m, vm.Settings.AbuseIpDbKeepDays);
        Assert.Equal(canExecute, commands.Select(c => c.CanExecute(null)));
        Assert.Equal(lines, new[] { vm.SettingsStatusText, vm.KeysStatusText, vm.BlobResultTitle, vm.BlobResultDetail });
        Assert.Equal(0, changes);
        Assert.Equal(0, page.Service.SaveSettingsCalls);
    }

    [Fact]
    public void AReloadKeepsTheSelectedTab()
    {
        var vm = NewPage().Vm;
        vm.SelectedTab = SettingsTab.Exceptions;

        vm.Reload();

        AssertOnTab(vm, SettingsTab.Exceptions);
    }

    // ----- settings -----

    [Fact]
    public async Task SavingStoresTheSettingsRaisesSettingsSavedAndShowsTheLine()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.ExportFolder = "/exports/chosen";
        vm.Settings.IPv6Enabled = false;
        Assert.Equal(AppText.ChangesNotSaved, vm.SettingsStatusText);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("/exports/chosen", page.Service.SavedSettings!.ExportFolder);
        Assert.False(page.Service.SavedSettings.IPv6Enabled);
        Assert.True(Assert.Single(page.Saved).IPv6Changed);
        Assert.Equal(AppText.SettingsSavedFolderChanged, vm.SettingsStatusText);
        Assert.True(vm.HasSettingsStatus);
        Assert.False(vm.IsSettingsStatusError);
        Assert.False(vm.Settings.HasChanges);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.True(page.Gate.CanStart);

        // A save that leaves IPv6 alone says so
        vm.Settings.AbuseIpDbKeepDays = 60;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(page.Saved[1].IPv6Changed);
        Assert.Equal(2, page.Service.SaveSettingsCalls);
        Assert.Equal(AppText.SettingsSaved, vm.SettingsStatusText);
    }

    // Feeds go only to the new folder after a save that moves it, so the line says the earlier copies stay
    [Fact]
    public async Task ASaveThatChangesTheExportFolderSaysTheEarlierFeedsStay()
    {
        var page = NewPage(new FakeIpInfoService { Settings = new UserSettings { ExportFolder = "/exports/saved" } });
        var vm = page.Vm;
        vm.Settings.ExportFolder = "/exports/moved";

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(AppText.SettingsSavedFolderChanged, vm.SettingsStatusText);
        Assert.False(vm.IsSettingsStatusError);
        Assert.Single(page.Saved);
        Assert.False(vm.HasUnsavedChanges);

        // The line clears on the next edit, as the plain line does
        vm.Settings.AbuseIpDbKeepDays = 60;
        Assert.Equal(AppText.ChangesNotSaved, vm.SettingsStatusText);
    }

    // The folders are compared as resolved full paths, not as the saved text: an empty setting is the default folder
    [Fact]
    public async Task ASaveFromTheDefaultToTheDefaultWrittenOutGivesThePlainLine()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.ExportFolder = DefaultFolder + Path.DirectorySeparatorChar;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(DefaultFolder + Path.DirectorySeparatorChar, page.Service.SavedSettings!.ExportFolder);
        Assert.Equal(AppText.SettingsSaved, vm.SettingsStatusText);
        Assert.Single(page.Saved);
    }

    [Fact]
    public async Task ASaveThatLeavesTheFolderAloneGivesThePlainLine()
    {
        var page = NewPage(new FakeIpInfoService { Settings = new UserSettings { ExportFolder = "/exports/saved" } });
        var vm = page.Vm;
        vm.Settings.IPv6Enabled = false;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("/exports/saved", page.Service.SavedSettings!.ExportFolder);
        Assert.Equal(AppText.SettingsSaved, vm.SettingsStatusText);
    }

    [Fact]
    public async Task AFailedSaveThatChangesTheFolderKeepsTheFailureLine()
    {
        var page = NewPage(new FakeIpInfoService { SaveSettingsResult = false });
        var vm = page.Vm;
        vm.Settings.ExportFolder = "/exports/moved";

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(AppText.SettingsSaveFailed, vm.SettingsStatusText);
        Assert.True(vm.IsSettingsStatusError);
        Assert.Empty(page.Saved);
    }

    // The comparison runs after the save has committed, so a folder that can't be made a full path never stops the
    // saved event or the line
    [Fact]
    public async Task AFolderThatCantBeMadeFullStillSavesAndShowsALine()
    {
        const string BadFolder = "/exports/bad\0folder";
        Assert.ThrowsAny<ArgumentException>(() => Path.GetFullPath(BadFolder));
        var page = NewPage(new FakeIpInfoService { Settings = new UserSettings { ExportFolder = BadFolder } });
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 60;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Service.SaveSettingsCalls);
        Assert.Single(page.Saved);
        Assert.Equal(AppText.SettingsSaved, vm.SettingsStatusText);
        Assert.False(vm.HasUnsavedChanges);

        // Moving away from it still says the folder changed
        vm.Settings.ExportFolder = "/exports/moved";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(2, page.Saved.Count);
        Assert.Equal(AppText.SettingsSavedFolderChanged, vm.SettingsStatusText);
    }

    [Fact]
    public void RevertGoesBackToTheSavedSettings()
    {
        var page = NewPage(new FakeIpInfoService { Settings = new UserSettings { AbuseIpDbKeepDays = 45 } });
        var vm = page.Vm;
        Assert.False(vm.RevertCommand.CanExecute(null));
        vm.Settings.AbuseIpDbKeepDays = null;
        vm.Settings.ExportFolder = "/exports/edited";
        Assert.True(vm.RevertCommand.CanExecute(null));

        vm.RevertCommand.Execute(null);

        Assert.Equal(45m, vm.Settings.AbuseIpDbKeepDays);
        Assert.Equal(DefaultFolder, vm.Settings.ExportFolder);
        Assert.False(vm.Settings.HasChanges);
        Assert.Equal("", vm.SettingsStatusText);
        Assert.False(vm.HasSettingsStatus);
        Assert.Equal(0, page.Service.SaveSettingsCalls);
        Assert.Empty(page.Saved);
    }

    [Fact]
    public void AnEditToTheModSecurityTickIsAnUnsavedChange()
    {
        var vm = NewPage().Vm;
        Assert.False(vm.HasUnsavedChanges);

        vm.Settings.WriteModSecurityLists = true;

        Assert.True(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task ASaveSendsTheFeedTypeFields()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.WriteFortigateFeeds = true;
        vm.Settings.WriteModSecurityLists = true;
        vm.Settings.IsDeny = true;
        vm.Settings.ModSecurityFirstRuleId = 25_000;
        vm.Settings.ModSecurityLocation = " /etc/modsecurity/lists ";

        await vm.SaveCommand.ExecuteAsync(null);

        UserSettings saved = page.Service.SavedSettings!;
        Assert.True(saved.WriteFortigateFeeds);
        Assert.True(saved.WriteModSecurityLists);
        Assert.Equal(PoorMansFeed.Core.ModSecurity.ModSecurityAction.Deny, saved.ModSecurityAction);
        Assert.Equal(25_000, saved.ModSecurityFirstRuleId);
        Assert.Equal("/etc/modsecurity/lists", saved.ModSecurityLocation);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task TheRefreshTimerFieldsAreUnsavedUntilSavedAndASaveSendsBoth()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.RefreshAllOnTimer = true;
        Assert.True(vm.HasUnsavedChanges);
        vm.Settings.RefreshAllOnTimer = false;
        Assert.False(vm.HasUnsavedChanges);
        vm.Settings.RefreshAllEveryHours = 3;
        Assert.True(vm.HasUnsavedChanges);
        vm.Settings.RefreshAllOnTimer = true;

        await vm.SaveCommand.ExecuteAsync(null);

        UserSettings saved = page.Service.SavedSettings!;
        Assert.True(saved.RefreshAllOnTimer);
        Assert.Equal(3, saved.RefreshAllEveryHours);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public void RevertPutsTheRefreshTimerFieldsBack()
    {
        var settings = new UserSettings { RefreshAllOnTimer = true, RefreshAllEveryHours = 10 };
        var vm = NewPage(new FakeIpInfoService { Settings = settings }).Vm;
        vm.Settings.RefreshAllEveryHours = 20;
        vm.Settings.RefreshAllOnTimer = false;
        Assert.True(vm.HasUnsavedChanges);

        vm.RevertCommand.Execute(null);

        Assert.True(vm.Settings.RefreshAllOnTimer);
        Assert.Equal(10m, vm.Settings.RefreshAllEveryHours);
        Assert.True(vm.Settings.CanEditRefreshAllHours);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public void RevertPutsTheFeedTypeFieldsBack()
    {
        var settings = new UserSettings
        {
            WriteFortigateFeeds = true,
            ModSecurityFirstRuleId = 15_000,
            ModSecurityLocation = "/srv/lists",
        };
        var vm = NewPage(new FakeIpInfoService { Settings = settings }).Vm;
        vm.Settings.WriteFortigateFeeds = false;
        vm.Settings.WriteModSecurityLists = true;
        vm.Settings.IsDeny = true;
        vm.Settings.ModSecurityFirstRuleId = 16_000;
        vm.Settings.ModSecurityLocation = "/srv/other";

        vm.RevertCommand.Execute(null);

        Assert.True(vm.Settings.WriteFortigateFeeds);
        Assert.False(vm.Settings.WriteModSecurityLists);
        Assert.True(vm.Settings.IsLogOnly);
        Assert.Equal(15_000m, vm.Settings.ModSecurityFirstRuleId);
        Assert.Equal("/srv/lists", vm.Settings.ModSecurityLocation);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task AFailedSettingsSaveKeepsTheEditsAndShowsTheLine()
    {
        var page = NewPage(new FakeIpInfoService { SaveSettingsResult = false });
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 90;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(90m, vm.Settings.AbuseIpDbKeepDays);
        Assert.True(vm.Settings.HasChanges);
        Assert.Equal(AppText.SettingsSaveFailed, vm.SettingsStatusText);
        Assert.True(vm.IsSettingsStatusError);
        Assert.Empty(page.Saved);
        Assert.True(vm.SaveCommand.CanExecute(null));

        // The next edit drops the failure; the line then says the edits are unsaved
        vm.Settings.AbuseIpDbKeepDays = 91;
        Assert.Equal(AppText.ChangesNotSaved, vm.SettingsStatusText);
        Assert.False(vm.IsSettingsStatusError);
    }

    [Fact]
    public void EditsStayWhenThePageIsLeftAndSayChangesNotSaved()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 12;
        vm.Exceptions.NetworkText = "203.0.113.0/24";
        Assert.True(vm.Exceptions.TryAdd());

        // Other work comes and goes meanwhile (an update, another page's dialog); nothing is reloaded or saved
        page.Gate.SetBusy(true);
        page.Gate.SetBusy(false);
        page.Gate.Hold().Dispose();

        Assert.Equal(12m, vm.Settings.AbuseIpDbKeepDays);
        Assert.Single(vm.Exceptions.Rows);
        Assert.Equal(AppText.ChangesNotSaved, vm.SettingsStatusText);
        Assert.False(vm.IsSettingsStatusError);
        Assert.Equal(0, page.Service.SaveSettingsCalls);
        Assert.Equal(0, page.Service.SaveExceptionsCalls);
    }

    [Fact]
    public void SaveIsDisabledWhileInvalidOrUnchanged()
    {
        var vm = NewPage().Vm;
        Assert.False(vm.SaveCommand.CanExecute(null));

        vm.Settings.AbuseIpDbKeepDays = 2.7m;
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.Equal("Enter whole numbers only on the Feeds tab.", vm.SettingsStatusText);
        Assert.Equal(AppText.WholeNumberRequired, vm.Settings.ValidationText);
        Assert.True(vm.IsSettingsStatusError);

        vm.Settings.AbuseIpDbKeepDays = null;
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.Equal("Enter the number of days of listings in the feed on the Feeds tab.", vm.SettingsStatusText);
        Assert.Equal(AppText.EnterKeepDays, vm.Settings.ValidationText);

        vm.Settings.AbuseIpDbKeepDays = 3;
        Assert.True(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.IsSettingsStatusError);
    }

    [Fact]
    public async Task SaveIsDisabledWhileAnUpdateRuns()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 3;
        vm.Exceptions.NetworkText = "203.0.113.0/24";
        int changes = 0;
        vm.SaveCommand.CanExecuteChanged += (_, _) => changes++;

        page.Gate.SetBusy(true);

        Assert.True(changes > 0);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.ChooseFolderCommand.CanExecute(null));
        Assert.False(vm.ResetTokenCommand.CanExecute(null));
        Assert.False(vm.SetAbuseKeyCommand.CanExecute(null));
        // Editing in place needs no gate
        Assert.True(vm.RevertCommand.CanExecute(null));
        Assert.True(vm.AddExceptionCommand.CanExecute(null));
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(0, page.Service.SaveSettingsCalls);

        page.Gate.SetBusy(false);
        Assert.True(vm.SaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task ChooseFolderSetsTheFolderAndACancelChangesNothing()
    {
        var page = NewPage(new FakeIpInfoService { Settings = new UserSettings { ExportFolder = "/exports/saved" } });
        var vm = page.Vm;
        bool canStartInPicker = true;
        page.Ui.OnDialogOpen = () => canStartInPicker = page.Gate.CanStart;
        page.Ui.FolderToReturn = null;

        await vm.ChooseFolderCommand.ExecuteAsync(null);
        Assert.Equal("/exports/saved", vm.Settings.ExportFolder);
        Assert.False(vm.Settings.HasChanges);
        Assert.False(canStartInPicker);

        page.Ui.FolderToReturn = "/exports/picked";
        await vm.ChooseFolderCommand.ExecuteAsync(null);

        Assert.Equal(["/exports/saved", "/exports/saved"], page.Ui.FolderPrompts);
        Assert.Equal("/exports/picked", vm.Settings.ExportFolder);
        Assert.Equal(AppText.ChangesNotSaved, vm.SettingsStatusText);
        Assert.Equal(0, page.Service.SaveSettingsCalls);
        Assert.True(page.Gate.CanStart);
    }

    // Issues are public, and a screenshot of this page can show the read link, a list's location or the exceptions
    [Fact]
    public void AnErrorThatSendsTheUserToGitHubAsksForNoScreenshotOfThePage()
    {
        string[] lines =
        [
            AppText.SettingsSaveFailed, AppText.ExceptionsSaveFailed, AppText.SettingsAndExceptionsSaveFailed,
            AppText.SettingsSavedExceptionsFailed, AppText.SettingsSavedFolderChangedExceptionsFailed,
            AppText.ExceptionsSavedSettingsFailed(1), AppText.FolderPickerFailed, AppText.BlobLinkSaveFailed,
            AppText.BlobLinkRemoveFailed, AppText.BlobReadLinkSaveFailed, AppText.GenericOnSettings,
        ];

        Assert.All(lines, line => Assert.Contains(
            " Please try again or open an issue on GitHub, without a screenshot of this page.", line, StringComparison.Ordinal));
    }

    [Fact]
    public async Task APickerThatFailsSaysSo()
    {
        var page = NewPage();
        page.Ui.FailFolderPicker = true;

        await page.Vm.ChooseFolderCommand.ExecuteAsync(null);

        Assert.Equal(AppText.FolderPickerFailed, page.Vm.SettingsStatusText);
        Assert.True(page.Vm.IsSettingsStatusError);
        Assert.True(page.Gate.CanStart);
    }

    [Fact]
    public async Task UseDefaultFolderSavesAnEmptyFolder()
    {
        var page = NewPage(new FakeIpInfoService { Settings = new UserSettings { ExportFolder = "/exports/saved" } });
        var vm = page.Vm;

        vm.UseDefaultFolderCommand.Execute(null);
        Assert.Equal(DefaultFolder, vm.Settings.ExportFolder);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("", page.Service.SavedSettings!.ExportFolder);
    }

    // ----- exceptions -----

    [Fact]
    public async Task SavedExceptionsAreStoredAndCounted()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Exceptions.NetworkText = "203.0.113.0/24";
        vm.AddExceptionCommand.Execute(null);
        vm.Exceptions.NetworkText = "2001:db8::/32";
        vm.AddExceptionCommand.Execute(null);
        Assert.Equal(AppText.ChangesNotSaved, vm.SettingsStatusText);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(["203.0.113.0/24", "2001:db8::/32"], page.Service.SavedExceptions!.Select(entry => entry.Network.Text));
        Assert.Equal(AppText.ExceptionsSaved(2), vm.SettingsStatusText);
        Assert.Equal("Saved 2 exceptions", vm.SettingsStatusText);
        Assert.False(vm.IsSettingsStatusError);
        Assert.False(vm.Exceptions.HasChanges);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.Empty(page.Saved);
        Assert.True(page.Gate.CanStart);
    }

    [Fact]
    public async Task CopyNetworkCopiesTheRowsNetworkAndRaisesNothingOnTheEditor()
    {
        var page = NewPage(new FakeIpInfoService { Exceptions = OneException() });
        var vm = page.Vm;
        int raised = 0;
        vm.Exceptions.PropertyChanged += (_, _) => raised++;
        ExceptionRow row = vm.Exceptions.Rows[0];

        Assert.True(vm.CopyExceptionNetworkCommand.CanExecute(row));
        await vm.CopyExceptionNetworkCommand.ExecuteAsync(row);

        Assert.Equal("192.0.2.0/24", page.Ui.ClipboardText);
        Assert.Equal(0, raised);
        Assert.Equal("", vm.Exceptions.FeedbackText);
    }

    [Fact]
    public async Task ACopyKeepsChangesNotSavedAndASavedLine()
    {
        var page = NewPage(new FakeIpInfoService { Exceptions = OneException() });
        var vm = page.Vm;
        vm.Exceptions.NetworkText = "203.0.113.0/24";
        vm.AddExceptionCommand.Execute(null);
        string added = vm.Exceptions.FeedbackText;
        Assert.Equal(AppText.ChangesNotSaved, vm.SettingsStatusText);

        await vm.CopyExceptionNetworkCommand.ExecuteAsync(vm.Exceptions.Rows[1]);
        Assert.Equal("203.0.113.0/24", page.Ui.ClipboardText);
        Assert.Equal(AppText.ChangesNotSaved, vm.SettingsStatusText);
        Assert.Equal(added, vm.Exceptions.FeedbackText);

        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(AppText.ExceptionsSaved(2), vm.SettingsStatusText);
        await vm.CopyExceptionNetworkCommand.ExecuteAsync(vm.Exceptions.Rows[0]);
        Assert.Equal("192.0.2.0/24", page.Ui.ClipboardText);
        Assert.Equal(AppText.ExceptionsSaved(2), vm.SettingsStatusText);
    }

    [Fact]
    public async Task ACopyThatFailsSaysSoAsAnErrorAndTheNextSuccessClearsOnlyThatLine()
    {
        var page = NewPage(new FakeIpInfoService { Exceptions = OneException() });
        var vm = page.Vm;
        ExceptionRow row = vm.Exceptions.Rows[0];

        page.Ui.FailClipboard = true;
        await vm.CopyExceptionNetworkCommand.ExecuteAsync(row);
        Assert.Equal(AppText.NetworkCopyFailed, vm.Exceptions.FeedbackText);
        Assert.True(vm.Exceptions.IsFeedbackError);
        Assert.True(vm.Exceptions.HasFeedback);

        page.Ui.FailClipboard = false;
        await vm.CopyExceptionNetworkCommand.ExecuteAsync(row);
        Assert.Equal("192.0.2.0/24", page.Ui.ClipboardText);
        Assert.Equal("", vm.Exceptions.FeedbackText);
        Assert.False(vm.Exceptions.IsFeedbackError);
        Assert.False(vm.Exceptions.HasFeedback);

        vm.Exceptions.NetworkText = "not a network";
        vm.AddExceptionCommand.Execute(null);
        await vm.CopyExceptionNetworkCommand.ExecuteAsync(row);
        Assert.Equal(AppText.ExceptionInvalid, vm.Exceptions.FeedbackText);
    }

    [Fact]
    public async Task CopyNetworkRunsWhileSomethingElseHoldsTheGate()
    {
        var page = NewPage(new FakeIpInfoService { Exceptions = OneException() });
        var vm = page.Vm;
        using IDisposable other = page.Gate.Hold();
        ExceptionRow row = vm.Exceptions.Rows[0];

        Assert.False(page.Gate.CanStart);
        Assert.True(vm.CopyExceptionNetworkCommand.CanExecute(row));
        await vm.CopyExceptionNetworkCommand.ExecuteAsync(row);
        Assert.Equal("192.0.2.0/24", page.Ui.ClipboardText);
    }

    [Fact]
    public void CopyNetworkIsOffAfterDisposeAndDisposeSaysSo()
    {
        var page = NewPage(new FakeIpInfoService { Exceptions = OneException() });
        var vm = page.Vm;
        ExceptionRow row = vm.Exceptions.Rows[0];
        int raised = 0;
        vm.CopyExceptionNetworkCommand.CanExecuteChanged += (_, _) => raised++;

        vm.Dispose();

        Assert.False(vm.CopyExceptionNetworkCommand.CanExecute(row));
        Assert.True(raised > 0);
    }

    [Fact]
    public void RevertGoesBackToTheSavedExceptions()
    {
        var page = NewPage(new FakeIpInfoService { Exceptions = OneException() });
        var vm = page.Vm;
        vm.Exceptions.Remove(vm.Exceptions.Rows[0]);
        Assert.True(vm.RevertCommand.CanExecute(null));

        vm.RevertCommand.Execute(null);

        Assert.Equal("192.0.2.0/24", Assert.Single(vm.Exceptions.Rows).NetworkText);
        Assert.False(vm.Exceptions.HasChanges);
        Assert.Equal("", vm.SettingsStatusText);
        Assert.Equal(0, page.Service.SaveExceptionsCalls);
    }

    [Fact]
    public async Task AFailedExceptionsSaveShowsItsLine()
    {
        var page = NewPage(new FakeIpInfoService { SaveExceptionsResult = ExceptionsSaveOutcome.Failed });
        var vm = page.Vm;
        vm.Exceptions.NetworkText = "203.0.113.0/24";
        vm.AddExceptionCommand.Execute(null);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(AppText.ExceptionsSaveFailed, vm.SettingsStatusText);
        Assert.True(vm.IsSettingsStatusError);
        Assert.True(vm.HasSettingsStatus);
        Assert.Single(vm.Exceptions.Rows);
        Assert.True(vm.Exceptions.HasChanges);
    }

    [Fact]
    public async Task SaveAddsANetworkStillInTheBox()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Exceptions.NetworkText = "203.0.113.0/24";
        vm.Exceptions.NoteText = "Typed, not added";
        Assert.True(vm.SaveCommand.CanExecute(null));

        await vm.SaveCommand.ExecuteAsync(null);

        ExceptionEntry saved = Assert.Single(page.Service.SavedExceptions!);
        Assert.Equal("203.0.113.0/24", saved.Network.Text);
        Assert.Equal("Typed, not added", saved.Note);
    }

    [Fact]
    public async Task SaveWithTextThatIsNotANetworkSavesNothing()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Exceptions.NetworkText = "not a network";

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(0, page.Service.SaveExceptionsCalls);
        Assert.Equal(AppText.ExceptionInvalid, vm.Exceptions.FeedbackText);
        Assert.Equal("not a network", vm.Exceptions.NetworkText);
    }

    [Fact]
    public async Task ASecondSaveWaitsWhileOneRuns()
    {
        var service = new FakeIpInfoService { SaveExceptionsPending = new TaskCompletionSource() };
        var page = NewPage(service);
        var vm = page.Vm;
        vm.Exceptions.NetworkText = "203.0.113.0/24";
        vm.AddExceptionCommand.Execute(null);
        vm.Settings.AbuseIpDbKeepDays = 3;

        Task first = vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.IsWorking);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.AddExceptionCommand.CanExecute(null));
        Assert.False(vm.RevertCommand.CanExecute(null));
        Assert.False(page.Gate.CanStart);

        service.SaveExceptionsPending!.SetResult();
        await first;

        Assert.Equal(1, service.SaveExceptionsCalls);
        Assert.Equal(1, service.SaveSettingsCalls);
        Assert.False(vm.IsWorking);
        Assert.True(page.Gate.CanStart);
        vm.Settings.AbuseIpDbKeepDays = 4;
        Assert.True(vm.SaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task EveryLookupCommandWaitsWhileASaveRuns()
    {
        var service = new FakeIpInfoService
        {
            Dataset = new DatasetInfo(new DateOnly(2026, 10, 8), 1234567, "abc", DateTimeOffset.UtcNow, true),
            HasToken = true,
            SaveExceptionsPending = new TaskCompletionSource(),
        };
        service.StartupResult = new StartupResult(StartupFailure.None, service.Dataset, true);
        var ui = new FakeUi();
        var gate = new WorkGate();
        using var main = new MainViewModel(service, ui, DefaultFolder, abuse: null, gate: gate);
        await main.InitializeAsync();
        if (main.PendingCheck is { } check)
        {
            await check;
        }

        main.SearchText = "AS15169";
        using var vm = new SettingsPageViewModel(service, ui, DefaultFolder, gate, main.ResetTokenAsync);
        Assert.True(main.SearchCommand.CanExecute(null));
        vm.Exceptions.NetworkText = "203.0.113.0/24";

        Task save = vm.SaveCommand.ExecuteAsync(null);
        Assert.False(main.SearchCommand.CanExecute(null));
        Assert.False(main.UpdateDatasetCommand.CanExecute(null));
        Assert.False(main.ExportCommand.CanExecute(null));
        Assert.Equal(TokenResetOutcome.Busy, await main.ResetTokenAsync());

        service.SaveExceptionsPending!.SetResult();
        await save;

        Assert.True(main.SearchCommand.CanExecute(null));
        Assert.True(main.UpdateDatasetCommand.CanExecute(null));
    }

    [Fact]
    public async Task TheTokenTextFollowsATokenSavedOutsideThePage()
    {
        var service = new FakeIpInfoService
        {
            Dataset = new DatasetInfo(new DateOnly(2026, 10, 8), 1234567, "abc", DateTimeOffset.UtcNow, true),
            HasToken = false,
        };
        service.StartupResult = new StartupResult(StartupFailure.None, service.Dataset, false);
        var ui = new FakeUi { ConfirmResult = true, TokenToReturn = "new-token" };
        var gate = new WorkGate();
        using var main = new MainViewModel(service, ui, DefaultFolder, abuse: null, gate: gate);
        using var vm = new SettingsPageViewModel(service, ui, DefaultFolder, gate, main.ResetTokenAsync);
        await main.InitializeAsync();
        Assert.Equal(AppText.NoTokenStatus, vm.TokenStatusText);

        // Each raise is recorded with the text it would show then; only those after the prompt opened count
        var raised = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsPageViewModel.TokenStatusText))
            {
                raised.Add(vm.TokenStatusText);
            }
        };
        ui.OnDialogOpen = raised.Clear;

        await main.ResetTokenAsync();
        if (main.PendingCheck is { } check)
        {
            await check;
        }

        Assert.Equal(1, service.SaveTokenCalls);
        Assert.Contains(AppText.TokenSavedStatus, raised);
        Assert.Equal(AppText.TokenSavedStatus, vm.TokenStatusText);
    }

    [Fact]
    public async Task TheKeyTextFollowsAKeySavedByCheckAbuseIpDbsPrompt()
    {
        var service = new FakeIpInfoService
        {
            Dataset = new DatasetInfo(new DateOnly(2026, 10, 8), 1234567, "abc", DateTimeOffset.UtcNow, true),
            HasToken = true,
        };
        service.StartupResult = new StartupResult(StartupFailure.None, service.Dataset, true);
        var address = new SearchQuery(SearchKind.IpAddress, "8.8.8.8", 0, new byte[] { 8, 8, 8, 8 });
        service.SearchFunc = (_, _) => new SearchResult(SearchOutcome.NoResults, address, [], 0);
        var ui = new FakeUi();
        ui.AbuseKeyAnswers.Enqueue(SentinelKey);
        var abuse = new FakeAbuseIpDbService();
        abuse.CheckResults.Enqueue(new AbuseCheckResult(AbuseIpDbFailure.NoKey, null, null));
        abuse.CheckResults.Enqueue(new AbuseCheckResult(AbuseIpDbFailure.ServiceError, null, null));
        var gate = new WorkGate();
        var keys = new AbuseKeyPrompt(ui, abuse, gate);
        using var main = new MainViewModel(service, ui, DefaultFolder, abuse, gate, keys);
        using var vm = new SettingsPageViewModel(service, ui, DefaultFolder, gate, main.ResetTokenAsync, abuse, keys);
        await main.InitializeAsync();
        if (main.PendingCheck is { } check)
        {
            await check;
        }

        main.SearchText = "8.8.8.8";
        await main.SearchCommand.ExecuteAsync(null);
        Assert.Equal(AppText.NoAbuseKeyStatus, vm.AbuseKeyStatusText);

        var raised = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsPageViewModel.AbuseKeyStatusText))
            {
                raised.Add(vm.AbuseKeyStatusText);
            }
        };
        ui.OnDialogOpen = raised.Clear;

        await main.CheckAbuseCommand.ExecuteAsync(null);

        Assert.Equal([SentinelKey], abuse.SavedKeys);
        Assert.Contains(AppText.AbuseKeySavedStatus, raised);
        Assert.Equal(AppText.AbuseKeySavedStatus, vm.AbuseKeyStatusText);
    }

    [Fact]
    public void AKeyPromptBuiltOnAnotherGateIsRefused()
    {
        var service = new FakeIpInfoService();
        var ui = new FakeUi();
        var abuse = new FakeAbuseIpDbService();
        var gate = new WorkGate();
        Func<Task<TokenResetOutcome>> reset = () => Task.FromResult(TokenResetOutcome.Saved);

        ArgumentException refused = Assert.Throws<ArgumentException>(() => new SettingsPageViewModel(
            service, ui, DefaultFolder, gate, reset, abuse, new AbuseKeyPrompt(ui, abuse, new WorkGate())));
        Assert.Equal("abuseKeys", refused.ParamName);

        using var vm = new SettingsPageViewModel(service, ui, DefaultFolder, gate, reset, abuse, new AbuseKeyPrompt(ui, abuse, gate));
    }

    // ----- API keys -----

    [Theory]
    [InlineData("Saved", AppText.TokenSaved)]
    [InlineData("Declined", "")]
    [InlineData("Busy", AppText.KeysBusy)]
    [InlineData("ClearFailed", AppText.TokenClearFailed)]
    [InlineData("NoNewToken", AppText.TokenRemovedNoNew)]
    [InlineData("SaveFailed", AppText.TokenSaveFailed)]
    [InlineData("DialogFailed", AppText.Generic)]
    public async Task ResetTokenShowsEachOutcomeInTheKeysLine(string outcome, string expected)
    {
        var page = NewPage(new FakeIpInfoService { HasToken = true });
        page.Resets.Enqueue(Enum.Parse<TokenResetOutcome>(outcome));
        Assert.Equal(AppText.TokenSavedStatus, page.Vm.TokenStatusText);
        page.Service.HasToken = false;
        var raised = new List<string?>();
        page.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await page.Vm.ResetTokenCommand.ExecuteAsync(null);

        Assert.Equal(1, page.ResetCalls);
        Assert.Equal(expected, page.Vm.KeysStatusText);
        Assert.Equal(expected.Length > 0, page.Vm.HasKeysStatus);
        Assert.Equal(AppText.NoTokenStatus, page.Vm.TokenStatusText);
        Assert.Contains(nameof(SettingsPageViewModel.TokenStatusText), raised);
    }

    [Fact]
    public void EveryResetOutcomeHasALine()
    {
        Assert.Equal(7, Enum.GetValues<TokenResetOutcome>().Length);
    }

    [Fact]
    public async Task SetKeyOpensTheReplacePromptAndSendsNothing()
    {
        var page = NewPage();
        page.Ui.AbuseKeyAnswers.Enqueue(SentinelKey);
        Assert.Equal(AppText.NoAbuseKeyStatus, page.Vm.AbuseKeyStatusText);

        await page.Vm.SetAbuseKeyCommand.ExecuteAsync(null);

        Assert.Equal([AbuseKeyAsk.Replace], page.Ui.AbuseKeyPrompts);
        Assert.Equal([SentinelKey], page.Abuse.SavedKeys);
        Assert.Equal(0, page.Abuse.CheckCalls);
        Assert.Equal(0, page.Abuse.DownloadCalls);
        Assert.Equal(AppText.AbuseKeySaved, page.Vm.KeysStatusText);
        Assert.Equal(AppText.AbuseKeySavedStatus, page.Vm.AbuseKeyStatusText);
        Assert.True(page.Vm.RemoveAbuseKeyCommand.CanExecute(null));
        Assert.True(page.Gate.CanStart);
    }

    [Fact]
    public async Task SetKeyShowsEachOutcome()
    {
        var page = NewPage();

        await page.Vm.SetAbuseKeyCommand.ExecuteAsync(null);
        Assert.Equal("", page.Vm.KeysStatusText);

        page.Ui.AbuseKeyAnswers.Enqueue(SentinelKey);
        page.Abuse.SaveResults.Enqueue(AbuseKeySave.NotAKey);
        await page.Vm.SetAbuseKeyCommand.ExecuteAsync(null);
        Assert.Equal(AppText.AbuseKeyNotAKey, page.Vm.KeysStatusText);

        page.Ui.AbuseKeyAnswers.Enqueue(SentinelKey);
        page.Abuse.SaveResults.Enqueue(AbuseKeySave.Failed);
        await page.Vm.SetAbuseKeyCommand.ExecuteAsync(null);
        Assert.Equal(AppText.AbuseKeySaveFailed, page.Vm.KeysStatusText);

        page.Ui.FailAbuseKeyPrompt = true;
        await page.Vm.SetAbuseKeyCommand.ExecuteAsync(null);
        Assert.Equal(AppText.Generic, page.Vm.KeysStatusText);
        Assert.False(page.Abuse.HasKey);
    }

    [Fact]
    public async Task WhileThePromptIsOpenTheKeyButtonsWait()
    {
        var page = NewPage();
        page.Abuse.HasKey = true;
        bool setWhileOpen = true;
        bool removeWhileOpen = true;
        page.Ui.OnDialogOpen = () =>
        {
            setWhileOpen = page.Vm.SetAbuseKeyCommand.CanExecute(null);
            removeWhileOpen = page.Vm.RemoveAbuseKeyCommand.CanExecute(null);
        };

        await page.Keys.AskAndSaveAsync(AbuseKeyAsk.Missing);

        Assert.False(setWhileOpen);
        Assert.False(removeWhileOpen);
        Assert.True(page.Vm.SetAbuseKeyCommand.CanExecute(null));
        Assert.True(page.Vm.RemoveAbuseKeyCommand.CanExecute(null));
    }

    [Fact]
    public async Task RemoveKeyAsksFirstAndADeclineRemovesNothing()
    {
        var page = NewPage();
        page.Abuse.HasKey = true;
        page.Ui.ConfirmResult = false;

        await page.Vm.RemoveAbuseKeyCommand.ExecuteAsync(null);

        (string title, string message, string confirm) = Assert.Single(page.Ui.Confirms);
        Assert.Equal(AppText.AbuseKeyRemoveTitle, title);
        Assert.Equal(AppText.AbuseKeyRemoveBody, message);
        Assert.Equal(AppText.AbuseKeyRemoveButton, confirm);
        Assert.Equal(0, page.Abuse.ClearKeyCalls);
        Assert.True(page.Abuse.HasKey);
        Assert.Equal("", page.Vm.KeysStatusText);

        page.Ui.ConfirmResult = true;
        await page.Vm.RemoveAbuseKeyCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Abuse.ClearKeyCalls);
        Assert.Equal(AppText.AbuseKeyRemoved, page.Vm.KeysStatusText);
        Assert.Equal(AppText.NoAbuseKeyStatus, page.Vm.AbuseKeyStatusText);
        Assert.False(page.Vm.RemoveAbuseKeyCommand.CanExecute(null));
    }

    [Fact]
    public async Task ARemoveConfirmationThatFailsToOpenShowsTheGenericLine()
    {
        var page = NewPage();
        page.Abuse.HasKey = true;
        page.Ui.OnDialogOpen = () => throw new InvalidOperationException("no dialog");

        await page.Vm.RemoveAbuseKeyCommand.ExecuteAsync(null);

        Assert.Equal(AppText.Generic, page.Vm.KeysStatusText);
        Assert.Equal(0, page.Abuse.ClearKeyCalls);
        Assert.True(page.Gate.CanStart);
    }

    [Fact]
    public async Task RemoveKeyThatFailsSaysSoAndKeepsTheButton()
    {
        var page = NewPage();
        page.Abuse.HasKey = true;
        page.Abuse.ClearKeyResults.Enqueue(false);

        await page.Vm.RemoveAbuseKeyCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Abuse.ClearKeyCalls);
        Assert.Equal(AppText.AbuseKeyRemoveFailed, page.Vm.KeysStatusText);
        Assert.Equal(AppText.AbuseKeySavedStatus, page.Vm.AbuseKeyStatusText);
        Assert.True(page.Vm.RemoveAbuseKeyCommand.CanExecute(null));
    }

    [Fact]
    public async Task RemoveKeyNeverTouchesTheListOrTheAccounting()
    {
        var page = NewPage();
        page.Abuse.HasKey = true;

        await page.Vm.RemoveAbuseKeyCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Abuse.ClearKeyCalls);
        Assert.Equal(0, page.Abuse.ClearCalls);
        Assert.Equal(0, page.Abuse.StatusCalls);
        Assert.Equal(0, page.Abuse.DownloadCalls);
        Assert.Equal(0, page.Abuse.FeedCalls);
        Assert.Equal(0, page.Abuse.EmptyCalls);
        Assert.Equal(0, page.Abuse.NetworksCalls);
        Assert.Equal(0, page.Abuse.CheckCalls);
        Assert.Empty(page.Abuse.SavedKeys);
    }

    [Fact]
    public void WithoutAbuseIpDbTheKeyButtonsAreDisabledAndTheRowSaysWhy()
    {
        var vm = NewPage(withAbuse: false).Vm;

        Assert.False(vm.CanUseAbuseKeys);
        Assert.Equal(AppText.AbuseKeysUnavailable, vm.AbuseKeyStatusText);
        Assert.False(vm.SetAbuseKeyCommand.CanExecute(null));
        Assert.False(vm.RemoveAbuseKeyCommand.CanExecute(null));
        Assert.True(vm.ResetTokenCommand.CanExecute(null));
    }

    [Fact]
    public async Task NoPropertyHoldsATypedKey()
    {
        var page = NewPage();
        page.Ui.AbuseKeyAnswers.Enqueue(SentinelKey);

        await page.Vm.SetAbuseKeyCommand.ExecuteAsync(null);
        Assert.Equal([SentinelKey], page.Abuse.SavedKeys);

        foreach (object instance in new object[] { page.Vm, page.Keys })
        {
            foreach (PropertyInfo property in instance.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.PropertyType == typeof(string) && property.GetIndexParameters().Length == 0)
                {
                    string? text = (string?)property.GetValue(instance);
                    Assert.True(text is null || !text.Contains(SentinelKey, StringComparison.Ordinal),
                        $"{instance.GetType().Name}.{property.Name} holds the typed key.");
                }
            }

            foreach (FieldInfo field in instance.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (field.FieldType == typeof(string))
                {
                    string? text = (string?)field.GetValue(instance);
                    Assert.True(text is null || !text.Contains(SentinelKey, StringComparison.Ordinal),
                        $"{instance.GetType().Name}.{field.Name} holds the typed key.");
                }
            }
        }
    }

    // ----- life cycle -----

    [Fact]
    public async Task ReloadTakesTheServicesValuesAndClearsTheLines()
    {
        var page = NewPage(new FakeIpInfoService { SaveSettingsResult = false, SaveExceptionsResult = ExceptionsSaveOutcome.Failed });
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 9;
        vm.Exceptions.NetworkText = "203.0.113.0/24";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(AppText.SettingsAndExceptionsSaveFailed, vm.SettingsStatusText);
        page.Resets.Enqueue(TokenResetOutcome.ClearFailed);
        await vm.ResetTokenCommand.ExecuteAsync(null);
        Assert.True(vm.HasSettingsStatus && vm.HasKeysStatus);

        page.Service.Settings = new UserSettings { AbuseIpDbKeepDays = 120, IPv6Enabled = false };
        page.Service.Exceptions = OneException();
        page.Service.HasToken = true;
        page.Abuse.HasKey = true;
        vm.Reload();

        Assert.Equal(120m, vm.Settings.AbuseIpDbKeepDays);
        Assert.False(vm.Settings.IPv6Enabled);
        Assert.Equal("192.0.2.0/24", Assert.Single(vm.Exceptions.Rows).NetworkText);
        Assert.Equal("", vm.SettingsStatusText);
        Assert.Equal("", vm.KeysStatusText);
        Assert.False(vm.HasSettingsStatus || vm.HasKeysStatus);
        Assert.Equal(AppText.TokenSavedStatus, vm.TokenStatusText);
        Assert.Equal(AppText.AbuseKeySavedStatus, vm.AbuseKeyStatusText);
        Assert.True(vm.RemoveAbuseKeyCommand.CanExecute(null));
    }

    [Fact]
    public void NothingRunsBeforeTheStart()
    {
        var vm = NewPage(started: false).Vm;
        vm.Settings.AbuseIpDbKeepDays = 3;

        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.ChooseFolderCommand.CanExecute(null));
        Assert.False(vm.ResetTokenCommand.CanExecute(null));
        Assert.False(vm.SetAbuseKeyCommand.CanExecute(null));
    }

    // Before start-up the page shows the defaults and start-up replaces them, so nothing can be edited until it starts
    [Fact]
    public void NothingCanBeEditedBeforeTheStart()
    {
        var page = NewPage(started: false);
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 3;
        vm.Exceptions.NetworkText = "192.0.2.0/24";

        Assert.False(vm.CanEditInputs);
        Assert.False(vm.AddExceptionCommand.CanExecute(null));
        Assert.False(vm.UseDefaultFolderCommand.CanExecute(null));
        Assert.False(vm.RevertCommand.CanExecute(null));
        Assert.False(vm.RevertCommand.CanExecute(null));

        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        page.Gate.SetStarted(true);

        Assert.Contains(nameof(SettingsPageViewModel.CanEditInputs), raised);
        Assert.True(vm.CanEditInputs);
        Assert.True(vm.AddExceptionCommand.CanExecute(null));
        Assert.True(vm.RevertCommand.CanExecute(null));
    }

    // Started while a hold is out: CanStart doesn't flip, but the inputs still turn on
    [Fact]
    public void StartingWhileHeldStillTurnsTheInputsOn()
    {
        var page = NewPage(started: false);
        IDisposable hold = page.Gate.Hold();
        page.Gate.SetStarted(true);

        Assert.True(page.Vm.CanEditInputs);
        Assert.True(page.Vm.AddExceptionCommand.CanExecute(null));
        hold.Dispose();
    }

    [Fact]
    public void CanEditInputsFollowsIsWorking()
    {
        var service = new FakeIpInfoService { SaveExceptionsPending = new TaskCompletionSource() };
        var vm = NewPage(service).Vm;
        vm.Exceptions.NetworkText = "192.0.2.0/24";
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Task save = vm.SaveCommand.ExecuteAsync(null);
        Assert.False(vm.CanEditInputs);
        Assert.Contains(nameof(SettingsPageViewModel.CanEditInputs), raised);

        service.SaveExceptionsPending.SetResult();
        Assert.True(save.IsCompleted);
        Assert.True(vm.CanEditInputs);
    }

    // Either section's unsaved edits count, and the property is raised as they come and go
    [Fact]
    public async Task HasUnsavedChangesCoversBothSectionsAndIsRaised()
    {
        var page = NewPage();
        var vm = page.Vm;
        var raised = 0;
        vm.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(SettingsPageViewModel.HasUnsavedChanges) ? 1 : 0;
        Assert.False(vm.HasUnsavedChanges);

        vm.Settings.AbuseIpDbKeepDays = 3;
        Assert.True(vm.HasUnsavedChanges);
        Assert.True(raised > 0);
        vm.RevertCommand.Execute(null);
        Assert.False(vm.HasUnsavedChanges);

        // An exception added but not saved counts on its own
        vm.Exceptions.NetworkText = "192.0.2.0/24";
        vm.AddExceptionCommand.Execute(null);
        Assert.False(vm.Settings.HasChanges);
        Assert.True(vm.HasUnsavedChanges);
        raised = 0;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(vm.HasUnsavedChanges);
        Assert.True(raised > 0);

        vm.Settings.AbuseIpDbKeepDays = 4;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task ConfirmDiscardAsksOnlyWhenSomethingIsUnsaved()
    {
        var page = NewPage();
        var vm = page.Vm;
        Assert.True(await vm.ConfirmDiscardAsync());
        Assert.Empty(page.Ui.Confirms);

        vm.Exceptions.NetworkText = "192.0.2.0/24";
        vm.AddExceptionCommand.Execute(null);
        page.Ui.ConfirmResult = false;
        Assert.False(await vm.ConfirmDiscardAsync());
        Assert.Equal((AppText.CloseUnsavedTitle, AppText.CloseUnsavedBody, AppText.CloseUnsavedButton), Assert.Single(page.Ui.Confirms));
        Assert.True(vm.HasUnsavedChanges);

        page.Ui.ConfirmResult = true;
        Assert.True(await vm.ConfirmDiscardAsync());
    }

    [Fact]
    public async Task AConfirmationThatFailsKeepsTheEdits()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 3;
        page.Ui.ConfirmException = new InvalidOperationException("dialog failed");

        Assert.False(await vm.ConfirmDiscardAsync());
        Assert.True(vm.HasUnsavedChanges);
    }

    // A network typed but not added is unsaved work: Save would add it, so leaving or closing must not drop it quietly
    [Fact]
    public async Task ANetworkTypedButNotAddedIsUnsavedAndRevertClearsIt()
    {
        var page = NewPage();
        var vm = page.Vm;
        var raised = 0;
        vm.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(SettingsPageViewModel.HasUnsavedChanges) ? 1 : 0;

        vm.Exceptions.NetworkText = "203.0.113.0/24";

        Assert.Empty(vm.Exceptions.Rows);
        Assert.False(vm.Exceptions.HasChanges);
        Assert.True(vm.HasUnsavedChanges);
        Assert.True(raised > 0);
        Assert.Equal(AppText.ChangesNotSaved, vm.SettingsStatusText);
        Assert.True(vm.SaveCommand.CanExecute(null));
        Assert.True(vm.RevertCommand.CanExecute(null));
        page.Ui.ConfirmResult = false;
        Assert.False(await vm.ConfirmDiscardAsync());
        Assert.Equal(AppText.CloseUnsavedTitle, Assert.Single(page.Ui.Confirms).Title);

        vm.RevertCommand.Execute(null);

        Assert.Equal("", vm.Exceptions.NetworkText);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal("", vm.SettingsStatusText);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.RevertCommand.CanExecute(null));
        Assert.Equal(0, page.Service.SaveExceptionsCalls);
    }

    // Save adds nothing for a note typed with no network, so the note alone isn't unsaved work
    [Fact]
    public async Task ANoteTypedAloneIsNotUnsaved()
    {
        var page = NewPage();
        var vm = page.Vm;

        vm.Exceptions.NoteText = "Head office";
        vm.Exceptions.NetworkText = "   ";

        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal("", vm.SettingsStatusText);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.RevertCommand.CanExecute(null));
        Assert.True(await vm.ConfirmDiscardAsync());
        Assert.Empty(page.Ui.Confirms);
    }

    // Text that isn't a network is still typed work: it counts as unsaved, and Save refuses it with the reason
    [Fact]
    public async Task TextThatIsNotANetworkIsUnsavedAndSaveRefusesIt()
    {
        var page = NewPage();
        var vm = page.Vm;

        vm.Exceptions.NetworkText = "not a network";

        Assert.True(vm.HasUnsavedChanges);
        Assert.Equal(AppText.ChangesNotSaved, vm.SettingsStatusText);
        Assert.True(vm.SaveCommand.CanExecute(null));
        Assert.True(vm.RevertCommand.CanExecute(null));
        page.Ui.ConfirmResult = false;
        Assert.False(await vm.ConfirmDiscardAsync());
        Assert.Single(page.Ui.Confirms);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(0, page.Service.SaveExceptionsCalls);
        Assert.Equal(AppText.ExceptionInvalid, vm.Exceptions.FeedbackText);
        Assert.True(vm.Exceptions.IsFeedbackError);
        Assert.Equal("not a network", vm.Exceptions.NetworkText);
        Assert.True(vm.HasUnsavedChanges);
    }

    // The discard question holds the gate like every other confirmation, so the menu's Reset API token can't start
    // behind it; the hold is gone once it is answered, either way
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDiscardQuestionHoldsTheGateWhileItIsOpen(bool answer)
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 3;
        bool? canResetWhileOpen = null;
        bool? canStartWhileOpen = null;
        page.Ui.ConfirmResult = answer;
        page.Ui.OnDialogOpen = () =>
        {
            canResetWhileOpen = vm.ResetTokenCommand.CanExecute(null);
            canStartWhileOpen = page.Gate.CanStart;
        };
        Assert.True(vm.ResetTokenCommand.CanExecute(null));

        Assert.Equal(answer, await vm.ConfirmDiscardAsync());

        Assert.False(canResetWhileOpen);
        Assert.False(canStartWhileOpen);
        Assert.True(page.Gate.CanStart);
        Assert.True(vm.ResetTokenCommand.CanExecute(null));
    }

    // A confirmation that fails to open releases the hold too
    [Fact]
    public async Task ADiscardQuestionThatFailsReleasesTheGate()
    {
        var page = NewPage();
        page.Vm.Settings.AbuseIpDbKeepDays = 3;
        page.Ui.ConfirmException = new InvalidOperationException("dialog failed");

        Assert.False(await page.Vm.ConfirmDiscardAsync());

        Assert.True(page.Gate.CanStart);
    }

    [Fact]
    public void IsStartedFollowsTheGateAndIsRaised()
    {
        var page = NewPage(started: false);
        var vm = page.Vm;
        Assert.False(vm.IsStarted);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        page.Gate.SetStarted(true);

        Assert.True(vm.IsStarted);
        Assert.Contains(nameof(SettingsPageViewModel.IsStarted), raised);
    }

    [Fact]
    public void DisposeDisablesEveryCommand()
    {
        var page = NewPage();
        var vm = page.Vm;
        page.Abuse.HasKey = true;
        vm.Settings.AbuseIpDbKeepDays = 3;
        vm.Exceptions.NetworkText = "203.0.113.0/24";
        Assert.True(vm.SaveCommand.CanExecute(null));

        vm.Dispose();

        foreach (System.Windows.Input.ICommand command in new System.Windows.Input.ICommand[]
                 {
                     vm.SaveCommand, vm.RevertCommand, vm.ChooseFolderCommand, vm.UseDefaultFolderCommand,
                     vm.AddExceptionCommand, vm.ResetTokenCommand,
                     vm.SetAbuseKeyCommand, vm.RemoveAbuseKeyCommand,
                 })
        {
            Assert.False(command.CanExecute(null));
        }

        // Unsubscribed: a later edit or gate change raises nothing on the page
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.Settings.AbuseIpDbKeepDays = 4;
        page.Gate.SetBusy(true);
        Assert.Empty(raised);
        vm.Dispose();
    }

    // ----- the location note -----

    private static readonly DateTimeOffset NoteNow = new(2026, 10, 23, 8, 0, 0, TimeSpan.Zero);

    private static string SasExpiring(DateTimeOffset expiry) =>
        "https://acct.blob.core.windows.net/feeds?sv=2026-01-01&sr=c&sp=rl&se="
        + expiry.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)
        + "&sig=SAMPLEONLY%2Bnot%3Dreal";

    // A save's hold release flips the gate, and every flip refreshes the note, so a refresh must not count as an edit
    [Fact]
    public async Task ANoteRefreshAfterASaveKeepsTheSavedLine()
    {
        var time = new FakeTimeProvider(NoteNow);
        var page = NewPage(time: time);
        var vm = page.Vm;
        vm.Settings.WriteModSecurityLists = true;
        vm.Settings.ModSecurityLocation = SasExpiring(NoteNow.AddDays(15));
        Assert.False(vm.Settings.LocationNote.IsCaution);

        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(AppText.SettingsSaved, vm.SettingsStatusText);

        vm.RefreshKeyTexts();
        Assert.Equal(AppText.SettingsSaved, vm.SettingsStatusText);

        time.Advance(TimeSpan.FromDays(2));
        vm.RefreshKeyTexts();

        Assert.True(vm.Settings.LocationNote.IsCaution);
        Assert.Equal(AppText.SettingsSaved, vm.SettingsStatusText);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task AGateFlipAfterASaveKeepsTheSavedLine()
    {
        var time = new FakeTimeProvider(NoteNow);
        var page = NewPage(time: time);
        var vm = page.Vm;
        vm.Settings.WriteModSecurityLists = true;
        vm.Settings.ModSecurityLocation = SasExpiring(NoteNow.AddDays(15));
        await vm.SaveCommand.ExecuteAsync(null);

        time.Advance(TimeSpan.FromDays(2));
        page.Gate.SetStarted(false);
        page.Gate.SetStarted(true);

        Assert.True(vm.Settings.LocationNote.IsCaution);
        Assert.Equal(AppText.SettingsSaved, vm.SettingsStatusText);
    }

    [Fact]
    public async Task AGateFlipAfterASaveThatMovedTheFolderKeepsItsLine()
    {
        var time = new FakeTimeProvider(NoteNow);
        var page = NewPage(time: time);
        var vm = page.Vm;
        vm.Settings.ExportFolder = "/exports/chosen";
        vm.Settings.WriteModSecurityLists = true;
        vm.Settings.ModSecurityLocation = SasExpiring(NoteNow.AddDays(15));
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(AppText.SettingsSavedFolderChanged, vm.SettingsStatusText);

        time.Advance(TimeSpan.FromDays(2));
        page.Gate.SetStarted(false);
        page.Gate.SetStarted(true);

        Assert.True(vm.Settings.LocationNote.IsCaution);
        Assert.Equal(AppText.SettingsSavedFolderChanged, vm.SettingsStatusText);
    }

    [Fact]
    public void ThePagePassesItsClockToTheForm()
    {
        var time = new FakeTimeProvider(NoteNow);
        var page = NewPage(time: time);
        page.Vm.Settings.WriteModSecurityLists = true;
        page.Vm.Settings.ModSecurityLocation = SasExpiring(NoteNow.AddDays(1));
        Assert.True(page.Vm.Settings.LocationNote.IsCaution);

        time.Advance(TimeSpan.FromDays(2));
        page.Vm.RefreshKeyTexts();

        Assert.True(page.Vm.Settings.LocationNote.IsError);
        Assert.False(page.Vm.Settings.LocationNote.IsCaution);
    }

    // ----- Blob Storage -----

    // Made up, not a link: only the publisher's save may receive it, and no assertion message names it
    private const string SentinelLink = "blob-upload-sentinel-0123456789";

    private static readonly DateTimeOffset BlobNow = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static string ReadLink(string expiry) =>
        "https://pmfacct.blob.core.windows.net/feeds?sv=2026-04-06&sr=c&sp=r&se=" + expiry + "&sig=abc%2Fdef%3D";

    private static BlobTestResult TestOf(BlobTestState state, bool canRead = false) =>
        new(state, BlobUploadFailure.Offline, null, false, false, canRead, BlobLinkProblem.None);

    private static void AssertBar(SettingsPageViewModel vm, string title, string detail, BlobResultTone tone)
    {
        Assert.Equal(title, vm.BlobResultTitle);
        Assert.Equal(detail, vm.BlobResultDetail);
        Assert.Equal((tone == BlobResultTone.Success, tone == BlobResultTone.Warning, tone == BlobResultTone.Error),
            (vm.IsBlobResultSuccess, vm.IsBlobResultWarning, vm.IsBlobResultError));
    }

    private static void AssertBar(SettingsPageViewModel vm, BlobResultLine expected) =>
        AssertBar(vm, expected.Title, expected.Detail, expected.Tone);

    private static void AssertTesting(SettingsPageViewModel vm, bool testing)
    {
        Assert.Equal(testing, vm.IsTesting);
        Assert.Equal(testing ? "Testing\u2026" : "Test", vm.TestButtonText);
        if (testing)
        {
            AssertBar(vm, "Testing the container\u2026", "", BlobResultTone.Info);
        }
    }

    public static TheoryData<string, string, string, BlobResultTone> LastingStates() => new()
    {
        { "no publisher", "Blob Storage unavailable", AppText.BlobUnavailable + ".", BlobResultTone.Error },
        { "no link", "No upload link", "Set an upload link to upload the feeds you write.", BlobResultTone.Info },
        { "null", "Not tested", "Nothing is uploaded until Test finds the container private.", BlobResultTone.Warning },
        { "untested", "Not tested", "Nothing is uploaded until Test finds the container private.", BlobResultTone.Warning },
        { "private at", "Container private", "Found private on 2026-12-31 at 23:05 UTC.", BlobResultTone.Success },
        { "private", "Container private", "Found private by the last test.", BlobResultTone.Success },
        { "newer", "Upload record from a newer version",
            "A newer version of PoorMansFeed keeps the upload record, so this version uploads nothing.", BlobResultTone.Warning },
        { "public", "Container public", "Nothing is uploaded until it's private and tested again.", BlobResultTone.Error },
    };

    [Theory]
    [MemberData(nameof(LastingStates))]
    public void WithNoResultTheBarShowsTheStateThatLasts(string state, string title, string detail, BlobResultTone tone)
    {
        var page = NewPage(withBlob: state != "no publisher");
        page.Blob.HasUploadLink = state != "no link";
        page.Blob.CurrentStatus = state switch
        {
            "untested" => new BlobContainerStatus(BlobAccessState.Untested, null),
            // Two hours west of UTC, so the line shows the time in UTC
            "private at" => new BlobContainerStatus(BlobAccessState.Private,
                new DateTimeOffset(2026, 12, 31, 21, 5, 0, TimeSpan.FromHours(-2))),
            "private" => new BlobContainerStatus(BlobAccessState.Private, null),
            "newer" => new BlobContainerStatus(BlobAccessState.RecordNewer, null),
            "public" => new BlobContainerStatus(BlobAccessState.Public, BlobNow),
            _ => null,
        };

        page.Vm.RefreshKeyTexts();

        AssertBar(page.Vm, title, detail, tone);
        AssertTesting(page.Vm, testing: false);
    }

    [Fact]
    public async Task SetLinkSavesTestsAtOnceAndTheLineSaysBoth()
    {
        var page = NewPage();
        page.Ui.BlobLinkAnswers.Enqueue(SentinelLink);
        page.Blob.SaveResult = new BlobLinkSaveResult(BlobLinkSave.Saved, BlobLinkProblem.None, BlobNow.AddDays(90), false);
        Assert.Equal(AppText.NoBlobLinkStatus, page.Vm.BlobLinkStatusText);
        Assert.False(page.Vm.RemoveBlobLinkCommand.CanExecute(null));
        Assert.False(page.Vm.TestBlobLinkCommand.CanExecute(null));

        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);

        Assert.Equal((1, 1, 1), (page.Ui.BlobLinkPrompts, page.Blob.SaveCalls, page.Blob.TestCalls));
        AssertBar(page.Vm, "Upload link saved", "It expires on 2027-04-01. The container is private. Feeds are uploaded to it.", BlobResultTone.Success);
        AssertTesting(page.Vm, testing: false);
        Assert.Equal(AppText.BlobLinkSavedStatus, page.Vm.BlobLinkStatusText);
        Assert.True(page.Vm.RemoveBlobLinkCommand.CanExecute(null));
        Assert.True(page.Vm.TestBlobLinkCommand.CanExecute(null));
        Assert.True(page.Blob.LastTestToken.CanBeCanceled);
        Assert.False(page.Vm.IsWorking);
        Assert.True(page.Gate.CanStart);
    }

    [Theory]
    [InlineData("public", BlobResultTone.Error)]
    [InlineData("unknown", BlobResultTone.Warning)]
    [InlineData("reads", BlobResultTone.Warning)]
    [InlineData("threw", BlobResultTone.Warning)]
    [InlineData("policy", BlobResultTone.Success)]
    [InlineData("failed", BlobResultTone.Error)]
    [InlineData("busy", BlobResultTone.Warning)]
    public async Task SetLinkTakesTheTonesOfWhatTheTestFound(string found, BlobResultTone tone)
    {
        var page = NewPage();
        page.Ui.BlobLinkAnswers.Enqueue(SentinelLink);
        switch (found)
        {
            case "public": page.Blob.TestResult = TestOf(BlobTestState.Public); break;
            case "unknown": page.Blob.TestResult = TestOf(BlobTestState.Unknown); break;
            case "reads": page.Blob.TestResult = TestOf(BlobTestState.Private, canRead: true); break;
            case "failed": page.Blob.TestResult = TestOf(BlobTestState.Failed); break;
            case "busy": page.Blob.TestResult = TestOf(BlobTestState.Busy); break;
            case "policy": page.Blob.SaveResult = new BlobLinkSaveResult(BlobLinkSave.Saved, BlobLinkProblem.None, null, true); break;
            default: page.Blob.ThrowOnTest = new InvalidOperationException("test"); break;
        }

        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);

        string detail = found switch
        {
            "public" => "The container can be read without a link: nothing is uploaded until it's private and tested again.",
            "failed" => "The container couldn't be tested. Blob Storage couldn't be reached.",
            "busy" => "The container wasn't tested: Blob Storage work is under way. Please try again.",
            "unknown" => "Whether the container is private couldn't be checked, so nothing is uploaded yet. Please test again.",
            "reads" => "The container is private. Feeds are uploaded to it. The upload link can also read; one that can't "
                + "read is safer.",
            "policy" => "Its access policy sets the expiry. The container is private. Feeds are uploaded to it.",
            _ => "The container couldn't be tested: press Test to try again.",
        };
        AssertBar(page.Vm, "Upload link saved", detail, tone);
        AssertBar(page.Vm, AppText.BlobLinkSavedResult(page.Blob.SaveResult, found == "threw" ? null : page.Blob.TestResult));
        AssertTesting(page.Vm, testing: false);
    }

    [Theory]
    [InlineData(BlobLinkSave.NotALink)]
    [InlineData(BlobLinkSave.Busy)]
    [InlineData(BlobLinkSave.Failed)]
    public async Task SetLinkThatDidntSaveSaysWhyAndTestsNothing(BlobLinkSave outcome)
    {
        var page = NewPage();
        page.Ui.BlobLinkAnswers.Enqueue(SentinelLink);
        page.Blob.SaveResult = new BlobLinkSaveResult(outcome, BlobLinkProblem.CannotUpload, null, false);

        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);

        (string detail, BlobResultTone tone) = outcome switch
        {
            BlobLinkSave.NotALink => (AppText.BlobLinkNotALink(BlobLinkProblem.CannotUpload), BlobResultTone.Error),
            BlobLinkSave.Busy => ("Wait until the current Blob Storage work ends, then try again.", BlobResultTone.Warning),
            _ => (AppText.BlobLinkSaveFailed, BlobResultTone.Error),
        };
        AssertBar(page.Vm, "Upload link not saved", detail, tone);
        Assert.Equal(0, page.Blob.TestCalls);
        Assert.Equal(AppText.NoBlobLinkStatus, page.Vm.BlobLinkStatusText);
        AssertTesting(page.Vm, testing: false);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("feeds", false)]
    public async Task SetLinkThatDidntSaveOverASavedLinkSaysWhetherUploadsWaitForATest(string? current, bool waits)
    {
        var page = NewPage();
        page.Ui.BlobLinkAnswers.Enqueue(SentinelLink);
        page.Blob.HasUploadLink = true;
        page.Blob.CurrentContainer = current;
        page.Blob.SaveResult = new BlobLinkSaveResult(BlobLinkSave.Failed, BlobLinkProblem.None, null, false);

        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);

        AssertBar(page.Vm, "Upload link not saved", waits ? AppText.BlobLinkSaveFailedUntested : AppText.BlobLinkSaveFailed,
            BlobResultTone.Error);
        Assert.Equal(0, page.Blob.TestCalls);
    }

    [Fact]
    public async Task SetLinkCancelledOrFailingToOpenSaysSoOrNothing()
    {
        var page = NewPage();
        page.Ui.FailBlobLinkPrompt = true;
        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);
        AssertBar(page.Vm, "Upload link not saved", AppText.GenericOnSettings, BlobResultTone.Error);
        Assert.Equal(0, page.Blob.SaveCalls);

        // A cancel drops the last result, so the bar shows the state that lasts
        page.Ui.FailBlobLinkPrompt = false;
        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);
        AssertBar(page.Vm, "No upload link", "Set an upload link to upload the feeds you write.", BlobResultTone.Info);
    }

    [Fact]
    public async Task WhileTheLinkPromptIsOpenTheBlobAndKeyButtonsWait()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Ui.BlobLinkAnswers.Enqueue(SentinelLink);
        var seen = new List<bool>();
        page.Ui.OnDialogOpen = () => seen.AddRange([page.Vm.SetBlobLinkCommand.CanExecute(null),
            page.Vm.RemoveBlobLinkCommand.CanExecute(null), page.Vm.TestBlobLinkCommand.CanExecute(null),
            page.Vm.SetAbuseKeyCommand.CanExecute(null), page.Vm.SaveCommand.CanExecute(null)]);

        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);

        Assert.Equal([false, false, false, false, false], seen);
        Assert.True(page.Vm.TestBlobLinkCommand.CanExecute(null));
    }

    [Fact]
    public void ALinkPromptBuiltOnAnotherGateIsRefused()
    {
        var gate = new WorkGate();
        var other = new WorkGate();
        var ui = new FakeUi();
        var blob = new FakeBlobPublisher();
        Assert.Throws<ArgumentException>(() => new SettingsPageViewModel(new FakeIpInfoService(), ui, DefaultFolder, gate,
            () => Task.FromResult(TokenResetOutcome.Saved), blob: blob, blobLinks: new BlobLinkPrompt(ui, blob, other)));
    }

    [Fact]
    public async Task RemoveLinkAsksFirstAndADeclineRemovesNothing()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Ui.ConfirmResult = false;

        await page.Vm.RemoveBlobLinkCommand.ExecuteAsync(null);

        var confirm = Assert.Single(page.Ui.Confirms);
        Assert.Equal((AppText.BlobLinkRemoveTitle, AppText.BlobLinkRemoveBody, AppText.BlobLinkRemoveButton), confirm);
        Assert.Equal("Remove upload link?", confirm.Title);
        Assert.Equal("Remove link", confirm.ConfirmText);
        Assert.Equal(0, page.Blob.RemoveCalls);
        Assert.Equal(AppText.BlobLinkSavedStatus, page.Vm.BlobLinkStatusText);
        Assert.True(page.Gate.CanStart);
    }

    [Theory]
    [InlineData(BlobLinkRemove.Removed)]
    [InlineData(BlobLinkRemove.Busy)]
    [InlineData(BlobLinkRemove.Failed)]
    public async Task RemoveLinkShowsEachOutcomeAndTheStatusFollowsTheLinkFile(BlobLinkRemove outcome)
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.RemoveResult = outcome;

        await page.Vm.RemoveBlobLinkCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Blob.RemoveCalls);
        switch (outcome)
        {
            case BlobLinkRemove.Removed:
                AssertBar(page.Vm, "Upload link removed", "Set an upload link to upload the feeds you write.", BlobResultTone.Info);
                break;
            case BlobLinkRemove.Busy:
                AssertBar(page.Vm, "Upload link not removed", "Wait until the current Blob Storage work ends, then try again.",
                    BlobResultTone.Warning);
                break;
            default:
                AssertBar(page.Vm, "Upload link not removed", AppText.BlobLinkRemoveFailed, BlobResultTone.Error);
                break;
        }

        Assert.Equal(outcome == BlobLinkRemove.Removed ? AppText.NoBlobLinkStatus : AppText.BlobLinkSavedStatus,
            page.Vm.BlobLinkStatusText);
        Assert.Equal(outcome != BlobLinkRemove.Removed, page.Vm.TestBlobLinkCommand.CanExecute(null));
    }

    [Fact]
    public async Task RemoveLinkWhoseConfirmationFailsSaysSo()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Ui.ConfirmException = new InvalidOperationException("dialog");

        await page.Vm.RemoveBlobLinkCommand.ExecuteAsync(null);

        Assert.Equal(0, page.Blob.RemoveCalls);
        AssertBar(page.Vm, "Upload link not removed", AppText.GenericOnSettings, BlobResultTone.Error);
    }

    [Fact]
    public async Task TestHoldsTheGateAndShowsItsResultWithItsTone()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.TestResult = TestOf(BlobTestState.Failed);
        page.Blob.TestGate = new TaskCompletionSource();
        var testGate = page.Blob.TestGate;

        Task run = page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        Assert.False(run.IsCompleted);
        Assert.True(page.Vm.IsWorking);
        Assert.False(page.Gate.CanStart);
        AssertTesting(page.Vm, testing: true);
        Assert.False(page.Vm.SetBlobLinkCommand.CanExecute(null));

        testGate.SetResult();
        await run;

        AssertBar(page.Vm, "Test failed", "Blob Storage couldn't be reached.", BlobResultTone.Error);
        AssertTesting(page.Vm, testing: false);
        Assert.False(page.Vm.IsWorking);
        Assert.True(page.Gate.CanStart);

        // A second Test shows Testing again before its own result
        page.Blob.TestResult = TestOf(BlobTestState.Private);
        page.Blob.TestGate = new TaskCompletionSource();
        testGate = page.Blob.TestGate;
        run = page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        AssertTesting(page.Vm, testing: true);
        testGate.SetResult();
        await run;
        AssertBar(page.Vm, "Container private", "Feeds are uploaded to it.", BlobResultTone.Success);
        AssertTesting(page.Vm, testing: false);
    }

    public static TheoryData<string, string, string, BlobResultTone> TestOutcomes() => new()
    {
        { "private", "Container private", "Feeds are uploaded to it.", BlobResultTone.Success },
        { "private soon", "Container private", "Feeds are uploaded to it. The upload link can also read; one that can't read "
            + "is safer. The upload link expires on 2027-01-04.", BlobResultTone.Warning },
        { "public", "Container public",
            "The container can be read without a link: nothing is uploaded until it's private and tested again.",
            BlobResultTone.Error },
        { "unknown", "Couldn't check access",
            "Whether the container is private couldn't be checked, so nothing is uploaded yet. Please test again.",
            BlobResultTone.Warning },
        { "busy", "Test didn't run", "The container wasn't tested: Blob Storage work is under way. Please try again.",
            BlobResultTone.Warning },
        { "failed", "Test failed", "Blob Storage couldn't be reached.", BlobResultTone.Error },
        { "feeds left", "Container private", "Feeds are uploaded to it. The container's AbuseIPDB feeds couldn't all be "
            + "emptied, so they may still be read without a link.", BlobResultTone.Error },
        { "threw", "Test failed", AppText.GenericOnSettings, BlobResultTone.Error },
    };

    [Theory]
    [MemberData(nameof(TestOutcomes))]
    public async Task EachTestOutcomeHasItsTitleDetailAndTone(string found, string title, string detail, BlobResultTone tone)
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.TestResult = found switch
        {
            "private soon" => new BlobTestResult(BlobTestState.Private, BlobUploadFailure.None,
                new DateTimeOffset(2027, 1, 4, 0, 0, 0, TimeSpan.Zero), true, false, true, BlobLinkProblem.None),
            "public" => TestOf(BlobTestState.Public),
            "unknown" => TestOf(BlobTestState.Unknown),
            "busy" => TestOf(BlobTestState.Busy),
            "failed" => TestOf(BlobTestState.Failed),
            "feeds left" => TestOf(BlobTestState.Private) with { AbuseFeedsLeft = true },
            _ => TestOf(BlobTestState.Private),
        };
        if (found == "threw")
        {
            page.Blob.ThrowOnTest = new InvalidOperationException("test");
        }

        await page.Vm.TestBlobLinkCommand.ExecuteAsync(null);

        AssertBar(page.Vm, title, detail, tone);
        AssertTesting(page.Vm, testing: false);
    }

    [Fact]
    public async Task AResultSurvivesAPollThatReadsTheSameStatusAndGivesWayToOneThatDoesNot()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Private, BlobNow);

        await page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        AssertBar(page.Vm, "Container private", "Feeds are uploaded to it.", BlobResultTone.Success);

        // An equal record from another read is the same status
        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Private, BlobNow);
        page.Vm.RefreshKeyTexts();
        AssertBar(page.Vm, "Container private", "Feeds are uploaded to it.", BlobResultTone.Success);

        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Public, BlobNow.AddMinutes(5));
        var raised = new List<string?>();
        page.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        page.Vm.RefreshKeyTexts();
        AssertBar(page.Vm, "Container public", "Nothing is uploaded until it's private and tested again.", BlobResultTone.Error);
        Assert.Contains(nameof(SettingsPageViewModel.BlobResultTitle), raised);
        Assert.Contains(nameof(SettingsPageViewModel.IsBlobResultError), raised);

        // Reload drops a result too
        await page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        AssertBar(page.Vm, "Container private", "Feeds are uploaded to it.", BlobResultTone.Success);
        page.Vm.Reload();
        AssertBar(page.Vm, "Container public", "Nothing is uploaded until it's private and tested again.", BlobResultTone.Error);
    }

    [Fact]
    public async Task APageShowDropsTheLastResultsAndShowsTheStateThatLasts()
    {
        var page = ReadLinkPage();
        page.Ui.BlobLinkAnswers.Enqueue(SentinelLink);
        page.Ui.ReadLinkAnswers.Enqueue("https://pmfacct.blob.core.windows.net/feeds");
        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);
        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);
        Assert.Equal("Upload link saved", page.Vm.BlobResultTitle);
        Assert.True(page.Vm.HasReadLinkResult);

        page.Vm.PageShown();

        AssertBar(page.Vm, AppText.BlobLastingResult(true, page.Blob.HasUploadLink, page.Blob.CurrentStatus));
        Assert.NotEqual("Upload link saved", page.Vm.BlobResultTitle);
        AssertReadLinkLine(page.Vm, "", isError: false);

        // Reload clears the read link line too
        page.Ui.ReadLinkAnswers.Enqueue("https://pmfacct.blob.core.windows.net/feeds");
        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);
        Assert.True(page.Vm.HasReadLinkResult);
        page.Vm.Reload();
        AssertReadLinkLine(page.Vm, "", isError: false);
    }

    [Fact]
    public async Task APageShowDuringATestKeepsTesting()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.TestGate = new TaskCompletionSource();
        var testGate = page.Blob.TestGate;

        Task run = page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        page.Vm.PageShown();
        AssertTesting(page.Vm, testing: true);

        testGate.SetResult();
        await run;
        Assert.Equal("Container private", page.Vm.BlobResultTitle);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("public")]
    [InlineData("caution")]
    public async Task APageShowKeepsAFailureOrACautionUntilTheStatusChanges(string found)
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Private, BlobNow);
        page.Blob.TestResult = found switch
        {
            "failed" => TestOf(BlobTestState.Failed),
            "public" => TestOf(BlobTestState.Public),
            _ => TestOf(BlobTestState.Private, canRead: true),
        };
        await page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        BlobResultLine shown = AppText.BlobTestResultLine(page.Blob.TestResult);
        Assert.NotEqual(BlobResultTone.Success, shown.Tone);
        AssertBar(page.Vm, shown);

        page.Vm.PageShown();
        AssertBar(page.Vm, shown);

        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Private, BlobNow.AddMinutes(5));
        page.Vm.RefreshKeyTexts();
        AssertBar(page.Vm, AppText.BlobLastingResult(true, true, page.Blob.CurrentStatus));
    }

    [Fact]
    public async Task APageShowDropsAPlainTestSuccessToTheStateThatLasts()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Public, BlobNow);
        page.Blob.TestResult = TestOf(BlobTestState.Private);
        await page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        AssertBar(page.Vm, "Container private", "Feeds are uploaded to it.", BlobResultTone.Success);

        page.Vm.PageShown();

        AssertBar(page.Vm, AppText.BlobLastingResult(true, true, page.Blob.CurrentStatus));
    }

    [Fact]
    public async Task APageShowKeepsATestThatThrew()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Private, BlobNow);
        page.Blob.ThrowOnTest = new InvalidOperationException("test");
        await page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        AssertBar(page.Vm, AppText.BlobTestFailedTitle, AppText.GenericOnSettings, BlobResultTone.Error);

        page.Vm.PageShown();

        AssertBar(page.Vm, AppText.BlobTestFailedTitle, AppText.GenericOnSettings, BlobResultTone.Error);
    }

    [Fact]
    public async Task APageShowDropsATestThatDidNotRunForWorkUnderWay()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Private, BlobNow);
        page.Blob.TestResult = TestOf(BlobTestState.Busy);
        await page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        AssertBar(page.Vm, AppText.BlobTestResultLine(page.Blob.TestResult));
        Assert.True(page.Vm.IsBlobResultWarning);

        page.Vm.PageShown();

        AssertBar(page.Vm, AppText.BlobLastingResult(true, true, page.Blob.CurrentStatus));
    }

    [Fact]
    public async Task ACancelledSetLinkKeepsWhatTheLastTestFoundWrong()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Private, BlobNow);
        page.Blob.TestResult = TestOf(BlobTestState.Failed);
        await page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        BlobResultLine failed = AppText.BlobTestResultLine(page.Blob.TestResult);
        AssertBar(page.Vm, failed);

        // The prompt is opened and cancelled: nothing changed, so the bar still says the Test failed
        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);

        AssertBar(page.Vm, failed);
        Assert.Equal(0, page.Blob.SaveCalls);
    }

    [Fact]
    public async Task TheTestRunsOnThePagesLifetimeWhichDisposeCancels()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Blob.TestGate = new TaskCompletionSource();

        Task run = page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        CancellationToken token = page.Blob.LastTestToken;
        Assert.False(token.IsCancellationRequested);
        page.Vm.Dispose();
        await run;

        Assert.True(token.IsCancellationRequested);
        Assert.True(page.Gate.CanStart);
    }

    [Fact]
    public void TheBlobButtonsWaitOnTheGateAndRefreshAll()
    {
        var page = NewPage();
        page.Blob.HasUploadLink = true;
        page.Vm.RefreshKeyTexts();
        Assert.True(page.Vm.TestBlobLinkCommand.CanExecute(null));

        page.Gate.SetRefreshing(true);
        Assert.False(page.Vm.SetBlobLinkCommand.CanExecute(null));
        Assert.False(page.Vm.RemoveBlobLinkCommand.CanExecute(null));
        Assert.False(page.Vm.TestBlobLinkCommand.CanExecute(null));
        page.Gate.SetRefreshing(false);

        using (page.Gate.Hold())
        {
            Assert.False(page.Vm.TestBlobLinkCommand.CanExecute(null));
        }

        Assert.True(page.Vm.SetBlobLinkCommand.CanExecute(null));
    }

    [Fact]
    public void WithoutBlobStorageTheButtonsAreOffAndTheRowSaysWhy()
    {
        var page = NewPage(withBlob: false);

        Assert.Equal(AppText.BlobUnavailable, page.Vm.BlobLinkStatusText);
        Assert.False(page.Vm.SetBlobLinkCommand.CanExecute(null));
        Assert.False(page.Vm.RemoveBlobLinkCommand.CanExecute(null));
        Assert.False(page.Vm.TestBlobLinkCommand.CanExecute(null));
        Assert.False(page.Vm.HasBlobQueueElsewhere);
    }

    [Fact]
    public async Task TheOtherContainerWarningFollowsTheRecordAndReloadClearsTheLine()
    {
        var page = NewPage();
        page.Ui.BlobLinkAnswers.Enqueue(SentinelLink);
        Assert.False(page.Vm.HasBlobQueueElsewhere);
        page.Blob.HasQueueElsewhere = true;
        var raised = new List<string?>();
        page.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);

        Assert.Contains(nameof(SettingsPageViewModel.HasBlobQueueElsewhere), raised);
        Assert.True(page.Vm.HasBlobQueueElsewhere);
        Assert.Equal("Upload link saved", page.Vm.BlobResultTitle);

        page.Vm.Reload();
        AssertBar(page.Vm, "Not tested", "Nothing is uploaded until Test finds the container private.", BlobResultTone.Warning);
    }

    [Theory]
    [InlineData(true, null, AppText.BlobQueueUntested)]
    [InlineData(true, "feeds", AppText.BlobQueueElsewhere)]
    [InlineData(false, null, AppText.BlobQueueElsewhere)]
    public void TheQueueLineCallsNoContainerAnotherWhenTheSavedLinkHasNone(bool hasLink, string? current, string expected)
    {
        var page = NewPage();
        page.Blob.HasQueueElsewhere = true;
        page.Blob.HasUploadLink = hasLink;
        page.Blob.CurrentContainer = current;
        var raised = new List<string?>();
        page.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        page.Vm.RefreshKeyTexts();

        Assert.Equal(expected, page.Vm.BlobQueueText);
        Assert.Contains(nameof(SettingsPageViewModel.BlobQueueText), raised);
        Assert.True(page.Vm.HasBlobQueueElsewhere);
    }

    // ----- the read link, saved at once by Set read link -----

    private const string PolicyReadLink =
        "https://pmfacct.blob.core.windows.net/feeds?sv=2026-04-06&sr=c&si=readers&sig=abc%2Fdef%3D";

    private static void AssertReadLinkLine(SettingsPageViewModel vm, string text, bool isError)
    {
        Assert.Equal(text, vm.ReadLinkResultText);
        Assert.Equal(text.Length > 0, vm.HasReadLinkResult);
        Assert.Equal(isError, vm.IsReadLinkResultError);
    }

    private static Page ReadLinkPage(string saved = "", FakeTimeProvider? time = null) =>
        NewPage(new FakeIpInfoService { Settings = new UserSettings { BlobReadLink = saved } },
            time: time ?? new FakeTimeProvider(BlobNow));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetReadLinkSavesAtOnceAndShowsTheLine(bool clear)
    {
        string old = ReadLink("2027-06-01T00:00:00Z");
        string answer = clear ? "" : ReadLink("2027-07-01T00:00:00Z");
        var page = ReadLinkPage(old);
        page.Ui.ReadLinkAnswers.Enqueue(answer);
        var seen = new List<bool>();
        page.Ui.OnDialogOpen = () => seen.AddRange([page.Vm.IsWorking, page.Gate.CanStart,
            page.Vm.SetReadLinkCommand.CanExecute(null), page.Vm.SaveCommand.CanExecute(null)]);

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);

        Assert.Equal([true, false, false, false], seen);
        (string promptedWith, Func<BlobReadLink, bool>? isUploadLink) = Assert.Single(page.Ui.ReadLinkPromptArguments);
        Assert.Equal(old, promptedWith);
        Assert.NotNull(isUploadLink);
        Assert.Equal(1, page.Service.SaveSettingsCalls);
        Assert.Equal(answer, page.Service.Settings.BlobReadLink);
        Assert.Equal(clear ? AppText.NoReadLinkSaved : answer, page.Vm.ReadLinkText);
        AssertReadLinkLine(page.Vm, clear
            ? "Read link cleared. Copy links needs a read link to give to your firewalls."
            : "Read link saved. Copy links on Saved feeds gives it to your firewalls.", isError: false);
        AssertBar(page.Vm, "No upload link", "Set an upload link to upload the feeds you write.", BlobResultTone.Info);

        Assert.Equal(clear, !page.Vm.ReadLinkNote.HasNote);
        Assert.Empty(page.Saved);
        Assert.False(page.Vm.HasUnsavedChanges);
        Assert.True(page.Gate.CanStart);
        Assert.False(page.Vm.IsWorking);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledOrUnchangedReadLinkSavesNothingAndShowsNoLine(bool unchanged)
    {
        string saved = ReadLink("2027-06-01T00:00:00Z");
        var page = ReadLinkPage(saved);
        if (unchanged)
        {
            page.Ui.ReadLinkAnswers.Enqueue(saved);
        }

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Ui.ReadLinkPrompts);
        Assert.Equal(0, page.Service.SaveSettingsCalls);
        Assert.Equal(0, page.Blob.CompareCalls);
        AssertBar(page.Vm, "No upload link", "Set an upload link to upload the feeds you write.", BlobResultTone.Info);
        AssertReadLinkLine(page.Vm, "", isError: false);
        Assert.Equal(saved, page.Vm.ReadLinkText);
        Assert.True(page.Gate.CanStart);
        Assert.False(page.Vm.IsWorking);
    }

    [Theory]
    [InlineData(BlobReadLinkMatch.Different, "")]
    [InlineData(BlobReadLinkMatch.Same, AppText.BlobReadLinkSameRefused)]
    [InlineData(BlobReadLinkMatch.Untested, AppText.BlobReadLinkUntestedRefused)]
    public async Task ANewReadLinkIsComparedWithTheUploadLinkBeforeItIsSaved(BlobReadLinkMatch match, string refusal)
    {
        var page = ReadLinkPage();
        page.Blob.ReadLinkMatch = match;
        string link = ReadLink("2027-06-01T00:00:00Z");
        page.Ui.ReadLinkAnswers.Enqueue(link);

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Blob.CompareCalls);
        Assert.StartsWith("The read link couldn't be saved", AppText.BlobReadLinkSameRefused, StringComparison.Ordinal);
        Assert.StartsWith("The read link couldn't be saved", AppText.BlobReadLinkUntestedRefused, StringComparison.Ordinal);
        if (refusal.Length > 0)
        {
            Assert.Equal(0, page.Service.SaveSettingsCalls);
            AssertReadLinkLine(page.Vm, refusal, isError: true);
            Assert.Equal(AppText.NoReadLinkSaved, page.Vm.ReadLinkText);
        }
        else
        {
            Assert.Equal(1, page.Service.SaveSettingsCalls);
            AssertReadLinkLine(page.Vm, AppText.BlobReadLinkSavedLine, isError: false);
            Assert.Equal(link, page.Vm.ReadLinkText);
        }

        AssertBar(page.Vm, "No upload link", "Set an upload link to upload the feeds you write.", BlobResultTone.Info);

        Assert.True(page.Gate.CanStart);
        Assert.False(page.Vm.IsWorking);
    }

    [Fact]
    public async Task AnEmptyReadLinkIsNotComparedAndAFormatRefusalIsNotSaved()
    {
        string saved = ReadLink("2027-06-01T00:00:00Z");
        var page = ReadLinkPage(saved);
        page.Blob.ReadLinkMatch = BlobReadLinkMatch.Same;
        page.Ui.ReadLinkAnswers.Enqueue("https://pmfacct.blob.core.windows.net/feeds");
        page.Ui.ReadLinkAnswers.Enqueue("");

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);
        Assert.Equal(0, page.Service.SaveSettingsCalls);
        Assert.StartsWith("The read link couldn't be saved: ", page.Vm.ReadLinkResultText, StringComparison.Ordinal);
        Assert.True(page.Vm.IsReadLinkResultError);
        AssertBar(page.Vm, "No upload link", "Set an upload link to upload the feeds you write.", BlobResultTone.Info);

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);
        Assert.Equal(0, page.Blob.CompareCalls);
        Assert.Equal(1, page.Service.SaveSettingsCalls);
        Assert.Equal("", page.Service.Settings.BlobReadLink);
        AssertReadLinkLine(page.Vm, AppText.BlobReadLinkClearedLine, isError: false);
    }

    [Fact]
    public async Task EachReadLinkPressClearsTheLastLineBeforeThePromptOpens()
    {
        var page = ReadLinkPage();
        page.Ui.ReadLinkAnswers.Enqueue("https://pmfacct.blob.core.windows.net/feeds");
        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);
        Assert.True(page.Vm.HasReadLinkResult);

        var seen = new List<string>();
        page.Ui.OnDialogOpen = () => seen.Add(page.Vm.ReadLinkResultText);
        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);

        Assert.Equal([""], seen);
        AssertReadLinkLine(page.Vm, "", isError: false);
    }

    [Fact]
    public async Task AReadLinkSaveLeavesTheBarOnAPublicContainer()
    {
        var page = ReadLinkPage();
        page.Blob.HasUploadLink = true;
        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Public, BlobNow);
        page.Vm.RefreshKeyTexts();
        page.Ui.ReadLinkAnswers.Enqueue(ReadLink("2027-06-01T00:00:00Z"));

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);

        AssertReadLinkLine(page.Vm, AppText.BlobReadLinkSavedLine, isError: false);
        AssertBar(page.Vm, "Container public", "Nothing is uploaded until it's private and tested again.", BlobResultTone.Error);
    }

    [Fact]
    public async Task AReadLinkPromptThatFailsToOpenSaysSoOnItsOwnLine()
    {
        string saved = ReadLink("2027-06-01T00:00:00Z");
        var page = ReadLinkPage(saved);
        page.Ui.FailReadLinkPrompt = true;
        page.Ui.ReadLinkAnswers.Enqueue(ReadLink("2027-07-01T00:00:00Z"));

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Ui.ReadLinkPrompts);
        Assert.Equal(0, page.Service.SaveSettingsCalls);
        Assert.Equal(saved, page.Service.Settings.BlobReadLink);
        AssertReadLinkLine(page.Vm, AppText.GenericOnSettings, isError: true);
        AssertBar(page.Vm, "No upload link", "Set an upload link to upload the feeds you write.", BlobResultTone.Info);
        Assert.False(page.Vm.IsWorking);
        Assert.True(page.Gate.CanStart);
        Assert.True(page.Vm.SetReadLinkCommand.CanExecute(null));
    }

    [Fact]
    public async Task AFailedReadLinkSaveKeepsTheOldLinkAndSaysSo()
    {
        string saved = ReadLink("2027-06-01T00:00:00Z");
        var page = ReadLinkPage(saved);
        page.Service.SaveSettingsResult = false;
        page.Ui.ReadLinkAnswers.Enqueue(ReadLink("2027-07-01T00:00:00Z"));

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Service.SaveSettingsCalls);
        Assert.Equal(saved, page.Service.Settings.BlobReadLink);
        Assert.Equal(saved, page.Vm.ReadLinkText);
        AssertReadLinkLine(page.Vm, AppText.BlobReadLinkSaveFailed, isError: true);
        AssertBar(page.Vm, "No upload link", "Set an upload link to upload the feeds you write.", BlobResultTone.Info);
        Assert.False(page.Vm.IsWorking);
        Assert.True(page.Gate.CanStart);
        Assert.True(page.Vm.SetReadLinkCommand.CanExecute(null));
    }

    [Fact]
    public async Task AFailedReadLinkSaveLeavesATestResultOnTheBar()
    {
        string saved = ReadLink("2027-06-01T00:00:00Z");
        var page = ReadLinkPage(saved);
        page.Blob.HasUploadLink = true;
        page.Blob.TestResult = TestOf(BlobTestState.Failed);
        await page.Vm.TestBlobLinkCommand.ExecuteAsync(null);
        BlobResultLine bar = AppText.BlobTestResultLine(page.Blob.TestResult);
        AssertBar(page.Vm, bar);
        page.Service.SaveSettingsResult = false;
        page.Ui.ReadLinkAnswers.Enqueue(ReadLink("2027-07-01T00:00:00Z"));

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Service.SaveSettingsCalls);
        Assert.Equal(saved, page.Service.Settings.BlobReadLink);
        AssertReadLinkLine(page.Vm, AppText.BlobReadLinkSaveFailed, isError: true);
        AssertBar(page.Vm, bar);
        Assert.False(page.Vm.IsWorking);
        Assert.True(page.Gate.CanStart);
    }

    [Fact]
    public async Task AnOptionsSaveAfterAReadLinkSaveKeepsTheNewLinkAndTheTypedEdits()
    {
        var page = ReadLinkPage(ReadLink("2027-06-01T00:00:00Z"));
        string link = ReadLink("2027-07-01T00:00:00Z");
        page.Vm.Settings.AbuseIpDbKeepDays = 60;
        page.Ui.ReadLinkAnswers.Enqueue(link);

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);
        Assert.Equal(60, page.Vm.Settings.AbuseIpDbKeepDays);
        Assert.True(page.Vm.HasUnsavedChanges);
        Assert.Equal(AppText.ChangesNotSaved, page.Vm.SettingsStatusText);

        await page.Vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(2, page.Service.SaveSettingsCalls);
        Assert.Equal(link, page.Service.SavedSettings!.BlobReadLink);
        Assert.Equal(60, page.Service.SavedSettings.AbuseIpDbKeepDays);
        Assert.Equal(link, page.Vm.ReadLinkText);
    }

    [Fact]
    public async Task RevertingTheOptionsLeavesTheSavedReadLink()
    {
        var page = ReadLinkPage(ReadLink("2027-06-01T00:00:00Z"));
        string link = ReadLink("2027-07-01T00:00:00Z");
        page.Ui.ReadLinkAnswers.Enqueue(link);
        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);
        page.Vm.Settings.AbuseIpDbKeepDays = 60;

        page.Vm.RevertCommand.Execute(null);

        Assert.False(page.Vm.HasUnsavedChanges);
        Assert.Equal(link, page.Vm.ReadLinkText);
        Assert.Equal(link, page.Service.Settings.BlobReadLink);
        Assert.Equal(1, page.Service.SaveSettingsCalls);
    }

    [Fact]
    public void ASavedReadLinkThisBuildRefusesIsNoUnsavedChange()
    {
        var page = ReadLinkPage("https://pmfacct.blob.core.windows.net/feeds");

        Assert.False(page.Vm.HasUnsavedChanges);
        Assert.Equal("", page.Vm.SettingsStatusText);
        Assert.True(page.Vm.ReadLinkNote.IsError);
        Assert.StartsWith("This read link can't be used: ", page.Vm.ReadLinkNote.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheReadLinkNoteFollowsTheSavedValueAndRefreshesWithTheKeyTexts()
    {
        var clock = new FakeTimeProvider(BlobNow);
        var page = ReadLinkPage(ReadLink("2027-01-20T00:00:00Z"), clock);
        Assert.StartsWith("This read link expires ", page.Vm.ReadLinkNote.Text, StringComparison.Ordinal);
        Assert.False(page.Vm.ReadLinkNote.IsCaution || page.Vm.ReadLinkNote.IsError);

        clock.Advance(TimeSpan.FromDays(7));
        page.Vm.RefreshKeyTexts();
        Assert.True(page.Vm.ReadLinkNote.IsCaution);
        Assert.False(page.Vm.ReadLinkNote.IsError);

        // The upload record's answer counts as well as the clock
        page.Blob.SameAsUploadLink = true;
        page.Vm.RefreshKeyTexts();
        Assert.Equal(AppText.BlobReadLinkIsUploadLinkNote, page.Vm.ReadLinkNote.Text);
        Assert.True(page.Vm.ReadLinkNote.IsError);
        page.Blob.SameAsUploadLink = false;

        clock.Advance(TimeSpan.FromDays(30));
        page.Vm.RefreshKeyTexts();
        Assert.True(page.Vm.ReadLinkNote.IsError);
        Assert.False(page.Vm.ReadLinkNote.IsCaution);
        Assert.Equal("", page.Vm.SettingsStatusText);
    }

    [Fact]
    public async Task AReadLinkWhosePolicySetsItsRightsIsACautionButStillSaves()
    {
        var page = ReadLinkPage();
        page.Ui.ReadLinkAnswers.Enqueue(PolicyReadLink);

        await page.Vm.SetReadLinkCommand.ExecuteAsync(null);

        Assert.Equal(PolicyReadLink, page.Service.Settings.BlobReadLink);
        Assert.Equal(AppText.BlobReadLinkPolicyNote, page.Vm.ReadLinkNote.Text);
        Assert.True(page.Vm.ReadLinkNote.IsCaution);
        Assert.False(page.Vm.ReadLinkNote.IsError);
    }

    [Fact]
    public async Task SetReadLinkIsOffWithoutBlobStorageWhileWorkingAndWhileTheUploadLinksPromptIsOpen()
    {
        Assert.False(NewPage(withBlob: false).Vm.SetReadLinkCommand.CanExecute(null));

        var page = ReadLinkPage();
        Assert.True(page.Vm.SetReadLinkCommand.CanExecute(null));
        using (page.Gate.Hold())
        {
            Assert.False(page.Vm.SetReadLinkCommand.CanExecute(null));
        }

        var seen = new List<bool>();
        page.Ui.OnDialogOpen = () => seen.Add(page.Vm.SetReadLinkCommand.CanExecute(null));
        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);

        Assert.Equal([false], seen);
        Assert.True(page.Vm.SetReadLinkCommand.CanExecute(null));
    }

    [Fact]
    public async Task SetLinkSaysTestingWhileItsTestRuns()
    {
        var page = NewPage();
        page.Ui.BlobLinkAnswers.Enqueue(SentinelLink);
        var testGate = new TaskCompletionSource();
        page.Blob.TestGate = testGate;

        Task run = page.Vm.SetBlobLinkCommand.ExecuteAsync(null);

        Assert.False(run.IsCompleted);
        AssertTesting(page.Vm, testing: true);
        // The prompt's own close polls before the outcome is stored; the bar must go from Testing to the outcome
        page.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Private, BlobNow);
        var titles = new List<string>();
        page.Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsPageViewModel.BlobResultTitle))
            {
                titles.Add(page.Vm.BlobResultTitle);
            }
        };
        page.Vm.RefreshKeyTexts();
        AssertTesting(page.Vm, testing: true);
        testGate.SetResult();
        await run;

        Assert.Equal(["Upload link saved"], titles.Distinct());
        AssertBar(page.Vm, AppText.BlobLinkSavedResult(page.Blob.SaveResult, page.Blob.TestResult));
        AssertTesting(page.Vm, testing: false);

        // A later poll that reads the same status keeps it
        page.Vm.RefreshKeyTexts();
        Assert.Equal("Upload link saved", page.Vm.BlobResultTitle);
    }

    [Fact]
    public async Task NoPropertyHoldsATypedLink()
    {
        var page = NewPage();
        page.Ui.BlobLinkAnswers.Enqueue(SentinelLink);

        await page.Vm.SetBlobLinkCommand.ExecuteAsync(null);
        Assert.Equal(1, page.Blob.SaveCalls);

        foreach (object instance in new object[] { page.Vm, page.Links, page.Vm.Settings })
        {
            foreach (PropertyInfo property in instance.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.PropertyType == typeof(string) && property.GetIndexParameters().Length == 0)
                {
                    string? text = (string?)property.GetValue(instance);
                    Assert.True(text is null || !text.Contains(SentinelLink, StringComparison.Ordinal),
                        $"{instance.GetType().Name}.{property.Name} holds the typed link.");
                }
            }

            foreach (FieldInfo field in instance.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (field.FieldType == typeof(string))
                {
                    string? text = (string?)field.GetValue(instance);
                    Assert.True(text is null || !text.Contains(SentinelLink, StringComparison.Ordinal),
                        $"{instance.GetType().Name}.{field.Name} holds the typed link.");
                }
            }
        }
    }

    // ----- one Save and one Revert for the options and the exceptions -----

    private static void AddOneException(SettingsPageViewModel vm)
    {
        vm.Exceptions.NetworkText = "203.0.113.0/24";
        vm.AddExceptionCommand.Execute(null);
    }

    [Fact]
    public async Task ASaveWithBothEditedSavesBothUnderOneHoldAndShowsTheCombinedLine()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 60;
        AddOneException(vm);
        int flips = 0;
        int gateChanges = 0;
        vm.PropertyChanged += (_, e) => flips += e.PropertyName == nameof(vm.IsWorking) ? 1 : 0;
        page.Gate.Changed += (_, _) => gateChanges++;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Service.SaveSettingsCalls);
        Assert.Equal(1, page.Service.SaveExceptionsCalls);
        Assert.Equal(AppText.SettingsAndExceptionsSaved(1), vm.SettingsStatusText);
        Assert.Equal("Settings and 1 exception saved", vm.SettingsStatusText);
        Assert.False(vm.IsSettingsStatusError);
        Assert.False(vm.HasUnsavedChanges);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.RevertCommand.CanExecute(null));
        Assert.Equal(2, flips);
        Assert.Equal(2, gateChanges);
        Assert.Single(page.Saved);
        Assert.True(page.Gate.CanStart);
    }

    [Fact]
    public async Task ABothSaveThatMovesTheFolderSaysTheEarlierFeedsStay()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.ExportFolder = "/exports/chosen";
        AddOneException(vm);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(AppText.SettingsAndExceptionsSavedFolderChanged(1), vm.SettingsStatusText);
        Assert.StartsWith("Settings and 1 exception saved" + AppText.Dash, vm.SettingsStatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOptionsOnlySaveLeavesTheExceptionsAlone()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 60;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Service.SaveSettingsCalls);
        Assert.Equal(0, page.Service.SaveExceptionsCalls);
        Assert.Equal(AppText.SettingsSaved, vm.SettingsStatusText);
        Assert.Single(page.Saved);
    }

    [Fact]
    public async Task AnExceptionsOnlySaveLeavesTheOptionsAloneAndRaisesNoSettingsSaved()
    {
        var page = NewPage();
        var vm = page.Vm;
        AddOneException(vm);
        Assert.True(vm.SaveCommand.CanExecute(null));

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(0, page.Service.SaveSettingsCalls);
        Assert.Equal(1, page.Service.SaveExceptionsCalls);
        Assert.Equal(AppText.ExceptionsSaved(1), vm.SettingsStatusText);
        Assert.Empty(page.Saved);
    }

    [Fact]
    public async Task OptionsThatFailStillLetTheExceptionsSaveAndTheLineSaysWhichFailed()
    {
        var page = NewPage(new FakeIpInfoService { SaveSettingsResult = false });
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 60;
        AddOneException(vm);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(1, page.Service.SaveSettingsCalls);
        Assert.Equal(1, page.Service.SaveExceptionsCalls);
        Assert.Equal(AppText.ExceptionsSavedSettingsFailed(1), vm.SettingsStatusText);
        Assert.True(vm.IsSettingsStatusError);
        Assert.True(vm.Settings.HasChanges);
        Assert.False(vm.Exceptions.HasChanges);
        Assert.Empty(page.Saved);
    }

    [Fact]
    public async Task ExceptionsThatFailStillLetTheOptionsSaveAndTheLineSaysWhichFailed()
    {
        var page = NewPage(new FakeIpInfoService { SaveExceptionsResult = ExceptionsSaveOutcome.Failed });
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 60;
        AddOneException(vm);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(AppText.SettingsSavedExceptionsFailed, vm.SettingsStatusText);
        Assert.True(vm.IsSettingsStatusError);
        Assert.False(vm.Settings.HasChanges);
        Assert.True(vm.Exceptions.HasChanges);
        Assert.Single(page.Saved);
    }

    [Fact]
    public async Task ExceptionsThatFailAfterAFolderMoveStillSayTheEarlierFeedsStay()
    {
        var page = NewPage(new FakeIpInfoService { SaveExceptionsResult = ExceptionsSaveOutcome.Failed });
        var vm = page.Vm;
        vm.Settings.ExportFolder = "/exports/chosen";
        AddOneException(vm);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(AppText.SettingsSavedFolderChangedExceptionsFailed, vm.SettingsStatusText);
        Assert.Equal(AppText.SettingsSavedExceptionsFailed
            + " Feeds already written to the earlier export folder stay there and aren't updated.", vm.SettingsStatusText);
        Assert.True(vm.IsSettingsStatusError);
    }

    [Fact]
    public async Task ARefusedSavedLocationNobodyEditedDoesNotBlockTheExceptions()
    {
        var service = new FakeIpInfoService
        {
            Settings = new UserSettings { WriteModSecurityLists = true, ModSecurityLocation = "http://example.com/lists" },
        };
        var page = NewPage(service);
        var vm = page.Vm;
        Assert.False(vm.Settings.IsValid);
        Assert.False(vm.Settings.HasChanges);
        Assert.False(vm.SaveCommand.CanExecute(null));

        AddOneException(vm);
        Assert.True(vm.SaveCommand.CanExecute(null));

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(0, page.Service.SaveSettingsCalls);
        Assert.Equal(1, page.Service.SaveExceptionsCalls);
        Assert.Equal(AppText.ExceptionsSaved(1), vm.SettingsStatusText);
        Assert.False(vm.IsSettingsStatusError);
        Assert.Empty(page.Saved);
    }

    [Fact]
    public async Task BothFailingSaysSo()
    {
        var page = NewPage(new FakeIpInfoService { SaveSettingsResult = false, SaveExceptionsResult = ExceptionsSaveOutcome.Failed });
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 60;
        AddOneException(vm);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(AppText.SettingsAndExceptionsSaveFailed, vm.SettingsStatusText);
        Assert.True(vm.IsSettingsStatusError);
        Assert.True(vm.HasUnsavedChanges);
        Assert.Empty(page.Saved);
    }

    [Fact]
    public async Task SettingsSavedComesAfterTheExceptionsPart()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 60;
        AddOneException(vm);
        int exceptionCallsWhenRaised = -1;
        vm.SettingsSaved += (_, _) => exceptionCallsWhenRaised = page.Service.SaveExceptionsCalls;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(1, exceptionCallsWhenRaised);
    }

    [Fact]
    public async Task ATypedNetworkThatCantBeAddedStopsTheSaveBeforeAnyHold()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 60;
        vm.Exceptions.NetworkText = "not a network";
        int flips = 0;
        int gateChanges = 0;
        vm.PropertyChanged += (_, e) => flips += e.PropertyName == nameof(vm.IsWorking) ? 1 : 0;
        page.Gate.Changed += (_, _) => gateChanges++;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(0, page.Service.SaveSettingsCalls);
        Assert.Equal(0, page.Service.SaveExceptionsCalls);
        Assert.Equal(AppText.ExceptionInvalid, vm.Exceptions.FeedbackText);
        Assert.Equal(AppText.SaveStoppedByNetwork, vm.SettingsStatusText);
        Assert.Equal("Nothing was saved: the network typed on the Exceptions tab can't be added.", vm.SettingsStatusText);
        Assert.True(vm.IsSettingsStatusError);
        Assert.Equal(SettingsTab.Exceptions, vm.SelectedTab);
        Assert.True(vm.Settings.HasChanges);
        Assert.Equal(0, flips);
        Assert.Equal(0, gateChanges);
        Assert.Empty(page.Saved);
    }

    [Fact]
    public void SaveIsOffWhileTheOptionsAreInvalidEvenWithExceptionsEdited()
    {
        var vm = NewPage().Vm;
        AddOneException(vm);
        Assert.True(vm.SaveCommand.CanExecute(null));

        vm.Settings.AbuseIpDbKeepDays = null;

        Assert.False(vm.Settings.IsValid);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.True(vm.RevertCommand.CanExecute(null));
    }

    [Fact]
    public void RevertPutsBackTheOptionsAndTheExceptions()
    {
        var page = NewPage();
        var vm = page.Vm;
        vm.Settings.AbuseIpDbKeepDays = 60;
        AddOneException(vm);
        vm.Exceptions.NetworkText = "198.51.100.0/24";

        vm.RevertCommand.Execute(null);

        Assert.False(vm.Settings.HasChanges);
        Assert.False(vm.Exceptions.HasChanges);
        Assert.Equal("", vm.Exceptions.NetworkText);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal("", vm.SettingsStatusText);
        Assert.False(vm.RevertCommand.CanExecute(null));
        Assert.False(vm.SaveCommand.CanExecute(null));
    }
}
