using PoorMansFeed.Core;
using PoorMansFeed.Core.AbuseIpDb;
using PoorMansFeed.Core.Aws;
using PoorMansFeed.Core.Azure;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.CloudFeeds;
using PoorMansFeed.Core.FeedExceptions;
using PoorMansFeed.Core.ModSecurity;
using GraphiteUi;

namespace PoorMansFeed.Tests;

/// <summary>
/// Scripted core service. Every result is settable. A gate (CheckGate, UpdateGate, SearchGate, ExportGate) holds the
/// NEXT call of that kind until its TaskCompletionSource completes, and honours the call's cancellation token.
/// </summary>
internal sealed class FakeIpInfoService : IIpInfoService
{
    public string DataFolder { get; set; } = Path.Combine(Path.GetTempPath(), "ipinfo-fake-data");
    // An upgraded install, with FortiGate ticked; a test of no feed type sets the settings itself
    private UserSettings _settings = new() { WriteFortigateFeeds = true };

    /// <summary>
    /// The settings; each read of the getter is counted in <see cref="SettingsReads"/>, and throws
    /// <see cref="SettingsFailure"/> when it is set.
    /// </summary>
    public UserSettings Settings
    {
        get
        {
            SettingsReads++;
            if (SettingsFailure is not null)
                throw SettingsFailure;
            return _settings;
        }
        set => _settings = value;
    }

    public int SettingsReads { get; private set; }

    /// <summary>When set, what the <see cref="Settings"/> getter throws.</summary>
    public Exception? SettingsFailure { get; set; }
    public bool HasToken { get; set; }
    public DatasetInfo? Dataset { get; set; }
    public ExceptionList Exceptions { get; set; } = ExceptionList.Empty;
    public IFeedRecords Records { get; set; } = FeedRecords.None;

    public StartupResult StartupResult { get; set; } = new(StartupFailure.None, null, false);
    public StartupResult StartFreshResult { get; set; } = new(StartupFailure.None, null, false);
    public StartupResult StartWithoutOldExceptionsResult { get; set; } = new(StartupFailure.None, null, false);
    /// <summary>Runs inside a Start fresh, before it answers; a test can read the view model's state from here.</summary>
    public Action? OnStartFresh { get; set; }
    /// <summary>When set, what a Start fresh throws.</summary>
    public Exception? StartFreshException { get; set; }
    public UpdateCheckResult CheckResult { get; set; } = new(UpdateCheckOutcome.UpToDate);
    public UpdateResult UpdateResult { get; set; } = new(UpdateFailure.None, false, null);
    public Func<string, int, SearchResult> SearchFunc { get; set; } = (_, _) => new SearchResult(SearchOutcome.NoResults, null, [], 0);
    public ExportPlan ExportPlan { get; set; } = new(0, "", []);
    public ExportResult ExportResult { get; set; } = new(ExportFailure.None, [], 0, 0);
    public string ResultsText { get; set; } = "";
    public bool SaveTokenResult { get; set; } = true;
    public bool ClearTokenResult { get; set; } = true;
    public bool SaveSettingsResult { get; set; } = true;
    public ExceptionsSaveOutcome SaveExceptionsResult { get; set; } = ExceptionsSaveOutcome.Saved;
    /// <summary>When set, an exceptions save waits for it before it returns, to test what happens meanwhile.</summary>
    public TaskCompletionSource? SaveExceptionsPending { get; set; }
    /// <summary>The answer to every rule id request; null gives each name the next id up from the first rule id.</summary>
    public ModSecurityRuleIdsResult? AssignRuleIdsResult { get; set; }
    /// <summary>When set, a rule id request waits for it before it returns, to test what happens meanwhile.</summary>
    public TaskCompletionSource? AssignRuleIdsPending { get; set; }

    /// <summary>Thrown by the next check or search, to test defensive handling.</summary>
    public Exception? CheckException { get; set; }
    public Exception? SearchException { get; set; }

    public TaskCompletionSource? CheckGate { get; set; }
    public TaskCompletionSource? UpdateGate { get; set; }
    public TaskCompletionSource? SearchGate { get; set; }
    public TaskCompletionSource? ExportGate { get; set; }
    public TaskCompletionSource? SaveTokenGate { get; set; }
    public TaskCompletionSource? ClearTokenGate { get; set; }
    /// <summary>When set, the next start-up step (a launch, a Start fresh or a Start without exceptions) is held until it completes.</summary>
    public TaskCompletionSource? InitializeGate { get; set; }
    public TaskCompletionSource? StartFreshGate { get; set; }
    public TaskCompletionSource? StartWithoutOldExceptionsGate { get; set; }

    /// <summary>Runs when an update starts, before its gate; a test can push progress from here.</summary>
    public Action<IProgress<UpdateProgress>?>? OnUpdateStarted { get; set; }

    /// <summary>The progress object the view model passed to the most recent update.</summary>
    public IProgress<UpdateProgress>? LastProgress { get; private set; }
    public IpInfoUpdatePolicy? LastPolicy { get; private set; }

    public int CheckCalls { get; private set; }
    public int UpdateCalls { get; private set; }
    public int SearchCalls { get; private set; }
    public int PrepareExportCalls { get; private set; }
    public int ExportCalls { get; private set; }
    public int ResultsTextCalls { get; private set; }
    public int SaveTokenCalls { get; private set; }
    public int ClearTokenCalls { get; private set; }
    public int SaveSettingsCalls { get; private set; }
    public int SaveExceptionsCalls { get; private set; }
    public int OverlapCalls { get; private set; }
    public int StartFreshCalls { get; private set; }
    public int StartWithoutOldExceptionsCalls { get; private set; }

    public Func<IReadOnlyList<CidrBlock>, OverlapResult>? OverlapFunc { get; set; }

    public IReadOnlyList<CidrBlock>? LastOverlapBlocks { get; private set; }

    public string? LastSearchInput { get; private set; }
    public int LastSearchLimit { get; private set; }
    public SearchQuery? LastExportQuery { get; private set; }
    public IReadOnlyCollection<string>? LastIncluded { get; private set; }
    public SearchQuery? LastResultsQuery { get; private set; }
    public string? SavedToken { get; private set; }
    public UserSettings? SavedSettings { get; private set; }
    public IReadOnlyList<ExceptionEntry>? SavedExceptions { get; private set; }
    public List<IReadOnlyList<string>> AssignRuleIdsCalls { get; } = [];

    public int InitializeCalls { get; private set; }

    /// <summary>Whether the token each start-up step was given had been cancelled by the time the step returned.</summary>
    public List<bool> StartStepTokensCancelled { get; } = [];

    public Task<StartupResult> InitializeAsync(CancellationToken ct)
    {
        InitializeCalls++;
        TaskCompletionSource? gate = InitializeGate;
        InitializeGate = null;
        return gate is null ? Task.FromResult(StartupResult) : HeldAsync(gate, () => StartupResult, ct);
    }

    public Task<StartupResult> StartFreshAsync(CancellationToken ct)
    {
        StartFreshCalls++;
        OnStartFresh?.Invoke();
        if (StartFreshException is { } failure)
            throw failure;
        TaskCompletionSource? gate = StartFreshGate;
        StartFreshGate = null;
        return gate is null ? Task.FromResult(StartFreshResult) : HeldAsync(gate, () => StartFreshResult, ct);
    }

