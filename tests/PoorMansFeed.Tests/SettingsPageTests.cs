using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PoorMansFeed.Core;
using PoorMansFeed.Core.AbuseIpDb;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.FeedExceptions;

namespace PoorMansFeed.Tests;

/// <summary>The Settings page in the real main window, driven headlessly through the fakes.</summary>
public sealed class SettingsPageTests
{
    private const string DefaultFolder = "/exports/default";

    private static readonly DatasetInfo SampleDataset = new(new DateOnly(2026, 10, 8), 1234567, "abc", DateTimeOffset.UtcNow, true);

    // ----- helpers -----

    private sealed class Shown
    {
        public required MainWindow Window { get; init; }
        public required MainViewModel Main { get; init; }
        public required SettingsPageViewModel Page { get; init; }
        public required FakeIpInfoService Service { get; init; }
        public required FakeUi Ui { get; init; }
        public required FakeBlobPublisher Blob { get; init; }

        public T Find<T>(string name) where T : Control => Window.FindControl<T>(name)!;
    }

    private static FakeIpInfoService WithDataset() => new()
    {
        Dataset = SampleDataset,
        HasToken = true,
        StartupResult = new StartupResult(StartupFailure.None, SampleDataset, true),
    };

    private static UserSettings SavedSettings() => new()
    {
        ExportFolder = "/exports/custom",
        FortigateEnabled = true,
        FortigateIncludeIPv4 = false,
        FortigateIncludeIPv6 = true,
        FortigateSplitByFamily = false,
        LargeRangeCheckEnabled = true,
        IPv4MinPrefix = 12,
        IPv6MinPrefix = 40,
        AbuseIpDbKeepDays = 90,
    };

    // The window as the app composes it: one gate for Lookup and the page, started, with the Settings page on show
    private static async Task<Shown> ShowAsync(FakeIpInfoService? service = null, FakeAbuseIpDbService? abuse = null,
        double width = 1280, double height = 880, bool navigate = true, FakeUi? ui = null,
        Action<FakeIpInfoService>? beforeStart = null, FakeBlobPublisher? blob = null)
    {
        service ??= WithDataset();
        blob ??= new FakeBlobPublisher { HasUploadLink = false };
        ui ??= new FakeUi();
        var gate = new WorkGate();
        AbuseKeyPrompt? keys = abuse is null ? null : new AbuseKeyPrompt(ui, abuse, gate);
        var main = new MainViewModel(service, ui, DefaultFolder, abuse, gate, keys)
        {
            ProgressFactory = handler => new ImmediateProgress<UpdateProgress>(handler),
        };
        var page = new SettingsPageViewModel(service, ui, DefaultFolder, gate, main.ResetTokenAsync, abuse, keys,
            blob: blob, blobLinks: new BlobLinkPrompt(ui, blob, gate));
        var window = new MainWindow();
        window.AttachViewModel(main, settings: page);
        beforeStart?.Invoke(service);
        await main.InitializeAsync();
        if (main.PendingCheck is { } check)
        {
            await check;
        }

        window.Width = width;
        window.Height = height;
        window.Show();
        var shown = new Shown { Window = window, Main = main, Page = page, Service = service, Ui = ui, Blob = blob };
        if (navigate)
        {
            Navigate(shown, "NavSettings");
        }

        Settle(window);
        return shown;
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Navigate(Shown shown, string item)
    {
        shown.Find<ListBox>("NavList").SelectedItem = shown.Find<ListBoxItem>(item);
        Settle(shown.Window);
    }

    // A control on a hidden tab has no bounds and takes no focus or click, so a test shows its tab first
    private static void SelectTab(Shown shown, SettingsTab tab)
    {
        shown.Page.SelectedTab = tab;
        Settle(shown.Window);
    }

    private static readonly (SettingsTab Tab, string Panel, string[] Controls)[] Tabs =
    [
        (SettingsTab.General, "GeneralPanel", ["SettingsCard", "ExportFolderText", "IPv6EnabledBox", "IPv4PrefixBox"]),
        (SettingsTab.Feeds, "FeedsPanel", ["FeedsCard", "FeedTypesSection", "FortigateEnabledBox", "AbuseIpDbKeepDaysBox"]),
        (SettingsTab.Publishing, "PublishingPanel",
            ["BlobCard", "TestBlobLinkButton", "BlobStatus", "BlobReadLinkText", "RefreshAllCard", "RefreshAllOnTimerBox"]),
        (SettingsTab.Keys, "KeysPanel", ["KeysCard", "ResetTokenButton", "KeysStatus"]),
        (SettingsTab.Exceptions, "ExceptionsPanel", ["ExceptionsEditor", "NetworkBox", "ExceptionsListCard", "ExceptionsCountText"]),
    ];

    private static void PressKey(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        Settle(window);
    }

    private static void PressEnter(Window window) => window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);

    private static Rect BoundsIn(Visual visual, Visual relativeTo) =>
        new(visual.TranslatePoint(new Point(0, 0), relativeTo)!.Value, visual.Bounds.Size);

    private static ExceptionList Exceptions(int count) => ExceptionList.Create(
        Enumerable.Range(0, count).Select(i => ExceptionEntryTests.Entry($"192.0.{i}.0/24", "Row " + i)).ToList());

    // ----- the three checks of Avalonia behaviour the page relies on, settled first -----