    public Task<StartupResult> StartWithoutOldExceptionsAsync(CancellationToken ct)
    {
        StartWithoutOldExceptionsCalls++;
        TaskCompletionSource? gate = StartWithoutOldExceptionsGate;
        StartWithoutOldExceptionsGate = null;
        return gate is null
            ? Task.FromResult(StartWithoutOldExceptionsResult)
            : HeldAsync(gate, () => StartWithoutOldExceptionsResult, ct);
    }

    /// <summary>
    /// When set, a held step whose token was cancelled by its release throws OperationCanceledException, as the real
    /// start methods do for a cancel that lands before they observe the token on entry under their gate.
    /// </summary>
    public bool HeldStepThrowsWhenCancelled { get; set; }

    /// <summary>How many held steps threw OperationCanceledException.</summary>
    public int HeldStepsCancelled { get; private set; }

    // The real start methods observe the token once, on entry under their gate: a cancel before that throws, and a
    // cancel after it lets the step run to its end. Released, a held step does the one or the other.
    private async Task<StartupResult> HeldAsync(TaskCompletionSource gate, Func<StartupResult> result, CancellationToken ct)
    {
        await gate.Task;
        StartStepTokensCancelled.Add(ct.IsCancellationRequested);
        if (HeldStepThrowsWhenCancelled && ct.IsCancellationRequested)
        {
            HeldStepsCancelled++;
            throw new OperationCanceledException(ct);
        }

        return result();
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct)
    {
        CheckCalls++;
        if (CheckException is { } failure)
        {
            CheckException = null;
            throw failure;
        }

        TaskCompletionSource? gate = CheckGate;
        CheckGate = null;
        if (gate is not null)
        {
            await gate.Task.WaitAsync(ct);
        }

        return CheckResult;
    }

    public async Task<UpdateResult> UpdateDatasetAsync(IProgress<UpdateProgress>? progress, CancellationToken ct,
                                                       IpInfoUpdatePolicy? policy = null)
    {
        UpdateCalls++;
        LastProgress = progress;
        LastPolicy = policy;
        OnUpdateStarted?.Invoke(progress);
        TaskCompletionSource? gate = UpdateGate;
        UpdateGate = null;
        if (gate is not null)
        {
            await gate.Task.WaitAsync(ct);
        }

        ct.ThrowIfCancellationRequested();
        if (UpdateResult.Failure == UpdateFailure.None && !UpdateResult.AlreadyCurrent && UpdateResult.Dataset is not null)
        {
            Dataset = UpdateResult.Dataset;
        }

        return UpdateResult;
    }

    public async Task<SearchResult> SearchAsync(string input, int displayLimit, CancellationToken ct)
    {
        SearchCalls++;
        LastSearchInput = input;
        LastSearchLimit = displayLimit;
        if (SearchException is { } failure)
        {
            SearchException = null;
            throw failure;
        }

        TaskCompletionSource? gate = SearchGate;
        SearchGate = null;
        if (gate is not null)
        {
            await gate.Task.WaitAsync(ct);
        }

        return SearchFunc(input, displayLimit);
    }

    public Dictionary<uint, string> AsNames { get; } = [];

    public Task<IReadOnlyDictionary<uint, string>> FindAsNamesAsync(IReadOnlyCollection<uint> asns, CancellationToken ct)
    {
        IReadOnlyDictionary<uint, string> found = asns.Where(AsNames.ContainsKey).ToDictionary(asn => asn, asn => AsNames[asn]);
        return Task.FromResult(found);
    }

    public Task<OverlapResult> LookUpOverlapsAsync(IReadOnlyList<CidrBlock> blocks, CancellationToken ct)
    {
        OverlapCalls++;
        LastOverlapBlocks = blocks.ToArray();
        if (Dataset is null)
            return Task.FromResult(new OverlapResult(OverlapOutcome.NoDataset, [], null));

        if (OverlapFunc is not null)
            return Task.FromResult(OverlapFunc(blocks));

        IEnumerable<CidrBlock> asked = Settings.IPv6Enabled ? blocks : blocks.Where(block => !block.IsIpv6);
        var overlaps = asked.Select(block => new NetworkOverlap(block, [])).ToList();
        return Task.FromResult(new OverlapResult(OverlapOutcome.Found, overlaps, Dataset));
    }

    public Task<ExportPlan> PrepareExportAsync(SearchQuery query, CancellationToken ct)
    {
        PrepareExportCalls++;
        return Task.FromResult(ExportPlan);
    }

    public async Task<ExportResult> ExportAsync(SearchQuery query, IReadOnlyCollection<string> includedLargeNetworks, CancellationToken ct)
    {
        ExportCalls++;
        LastExportQuery = query;
        LastIncluded = includedLargeNetworks.ToArray();
        TaskCompletionSource? gate = ExportGate;
        ExportGate = null;
        if (gate is not null)
        {
            await gate.Task.WaitAsync(ct);
        }

        return ExportResult;
    }

    public Task<string> GetResultsTextAsync(SearchQuery query, CancellationToken ct)
    {
        ResultsTextCalls++;
        LastResultsQuery = query;
        return Task.FromResult(ResultsText);
    }

    public async Task<bool> SaveTokenAsync(string token)
    {
        SaveTokenCalls++;
        SavedToken = token;
        TaskCompletionSource? gate = SaveTokenGate;
        SaveTokenGate = null;
        if (gate is not null)
        {
            await gate.Task;
        }

        if (SaveTokenResult)
        {
            HasToken = true;
        }

        return SaveTokenResult;
    }

    public async Task<bool> ClearTokenAsync()
    {
        ClearTokenCalls++;
        TaskCompletionSource? gate = ClearTokenGate;
        ClearTokenGate = null;
        if (gate is not null)
        {
            await gate.Task;
        }

        if (ClearTokenResult)
        {
            HasToken = false;
        }

        return ClearTokenResult;
    }

    public Task<bool> SaveSettingsAsync(UserSettings settings)
    {
        SaveSettingsCalls++;
        SavedSettings = settings;
        if (SaveSettingsResult)
        {
            Settings = settings;
        }

        return Task.FromResult(SaveSettingsResult);
    }

    public Task<ExceptionsSaveOutcome> SaveExceptionsAsync(IReadOnlyList<ExceptionEntry> entries)
    {
        SaveExceptionsCalls++;
        SavedExceptions = entries;
        return SaveExceptionsPending is { } pending ? SaveExceptionsAfterAsync(pending) : Task.FromResult(FinishSaveExceptions(entries));

        async Task<ExceptionsSaveOutcome> SaveExceptionsAfterAsync(TaskCompletionSource gate)
        {
            await gate.Task;
            return FinishSaveExceptions(entries);
        }
    }

    public Task<ModSecurityRuleIdsResult> AssignModSecurityRuleIdsAsync(IReadOnlyList<string> fileNames, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fileNames);
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<ModSecurityRuleIdsResult>(ct);
        AssignRuleIdsCalls.Add([.. fileNames]);

        return AssignRuleIdsPending is { } pending ? AssignAfterAsync(pending) : Task.FromResult(FinishAssign(fileNames));

        async Task<ModSecurityRuleIdsResult> AssignAfterAsync(TaskCompletionSource gate)
        {
            await gate.Task;
            return FinishAssign(fileNames);
        }
    }

    private ModSecurityRuleIdsResult FinishAssign(IReadOnlyList<string> fileNames) =>
        AssignRuleIdsResult ?? new ModSecurityRuleIdsResult(ModSecurityRuleIdsFailure.None,
            [.. fileNames.Select((_, i) => Settings.ModSecurityFirstRuleId + i)]);

    private ExceptionsSaveOutcome FinishSaveExceptions(IReadOnlyList<ExceptionEntry> entries)
    {
        if (SaveExceptionsResult != ExceptionsSaveOutcome.Failed)
        {
            Exceptions = ExceptionList.Create(entries);
        }

        return SaveExceptionsResult;
    }

    public void Dispose()
    {
    }
}

/// <summary>Scripted window services. Records what the view model asked for; never opens a window.</summary>
internal sealed class FakeUi : IUiServices
{
    /// <summary>The answer to every confirmation.</summary>
    public bool ConfirmResult { get; set; } = true;
    /// <summary>Thrown by the next confirmation, after it is recorded, as a dialog that fails to show.</summary>
    public Exception? ConfirmException { get; set; }

    /// <summary>The token the token dialog returns; null = cancelled.</summary>
    public string? TokenToReturn { get; set; }

    /// <summary>When set, answers the token dialog in place of TokenToReturn, so a test can hold it or open a real window.</summary>
    public Func<TokenPromptReason, Task<string?>>? TokenPrompt { get; set; }

    /// <summary>The keys the AbuseIPDB key dialog returns, one per prompt; once empty, every prompt is cancelled.</summary>
    public Queue<string?> AbuseKeyAnswers { get; } = new();

    /// <summary>Answers the large-range dialog; the default cancels it.</summary>
    public Func<LargeRangePrompt, IReadOnlyList<string>?> LargeRangeAnswer { get; set; } = _ => null;

    /// <summary>When set, runs as the new addresses dialog, so a test can hold it open or make it fail; unset, it closes at once.</summary>
    public Func<NewAddressesPrompt, Task>? NewAddressesAnswer { get; set; }

    /// <summary>Runs as the rules dialog when set, so a test can hold it open or make it fail.</summary>
    public Func<ModSecurityRulesPrompt, Task>? ModSecurityRulesAnswer { get; set; }

    /// <summary>Runs as the Copy links dialog when set, so a test can press a row's Copy or make it fail.</summary>
    public Func<CopyLinksPrompt, Task>? CopyLinksAnswer { get; set; }

    /// <summary>The configure dialog's answer; Close by default, as Esc gives.</summary>
    public ConfigureFeedsChoice ConfigureFeedsAnswer { get; set; } = ConfigureFeedsChoice.Close;
    /// <summary>Thrown by the next configure dialog, after it is recorded, as a dialog that fails to show.</summary>
    public Exception? ConfigureFeedsException { get; set; }
    /// <summary>
    /// When set, the next configure dialog stays open until it completes, then answers ConfigureFeedsAnswer.
    /// </summary>
    public TaskCompletionSource? ConfigureFeedsGate { get; set; }
    public int ConfigureFeedsAsks { get; private set; }
    public int SettingsPageShows { get; private set; }
    /// <summary>The tab the last ShowSettingsPage asked for; null keeps the selected tab.</summary>
    public SettingsTab? LastSettingsTab { get; private set; }

    /// <summary>Runs while a dialog is "open", before it answers.</summary>
    public Action? OnDialogOpen { get; set; }

    /// <summary>When set, the AbuseIPDB key dialog fails to open after the prompt is recorded.</summary>
    public bool FailAbuseKeyPrompt { get; set; }

    /// <summary>
    /// The links the upload link dialog returns, one per prompt; once empty, every prompt is cancelled.
    /// </summary>
    public Queue<string?> BlobLinkAnswers { get; } = new();

    /// <summary>When set, the upload link dialog fails to open after the prompt is counted.</summary>
    public bool FailBlobLinkPrompt { get; set; }

    public int BlobLinkPrompts { get; private set; }

    /// <summary>
    /// The texts the read link dialog returns, one per prompt; once empty, every prompt is cancelled.
    /// </summary>
    public Queue<string?> ReadLinkAnswers { get; } = new();

    /// <summary>When set, the read link dialog fails to open after the prompt is counted.</summary>
    public bool FailReadLinkPrompt { get; set; }

    public int ReadLinkPrompts { get; private set; }

    /// <summary>The saved link and the upload link check each read link prompt was given, in order.</summary>
    public List<(string SavedReadLink, Func<BlobReadLink, bool>? IsUploadLink)> ReadLinkPromptArguments { get; } = [];

    /// <summary>The folder the folder picker returns; null = cancelled.</summary>
    public string? FolderToReturn { get; set; }

    /// <summary>When set, the folder picker fails to open after the prompt is recorded.</summary>
    public bool FailFolderPicker { get; set; }

    /// <summary>The start folder of each folder picker, in order.</summary>
    public List<string?> FolderPrompts { get; } = [];

    public bool FailClipboard { get; set; }
    public bool FailOpenFolder { get; set; }
    public bool FailOpenWebPage { get; set; }

    public string? ClipboardText { get; private set; }
    public List<string> OpenedFolders { get; } = [];
    public List<string> OpenedFiles { get; } = [];
    public List<WebPage> OpenedPages { get; } = [];
    public List<(string Title, string Message)> ClosingNotices { get; } = [];
    public int CloseCalls { get; private set; }
    public List<(string Title, string Message, string ConfirmText)> Confirms { get; } = [];
    /// <summary>When set, the next confirmation stays open until it completes, then answers ConfirmResult.</summary>
    public TaskCompletionSource? ConfirmGate { get; set; }
    public List<TokenPromptReason> TokenPrompts { get; } = [];

    /// <summary>Why each AbuseIPDB key prompt was asked, in order.</summary>
    public List<AbuseKeyAsk> AbuseKeyPrompts { get; } = [];
    public List<LargeRangePrompt> LargeRangePrompts { get; } = [];
    public List<NewAddressesPrompt> NewAddressesPrompts { get; } = [];
    public List<ModSecurityRulesPrompt> ModSecurityRulesPrompts { get; } = [];
    public List<CopyLinksPrompt> CopyLinksPrompts { get; } = [];

    public Task<bool> ConfirmAsync(string title, string message, string confirmText)
    {
        Confirms.Add((title, message, confirmText));
        if (ConfirmException is { } failure)
        {
            ConfirmException = null;
            throw failure;
        }

        OnDialogOpen?.Invoke();
        TaskCompletionSource? gate = ConfirmGate;
        ConfirmGate = null;
        return gate is null ? Task.FromResult(ConfirmResult) : AnswerWhenReleasedAsync(gate);
    }

    private async Task<bool> AnswerWhenReleasedAsync(TaskCompletionSource gate)
    {
        await gate.Task;
        return ConfirmResult;
    }

    public Task CopyTextAsync(string text)
    {
        if (FailClipboard)
        {
            throw new InvalidOperationException("clipboard unavailable");
        }

        ClipboardText = text;
        return Task.CompletedTask;
    }

    public Task OpenFolderAsync(string path)
    {
        if (FailOpenFolder)
        {
            throw new InvalidOperationException("no folder");
        }

        OpenedFolders.Add(path);
        return Task.CompletedTask;
    }