    // Settled: the DockPanel reads DockPanel.Dock from an inline ListBoxItem. The arrow keys need a panel implementing
    // INavigableContainer (NavItemsPanel): neither DockPanel nor Grid does, and without it Up and Down did nothing.
    [AvaloniaFact]
    public async Task TheSettingsNavItemSitsAtTheFootOfTheNavPane()
    {
        foreach ((double width, double height) in new[] { (1280d, 880d), (960d, 600d) })
        {
            Shown shown = await ShowAsync(width: width, height: height, navigate: false);
            try
            {
                MainWindow window = shown.Window;
                ListBox nav = shown.Find<ListBox>("NavList");
                Rect settings = BoundsIn(shown.Find<ListBoxItem>("NavSettings"), window);
                Rect abuse = BoundsIn(shown.Find<ListBoxItem>("NavAbuseIpDb"), window);
                Rect savedFeeds = BoundsIn(shown.Find<ListBoxItem>("NavSavedFeeds"), window);
                Rect changeHistory = BoundsIn(shown.Find<ListBoxItem>("NavChangeHistory"), window);
                Rect aws = BoundsIn(shown.Find<ListBoxItem>("NavAws"), window);
                Rect cloudSearch = BoundsIn(shown.Find<ListBoxItem>("NavCloudSearch"), window);
                Rect azure = BoundsIn(shown.Find<ListBoxItem>("NavAzure"), window);
                Rect footer = BoundsIn(shown.Find<TextBlock>("FooterNotice"), window);
                Panel panel = nav.GetVisualDescendants().OfType<ItemsPresenter>().Single().Panel!;
                Rect content = BoundsIn(panel, window);

                Assert.True(Math.Abs(settings.Bottom - content.Bottom) <= 1,
                    $"{width}x{height}: Settings ends at {settings.Bottom}, the list's content at {content.Bottom}.");
                Assert.True(settings.Bottom <= footer.Top, $"{width}x{height}: Settings overlaps the attribution.");
                Assert.True(settings.Top > changeHistory.Bottom + 40, $"{width}x{height}: Settings is not docked at the foot.");
                Assert.Equal(2, aws.Top - azure.Bottom, 1);
                Assert.Equal(2, cloudSearch.Top - aws.Bottom, 1);
                Assert.Equal(2, abuse.Top - cloudSearch.Bottom, 1);
                Assert.Equal(2, savedFeeds.Top - abuse.Bottom, 1);
                Assert.Equal(2, changeHistory.Top - savedFeeds.Bottom, 1);
            }
            finally
            {
                shown.Window.Close();
            }
        }

        Shown keyed = await ShowAsync(navigate: false);
        try
        {
            ListBox nav = keyed.Find<ListBox>("NavList");
            keyed.Find<ListBoxItem>("NavLookup").Focus();
            PressKey(keyed.Window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Same(keyed.Find<ListBoxItem>("NavGoogleCloud"), nav.SelectedItem);

            Navigate(keyed, "NavAws");
            keyed.Find<ListBoxItem>("NavAws").Focus();
            PressKey(keyed.Window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Same(keyed.Find<ListBoxItem>("NavCloudSearch"), nav.SelectedItem);
            Assert.True(keyed.Find<Control>("CloudSearchPage").IsVisible);
            Assert.True(keyed.Find<Control>("CloudSearchHeading").IsVisible);

            PressKey(keyed.Window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Same(keyed.Find<ListBoxItem>("NavAbuseIpDb"), nav.SelectedItem);
            Assert.True(keyed.Find<Control>("AbuseIpDbPage").IsVisible);

            PressKey(keyed.Window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Same(keyed.Find<ListBoxItem>("NavSavedFeeds"), nav.SelectedItem);
            Assert.True(keyed.Find<Control>("SavedFeedsPage").IsVisible);

            PressKey(keyed.Window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Same(keyed.Find<ListBoxItem>("NavChangeHistory"), nav.SelectedItem);
            Assert.True(keyed.Find<Control>("ChangeHistoryPage").IsVisible);
            Assert.True(keyed.Find<Control>("ChangeHistoryHeading").IsVisible);

            PressKey(keyed.Window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Same(keyed.Find<ListBoxItem>("NavSettings"), nav.SelectedItem);
            Assert.True(keyed.Find<Control>("SettingsPage").IsVisible);
            Assert.True(keyed.Find<Control>("SettingsHeading").IsVisible);

            PressKey(keyed.Window, Key.Up, PhysicalKey.ArrowUp);
            Assert.Same(keyed.Find<ListBoxItem>("NavChangeHistory"), nav.SelectedItem);
            Assert.True(keyed.Find<Control>("ChangeHistoryPage").IsVisible);
            Assert.True(keyed.Find<Control>("ChangeHistoryHeading").IsVisible);

            PressKey(keyed.Window, Key.Up, PhysicalKey.ArrowUp);
            Assert.Same(keyed.Find<ListBoxItem>("NavSavedFeeds"), nav.SelectedItem);
            Assert.True(keyed.Find<Control>("SavedFeedsPage").IsVisible);
            Assert.True(keyed.Find<Control>("SavedFeedsHeading").IsVisible);
        }
        finally
        {
            keyed.Window.Close();
        }
    }

    // Settled: with chaining at its default, a wheel over a list that can't scroll moves the page, and over a list
    // that can scroll moves the list first. No fallback was needed.
    [AvaloniaFact]
    public async Task AWheelOverTheExceptionsListAtItsEndScrollsTheSettingsPage()
    {
        foreach (int rows in new[] { 3, 50 })
        {
            FakeIpInfoService service = WithDataset();
            service.Exceptions = Exceptions(rows);
            Shown shown = await ShowAsync(service, width: 960, height: 600);
            try
            {
                SelectTab(shown, SettingsTab.Exceptions);
                ScrollViewer page = shown.Find<ScrollViewer>("SettingsScroll");
                ScrollViewer list = shown.Find<ScrollViewer>("ExceptionsScroll");
                Border card = shown.Find<Border>("ExceptionsListCard");
                Assert.True(page.Extent.Height > page.Viewport.Height, "The Exceptions tab does not scroll at 960x600.");

                // Bring the list's top edge just into view, so the page still has room to scroll
                Point cardInPage = card.TranslatePoint(new Point(0, 0), (Visual)page.Content!)!.Value;
                page.Offset = new Vector(0, Math.Max(0, cardInPage.Y - page.Viewport.Height + 60));
                Settle(shown.Window);
                double pageBefore = page.Offset.Y;
                double listBefore = list.Offset.Y;
                Point over = card.TranslatePoint(new Point(card.Bounds.Width / 2, 20), shown.Window)!.Value;

                shown.Window.MouseWheel(over, new Vector(0, -1), RawInputModifiers.None);
                Settle(shown.Window);

                if (rows == 3)
                {
                    Assert.True(page.Offset.Y > pageBefore, $"The page stayed at {page.Offset.Y}.");
                }
                else
                {
                    Assert.True(list.Offset.Y > listBefore, $"The list stayed at {list.Offset.Y}.");
                    Assert.Equal(pageBefore, page.Offset.Y);
                }
            }
            finally
            {
                shown.Window.Close();
            }
        }
    }

    // Settled: a fraction reaches the model as typed, and the model refuses it, so it is never saved
    [AvaloniaFact]
    public async Task AFractionTypedIntoANumberBoxIsNeverSaved()
    {
        foreach ((string name, SettingsTab tab) in new[]
                 {
                     ("AbuseIpDbKeepDaysBox", SettingsTab.Feeds), ("IPv4PrefixBox", SettingsTab.General),
                     ("IPv6PrefixBox", SettingsTab.General),
                 })
        {
            FakeIpInfoService service = WithDataset();
            service.Settings = SavedSettings() with { IPv6Enabled = true };
            Shown shown = await ShowAsync(service);
            try
            {
                SelectTab(shown, tab);
                NumericUpDown box = shown.Find<NumericUpDown>(name);
                Assert.True(box.IsEffectivelyEnabled, name);
                box.Focus();
                box.Text = "2.7";
                shown.Find<Button>("SettingsRevertButton").Focus();
                Settle(shown.Window);

                // What NumericUpDown 12.1.4 did: Value is 2.7 while the box shows "3" (FormatString only formats),
                // so the form's whole-number rule is what refuses it. No ParsingNumberStyle fallback was needed.
                Button save = shown.Find<Button>("SettingsSaveButton");
                Assert.Equal(2.7m, box.Value);
                Assert.Equal("3", box.Text);
                Assert.Equal(AppText.ProblemOnTab(AppText.WholeNumberRequired, tab), shown.Find<TextBlock>("SettingsStatus").Text);
                Assert.False(save.IsEffectivelyEnabled, name);
                Assert.False(shown.Page.SaveCommand.CanExecute(null), name);
                Assert.Equal(0, shown.Service.SaveSettingsCalls);
            }
            finally
            {
                shown.Window.Close();
            }
        }
    }

    // ----- the options -----

    [AvaloniaFact]
    public async Task TheSettingsPageShowsTheSavedSettings()
    {
        FakeIpInfoService service = WithDataset();
        service.Settings = SavedSettings();
        Shown shown = await ShowAsync(service);
        try
        {
            Assert.Equal("/exports/custom", shown.Find<TextBlock>("ExportFolderText").Text);
            Assert.True(shown.Find<CheckBox>("FortigateEnabledBox").IsChecked == true);
            Assert.False(shown.Find<CheckBox>("FortigateIPv4Box").IsChecked == true);
            Assert.True(shown.Find<CheckBox>("FortigateIPv6Box").IsChecked == true);
            Assert.False(shown.Find<CheckBox>("FortigateSplitBox").IsChecked == true);
            Assert.True(shown.Find<CheckBox>("LargeRangeCheckBox").IsChecked == true);
            Assert.Equal((decimal?)12, shown.Find<NumericUpDown>("IPv4PrefixBox").Value);
            Assert.Equal((decimal?)40, shown.Find<NumericUpDown>("IPv6PrefixBox").Value);
            Assert.Equal((decimal?)90, shown.Find<NumericUpDown>("AbuseIpDbKeepDaysBox").Value);
            Assert.Equal(AppText.IPv4PrefixLabel, AutomationProperties.GetName(shown.Find<NumericUpDown>("IPv4PrefixBox")));
            Assert.Equal(AppText.IPv6PrefixLabel, AutomationProperties.GetName(shown.Find<NumericUpDown>("IPv6PrefixBox")));
            Assert.Equal(AppText.AbuseIpDbKeepDaysLabel, AutomationProperties.GetName(shown.Find<NumericUpDown>("AbuseIpDbKeepDaysBox")));
            Assert.False(shown.Find<Button>("SettingsSaveButton").IsEffectivelyEnabled);
            Assert.False(shown.Find<Button>("SettingsRevertButton").IsEffectivelyEnabled);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    // Start-up opens the service after the page was built, so the page takes the settings and exceptions again then
    [AvaloniaFact]
    public async Task ThePageTakesWhatStartUpRead()
    {
        Shown shown = await ShowAsync(beforeStart: service =>
        {
            service.Settings = SavedSettings();
            service.Exceptions = Exceptions(2);
        });
        try
        {
            Assert.Equal("/exports/custom", shown.Find<TextBlock>("ExportFolderText").Text);
            Assert.Equal((decimal?)90, shown.Find<NumericUpDown>("AbuseIpDbKeepDaysBox").Value);
            Assert.Equal(2, shown.Find<ItemsControl>("ExceptionItems").ItemCount);
            Assert.False(shown.Page.Settings.HasChanges);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task UntickingBothFamiliesDisablesSaveAndShowsTheLineWithoutResizing()
    {
        Shown shown = await ShowAsync();
        try
        {
            SelectTab(shown, SettingsTab.Feeds);
            ScrollViewer page = shown.Find<ScrollViewer>("SettingsScroll");
            TextBlock status = shown.Find<TextBlock>("SettingsStatus");
            double extentBefore = page.Extent.Height;

            shown.Find<CheckBox>("FortigateIPv4Box").IsChecked = false;
            shown.Find<CheckBox>("FortigateIPv6Box").IsChecked = false;
            Settle(shown.Window);

            Assert.False(shown.Find<Button>("SettingsSaveButton").IsEffectivelyEnabled);
            Assert.Equal("Choose at least one address family on the Feeds tab.", status.Text);
            Assert.Contains("critical", status.Classes);
            Assert.Equal(32d, status.Bounds.Height);
            Assert.Equal(extentBefore, page.Extent.Height);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheKeepDaysBoxIsLimitedToTheKeepDaysRange()
    {
        Shown shown = await ShowAsync();
        try
        {
            NumericUpDown box = shown.Find<NumericUpDown>("AbuseIpDbKeepDaysBox");
            Assert.Equal((decimal)AbuseIpDbLimits.MinKeepDays, box.Minimum);
            Assert.Equal((decimal)AbuseIpDbLimits.MaxKeepDays, box.Maximum);
            Assert.Equal((decimal?)AbuseIpDbLimits.DefaultKeepDays, box.Value);
            Assert.True(box.IsEffectivelyEnabled);
            Assert.Equal(1m, shown.Find<NumericUpDown>("IPv4PrefixBox").Minimum);
            Assert.Equal(32m, shown.Find<NumericUpDown>("IPv4PrefixBox").Maximum);
            Assert.Equal(1m, shown.Find<NumericUpDown>("IPv6PrefixBox").Minimum);
            Assert.Equal(128m, shown.Find<NumericUpDown>("IPv6PrefixBox").Maximum);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheRefreshTimerCardFollowsTheBlobCardAndItsBoxIsOnOnlyWhileTicked()
    {
        Shown shown = await ShowAsync();
        try
        {
            SelectTab(shown, SettingsTab.Publishing);
            CheckBox timer = shown.Find<CheckBox>("RefreshAllOnTimerBox");
            NumericUpDown hours = shown.Find<NumericUpDown>("RefreshAllEveryHoursBox");
            Border card = shown.Find<Border>("RefreshAllCard");
            ScrollViewer page = shown.Find<ScrollViewer>("SettingsScroll");
            double extentBefore = page.Extent.Height;

            Assert.Equal(AppText.RefreshAllOnTimer, timer.Content);
            Assert.Equal(AppText.RefreshAllOnTimer, AutomationProperties.GetName(timer));
            Assert.Equal(AppText.RefreshAllEveryHoursLabel, AutomationProperties.GetName(hours));
            Assert.False(timer.IsChecked == true);
            Assert.Equal((decimal)RefreshAllLimits.MinHours, hours.Minimum);
            Assert.Equal((decimal)RefreshAllLimits.MaxHours, hours.Maximum);
            Assert.Equal((decimal?)RefreshAllLimits.DefaultHours, hours.Value);
            Assert.False(hours.IsEffectivelyEnabled);
            Assert.Contains(card, timer.GetVisualAncestors());
            Assert.Contains(card, hours.GetVisualAncestors());
            Assert.True(BoundsIn(shown.Find<Border>("BlobCard"), shown.Window).Bottom < BoundsIn(card, shown.Window).Top);

            timer.IsChecked = true;
            Settle(shown.Window);
            Assert.True(hours.IsEffectivelyEnabled);
            Assert.True(shown.Page.Settings.RefreshAllOnTimer);
            Assert.Equal(AppText.ChangesNotSaved, shown.Find<TextBlock>("SettingsStatus").Text);

            hours.Value = null;
            Settle(shown.Window);
            Assert.False(shown.Find<Button>("SettingsSaveButton").IsEffectivelyEnabled);
            Assert.Equal(AppText.ProblemOnTab(AppText.EnterRefreshAllHours, SettingsTab.Publishing), shown.Find<TextBlock>("SettingsStatus").Text);
            Assert.Equal(extentBefore, page.Extent.Height);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ABlankKeepDaysDisablesSaveAndShowsTheLineWithoutResizing()
    {
        Shown shown = await ShowAsync();
        try
        {
            SelectTab(shown, SettingsTab.Feeds);
            ScrollViewer page = shown.Find<ScrollViewer>("SettingsScroll");
            TextBlock status = shown.Find<TextBlock>("SettingsStatus");
            double extentBefore = page.Extent.Height;

            shown.Find<NumericUpDown>("AbuseIpDbKeepDaysBox").Value = null;
            Settle(shown.Window);

            Assert.False(shown.Find<Button>("SettingsSaveButton").IsEffectivelyEnabled);
            Assert.Equal(AppText.ProblemOnTab(AppText.EnterKeepDays, SettingsTab.Feeds), status.Text);
            Assert.Equal(32d, status.Bounds.Height);
            Assert.Equal(extentBefore, page.Extent.Height);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task IPv6BoxReflectsTheSettingAndUntickingItDisablesTheIPv6Controls()
    {
        FakeIpInfoService service = WithDataset();
        service.Settings = SavedSettings() with { IPv6Enabled = true };
        Shown shown = await ShowAsync(service);
        try
        {
            CheckBox ipv6 = shown.Find<CheckBox>("IPv6EnabledBox");
            CheckBox fortigateIPv6 = shown.Find<CheckBox>("FortigateIPv6Box");
            NumericUpDown prefix = shown.Find<NumericUpDown>("IPv6PrefixBox");
            double extentBefore = shown.Find<ScrollViewer>("SettingsScroll").Extent.Height;
            Assert.True(ipv6.IsChecked == true);
            Assert.True(fortigateIPv6.IsEffectivelyEnabled);
            Assert.True(prefix.IsEffectivelyEnabled);

            ipv6.IsChecked = false;
            Settle(shown.Window);

            Assert.False(fortigateIPv6.IsEffectivelyEnabled);
            Assert.False(prefix.IsEffectivelyEnabled);
            Assert.Equal(extentBefore, shown.Find<ScrollViewer>("SettingsScroll").Extent.Height);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task IPv6BoxShowsOffWhenTheSettingIsOff()
    {
        FakeIpInfoService service = WithDataset();
        service.Settings = SavedSettings() with { IPv6Enabled = false };
        Shown shown = await ShowAsync(service);
        try
        {
            Assert.False(shown.Find<CheckBox>("IPv6EnabledBox").IsChecked == true);
            Assert.False(shown.Find<CheckBox>("FortigateIPv6Box").IsEffectivelyEnabled);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task IPv6OffWithOnlyTheFortigateIPv6BoxTickedDisablesSave()
    {
        FakeIpInfoService service = WithDataset();
        service.Settings = SavedSettings();
        Shown shown = await ShowAsync(service);
        try
        {
            shown.Find<CheckBox>("IPv6EnabledBox").IsChecked = false;
            Settle(shown.Window);

            Assert.False(shown.Find<Button>("SettingsSaveButton").IsEffectivelyEnabled);
            Assert.Equal(AppText.ProblemOnTab(AppText.ChooseAddressFamily, SettingsTab.Feeds), shown.Find<TextBlock>("SettingsStatus").Text);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task EnterOnEveryTabNeverSaves()
    {
        Shown shown = await ShowAsync();
        try
        {
            shown.Find<NumericUpDown>("AbuseIpDbKeepDaysBox").Value = 60;
            shown.Page.Exceptions.NetworkText = "203.0.113.0/24";
            Settle(shown.Window);
            Assert.True(shown.Find<Button>("SettingsSaveButton").IsEffectivelyEnabled);
            Assert.False(shown.Find<Button>("SettingsSaveButton").IsDefault);
            Assert.False(shown.Find<Button>("SettingsRevertButton").IsDefault);
            Assert.False(shown.Find<Button>("AddExceptionButton").IsDefault);

            // Each tab's strip item, then an input on the tab that Enter doesn't press
            (SettingsTab Tab, string Item, string? Input)[] stops =
            [
                (SettingsTab.General, "TabGeneral", "IPv4PrefixBox"),
                (SettingsTab.Feeds, "TabFeeds", "AbuseIpDbKeepDaysBox"),
                (SettingsTab.Publishing, "TabPublishing", null),
                (SettingsTab.Keys, "TabKeys", null),
                (SettingsTab.Exceptions, "TabExceptions", "NoteBox"),
            ];
            foreach ((SettingsTab tab, string item, string? input) in stops)
            {
                SelectTab(shown, tab);
                ListBoxItem tabItem = shown.Find<ListBoxItem>(item);
                tabItem.Focus();
                Settle(shown.Window);
                Assert.True(tabItem.IsFocused, item);
                PressEnter(shown.Window);
                Settle(shown.Window);
                Assert.Equal(tab, shown.Page.SelectedTab);

                if (input is not null)
                {
                    Control control = shown.Find<Control>(input);
                    InputElement target = control is NumericUpDown number
                        ? number.GetVisualDescendants().OfType<TextBox>().First()
                        : control;
                    target.Focus();
                    Settle(shown.Window);
                    Assert.True(target.IsFocused, input);
                    PressEnter(shown.Window);
                    Settle(shown.Window);
                }

                Assert.Equal(0, shown.Service.SaveSettingsCalls);
                Assert.Equal(0, shown.Service.SaveExceptionsCalls);
                Assert.Equal(AppText.ChangesNotSaved, shown.Page.SettingsStatusText);
            }
        }
        finally
        {
            shown.Window.Close();
        }
    }

    // ----- the exceptions -----

    [AvaloniaFact]
    public async Task EnterInTheNetworkBoxAddsTheNetworkAndDoesNotSave()
    {
        Shown shown = await ShowAsync();
        try
        {
            SelectTab(shown, SettingsTab.Exceptions);
            Assert.True(shown.Find<TextBlock>("ExceptionsEmpty").IsVisible);
            double extentBefore = shown.Find<ScrollViewer>("SettingsScroll").Extent.Height;
            TextBox network = shown.Find<TextBox>("NetworkBox");
            network.Focus();
            shown.Window.KeyTextInput("203.0.113.7");
            PressEnter(shown.Window);
            Settle(shown.Window);

            Assert.Equal(0, shown.Service.SaveExceptionsCalls);
            Assert.Equal("", network.Text);
            Assert.Equal("203.0.113.7/32", Assert.Single(shown.Page.Exceptions.Rows).NetworkText);
            Assert.Equal(AppText.ExceptionAdded("203.0.113.7/32"), shown.Find<TextBlock>("FeedbackTextBlock").Text);
            Assert.Equal(AppText.ChangesNotSaved, shown.Find<TextBlock>("SettingsStatus").Text);
            Assert.Equal(extentBefore, shown.Find<ScrollViewer>("SettingsScroll").Extent.Height);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task EnterWithTextThatIsNotANetworkShowsTheErrorAndKeepsTheText()
    {
        Shown shown = await ShowAsync();
        try
        {
            SelectTab(shown, SettingsTab.Exceptions);
            shown.Find<TextBox>("NetworkBox").Focus();
            shown.Window.KeyTextInput("010.0.0.1");
            PressEnter(shown.Window);
            Settle(shown.Window);

            TextBlock feedback = shown.Find<TextBlock>("FeedbackTextBlock");
            Assert.Equal(AppText.ExceptionInvalid, feedback.Text);
            Assert.Contains("critical", feedback.Classes);
            Assert.DoesNotContain("placeholder", feedback.Classes);
            Assert.Equal("010.0.0.1", shown.Find<TextBox>("NetworkBox").Text);
            Assert.Empty(shown.Page.Exceptions.Rows);
            Assert.Equal(0, shown.Service.SaveExceptionsCalls);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheExceptionsListShowsTheSavedEntries()
    {
        FakeIpInfoService service = WithDataset();
        service.Exceptions = Exceptions(2);
        Shown shown = await ShowAsync(service);
        try
        {
            SelectTab(shown, SettingsTab.Exceptions);
            Assert.Equal(2, shown.Find<ItemsControl>("ExceptionItems").ItemCount);
            Assert.False(shown.Find<TextBlock>("ExceptionsEmpty").IsVisible);
            Assert.Equal("2 exceptions", shown.Find<TextBlock>("ExceptionsCountText").Text);
            Assert.Equal(216d, shown.Find<Border>("ExceptionsListCard").Bounds.Height);
            // Each row's remove button is icon-only, so it has a name and a tooltip
            Button remove = shown.Find<ItemsControl>("ExceptionItems").GetVisualDescendants().OfType<Button>().First();
            Assert.Equal(AppText.ExceptionRemoveName("192.0.0.0/24"), AutomationProperties.GetName(remove));
            Assert.NotNull(ToolTip.GetTip(remove));
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheExceptionsEditorShowsTheWarningWhenTheListIsUnreadable()
    {
        FakeIpInfoService service = WithDataset();
        service.Exceptions = ExceptionList.Unreadable;
        Shown shown = await ShowAsync(service);
        try
        {
            TextBlock feedback = shown.Find<TextBlock>("FeedbackTextBlock");
            Assert.Equal(AppText.ExceptionsUnreadableWarning, feedback.Text);
            Assert.Contains("critical", feedback.Classes);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    // Add is no default button on any page; Enter adds only from the network and note boxes, and Search stays
    // Lookup's default
    [AvaloniaFact]
    public async Task EnterAddsOnlyFromTheExceptionBoxes()
    {
        Shown shown = await ShowAsync(navigate: false);
        try
        {
            foreach (string item in new[] { "NavLookup", "NavGoogleCloud", "NavAzure", "NavAws", "NavCloudSearch", "NavAbuseIpDb", "NavSettings", "NavLookup" })
            {
                Navigate(shown, item);
                Assert.False(shown.Find<Button>("AddExceptionButton").IsDefault);
                Assert.Equal(item == "NavLookup", shown.Find<Button>("SearchButton").IsDefault);
            }

            Navigate(shown, "NavSettings");
            TextBlock feedback = shown.Find<TextBlock>("FeedbackTextBlock");
            shown.Page.Exceptions.NetworkText = "203.0.113.0/24";
            Settle(shown.Window);

            // Enter in a number box or on a check box neither adds the half-typed network nor touches its line
            foreach ((string name, SettingsTab tab) in new[]
                     {
                         ("AbuseIpDbKeepDaysBox", SettingsTab.Feeds), ("IPv6EnabledBox", SettingsTab.General),
                         ("FortigateEnabledBox", SettingsTab.Feeds),
                     })
            {
                SelectTab(shown, tab);
                Control control = shown.Find<Control>(name);
                if (control is NumericUpDown number)
                    number.GetVisualDescendants().OfType<TextBox>().First().Focus();
                else
                    control.Focus();
                PressEnter(shown.Window);
                Settle(shown.Window);

                Assert.Empty(shown.Page.Exceptions.Rows);
                Assert.Equal("", shown.Page.Exceptions.FeedbackText);
                Assert.Contains("placeholder", feedback.Classes);
                Assert.Equal("203.0.113.0/24", shown.Find<TextBox>("NetworkBox").Text);
            }

            // Enter in the note box adds the network in the other box
            SelectTab(shown, SettingsTab.Exceptions);
            shown.Find<TextBox>("NoteBox").Focus();
            shown.Window.KeyTextInput("Head office");
            PressEnter(shown.Window);
            Settle(shown.Window);

            ExceptionRow row = Assert.Single(shown.Page.Exceptions.Rows);
            Assert.Equal("203.0.113.0/24", row.NetworkText);
            Assert.Equal("Head office", row.NoteText);
            Assert.Equal(AppText.ExceptionAdded("203.0.113.0/24"), feedback.Text);
            Assert.Equal(0, shown.Service.SaveExceptionsCalls);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    // A save loads the saved values back into the form, so nothing can be typed while one runs
    [AvaloniaFact]
    public async Task TheInputsAreOffWhileASaveRuns()
    {
        FakeIpInfoService service = WithDataset();
        service.SaveExceptionsPending = new TaskCompletionSource();
        Shown shown = await ShowAsync(service);
        try
        {
            string[] inputs = ["IPv6EnabledBox", "AbuseIpDbKeepDaysBox", "UseDefaultButton", "NetworkBox", "NoteBox", "AddExceptionButton"];
            Assert.All(inputs, name => Assert.True(shown.Find<Control>(name).IsEffectivelyEnabled, name));
            shown.Page.Exceptions.NetworkText = "203.0.113.0/24";

            Task save = shown.Page.SaveCommand.ExecuteAsync(null);
            Settle(shown.Window);

            Assert.True(shown.Page.IsWorking);
            Assert.All(inputs, name => Assert.False(shown.Find<Control>(name).IsEffectivelyEnabled, name));

            service.SaveExceptionsPending.SetResult();
            await save;
            Settle(shown.Window);

            Assert.All(inputs, name => Assert.True(shown.Find<Control>(name).IsEffectivelyEnabled, name));
            Assert.Equal(AppText.ExceptionsSaved(1), shown.Page.SettingsStatusText);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    // Each line is measured on its own tab; the save bar's line shows on every tab
    [AvaloniaFact]
    public async Task EveryStatusLineKeepsItsHeight()
    {
        var ui = new FakeUi { ConfirmResult = true, TokenToReturn = "new-token" };
        Shown shown = await ShowAsync(ui: ui);
        try
        {
            (string Name, SettingsTab Tab, double Height)[] lines =
            [
                ("SettingsStatus", SettingsTab.General, 32), ("KeysStatus", SettingsTab.Keys, 18),
                ("FeedbackTextBlock", SettingsTab.Exceptions, 18), ("BlobQueueElsewhere", SettingsTab.Publishing, 18),
            ];
            ScrollViewer page = shown.Find<ScrollViewer>("SettingsScroll");
            Dictionary<SettingsTab, double> extentsBefore = new();
            foreach (SettingsTab tab in Enum.GetValues<SettingsTab>())
            {
                SelectTab(shown, tab);
                extentsBefore[tab] = page.Extent.Height;
            }

            foreach ((string name, SettingsTab tab, double height) in lines)
            {
                SelectTab(shown, tab);
                TextBlock line = shown.Find<TextBlock>(name);
                Assert.True(name == "BlobQueueElsewhere" || line.Text is "", name);
                Assert.Contains("placeholder", line.Classes);
                Assert.Equal(height, line.Bounds.Height);
            }

            SelectTab(shown, SettingsTab.Publishing);
            TextBlock queue = shown.Find<TextBlock>("BlobQueueElsewhere");
            Assert.Equal(shown.Page.BlobQueueText, queue.Text);
            Assert.Equal(shown.Page.BlobQueueText, ToolTip.GetTip(queue));

            TextBlock readLinkNote = shown.Find<TextBlock>("BlobReadLinkNote");
            TextBlock readLinkResult = shown.Find<TextBlock>("BlobReadLinkResult");
            Assert.Equal("", readLinkResult.Text);
            Assert.Contains("placeholder", readLinkResult.Classes);
            Assert.Equal(32d, readLinkResult.Bounds.Height);
            Assert.Equal((2, TextWrapping.Wrap, TextTrimming.CharacterEllipsis),
                (readLinkResult.MaxLines, readLinkResult.TextWrapping, readLinkResult.TextTrimming));
            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(readLinkResult));
            Border blobStatus = shown.Find<Border>("BlobStatus");
            TextBlock blobTitle = shown.Find<TextBlock>("BlobResultTitle");
            TextBlock blobDetail = shown.Find<TextBlock>("BlobResultDetail");
            Button test = shown.Find<Button>("TestBlobLinkButton");
            Assert.Contains("placeholder", readLinkNote.Classes);
            Assert.Equal(32d, readLinkNote.Bounds.Height);
            Assert.Equal((2, TextWrapping.Wrap, TextTrimming.CharacterEllipsis),
                (readLinkNote.MaxLines, readLinkNote.TextWrapping, readLinkNote.TextTrimming));

            // Never hidden or blank: with nothing done yet it shows the state that lasts
            Assert.Contains("infobar", blobStatus.Classes);
            Assert.DoesNotContain("placeholder", blobStatus.Classes);
            Assert.Equal(80d, blobStatus.Bounds.Height);
            Assert.Equal((shown.Page.BlobResultTitle, shown.Page.BlobResultDetail), (blobTitle.Text, blobDetail.Text));
            Assert.True(blobTitle.Text is { Length: > 0 });
            Assert.Equal(shown.Page.BlobResultDetail, ToolTip.GetTip(blobDetail));
            Assert.Equal((2, TextWrapping.Wrap, TextTrimming.CharacterEllipsis),
                (blobDetail.MaxLines, blobDetail.TextWrapping, blobDetail.TextTrimming));
            Assert.Contains("body-strong", blobTitle.Classes);
            Assert.Contains("small", blobDetail.Classes);
            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(blobTitle));
            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(blobDetail));
            Assert.Equal(AppText.TestBlobLink, test.Content);
            Assert.Equal((shown.Page.IsBlobResultSuccess, shown.Page.IsBlobResultWarning, shown.Page.IsBlobResultError),
                (blobStatus.Classes.Contains("success"), blobStatus.Classes.Contains("warning"), blobStatus.Classes.Contains("error")));

            shown.Page.Settings.AbuseIpDbKeepDays = 60;
            shown.Page.Exceptions.NetworkText = "203.0.113.0/24";
            shown.Page.AddExceptionCommand.Execute(null);
            await shown.Page.ResetTokenCommand.ExecuteAsync(null);
            ui.BlobLinkAnswers.Enqueue("blob-upload-sentinel-0123456789");
            shown.Blob.HasQueueElsewhere = true;
            await shown.Page.SetBlobLinkCommand.ExecuteAsync(null);
            // A read link save leaves the bar on the container's state, here a public one
            shown.Blob.CurrentStatus = new BlobContainerStatus(BlobAccessState.Public, DateTimeOffset.UnixEpoch);
            shown.Page.RefreshKeyTexts();
            ui.ReadLinkAnswers.Enqueue("https://pmfacct.blob.core.windows.net/feeds?sv=2026-04-06&sr=c&sp=r&se=2099-01-01&sig=a");
            await shown.Page.SetReadLinkCommand.ExecuteAsync(null);
            shown.Blob.SameAsUploadLink = true;
            shown.Page.RefreshKeyTexts();
            SelectTab(shown, SettingsTab.Publishing);

            Assert.DoesNotContain("placeholder", readLinkNote.Classes);
            Assert.Contains("critical", readLinkNote.Classes);
            Assert.Equal(32d, readLinkNote.Bounds.Height);
            Assert.True(readLinkNote.Text is { Length: > 0 });
            Assert.Equal(readLinkNote.Text, ToolTip.GetTip(readLinkNote));
            Assert.Equal("Container public", blobTitle.Text);
            Assert.Contains("error", blobStatus.Classes);
            Assert.DoesNotContain("success", blobStatus.Classes);
            Assert.Equal(AppText.BlobReadLinkSavedLine, readLinkResult.Text);
            Assert.Equal(AppText.BlobReadLinkSavedLine, ToolTip.GetTip(readLinkResult));
            Assert.DoesNotContain("placeholder", readLinkResult.Classes);
            Assert.DoesNotContain("critical", readLinkResult.Classes);
            Assert.Equal(32d, readLinkResult.Bounds.Height);
            Assert.Equal(80d, blobStatus.Bounds.Height);

            // The Test button reads Testing while a test runs, and the bar says so in the info tone
            shown.Blob.TestGate = new TaskCompletionSource();
            TaskCompletionSource testGate = shown.Blob.TestGate;
            Task run = shown.Page.TestBlobLinkCommand.ExecuteAsync(null);
            Settle(shown.Window);
            Assert.Equal(AppText.TestingBlobLink, test.Content);
            Assert.Equal(AppText.BlobTesting, blobTitle.Text);
            Assert.DoesNotContain("success", blobStatus.Classes);
            Assert.DoesNotContain("warning", blobStatus.Classes);
            Assert.DoesNotContain("error", blobStatus.Classes);
            Assert.Equal(80d, blobStatus.Bounds.Height);
            testGate.SetResult();
            await run;
            Settle(shown.Window);
            Assert.Equal(AppText.TestBlobLink, test.Content);
            Assert.Equal(80d, blobStatus.Bounds.Height);

            foreach ((string name, SettingsTab tab, double height) in lines)
            {
                SelectTab(shown, tab);
                TextBlock line = shown.Find<TextBlock>(name);
                Assert.True(line.Text is { Length: > 0 }, name);
                Assert.DoesNotContain("placeholder", line.Classes);
                Assert.Equal(height, line.Bounds.Height);
            }

            Assert.Equal(AppText.TokenSaved, shown.Find<TextBlock>("KeysStatus").Text);
            foreach (SettingsTab tab in Enum.GetValues<SettingsTab>())
            {
                SelectTab(shown, tab);
                Assert.Equal(extentsBefore[tab], page.Extent.Height);
            }
        }
        finally
        {
            shown.Window.Close();
        }
    }

    // ----- the keys -----

    [AvaloniaFact]
    public async Task TheKeysCardShowsWhetherEachKeyIsSaved()
    {
        var abuse = new FakeAbuseIpDbService { HasKey = true };
        Shown shown = await ShowAsync(abuse: abuse);
        try
        {
            Assert.Equal(AppText.TokenSavedStatus, shown.Find<TextBlock>("TokenStatus").Text);
            Assert.Equal(AppText.AbuseKeySavedStatus, shown.Find<TextBlock>("AbuseKeyStatus").Text);
            Assert.True(shown.Find<Button>("ResetTokenButton").IsEffectivelyEnabled);
            Assert.True(shown.Find<Button>("SetAbuseKeyButton").IsEffectivelyEnabled);
            Assert.True(shown.Find<Button>("RemoveAbuseKeyButton").IsEffectivelyEnabled);

            shown.Service.HasToken = false;
            abuse.HasKey = false;
            shown.Page.Reload();
            Settle(shown.Window);

            Assert.Equal(AppText.NoTokenStatus, shown.Find<TextBlock>("TokenStatus").Text);
            Assert.Equal(AppText.NoAbuseKeyStatus, shown.Find<TextBlock>("AbuseKeyStatus").Text);
            Assert.False(shown.Find<Button>("RemoveAbuseKeyButton").IsEffectivelyEnabled);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task WithoutAbuseIpDbTheKeyButtonsAreDisabledAndTheRowSaysWhy()
    {
        Shown shown = await ShowAsync(abuse: null);
        try
        {
            Assert.Equal(AppText.AbuseKeysUnavailable, shown.Find<TextBlock>("AbuseKeyStatus").Text);
            Assert.False(shown.Find<Button>("SetAbuseKeyButton").IsEffectivelyEnabled);
            Assert.False(shown.Find<Button>("RemoveAbuseKeyButton").IsEffectivelyEnabled);
            Assert.True(shown.Find<Button>("ResetTokenButton").IsEffectivelyEnabled);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    // ----- Blob Storage -----

    [AvaloniaFact]
    public async Task TheBlobCardHoldsTheTestResultUnderTheTestRowAndItsButtonsFollowTheLink()
    {
        Shown shown = await ShowAsync();
        try
        {
            SelectTab(shown, SettingsTab.Publishing);
            Assert.Equal(AppText.NoBlobLinkStatus, shown.Find<TextBlock>("BlobLinkStatus").Text);
            Assert.True(shown.Find<Button>("SetBlobLinkButton").IsEffectivelyEnabled);
            Assert.False(shown.Find<Button>("RemoveBlobLinkButton").IsEffectivelyEnabled);
            Assert.False(shown.Find<Button>("TestBlobLinkButton").IsEffectivelyEnabled);
            Assert.Equal(AppText.SetBlobLink, shown.Find<Button>("SetBlobLinkButton").Content);
            Assert.False(shown.Find<Button>("SetBlobLinkButton").IsDefault);

            Border card = shown.Find<Border>("BlobCard");
            Border status = shown.Find<Border>("BlobStatus");
            Button test = shown.Find<Button>("TestBlobLinkButton");
            Assert.Contains(card, status.GetVisualAncestors());
            Assert.Contains(card, test.GetVisualAncestors());
            Assert.True(BoundsIn(test, shown.Window).Bottom < BoundsIn(status, shown.Window).Top,
                "The Test result is not under the Test row.");

            shown.Blob.HasUploadLink = true;
            shown.Page.RefreshKeyTexts();
            Settle(shown.Window);

            Assert.Equal(AppText.BlobLinkSavedStatus, shown.Find<TextBlock>("BlobLinkStatus").Text);
            Assert.True(shown.Find<Button>("RemoveBlobLinkButton").IsEffectivelyEnabled);
            Assert.True(shown.Find<Button>("TestBlobLinkButton").IsEffectivelyEnabled);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheSavedReadLinkIsMonoTextWithItsButtonInTheBlobCardUnderTheResult()
    {
        Shown shown = await ShowAsync();
        try
        {
            SelectTab(shown, SettingsTab.Publishing);
            TextBlock text = shown.Find<TextBlock>("BlobReadLinkText");
            Button button = shown.Find<Button>("SetReadLinkButton");
            Border card = shown.Find<Border>("BlobCard");
            Assert.Contains("mono", text.Classes);
            Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, text.TextTrimming);
            Assert.Equal(AppText.NoReadLinkSaved, text.Text);
            Assert.Equal(AppText.NoReadLinkSaved, ToolTip.GetTip(text));
            Assert.Equal(AppText.BlobReadLinkName, AutomationProperties.GetName(text));
            Assert.Equal(AppText.SetReadLink, button.Content);
            Assert.Same(shown.Page.SetReadLinkCommand, button.Command);
            Assert.Contains(card, text.GetVisualAncestors());
            Assert.Contains(card, button.GetVisualAncestors());
            Assert.True(BoundsIn(shown.Find<Border>("BlobStatus"), shown.Window).Bottom < BoundsIn(text, shown.Window).Top);
            Assert.True(BoundsIn(card, shown.Window).Bottom < BoundsIn(shown.Find<Border>("RefreshAllCard"), shown.Window).Top);

            string link = "https://pmfacct.blob.core.windows.net/feeds?sv=2026-04-06&sr=c&sp=r&se=2099-01-01&sig=a";
            shown.Ui.ReadLinkAnswers.Enqueue(link);
            await shown.Page.SetReadLinkCommand.ExecuteAsync(null);
            Settle(shown.Window);
            Assert.Equal(link, text.Text);
            Assert.Equal(link, ToolTip.GetTip(text));
            Assert.False(shown.Find<Button>("SettingsSaveButton").IsEffectivelyEnabled);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    // ----- the frame -----

    // The frame drops its minimum while Settings shows, so only SettingsScroll scrolls, and only a tab taller than it
    [AvaloniaFact]
    public async Task OnEveryTabThePageFillsTheFrameAndKeepsClearOfTheScrollBar()
    {
        (SettingsTab Tab, string[] Names)[] edges =
        [
            (SettingsTab.General, ["SettingsCard", "UseDefaultButton", "IPv6PrefixBox"]),
            (SettingsTab.Feeds, ["FeedsCard", "FeedTypesSection", "AbuseIpDbKeepDaysBox"]),
            (SettingsTab.Publishing,
                ["BlobCard", "RemoveBlobLinkButton", "BlobStatus", "SetReadLinkButton", "BlobReadLinkNote", "RefreshAllEveryHoursBox"]),
            (SettingsTab.Keys, ["KeysCard", "RemoveAbuseKeyButton"]),
            (SettingsTab.Exceptions, ["ExceptionsEditor", "AddExceptionButton", "ExceptionsListCard"]),
        ];
        foreach ((double width, double height) in new[] { (1280d, 880d), (960d, 600d) })
        {
            Shown shown = await ShowAsync(width: width, height: height);
            try
            {
                ScrollViewer frame = shown.Find<ScrollViewer>("PageScroll");
                ScrollViewer page = shown.Find<ScrollViewer>("SettingsScroll");
                Border pageFrame = shown.Find<Border>("PageFrame");
                Assert.Equal(0d, pageFrame.MinHeight);
                foreach ((SettingsTab tab, string[] names) in edges)
                {
                    SelectTab(shown, tab);
                    Assert.True(Math.Abs(frame.Extent.Height - frame.Viewport.Height) < 0.5,
                        $"{width}x{height} {tab}: the frame is {frame.Extent.Height} px high in a {frame.Viewport.Height} px viewport.");
                    foreach (string name in names)
                    {
                        Rect bounds = BoundsIn(shown.Find<Control>(name), page);
                        Assert.True(bounds.Width > 0, $"{width}x{height} {tab}: {name} is not shown.");
                        Assert.True(bounds.Right <= page.Viewport.Width - 16 + 0.5,
                            $"{width}x{height} {tab}: {name} runs under the scroll bar.");
                    }
                }

                Navigate(shown, "NavLookup");
                Assert.Equal(598d, pageFrame.MinHeight);
                Navigate(shown, "NavSettings");
                Assert.Equal(0d, pageFrame.MinHeight);
            }
            finally
            {
                shown.Window.Close();
            }
        }
    }

    // ----- the tabs and the save bar -----

    [AvaloniaFact]
    public async Task EachTabShowsOnlyItsOwnPanelAndControls()
    {
        Shown shown = await ShowAsync();
        try
        {
            ListBox strip = shown.Find<ListBox>("SettingsTabs");
            Assert.Equal(SettingsTab.General, shown.Page.SelectedTab);
            foreach ((SettingsTab tab, _, _) in Tabs)
            {
                SelectTab(shown, tab);
                Assert.Equal((int)tab, strip.SelectedIndex);
                Assert.True(strip.IsEffectivelyVisible, tab.ToString());
                Assert.True(shown.Find<Border>("SettingsSaveBar").IsEffectivelyVisible, tab.ToString());
                foreach ((SettingsTab other, string panel, string[] controls) in Tabs)
                {
                    bool own = other == tab;
                    Assert.Equal(own, shown.Find<Control>(panel).IsVisible);
                    foreach (string name in controls)
                    {
                        Control control = shown.Find<Control>(name);
                        Assert.True(own == control.IsEffectivelyVisible, $"{tab}: {name}");
                        if (own)
                        {
                            Assert.True(control.Bounds.Height > 0, $"{tab}: {name} has no height.");
                        }
                    }
                }
            }
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheTabStripIsNamedAlwaysHasOneSelectedAndTheArrowKeysMoveIt()
    {
        Shown shown = await ShowAsync();
        try
        {
            ListBox strip = shown.Find<ListBox>("SettingsTabs");
            Assert.Contains("tabs", strip.Classes);
            Assert.Equal(AppText.SettingsTabsName, AutomationProperties.GetName(strip));
            Assert.Equal(SelectionMode.AlwaysSelected, strip.SelectionMode);
            string[] labels =
            [
                AppText.SettingsTabGeneral, AppText.SettingsTabFeeds, AppText.SettingsTabPublishing, AppText.SettingsTabKeys,
                AppText.SettingsTabExceptions,
            ];
            Assert.Equal(labels, strip.Items.Cast<ListBoxItem>().Select(item => item.Content as string).ToArray());
            Assert.Equal(Enum.GetValues<SettingsTab>().Length, strip.ItemCount);

            shown.Find<ListBoxItem>("TabGeneral").Focus();
            Settle(shown.Window);
            PressKey(shown.Window, Key.Right, PhysicalKey.ArrowRight);
            Assert.Equal(SettingsTab.Feeds, shown.Page.SelectedTab);
            Assert.True(shown.Find<Control>("FeedsPanel").IsVisible);
            Assert.True(shown.Find<ListBoxItem>("TabFeeds").IsFocused);

            PressKey(shown.Window, Key.Right, PhysicalKey.ArrowRight);
            PressKey(shown.Window, Key.Right, PhysicalKey.ArrowRight);
            Assert.Equal(SettingsTab.Keys, shown.Page.SelectedTab);
            PressKey(shown.Window, Key.Left, PhysicalKey.ArrowLeft);
            Assert.Equal(SettingsTab.Publishing, shown.Page.SelectedTab);
            Assert.True(shown.Find<Control>("PublishingPanel").IsVisible);
            Assert.Same(shown.Find<ListBoxItem>("TabPublishing"), strip.SelectedItem);

            // A click on the selected item leaves it selected
            Point centre = shown.Find<ListBoxItem>("TabPublishing")
                .TranslatePoint(new Point(10, 10), shown.Window)!.Value;
            shown.Window.MouseDown(centre, MouseButton.Left);
            shown.Window.MouseUp(centre, MouseButton.Left);
            Settle(shown.Window);
            Assert.Equal(SettingsTab.Publishing, shown.Page.SelectedTab);
            Assert.Equal((int)SettingsTab.Publishing, strip.SelectedIndex);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ATabSwitchKeepsTheEditsAndTheLineAndMovesNoFocus()
    {
        Shown shown = await ShowAsync();
        try
        {
            SelectTab(shown, SettingsTab.Feeds);
            NumericUpDown keepDays = shown.Find<NumericUpDown>("AbuseIpDbKeepDaysBox");
            keepDays.Value = 60;
            SelectTab(shown, SettingsTab.Exceptions);
            TextBox network = shown.Find<TextBox>("NetworkBox");
            network.Focus();
            shown.Window.KeyTextInput("203.0.113.0/24");
            Settle(shown.Window);
            TextBlock status = shown.Find<TextBlock>("SettingsStatus");
            TextBlock mark = shown.Find<TextBlock>("NavSettingsMark");
            ListBoxItem item = shown.Find<ListBoxItem>("TabExceptions");
            item.Focus();
            Settle(shown.Window);

            foreach (SettingsTab tab in new[] { SettingsTab.General, SettingsTab.Keys, SettingsTab.Publishing, SettingsTab.Feeds })
            {
                SelectTab(shown, tab);
                Assert.Same(item, shown.Window.FocusManager!.GetFocusedElement());
                Assert.True(shown.Page.HasUnsavedChanges, tab.ToString());
                Assert.Equal(AppText.ChangesNotSaved, status.Text);
                Assert.DoesNotContain("placeholder", status.Classes);
                Assert.DoesNotContain("placeholder", mark.Classes);
                Assert.Equal(60, shown.Page.Settings.AbuseIpDbKeepDays);
                Assert.Equal("203.0.113.0/24", network.Text);
            }

            Assert.Equal(60m, keepDays.Value);
            Assert.Equal(0, shown.Service.SaveSettingsCalls);
            Assert.Equal(0, shown.Service.SaveExceptionsCalls);
        }
        finally
        {
            shown.Page.RevertCommand.Execute(null);
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task EachTabOpensAtTheTopWhetherClickedOrSentTo()
    {
        Shown shown = await ShowAsync(width: 960, height: 600);
        try
        {
            ScrollViewer page = shown.Find<ScrollViewer>("SettingsScroll");
            SelectTab(shown, SettingsTab.Feeds);
            Assert.True(page.Extent.Height > page.Viewport.Height, "The Feeds tab doesn't scroll at 960x600.");

            // Sent to the tab already selected, as Configure feeds' Open Settings does
            page.Offset = new Vector(0, page.Extent.Height - page.Viewport.Height);
            Settle(shown.Window);
            Assert.True(page.Offset.Y > 0);
            shown.Window.ShowSettingsPage(SettingsTab.Feeds);
            Settle(shown.Window);
            Assert.Equal(SettingsTab.Feeds, shown.Page.SelectedTab);
            Assert.Equal(default, page.Offset);

            // A click in the strip
            page.Offset = new Vector(0, page.Extent.Height - page.Viewport.Height);
            Settle(shown.Window);
            Assert.True(page.Offset.Y > 0);
            shown.Find<ListBox>("SettingsTabs").SelectedItem = shown.Find<ListBoxItem>("TabExceptions");
            Settle(shown.Window);
            Assert.Equal(SettingsTab.Exceptions, shown.Page.SelectedTab);
            Assert.Equal(default, page.Offset);

            // Sent to another tab from another page
            SelectTab(shown, SettingsTab.Publishing);
            page.Offset = new Vector(0, page.Extent.Height - page.Viewport.Height);
            Settle(shown.Window);
            Assert.True(page.Offset.Y > 0, "The Publishing tab doesn't scroll at 960x600.");
            Navigate(shown, "NavLookup");
            shown.Window.ShowSettingsPage(SettingsTab.Feeds);
            Settle(shown.Window);
            Assert.Equal(default, page.Offset);
        }
        finally
        {
            shown.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheSaveBarStaysInTheWindowOutsideTheScrollOnEveryTab()
    {
        Shown shown = await ShowAsync(width: 960, height: 600);
        try
        {
            Border bar = shown.Find<Border>("SettingsSaveBar");
            ScrollViewer page = shown.Find<ScrollViewer>("SettingsScroll");
            TextBlock status = shown.Find<TextBlock>("SettingsStatus");
            Assert.Contains("savebar", bar.Classes);
            Assert.DoesNotContain(page, bar.GetVisualAncestors());
            Assert.Contains(bar, status.GetVisualAncestors());
            foreach (string name in new[] { "SettingsSaveButton", "SettingsRevertButton" })
            {
                Button button = shown.Find<Button>(name);
                Assert.Contains(bar, button.GetVisualAncestors());
                Assert.Equal(88d, button.MinWidth);
                Assert.DoesNotContain("accent", button.Classes);
                Assert.False(button.IsDefault, name);
            }

            Assert.Equal((32d, 2, TextWrapping.Wrap, TextTrimming.CharacterEllipsis),
                (status.Height, status.MaxLines, status.TextWrapping, status.TextTrimming));
            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(status));

            foreach (SettingsTab tab in Enum.GetValues<SettingsTab>())
            {
                SelectTab(shown, tab);
                Assert.Equal(default, page.Offset);
                Rect before = BoundsIn(bar, shown.Window);
                Assert.True(before.Top >= 0 && before.Bottom <= shown.Window.Bounds.Height + 0.5
                            && before.Right <= shown.Window.Bounds.Width + 0.5,
                    $"{tab}: the bar at {before} is outside the {shown.Window.Bounds.Size} window.");
                Assert.True(BoundsIn(page, shown.Window).Bottom <= before.Top + 0.5, $"{tab}: the panel runs under the bar.");
                Assert.Equal(32d, status.Bounds.Height);

                page.Offset = new Vector(0, Math.Max(0, page.Extent.Height - page.Viewport.Height));
                Settle(shown.Window);
                Assert.Equal(before, BoundsIn(bar, shown.Window));
            }
        }
        finally
        {
            shown.Window.Close();
        }
    }
}