    public Task OpenFileAsync(string path)
    {
        OpenedFiles.Add(path);
        return Task.CompletedTask;
    }

    public Task OpenWebPageAsync(WebPage page)
    {
        if (FailOpenWebPage)
        {
            throw new InvalidOperationException("no browser");
        }

        OpenedPages.Add(page);
        return Task.CompletedTask;
    }

    public Task ShowClosingNoticeAsync(string title, string message)
    {
        ClosingNotices.Add((title, message));
        OnDialogOpen?.Invoke();
        return Task.CompletedTask;
    }

    public void CloseApplication() => CloseCalls++;

    public Task<string?> PromptForTokenAsync(TokenPromptReason reason)
    {
        TokenPrompts.Add(reason);
        OnDialogOpen?.Invoke();
        return TokenPrompt is { } prompt ? prompt(reason) : Task.FromResult(TokenToReturn);
    }

    public Task<string?> PromptForAbuseIpDbKeyAsync(AbuseKeyAsk why)
    {
        AbuseKeyPrompts.Add(why);
        if (FailAbuseKeyPrompt)
        {
            throw new InvalidOperationException("dialog failed");
        }

        OnDialogOpen?.Invoke();
        return Task.FromResult(AbuseKeyAnswers.TryDequeue(out string? key) ? key : null);
    }

    public Task<string?> PromptForBlobUploadLinkAsync()
    {
        BlobLinkPrompts++;
        if (FailBlobLinkPrompt)
        {
            throw new InvalidOperationException("dialog failed");
        }

        OnDialogOpen?.Invoke();
        return Task.FromResult(BlobLinkAnswers.TryDequeue(out string? link) ? link : null);
    }

    public Task<string?> PromptForBlobReadLinkAsync(string savedReadLink, Func<BlobReadLink, bool>? isUploadLink)
    {
        ReadLinkPrompts++;
        ReadLinkPromptArguments.Add((savedReadLink, isUploadLink));
        if (FailReadLinkPrompt)
        {
            throw new InvalidOperationException("dialog failed");
        }

        OnDialogOpen?.Invoke();
        return Task.FromResult(ReadLinkAnswers.TryDequeue(out string? link) ? link : null);
    }

    public Task<string?> ChooseFolderAsync(string? startFolder)
    {
        FolderPrompts.Add(startFolder);
        if (FailFolderPicker)
        {
            throw new InvalidOperationException("picker failed");
        }

        OnDialogOpen?.Invoke();
        return Task.FromResult(FolderToReturn);
    }

    public Task<IReadOnlyList<string>?> ChooseLargeRangesAsync(LargeRangePrompt prompt)
    {
        LargeRangePrompts.Add(prompt);
        OnDialogOpen?.Invoke();
        return Task.FromResult(LargeRangeAnswer(prompt));
    }

    public Task ShowNewAddressesAsync(NewAddressesPrompt prompt)
    {
        NewAddressesPrompts.Add(prompt);
        OnDialogOpen?.Invoke();
        return NewAddressesAnswer is { } answer ? answer(prompt) : Task.CompletedTask;
    }

    public Task ShowModSecurityRulesAsync(ModSecurityRulesPrompt prompt)
    {
        ModSecurityRulesPrompts.Add(prompt);
        OnDialogOpen?.Invoke();
        return ModSecurityRulesAnswer is { } answer ? answer(prompt) : Task.CompletedTask;
    }

    public Task ShowCopyLinksAsync(CopyLinksPrompt prompt)
    {
        CopyLinksPrompts.Add(prompt);
        OnDialogOpen?.Invoke();
        return CopyLinksAnswer is { } answer ? answer(prompt) : Task.CompletedTask;
    }

    public Task<ConfigureFeedsChoice> AskToConfigureFeedsAsync()
    {
        ConfigureFeedsAsks++;
        if (ConfigureFeedsException is { } failure)
        {
            ConfigureFeedsException = null;
            throw failure;
        }

        OnDialogOpen?.Invoke();
        TaskCompletionSource? gate = ConfigureFeedsGate;
        ConfigureFeedsGate = null;
        return gate is null ? Task.FromResult(ConfigureFeedsAnswer) : AnswerConfigureFeedsWhenReleasedAsync(gate);
    }

    private async Task<ConfigureFeedsChoice> AnswerConfigureFeedsWhenReleasedAsync(TaskCompletionSource gate)
    {
        await gate.Task;
        return ConfigureFeedsAnswer;
    }

    public void ShowSettingsPage(SettingsTab? tab = null)
    {
        SettingsPageShows++;
        LastSettingsTab = tab;
    }

    /// <summary>How many times the dataset update window was asked to show.</summary>
    public int DatasetUpdateShows { get; private set; }

    /// <summary>Runs inside each show, as the window would show before the update starts.</summary>
    public Action? OnDatasetUpdateShow { get; set; }

    public void ShowDatasetUpdate()
    {
        DatasetUpdateShows++;
        OnDatasetUpdateShow?.Invoke();
    }

    private readonly Queue<Action> _posted = new();

    /// <summary>Every action posted so far, run or not.</summary>
    public int PostedCount { get; private set; }

    public void PostToUiThread(Action action)
    {
        PostedCount++;
        _posted.Enqueue(action);
    }

    /// <summary>Runs the posted actions in order, those posted while it runs included.</summary>
    public void RunPosted()
    {
        while (_posted.TryDequeue(out Action? action))
            action();
    }
}

/// <summary>
/// The download accounting in memory. Every call to TryRecordAnswer is recorded in Writes, a failed one too; with
/// FailWrites it returns false and Current stays as it was, otherwise Current becomes Current.After(...).
/// </summary>
internal sealed class FakeAbuseAccounting : IAbuseAccounting
{
    public AbuseAccounting Current { get; set; } = AbuseAccounting.Empty;

    public bool IsAvailable { get; set; } = true;

    public bool FailWrites { get; set; }

    public List<(AbuseRateLimit RateLimit, DateTimeOffset AnsweredAt, bool CountDownload)> Writes { get; } = [];

    public bool TryRecordAnswer(AbuseRateLimit rateLimit, DateTimeOffset answeredAt, bool countDownload)
    {
        Writes.Add((rateLimit, answeredAt, countDownload));
        if (FailWrites)
            return false;

        Current = Current.After(rateLimit, answeredAt, countDownload);
        return true;
    }
}

/// <summary>
/// Scripted AbuseIPDB service. CheckHoldIgnoringCancel holds the next check without its token, so a check called off
/// meanwhile still returns its answer, as a real one whose answer was already in does.
/// </summary>
internal sealed class FakeAbuseIpDbService : IAbuseIpDbService
{
    public bool HasKey { get; set; }

    public Queue<AbuseCheckResult> CheckResults { get; } = new();
    public List<SearchQuery> CheckQueries { get; } = [];
    public int CheckCalls => CheckQueries.Count;
    public TaskCompletionSource? CheckGate { get; set; }
    public TaskCompletionSource? CheckHoldIgnoringCancel { get; set; }

    /// <summary>Thrown once by the next check, to test defensive handling.</summary>
    public Exception? CheckException { get; set; }

    public Queue<AbuseKeySave> SaveResults { get; } = new();
    public List<string> SavedKeys { get; } = [];
    public TaskCompletionSource? SaveGate { get; set; }

    public async Task<AbuseKeySave> SaveKeyAsync(string key)
    {
        SavedKeys.Add(key);
        Calls.Add(nameof(SaveKeyAsync));
        TaskCompletionSource? gate = SaveGate;
        SaveGate = null;
        if (gate is not null)
        {
            await gate.Task;
        }

        AbuseKeySave result = SaveResults.TryDequeue(out AbuseKeySave queued) ? queued : AbuseKeySave.Saved;
        if (result == AbuseKeySave.Saved)
        {
            HasKey = true;
        }

        return result;
    }

    /// <summary>Dequeued by each clear; none queued means the key is removed.</summary>
    public Queue<bool> ClearKeyResults { get; } = new();
    public int ClearKeyCalls { get; private set; }

    public Task<bool> ClearKeyAsync()
    {
        ClearKeyCalls++;
        Calls.Add(nameof(ClearKeyAsync));
        bool result = !ClearKeyResults.TryDequeue(out bool queued) || queued;
        HasKey = !result;
        return Task.FromResult(result);
    }

    public async Task<AbuseCheckResult> CheckAsync(SearchQuery query, CancellationToken ct)
    {
        CheckQueries.Add(query);
        Calls.Add(nameof(CheckAsync));
        if (CheckException is { } failure)
        {
            CheckException = null;
            throw failure;
        }

        TaskCompletionSource? gate = CheckGate;
        CheckGate = null;
        if (gate is not null)
        {
            await gate.Task.WaitAsync(ct);
        }

        TaskCompletionSource? hold = CheckHoldIgnoringCancel;
        CheckHoldIgnoringCancel = null;
        if (hold is not null)
        {
            await hold.Task;
        }

        return CheckResults.TryDequeue(out AbuseCheckResult? result)
            ? result
            : throw new InvalidOperationException("no check result queued");
    }

    /// <summary>Member names in call order: the list calls, the check and the key calls.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Each held once: the next call of its member awaits it with its own token, then the gate is cleared.</summary>
    public TaskCompletionSource? StatusGate { get; set; }
    public TaskCompletionSource? DownloadGate { get; set; }

    /// <summary>When set, the next download awaits DownloadGate without its token, as a merge already under way does;
    /// then it is cleared.</summary>
    public bool DownloadIgnoresToken { get; set; }
    public TaskCompletionSource? ClearGate { get; set; }
    public TaskCompletionSource? FeedGate { get; set; }
    public TaskCompletionSource? EmptyGate { get; set; }
    public TaskCompletionSource? NetworksGate { get; set; }

    /// <summary>The token each call was given, in call order.</summary>
    public List<CancellationToken> StatusTokens { get; } = [];
    public List<CancellationToken> DownloadTokens { get; } = [];
    public List<CancellationToken> ClearTokens { get; } = [];
    public List<CancellationToken> FeedTokens { get; } = [];
    public List<CancellationToken> EmptyTokens { get; } = [];
    public List<CancellationToken> NetworksTokens { get; } = [];

    private static async Task TakeGateAsync(TaskCompletionSource? gate, CancellationToken ct)
    {
        if (gate is not null)
        {
            await gate.Task.WaitAsync(ct);
        }
    }

    /// <summary>Dequeued by each status call; an empty queue gives a missing list.</summary>
    public Queue<AbuseListStatus> StatusResults { get; } = new();
    public int StatusCalls { get; private set; }

    /// <summary>Thrown once by the next status call, after its gate, to test defensive handling.</summary>
    public Exception? StatusException { get; set; }

    public Queue<AbuseDownloadResult> DownloadResults { get; } = new();
    public int DownloadCalls { get; private set; }

    /// <summary>Dequeued by each clear; an empty queue gives None.</summary>
    public Queue<AbuseIpDbFailure> ClearResults { get; } = new();
    public int ClearCalls { get; private set; }

    public async Task<AbuseListStatus> GetStatusAsync(CancellationToken ct)
    {
        StatusCalls++;
        StatusTokens.Add(ct);
        Calls.Add(nameof(GetStatusAsync));
        TaskCompletionSource? gate = StatusGate;
        StatusGate = null;
        await TakeGateAsync(gate, ct);
        if (StatusException is { } failure)
        {
            StatusException = null;
            throw failure;
        }

        return StatusResults.TryDequeue(out AbuseListStatus? result)
            ? result
            : new AbuseListStatus(AbuseListState.Missing, 0, 0, null, null, null, 0, null);
    }

    /// <summary>What each new-address call gives: by default the set isn't known and holds nothing.</summary>
    public AbuseNewAddresses NewAddresses { get; set; } = new(AbuseNewAddressesFailure.NotKnown, [], null);

    /// <summary>Held once, like StatusGate: the next new-address call awaits it with its own token, then it is cleared.</summary>
    public TaskCompletionSource? NewAddressesGate { get; set; }
    public List<CancellationToken> NewAddressesTokens { get; } = [];

    /// <summary>When set, every new-address call throws it after its gate.</summary>
    public Exception? NewAddressesException { get; set; }

    public async Task<AbuseNewAddresses> GetNewAddressesAsync(CancellationToken ct)
    {
        NewAddressesTokens.Add(ct);
        Calls.Add(nameof(GetNewAddressesAsync));
        TaskCompletionSource? gate = NewAddressesGate;
        NewAddressesGate = null;
        await TakeGateAsync(gate, ct);
        if (NewAddressesException is { } failure)
        {
            throw failure;
        }

        return NewAddresses;
    }

    public async Task<AbuseDownloadResult> DownloadBlacklistAsync(AbuseDownloadPolicy? policy, CancellationToken ct)
    {
        DownloadCalls++;
        DownloadTokens.Add(ct);
        Calls.Add(nameof(DownloadBlacklistAsync));
        TaskCompletionSource? gate = DownloadGate;
        DownloadGate = null;
        bool ignoresToken = DownloadIgnoresToken;
        DownloadIgnoresToken = false;
        RaiseWorkStarted(AbuseWorkKind.Download);
        try
        {
            await TakeGateAsync(gate, ignoresToken ? CancellationToken.None : ct);
            if (!DownloadResults.TryDequeue(out AbuseDownloadResult? result))
                throw new InvalidOperationException("no download result queued");
            if (DownloadMerges)
                RaiseListChanged(ListVersion + 1, AbuseListChangeKind.Merged);
            return result;
        }
        finally
        {
            RaiseWorkEnded();
        }
    }

    public async Task<AbuseIpDbFailure> ClearListAsync(CancellationToken ct)
    {
        ClearCalls++;
        ClearTokens.Add(ct);
        Calls.Add(nameof(ClearListAsync));
        TaskCompletionSource? gate = ClearGate;
        ClearGate = null;
        RaiseWorkStarted(AbuseWorkKind.ClearList);
        try
        {
            await TakeGateAsync(gate, ct);
            AbuseIpDbFailure result = ClearResults.TryDequeue(out AbuseIpDbFailure queued) ? queued : AbuseIpDbFailure.None;
            if (ClearRaisesListChanged)
                RaiseListChanged(ListVersion + 1, AbuseListChangeKind.Cleared);
            return result;
        }
        finally
        {
            RaiseWorkEnded();
        }
    }

    /// <summary>Dequeued by each feed write; an empty queue throws, like a download with nothing queued.</summary>
    public Queue<AbuseFeedWriteResult> FeedResults { get; } = new();
    public int FeedCalls { get; private set; }

    public async Task<AbuseFeedWriteResult> WriteFeedAsync(CancellationToken ct)
    {
        FeedCalls++;
        FeedTokens.Add(ct);
        Calls.Add(nameof(WriteFeedAsync));
        TaskCompletionSource? gate = FeedGate;
        FeedGate = null;
        RaiseWorkStarted(AbuseWorkKind.WriteFeed);
        try
        {
            await TakeGateAsync(gate, ct);
            return FeedResults.TryDequeue(out AbuseFeedWriteResult? result)
                ? result
                : throw new InvalidOperationException("no feed result queued");
        }
        finally
        {
            RaiseWorkEnded();
        }
    }

    /// <summary>Dequeued by each Empty feed; an empty queue throws, like a feed write with nothing queued.</summary>
    public Queue<AbuseFeedWriteResult> EmptyResults { get; } = new();
    public int EmptyCalls { get; private set; }

    public async Task<AbuseFeedWriteResult> EmptyFeedAsync(CancellationToken ct)
    {
        EmptyCalls++;
        EmptyTokens.Add(ct);
        Calls.Add(nameof(EmptyFeedAsync));
        TaskCompletionSource? gate = EmptyGate;
        EmptyGate = null;
        RaiseWorkStarted(AbuseWorkKind.RetireFeed);
        try
        {
            await TakeGateAsync(gate, ct);
            return EmptyResults.TryDequeue(out AbuseFeedWriteResult? result)
                ? result
                : throw new InvalidOperationException("no empty result queued");
        }
        finally
        {
            RaiseWorkEnded();
        }
    }

    public long ListVersion { get; set; }
    public event EventHandler<AbuseListChange>? ListChanged;
    public AbuseWork? WorkUnderWay { get; set; }
    public event EventHandler? WorkChanged;

    public int ListenerCount => (ListChanged?.GetInvocationList().Length ?? 0) + (WorkChanged?.GetInvocationList().Length ?? 0);

    /// <summary>A download that returns a result raises a merged change first, as the service's merge does.</summary>
    public bool DownloadMerges { get; set; }

    public void RaiseListChanged(long version, AbuseListChangeKind kind)
    {
        ListVersion = version;
        ListChanged?.Invoke(this, new AbuseListChange(version, kind));
    }

    public void RaiseWorkChanged() => WorkChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>When set, a download, Clear list, Write feed and Retire raise work set, then cleared.</summary>
    public bool RaisesWork { get; set; }

    /// <summary>When set, a Clear list raises a cleared change before it returns, as the service does.</summary>
    public bool ClearRaisesListChanged { get; set; }

    private void RaiseWorkStarted(AbuseWorkKind kind)
    {
        if (!RaisesWork)
            return;
        WorkUnderWay = new AbuseWork(kind);
        RaiseWorkChanged();
    }

    private void RaiseWorkEnded()
    {
        if (!RaisesWork)
            return;
        WorkUnderWay = null;
        RaiseWorkChanged();
    }

    /// <summary>What each offending-networks call gives when NetworksResults is empty; a list with no download until it is set.</summary>
    public AbuseNetworksResult NetworksResult { get; set; } =
        new(AbuseNetworksFailure.NoDownload, [], 0, [], 0, 0, 0, true, 30, null, null, 0);
    public int NetworksCalls { get; private set; }

    /// <summary>Dequeued by each offending-networks call first; NetworksResult when empty.</summary>
    public Queue<AbuseNetworksResult> NetworksResults { get; } = new();

    /// <summary>Reported to the call's progress, in order, before NetworksGate is awaited.</summary>
    public List<GroupingProgress> NetworksProgress { get; } = [];

    public async Task<AbuseNetworksResult> FindOffendingNetworksAsync(IProgress<GroupingProgress>? progress, CancellationToken ct)
    {
        NetworksCalls++;
        NetworksTokens.Add(ct);
        Calls.Add(nameof(FindOffendingNetworksAsync));
        foreach (GroupingProgress step in NetworksProgress)
        {
            progress?.Report(step);
        }

        TaskCompletionSource? gate = NetworksGate;
        NetworksGate = null;
        await TakeGateAsync(gate, ct);
        return NetworksResults.TryDequeue(out AbuseNetworksResult? result) ? result : NetworksResult;
    }
}

/// <summary>A progress sink that runs the handler inline, so a report has taken effect when Report returns.</summary>
internal sealed class ImmediateProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

/// <summary>
/// Scripted stand-in for the Azure feed service. The cache, the update check and its gate are scripted; checking,
/// planning and writing go to a real AzureFeedService so a test gets real rows and real files.
/// </summary>
internal sealed class FakeAzureFeedService(AzureFeedService inner) : IAzureFeedService
{
    public event EventHandler<CloudSourceUpdated<AzureTagCatalogue>>? SourceUpdated;

    public void RaiseSourceUpdated(CloudSourceUpdated<AzureTagCatalogue> update) => SourceUpdated?.Invoke(this, update);

    public AzureTagCatalogue? Cached { get; set; }

    public Func<AzureTagCatalogue?, AzureLoadResult> UpdateFunc { get; set; } =
        _ => throw new InvalidOperationException("No update was scripted.");

    /// <summary>Holds the next update check until it completes, and honours the call's cancellation token.</summary>
    public TaskCompletionSource? UpdateGate { get; set; }

    public int LoadCachedCalls { get; private set; }

    public int LoadSavedCalls { get; private set; }

    public int UpdateCalls { get; private set; }

    public int CheckCalls { get; private set; }

    /// <summary>"cache" and "update", in the order the view model called them.</summary>
    public List<string> Calls { get; } = [];

    public AzureTagCatalogue? LastCurrent { get; private set; }

    public AzureTagSelection? LastSelection { get; private set; }

    public Task<AzureTagCatalogue?> LoadCachedAsync(CancellationToken ct)
    {
        LoadCachedCalls++;
        Calls.Add("cache");
        return Task.FromResult(Cached);
    }

    public Task<SavedRanges<AzureTagCatalogue>> LoadSavedAsync(CancellationToken ct)
    {
        LoadSavedCalls++;
        return inner.LoadSavedAsync(ct);
    }

    public async Task<AzureLoadResult> CheckForUpdateAsync(AzureTagCatalogue? current, CancellationToken ct)
    {
        UpdateCalls++;
        Calls.Add("update");
        LastCurrent = current;
        if (UpdateGate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        return UpdateFunc(current);
    }

    public Task<CheckResult> CheckAsync(AzureTagCatalogue catalogue, AzureTagSelection selection, CancellationToken ct)
    {
        CheckCalls++;
        LastSelection = selection;
        return inner.CheckAsync(catalogue, selection, ct);
    }

    public CloudFeedPlan PlanWrite(CloudFeedCheck check, IReadOnlyCollection<CidrBlock> ticked) => inner.PlanWrite(check, ticked);

    public Task<CloudFeedWriteResult> WriteAsync(CloudFeedPlan plan, IReadOnlyCollection<CidrBlock> includedLargeRanges, CancellationToken ct) =>
        inner.WriteAsync(plan, includedLargeRanges, ct);
}

/// <summary>
/// A scripted AWS service for view model tests. The load and update steps are scripted; checking, planning and
/// writing go to a real AwsFeedService so a test gets real rows and real files.
/// </summary>
internal sealed class FakeAwsFeedService(AwsFeedService inner) : IAwsFeedService
{
    public event EventHandler<CloudSourceUpdated<AwsRangeCatalogue>>? SourceUpdated;

    public void RaiseSourceUpdated(CloudSourceUpdated<AwsRangeCatalogue> update) => SourceUpdated?.Invoke(this, update);

    public AwsRangeCatalogue? Cached { get; set; }

    public Func<AwsRangeCatalogue?, AwsLoadResult> UpdateFunc { get; set; } =
        _ => throw new InvalidOperationException("No update was scripted.");

    /// <summary>Holds the next update check until it completes, and honours the call's cancellation token.</summary>
    public TaskCompletionSource? UpdateGate { get; set; }

    public int LoadCachedCalls { get; private set; }

    public int LoadSavedCalls { get; private set; }

    public int UpdateCalls { get; private set; }

    public int CheckCalls { get; private set; }

    /// <summary>"cache" and "update", in the order the view model called them.</summary>
    public List<string> Calls { get; } = [];

    public AwsRangeCatalogue? LastCurrent { get; private set; }

    public AwsSelection? LastSelection { get; private set; }

    public Task<AwsRangeCatalogue?> LoadCachedAsync(CancellationToken ct)
    {
        LoadCachedCalls++;
        Calls.Add("cache");
        return Task.FromResult(Cached);
    }

    public Task<SavedRanges<AwsRangeCatalogue>> LoadSavedAsync(CancellationToken ct)
    {
        LoadSavedCalls++;
        return inner.LoadSavedAsync(ct);
    }

    public async Task<AwsLoadResult> CheckForUpdateAsync(AwsRangeCatalogue? current, CancellationToken ct)
    {
        UpdateCalls++;
        Calls.Add("update");
        LastCurrent = current;
        if (UpdateGate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        return UpdateFunc(current);
    }

    public Task<CheckResult> CheckAsync(AwsRangeCatalogue catalogue, AwsSelection selection, CancellationToken ct)
    {
        CheckCalls++;
        LastSelection = selection;
        return inner.CheckAsync(catalogue, selection, ct);
    }

    public CloudFeedPlan PlanWrite(CloudFeedCheck check, IReadOnlyCollection<CidrBlock> ticked) => inner.PlanWrite(check, ticked);

    public Task<CloudFeedWriteResult> WriteAsync(CloudFeedPlan plan, IReadOnlyCollection<CidrBlock> includedLargeRanges, CancellationToken ct) =>
        inner.WriteAsync(plan, includedLargeRanges, ct);
}

/// <summary>
/// Records each request and answers NotAsked, with the history Recorded for a change; Locks, when set, gives the locks.
/// </summary>
internal sealed class RecordingRecords : IFeedRecords
{
    public List<FeedRecordRequest> Requests { get; } = [];
    public Exception? Failure { get; set; }
    public IFeedRecords? Locks { get; init; }
    public SavedFeedsRead Saved { get; set; } = new(false, []);

    public FeedRecordResult Record(FeedRecordRequest request)
    {
        Requests.Add(request);
        if (Failure is not null)
            throw Failure;
        return new FeedRecordResult(FeedSaveOutcome.NotAsked,
                                    request.Change is null ? HistoryOutcome.NothingToRecord : HistoryOutcome.Recorded);
    }

    public IDisposable EnterWrite(string feedKey) => Locks?.EnterWrite(feedKey) ?? throw new NotSupportedException();
    public int WritesInFlight => Locks?.WritesInFlight ?? 0;
    public Task StopWritesAsync(CancellationToken ct) => Locks?.StopWritesAsync(ct) ?? Task.CompletedTask;
    public Task<PoorMansFeed.Core.History.HistoryRead> SearchHistoryAsync(PoorMansFeed.Core.History.HistoryQuery query,
                                                                          int limit, CancellationToken ct) =>
        throw new NotSupportedException();
    public Task<PoorMansFeed.Core.History.HistoryState> ClearHistoryAsync(CancellationToken ct) =>
        throw new NotSupportedException();
    public SavedFeedsRead ReadSavedFeeds() => Saved;
    public Task<SavedFeedRemoval> RemoveSavedFeedAsync(string key, bool retired, CancellationToken ct) =>
        throw new NotSupportedException();
    IReadOnlyList<SavedFeedStampOutcome> IFeedRecords.CommitRefresh(IReadOnlyList<SavedFeedStamp> stamps) =>
        throw new NotSupportedException();
    bool IFeedRecords.SaveRefusedThisSession(string feedKey) => false;
}

/// <summary>A schedule a test sets by hand; Set raises Changed as the timer does.</summary>
internal sealed class FakeRefreshSchedule : IRefreshSchedule
{
    public DateTimeOffset? NextDueUtc { get; private set; }

    public bool IsWaiting { get; private set; }

    public event EventHandler? Changed;

    public int Listeners => Changed?.GetInvocationList().Length ?? 0;

    public void Set(DateTimeOffset? nextDueUtc, bool isWaiting = false)
    {
        NextDueUtc = nextDueUtc;
        IsWaiting = isWaiting;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// A scripted publisher. UploadGate holds the NEXT saved-feeds pass, busy, until it completes; StopAsync ends that wait
/// with Stopped for every feed passed, and a cancel of the caller's token ends it with OperationCanceledException.
/// </summary>
internal sealed class FakeBlobPublisher : IBlobPublisher
{
    private TaskCompletionSource? _stop;

    public bool HasUploadLink { get; set; } = true;
    public bool IsBusy { get; set; }
    public string? CurrentContainer { get; set; }
    public BlobContainerStatus? CurrentStatus { get; set; }
    public bool HasQueueElsewhere { get; set; }

    public int UploadSavedFeedsCalls { get; private set; }
    public IReadOnlyList<SavedFeed>? LastFeeds { get; private set; }
    public CancellationToken LastToken { get; private set; }
    /// <summary>Null answers an empty map.</summary>
    public IReadOnlyDictionary<string, BlobUploadOutcome>? UploadsResult { get; set; }
    public TaskCompletionSource? UploadGate { get; set; }
    public Exception? ThrowOnUpload { get; set; }
    /// <summary>Runs as a pass starts, after it is counted and marked busy.</summary>
    public Action? OnUpload { get; set; }
    public int StopCalls { get; private set; }

    public BlobLinkSaveResult SaveResult { get; set; } = new(BlobLinkSave.Saved, BlobLinkProblem.None, null, false);
    public BlobLinkRemove RemoveResult { get; set; } = BlobLinkRemove.Removed;
    public BlobTestResult TestResult { get; set; } =
        new(BlobTestState.Private, BlobUploadFailure.None, null, false, false, false, BlobLinkProblem.None);
    public BlobUploadOutcome FilesResult { get; set; } = BlobUploadOutcome.NotSet;
    public bool Uploaded { get; set; }
    public bool SameAsUploadLink { get; set; }

    /// <summary>The close's holds now out.</summary>
    public int Holds { get; private set; }

    private static readonly BlobUploadOutcome Stopped =
        new(true, 0, 0, BlobUploadFailure.Stopped, null, false, null, false, BlobLinkProblem.None);

    private static Dictionary<string, BlobUploadOutcome> StoppedMap(IReadOnlyList<SavedFeed> feeds) =>
        feeds.ToDictionary(feed => feed.Key, _ => Stopped, StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyDictionary<string, BlobUploadOutcome>> UploadSavedFeedsAsync(IReadOnlyList<SavedFeed> feeds,
                                                                                            CancellationToken ct)
    {
        if (!HasUploadLink || feeds.Count == 0)
            return new Dictionary<string, BlobUploadOutcome>(StringComparer.OrdinalIgnoreCase);
        if (Holds > 0)
            return StoppedMap(feeds);
        UploadSavedFeedsCalls++;
        LastFeeds = feeds.ToList();
        LastToken = ct;
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stop = stop;
        IsBusy = true;
        try
        {
            OnUpload?.Invoke();
            if (ThrowOnUpload is { } failure)
                throw failure;
            TaskCompletionSource? gate = UploadGate;
            UploadGate = null;
            if (gate is not null)
                await Task.WhenAny(gate.Task, stop.Task).WaitAsync(ct);
            // The caller's cancel wins over a stop, as the real publisher lets only that escape
            ct.ThrowIfCancellationRequested();
            if (stop.Task.IsCompleted)
                return StoppedMap(feeds);
            return UploadsResult ?? new Dictionary<string, BlobUploadOutcome>(StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            if (ReferenceEquals(_stop, stop))
            {
                _stop = null;
                IsBusy = false;
            }
        }
    }

    public int DeleteCalls { get; private set; }
    public SavedFeed? LastDeletedFeed { get; private set; }
    public CancellationToken LastDeleteToken { get; private set; }
    public BlobDeleteOutcome DeleteResult { get; set; } = BlobDeleteOutcome.NotSet;
    public Exception? ThrowOnDelete { get; set; }
    /// <summary>When set, the next delete stays out until it completes; the caller's cancel ends it.</summary>
    public TaskCompletionSource? DeleteGate { get; set; }

    public async Task<BlobDeleteOutcome> DeleteRetiredFeedAsync(SavedFeed feed, CancellationToken ct)
    {
        DeleteCalls++;
        LastDeletedFeed = feed;
        LastDeleteToken = ct;
        TaskCompletionSource? gate = DeleteGate;
        DeleteGate = null;
        if (gate is not null)
            await gate.Task.WaitAsync(ct);
        if (ThrowOnDelete is { } failure)
            throw failure;
        return DeleteResult;
    }

    /// <summary>When set, the next StopAsync returns only once it completes, after ending the pass's wait.</summary>
    public TaskCompletionSource? StopGate { get; set; }
    public Exception? StopFailure { get; set; }

    // Busy ends with the pass, not the stop, as the real publisher's lock is released only when the pass ends
    public Task StopAsync()
    {
        StopCalls++;
        _stop?.TrySetResult();
        if (StopFailure is { } failure)
            return Task.FromException(failure);
        TaskCompletionSource? gate = StopGate;
        StopGate = null;
        return gate?.Task ?? Task.CompletedTask;
    }

    public IDisposable HoldForClose()
    {
        Holds++;
        return new CloseHold(this);
    }

    private sealed class CloseHold(FakeBlobPublisher owner) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released)
                return;
            _released = true;
            owner.Holds--;
        }
    }

    public int SaveCalls { get; private set; }
    public int RemoveCalls { get; private set; }
    public int TestCalls { get; private set; }
    public CancellationToken LastTestToken { get; private set; }
    public Exception? ThrowOnSave { get; set; }
    public Exception? ThrowOnTest { get; set; }
    /// <summary>When set, the next Test waits for it, honouring its token.</summary>
    public TaskCompletionSource? TestGate { get; set; }

    // A save or a removal changes HasUploadLink as the real publisher's link file does; the text is never kept
    public Task<BlobLinkSaveResult> SaveUploadLinkAsync(string text)
    {
        SaveCalls++;
        if (ThrowOnSave is { } failure)
            throw failure;
        BlobLinkSaveResult result = Holds > 0 ? new BlobLinkSaveResult(BlobLinkSave.Busy, BlobLinkProblem.None, null, false) : SaveResult;
        if (result.Outcome == BlobLinkSave.Saved)
            HasUploadLink = true;
        return Task.FromResult(result);
    }

    public Task<BlobLinkRemove> RemoveUploadLinkAsync()
    {
        RemoveCalls++;
        BlobLinkRemove result = Holds > 0 ? BlobLinkRemove.Busy : RemoveResult;
        if (result == BlobLinkRemove.Removed)
            HasUploadLink = false;
        return Task.FromResult(result);
    }

    public async Task<BlobTestResult> TestAsync(CancellationToken ct)
    {
        TestCalls++;
        LastTestToken = ct;
        if (ThrowOnTest is { } failure)
            throw failure;
        TaskCompletionSource? gate = TestGate;
        TestGate = null;
        if (gate is not null)
            await gate.Task.WaitAsync(ct);
        return Holds > 0
            ? new BlobTestResult(BlobTestState.Failed, BlobUploadFailure.Stopped, null, false, false, false, BlobLinkProblem.None)
            : TestResult;
    }
    public int UploadFilesCalls { get; private set; }
    public IReadOnlyList<FeedUploadFile>? LastFiles { get; private set; }
    public BlobUploadOutcome UploadFilesResult { get => FilesResult; set => FilesResult = value; }
    /// <summary>Holds the next files call once, honouring its token; a stop ends the wait as Stopped.</summary>
    public TaskCompletionSource? UploadFilesGate { get; set; }
    public Exception? ThrowOnUploadFiles { get; set; }

    public async Task<BlobUploadOutcome> UploadFilesAsync(IReadOnlyList<FeedUploadFile> files, CancellationToken ct)
    {
        if (!HasUploadLink || files.Count == 0)
            return BlobUploadOutcome.NotSet;
        if (Holds > 0)
            return Stopped;
        UploadFilesCalls++;
        LastFiles = files.ToList();
        LastToken = ct;
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stop = stop;
        IsBusy = true;
        try
        {
            if (ThrowOnUploadFiles is { } failure)
                throw failure;
            TaskCompletionSource? gate = UploadFilesGate;
            UploadFilesGate = null;
            if (gate is not null)
                await Task.WhenAny(gate.Task, stop.Task).WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            return stop.Task.IsCompleted ? Stopped : FilesResult;
        }
        finally
        {
            if (ReferenceEquals(_stop, stop))
            {
                _stop = null;
                IsBusy = false;
            }
        }
    }

    /// <summary>
    /// When set, the uploads the record holds by container and key; otherwise <see cref="Uploaded"/>.
    /// </summary>
    public HashSet<(string Container, string Key)>? UploadedKeys { get; set; }

    public bool HasUploaded(string container, string blobKey) =>
        UploadedKeys is { } keys ? keys.Contains((container, blobKey)) : Uploaded;
    public bool IsSameAsUploadLink(BlobReadLink readLink) => SameAsUploadLink;

    public BlobReadLinkMatch ReadLinkMatch { get; set; }

    public int CompareCalls { get; private set; }

    public BlobReadLinkMatch CompareWithUploadLink(BlobReadLink readLink)
    {
        CompareCalls++;
        return SameAsUploadLink ? BlobReadLinkMatch.Same : ReadLinkMatch;
    }
}
