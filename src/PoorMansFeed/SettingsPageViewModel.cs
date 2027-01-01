using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PoorMansFeed.Core;
using PoorMansFeed.Core.AbuseIpDb;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.FeedExceptions;

namespace PoorMansFeed;

/// <summary>Raised after the settings were saved, so the pages that show them can follow.</summary>
public sealed class SettingsSavedEventArgs(bool ipv6Changed) : EventArgs
{
    public bool IPv6Changed { get; } = ipv6Changed;
}

/// <summary>
/// Every action waits on the shared gate, so nothing here starts while an update, a dialog or a save is out. The
/// AbuseIPDB key and the upload link pass through their prompts only and are never held here.
/// </summary>
public sealed class SettingsPageViewModel : ObservableObject, IDisposable, IUnsavedSettings
{
    private readonly IIpInfoService _service;
    private readonly IUiServices _ui;
    private readonly IWorkGate _gate;
    private readonly Func<Task<TokenResetOutcome>> _resetToken;
    private readonly IAbuseIpDbService? _abuse;
    private readonly AbuseKeyPrompt? _abuseKeys;
    private readonly IBlobPublisher? _blob;
    private readonly BlobLinkPrompt? _blobLinks;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TimeProvider _time;
    private readonly string _defaultExportFolder;
    private bool _disposed;
    private bool _isWorking;
    private SettingsTab _selectedTab;

    // The last save's result, for the options and the exceptions alike. It shows until the next edit.
    private string _settingsResult = "";
    private bool _isSettingsResultError;
    private string _keysStatusText = "";
    // An action's result, kept with the upload record's status read just after it; a poll that reads another drops it
    private BlobResultLine? _blobOutcome;
    private string _readLinkResult = "";
    private bool _isReadLinkResultError;
    private BlobContainerStatus? _blobOutcomeStatus;
    // A Test's failure or caution, which the lasting state can't show, so a page show or a cancel keeps it
    private bool _blobOutcomeLasts;
    private BlobResultLine _blobShown;
    private bool _isTesting;

    internal SettingsPageViewModel(IIpInfoService service, IUiServices ui, string defaultExportFolder, IWorkGate gate,
        Func<Task<TokenResetOutcome>> resetToken, IAbuseIpDbService? abuse = null, AbuseKeyPrompt? abuseKeys = null,
        TimeProvider? time = null, IBlobPublisher? blob = null, BlobLinkPrompt? blobLinks = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _resetToken = resetToken ?? throw new ArgumentNullException(nameof(resetToken));
        _abuse = abuse;
        if (abuseKeys is not null && !ReferenceEquals(abuseKeys.Gate, _gate))
        {
            throw new ArgumentException("The key prompt must hold the page's own gate.", nameof(abuseKeys));
        }

        _abuseKeys = abuseKeys;
        if (blobLinks is not null && !ReferenceEquals(blobLinks.Gate, _gate))
        {
            throw new ArgumentException("The link prompt must hold the page's own gate.", nameof(blobLinks));
        }

        _blob = blob;
        _blobLinks = blobLinks;
        _time = time ?? TimeProvider.System;
        _defaultExportFolder = defaultExportFolder;

        Settings = new SettingsFormModel(service.Settings, defaultExportFolder, time);
        Exceptions = new ExceptionsEditorModel(service.Exceptions);

        SaveCommand = new AsyncRelayCommand(SaveAsync, CanSave);
        RevertCommand = new RelayCommand(Revert, () => CanEdit() && HasUnsavedChanges);
        ChooseFolderCommand = new AsyncRelayCommand(ChooseFolderAsync, CanWork);
        UseDefaultFolderCommand = new RelayCommand(() => Settings.UseDefaultFolder(), CanEdit);
        AddExceptionCommand = new RelayCommand(() => Exceptions.TryAdd(), CanEdit);
        // Not CanEdit: a copy changes nothing, so it doesn't wait on the work gate
        CopyExceptionNetworkCommand = new AsyncRelayCommand<ExceptionRow>(CopyExceptionNetworkAsync,
            row => row is not null && !_disposed);
        ResetTokenCommand = new AsyncRelayCommand(ResetTokenAsync, CanWork);
        SetAbuseKeyCommand = new AsyncRelayCommand(SetAbuseKeyAsync, () => CanWork() && _abuseKeys is { IsOpen: false });
        RemoveAbuseKeyCommand = new AsyncRelayCommand(RemoveAbuseKeyAsync, CanRemoveAbuseKey);
        SetBlobLinkCommand = new AsyncRelayCommand(SetBlobLinkAsync, () => CanWork() && _blob is not null && _blobLinks is { IsOpen: false });
        RemoveBlobLinkCommand = new AsyncRelayCommand(RemoveBlobLinkAsync, CanUseSavedBlobLink);
        TestBlobLinkCommand = new AsyncRelayCommand(TestBlobLinkAsync, CanUseSavedBlobLink);
        SetReadLinkCommand = new AsyncRelayCommand(SetReadLinkAsync, CanSetReadLink);
        UpdateReadLinkNote();
        _blobShown = BlobLasting(_blob?.CurrentStatus);

        _gate.Changed += GateChanged;
        if (_abuseKeys is not null)
        {
            _abuseKeys.IsOpenChanged += GateChanged;
        }

        if (_blobLinks is not null)
        {
            _blobLinks.IsOpenChanged += GateChanged;
        }

        Settings.PropertyChanged += SettingsChanged;
        Exceptions.PropertyChanged += ExceptionsChanged;
    }

    public SettingsFormModel Settings { get; }

    public ExceptionsEditorModel Exceptions { get; }

    /// <summary>A save, the folder picker, a confirmation or a key action is out.</summary>
    public bool IsWorking
    {
        get => _isWorking;
        private set
        {
            if (SetProperty(ref _isWorking, value))
            {
                RefreshCommands();
            }
        }
    }

    /// <summary>
    /// The tab the page shows. Switching is not an edit: it changes no value, line or command. An undefined value is
    /// ignored, and a reload keeps the tab.
    /// </summary>
    public SettingsTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (!Enum.IsDefined(value) || !SetProperty(ref _selectedTab, value))
            {
                return;
            }

            OnPropertyChanged(nameof(SelectedTabIndex));
            OnPropertyChanged(nameof(IsGeneralTab));
            OnPropertyChanged(nameof(IsFeedsTab));
            OnPropertyChanged(nameof(IsPublishingTab));
            OnPropertyChanged(nameof(IsKeysTab));
            OnPropertyChanged(nameof(IsExceptionsTab));
        }
    }

    /// <summary>The strip's index of <see cref="SelectedTab"/>. A list sends -1 when it loses its selection: ignored.</summary>
    public int SelectedTabIndex
    {
        get => (int)_selectedTab;
        set => SelectedTab = (SettingsTab)value;
    }

    public bool IsGeneralTab => _selectedTab == SettingsTab.General;
    public bool IsFeedsTab => _selectedTab == SettingsTab.Feeds;
    public bool IsPublishingTab => _selectedTab == SettingsTab.Publishing;
    public bool IsKeysTab => _selectedTab == SettingsTab.Keys;
    public bool IsExceptionsTab => _selectedTab == SettingsTab.Exceptions;

    /// <summary>
    /// The inputs can be typed in: the app has started, so start-up can no longer replace what is typed, and no
    /// save, picker, confirmation or key action of this page is out.
    /// </summary>
    public bool CanEditInputs => CanEdit();

    /// <summary>
    /// The app has started, so the page holds the saved settings and exceptions. Until then the page shows one line in
    /// place of its cards, because what it holds is only the defaults start-up will replace.
    /// </summary>
    public bool IsStarted => _gate.IsStarted;

    /// <summary>The settings or the exceptions have edits that aren't saved. The Settings nav item shows it on every page.</summary>
    public bool HasUnsavedChanges => Settings.HasChanges || HasUnsavedExceptions;

    /// <summary>
    /// A network typed but not added counts as unsaved; a note typed alone doesn't, because Save adds nothing for it.
    /// </summary>
    private bool HasUnsavedExceptions => Exceptions.HasChanges || !string.IsNullOrWhiteSpace(Exceptions.NetworkText);

    /// <summary>Saves the options and the exceptions, each only when it has edits.</summary>
    public IAsyncRelayCommand SaveCommand { get; }
    public IRelayCommand RevertCommand { get; }
    public IAsyncRelayCommand ChooseFolderCommand { get; }
    public IRelayCommand UseDefaultFolderCommand { get; }
    public IRelayCommand AddExceptionCommand { get; }
    public IAsyncRelayCommand<ExceptionRow> CopyExceptionNetworkCommand { get; }
    public IAsyncRelayCommand ResetTokenCommand { get; }
    public IAsyncRelayCommand SetAbuseKeyCommand { get; }
    public IAsyncRelayCommand RemoveAbuseKeyCommand { get; }
    public IAsyncRelayCommand SetBlobLinkCommand { get; }
    public IAsyncRelayCommand RemoveBlobLinkCommand { get; }
    public IAsyncRelayCommand TestBlobLinkCommand { get; }
    public IAsyncRelayCommand SetReadLinkCommand { get; }

    /// <summary>The saved read link as the firewalls get it; the upload link is never shown.</summary>
    public string ReadLinkText => SavedReadLink is { Length: > 0 } link ? link : AppText.NoReadLinkSaved;

    /// <summary>The saved read link's note, its own object so that a clock change is never a form edit.</summary>
    public LocationNote ReadLinkNote { get; } = new();

    private string SavedReadLink => (_service.Settings.BlobReadLink ?? "").Trim();

    /// <summary>The last save's line until the next edit, else what is wrong with the options, else whether edits are unsaved.</summary>
    public string SettingsStatusText =>
        _settingsResult.Length > 0 ? _settingsResult
        : !Settings.IsValid ? AppText.ProblemOnTab(Settings.ValidationText, Settings.ProblemTab)
        : HasUnsavedChanges ? AppText.ChangesNotSaved
        : "";

    public bool HasSettingsStatus => SettingsStatusText.Length > 0;

    public bool IsSettingsStatusError => _settingsResult.Length > 0 ? _isSettingsResultError : !Settings.IsValid;

    /// <summary>The result of the last key action.</summary>
    public string KeysStatusText
    {
        get => _keysStatusText;
        private set
        {
            if (SetProperty(ref _keysStatusText, value))
            {
                OnPropertyChanged(nameof(HasKeysStatus));
            }
        }
    }

    public bool HasKeysStatus => KeysStatusText.Length > 0;

    public string TokenStatusText => _service.HasToken ? AppText.TokenSavedStatus : AppText.NoTokenStatus;

    public string AbuseKeyStatusText =>
        _abuse is null ? AppText.AbuseKeysUnavailable
        : _abuse.HasKey ? AppText.AbuseKeySavedStatus
        : AppText.NoAbuseKeyStatus;

    /// <summary>False when the app has no AbuseIPDB service (no data folder), so the key buttons can't be used.</summary>
    public bool CanUseAbuseKeys => _abuse is not null;

    /// <summary>Whether an upload link is saved, from a file check that never reads the link.</summary>
    public string BlobLinkStatusText =>
        _blob is null ? AppText.BlobUnavailable
        : _blob.HasUploadLink ? AppText.BlobLinkSavedStatus
        : AppText.NoBlobLinkStatus;

    /// <summary>True from a Test's start until its result is shown, in Test and in Set link alike.</summary>
    public bool IsTesting => _isTesting;

    public string TestButtonText => _isTesting ? AppText.TestingBlobLink : AppText.TestBlobLink;

    /// <summary>The result bar: Testing, the last action's result, or the state that lasts.</summary>
    public string BlobResultTitle => _blobShown.Title;

    public string BlobResultDetail => _blobShown.Detail;

    public bool IsBlobResultSuccess => _blobShown.Tone == BlobResultTone.Success;

    public bool IsBlobResultWarning => _blobShown.Tone == BlobResultTone.Warning;

    public bool IsBlobResultError => _blobShown.Tone == BlobResultTone.Error;

    /// <summary>Another container still has AbuseIPDB feeds to empty; read from the record, never the link.</summary>
    public bool HasBlobQueueElsewhere => _blob is { HasQueueElsewhere: true };

    /// <summary>With a saved link but no current container, the queue may be that link's own: not "another".</summary>
    public string BlobQueueText =>
        _blob is { HasUploadLink: true, CurrentContainer: null } ? AppText.BlobQueueUntested : AppText.BlobQueueElsewhere;

    /// <summary>Set read link's own result, apart from the bar, so the container's state stays in view.</summary>
    public string ReadLinkResultText => _readLinkResult;

    public bool IsReadLinkResultError => _isReadLinkResultError;

    public bool HasReadLinkResult => _readLinkResult.Length > 0;

    public event EventHandler<SettingsSavedEventArgs>? SettingsSaved;

    /// <summary>Takes the service's settings and exceptions again, as after a start-up, and clears the three lines.</summary>
    public void Reload()
    {
        if (_disposed)
        {
            return;
        }

        Settings.Load(_service.Settings);
        Exceptions.Load(_service.Exceptions);
        SetSettingsResult("", isError: false);
        KeysStatusText = "";
        _blobOutcome = null;
        SetReadLinkResult("", isError: false);
        OnPropertyChanged(nameof(ReadLinkText));
        RefreshKeyTexts();
        RefreshCommands();
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    /// <summary>
    /// False when the user declines or the confirmation can't be shown, so the edits stay. The gate is held while it
    /// asks, as for every other confirmation.
    /// </summary>
    internal async Task<bool> ConfirmDiscardAsync()
    {
        if (!HasUnsavedChanges)
        {
            return true;
        }

        using IDisposable hold = _gate.Hold();
        try
        {
            return await _ui.ConfirmAsync(AppText.CloseUnsavedTitle, AppText.CloseUnsavedBody, AppText.CloseUnsavedButton);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool CanEdit() => !_disposed && !IsWorking && _gate.IsStarted;

    private bool CanWork() => CanEdit() && _gate.CanStart;

    // Options nobody edited aren't saved, so a saved value this build refuses doesn't hold back the exceptions
    private bool CanSave() => CanWork() && HasUnsavedChanges && (Settings.IsValid || !Settings.HasChanges);

    private bool CanUseSavedBlobLink() => CanWork() && _blob is { HasUploadLink: true } && _blobLinks is not { IsOpen: true };

    private bool CanSetReadLink() => CanWork() && _blob is not null && _blobLinks is not { IsOpen: true };

    private bool CanRemoveAbuseKey() => CanWork() && _abuse is { HasKey: true } && _abuseKeys is not { IsOpen: true };

    private async Task SaveAsync()
    {
        if (!CanSave())
        {
            return;
        }

        // A network still in the box is added first. The feedback it sets is an edit, which clears the line, so the
        // line is set after it
        if (HasUnsavedExceptions && !Exceptions.TryAddPending())
        {
            SelectedTab = SettingsTab.Exceptions;
            SetSettingsResult(AppText.SaveStoppedByNetwork, isError: true);
            return;
        }

        bool optionsDirty = Settings.HasChanges;
        bool exceptionsDirty = Exceptions.HasChanges;
        if (!optionsDirty && !exceptionsDirty)
        {
            return;
        }

        using IDisposable hold = _gate.Hold();
        IsWorking = true;
        try
        {
            bool? optionsSaved = null;
            bool ipv6Changed = false;
            bool folderMoved = false;
            if (optionsDirty)
            {
                UserSettings edited = Settings.ToSettings(_service.Settings);
                ipv6Changed = edited.IPv6Enabled != _service.Settings.IPv6Enabled;
                string folderBefore = ExportFolders.Resolve(_service.Settings, _defaultExportFolder);
                try
                {
                    optionsSaved = await _service.SaveSettingsAsync(edited);
                }
                catch (Exception)
                {
                    optionsSaved = false;
                }

                if (_disposed)
                {
                    return;
                }

                if (optionsSaved == true)
                {
                    // The store normalises what it saves, so the form shows what was saved
                    Settings.Load(_service.Settings);
                    folderMoved = !SameFolder(folderBefore, ExportFolders.Resolve(_service.Settings, _defaultExportFolder));
                }
            }

            bool? exceptionsSaved = null;
            int count = 0;
            if (exceptionsDirty)
            {
                IReadOnlyList<ExceptionEntry> entries = Exceptions.ToEntries();
                count = entries.Count;
                ExceptionsSaveOutcome outcome;
                try
                {
                    outcome = await _service.SaveExceptionsAsync(entries);
                }
                catch (Exception)
                {
                    outcome = ExceptionsSaveOutcome.Failed;
                }

                if (_disposed)
                {
                    return;
                }

                exceptionsSaved = outcome == ExceptionsSaveOutcome.Saved;
                if (exceptionsSaved == true)
                {
                    Exceptions.Load(_service.Exceptions);
                }
            }

            // Each Load clears the result, so the line is set once both parts are done
            (string line, bool isError) = SaveLine(optionsSaved, exceptionsSaved, folderMoved, count);
            SetSettingsResult(line, isError);
            OnPropertyChanged(nameof(HasUnsavedChanges));
            if (optionsSaved == true)
            {
                SettingsSaved?.Invoke(this, new SettingsSavedEventArgs(ipv6Changed));
            }
        }
        finally
        {
            IsWorking = false;
        }
    }

    // Null is a part that had no edits, so it wasn't saved
    private static (string Line, bool IsError) SaveLine(bool? optionsSaved, bool? exceptionsSaved, bool folderMoved, int count) =>
        (optionsSaved, exceptionsSaved) switch
        {
            (true, true) => (folderMoved ? AppText.SettingsAndExceptionsSavedFolderChanged(count) : AppText.SettingsAndExceptionsSaved(count), false),
            (true, false) => (folderMoved ? AppText.SettingsSavedFolderChangedExceptionsFailed : AppText.SettingsSavedExceptionsFailed, true),
            (true, null) => (folderMoved ? AppText.SettingsSavedFolderChanged : AppText.SettingsSaved, false),
            (false, true) => (AppText.ExceptionsSavedSettingsFailed(count), true),
            (false, false) => (AppText.SettingsAndExceptionsSaveFailed, true),
            (false, null) => (AppText.SettingsSaveFailed, true),
            (null, true) => (AppText.ExceptionsSaved(count), false),
            (null, false) => (AppText.ExceptionsSaveFailed, true),
            (null, null) => ("", false),
        };

    // A read link that judges clean may still be the saved upload link: one naming a policy with no rights shown
    // can't be told from it until a Test has put the saved link in the record; null lets the save go on
    private string? ReadLinkRefusal(string readLink)
    {
        if (_blob is not { } blob || readLink.Length == 0)
        {
            return null;
        }

        BlobLinkCheck<BlobReadLink> check = BlobLinks.CheckReadLink(readLink, _time.GetUtcNow());
        if (check.Link is not { } link)
        {
            return AppText.BlobReadLinkRefused(check.Problem);
        }

        return blob.CompareWithUploadLink(link) switch
        {
            BlobReadLinkMatch.Different => null,
            BlobReadLinkMatch.Same => AppText.BlobReadLinkSameRefused,
            _ => AppText.BlobReadLinkUntestedRefused,
        };
    }

    // Saved at once and apart from the options, so the typed options stay as they are and their Save keeps this link
    private async Task SetReadLinkAsync()
    {
        if (!CanSetReadLink() || _blob is not { } blob)
        {
            return;
        }

        using IDisposable hold = _gate.Hold();
        IsWorking = true;
        SetReadLinkResult("", isError: false);
        try
        {
            string? text;
            try
            {
                text = await _ui.PromptForBlobReadLinkAsync(SavedReadLink, blob.IsSameAsUploadLink);
            }
            catch (Exception)
            {
                if (!_disposed)
                {
                    SetReadLinkResult(AppText.GenericOnSettings, isError: true);
                }

                return;
            }

            if (_disposed || text is null)
            {
                return;
            }

            text = text.Trim();
            if (string.Equals(text, SavedReadLink, StringComparison.Ordinal))
            {
                return;
            }

            if (ReadLinkRefusal(text) is { } refusal)
            {
                SetReadLinkResult(refusal, isError: true);
                return;
            }

            bool saved;
            try
            {
                saved = await _service.SaveSettingsAsync(_service.Settings with { BlobReadLink = text });
            }
            catch (Exception)
            {
                saved = false;
            }

            if (_disposed)
            {
                return;
            }

            if (saved)
            {
                SetReadLinkResult(text.Length == 0 ? AppText.BlobReadLinkClearedLine : AppText.BlobReadLinkSavedLine, isError: false);
            }
            else
            {
                SetReadLinkResult(AppText.BlobReadLinkSaveFailed, isError: true);
            }
        }
        finally
        {
            IsWorking = false;
            if (!_disposed)
            {
                OnPropertyChanged(nameof(ReadLinkText));
                RefreshKeyTexts();
            }
        }
    }

    // Unlike the ModSecurity location, the read link is used whatever is ticked, so its note always takes its tone
    private void UpdateReadLinkNote()
    {
        BlobReadLinkNote note = AppText.BlobReadLinkNoteFor(SavedReadLink, _time.GetUtcNow(),
            _blob is null ? null : _blob.IsSameAsUploadLink);
        bool error = note.IsRefused || note.Nearness == SasExpiryNearness.Passed;
        ReadLinkNote.Set(note.Text, error, !error && (note.Nearness == SasExpiryNearness.Soon || note.RightsUnseen));
    }

    // Compared as full paths without a trailing separator. The save has committed by now, so a path that can't be made
    // full falls back to the plain text rather than throwing past the saved event.
    private static bool SameFolder(string before, string after)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(before)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(after)), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
                                   or NotSupportedException or System.Security.SecurityException)
        {
            return string.Equals(before, after, StringComparison.Ordinal);
        }
    }

    private void Revert()
    {
        Settings.Load(_service.Settings);
        Exceptions.Load(_service.Exceptions);
        SetSettingsResult("", isError: false);
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private async Task ChooseFolderAsync()
    {
        if (!CanWork())
        {
            return;
        }

        using IDisposable hold = _gate.Hold();
        IsWorking = true;
        try
        {
            string? path = await _ui.ChooseFolderAsync(Settings.ExportFolder);
            if (!_disposed && path is not null)
            {
                Settings.ExportFolder = path;
            }
        }
        catch (Exception)
        {
            SetSettingsResult(AppText.FolderPickerFailed, isError: true);
        }
        finally
        {
            IsWorking = false;
        }
    }

    // The main view model holds the gate itself for the whole flow, from the confirmation to the save, so no hold is
    // taken here
    private async Task ResetTokenAsync()
    {
        if (!CanWork())
        {
            return;
        }

        IsWorking = true;
        TokenResetOutcome outcome;
        try
        {
            outcome = await _resetToken();
        }
        catch (Exception)
        {
            outcome = TokenResetOutcome.DialogFailed;
        }
        finally
        {
            IsWorking = false;
        }

        if (_disposed)
        {
            return;
        }

        KeysStatusText = outcome switch
        {
            TokenResetOutcome.Saved => AppText.TokenSaved,
            TokenResetOutcome.Declined => "",
            TokenResetOutcome.Busy => AppText.KeysBusy,
            TokenResetOutcome.ClearFailed => AppText.TokenClearFailed,
            TokenResetOutcome.NoNewToken => AppText.TokenRemovedNoNew,
            TokenResetOutcome.SaveFailed => AppText.TokenSaveFailed,
            _ => AppText.Generic,
        };
        RefreshKeyTexts();
    }

    // The prompt holds the gate itself, so no hold is taken here
    private async Task SetAbuseKeyAsync()
    {
        if (!CanWork() || _abuseKeys is not { } keys)
        {
            return;
        }

        IsWorking = true;
        AbuseKeyOutcome outcome;
        try
        {
            outcome = await keys.AskAndSaveAsync(AbuseKeyAsk.Replace);
        }
        finally
        {
            IsWorking = false;
        }

        if (_disposed)
        {
            return;
        }

        KeysStatusText = outcome switch
        {
            AbuseKeyOutcome.Saved => AppText.AbuseKeySaved,
            AbuseKeyOutcome.Cancelled => "",
            AbuseKeyOutcome.Busy => AppText.KeysBusy,
            AbuseKeyOutcome.NotAKey => AppText.AbuseKeyNotAKey,
            AbuseKeyOutcome.SaveFailed => AppText.AbuseKeySaveFailed,
            _ => AppText.Generic,
        };
        RefreshKeyTexts();
    }

    private async Task RemoveAbuseKeyAsync()
    {
        if (!CanRemoveAbuseKey() || _abuse is not { } abuse)
        {
            return;
        }

        using IDisposable hold = _gate.Hold();
        IsWorking = true;
        try
        {
            bool confirmed;
            try
            {
                confirmed = await _ui.ConfirmAsync(AppText.AbuseKeyRemoveTitle, AppText.AbuseKeyRemoveBody, AppText.AbuseKeyRemoveButton);
            }
            catch (Exception)
            {
                KeysStatusText = AppText.Generic;
                return;
            }

            if (!confirmed || _disposed)
            {
                return;
            }

            bool cleared;
            try
            {
                cleared = await abuse.ClearKeyAsync();
            }
            catch (Exception)
            {
                cleared = false;
            }

            if (!_disposed)
            {
                KeysStatusText = cleared ? AppText.AbuseKeyRemoved : AppText.AbuseKeyRemoveFailed;
            }
        }
        finally
        {
            IsWorking = false;
            // A failed removal keeps the key, so whether one is saved is read again rather than assumed
            RefreshKeyTexts();
        }
    }

    // The prompt holds the gate itself, so no hold is taken here
    private async Task SetBlobLinkAsync()
    {
        if (!CanWork() || _blobLinks is not { } links)
        {
            return;
        }

        IsWorking = true;
        try
        {
            BlobLinkPromptResult result;
            try
            {
                result = await links.AskSaveAndTestAsync(() => SetTesting(true), _lifetime.Token);
            }
            finally
            {
                IsWorking = false;
            }

            if (_disposed)
            {
                return;
            }

            switch (result.Outcome)
            {
                case BlobLinkOutcome.Saved when result.Save is { } save:
                    SetBlobOutcome(AppText.BlobLinkSavedResult(save, result.Test), FoundByTest(result.Test));
                    break;
                case BlobLinkOutcome.Cancelled:
                    if (!_blobOutcomeLasts)
                    {
                        _blobOutcome = null;
                    }

                    break;
                case BlobLinkOutcome.Busy:
                    // A save the publisher refused found Blob Storage work under way; otherwise the page's gate was held
                    SetBlobOutcome(new BlobResultLine(AppText.BlobLinkNotSaved,
                        result.Save is null ? AppText.BlobGateBusy : AppText.BlobBusy, BlobResultTone.Warning));
                    break;
                case BlobLinkOutcome.NotALink when result.Save is { } refused:
                    SetBlobOutcome(AppText.BlobLinkNotSavedResult(AppText.BlobLinkNotALink(refused.Problem)));
                    break;
                case BlobLinkOutcome.SaveFailed:
                    // A link saved before is kept, but its container is forgotten until a Test finds it private
                    SetBlobOutcome(AppText.BlobLinkNotSavedResult(_blob is { HasUploadLink: true, CurrentContainer: null }
                        ? AppText.BlobLinkSaveFailedUntested : AppText.BlobLinkSaveFailed));
                    break;
                default:
                    SetBlobOutcome(AppText.BlobLinkNotSavedResult(AppText.GenericOnSettings));
                    break;
            }
        }
        finally
        {
            // Off only once the outcome is kept, so the prompt's own poll never shows the lasting state in between
            SetTesting(false);
        }

        RefreshKeyTexts();
    }

    private async Task RemoveBlobLinkAsync()
    {
        if (!CanUseSavedBlobLink() || _blob is not { } blob)
        {
            return;
        }

        using IDisposable hold = _gate.Hold();
        IsWorking = true;
        try
        {
            bool confirmed;
            try
            {
                confirmed = await _ui.ConfirmAsync(AppText.BlobLinkRemoveTitle, AppText.BlobLinkRemoveBody, AppText.BlobLinkRemoveButton);
            }
            catch (Exception)
            {
                SetBlobOutcome(AppText.BlobLinkNotRemovedResult(AppText.GenericOnSettings));
                return;
            }

            if (!confirmed || _disposed)
            {
                return;
            }

            BlobLinkRemove outcome;
            try
            {
                outcome = await blob.RemoveUploadLinkAsync();
            }
            catch (Exception)
            {
                outcome = BlobLinkRemove.Failed;
            }

            if (!_disposed)
            {
                switch (outcome)
                {
                    case BlobLinkRemove.Removed:
                        SetBlobOutcome(new BlobResultLine(AppText.BlobLinkRemoved, AppText.BlobSetLinkDetail,
                            BlobResultTone.Info));
                        break;
                    case BlobLinkRemove.Busy:
                        SetBlobOutcome(new BlobResultLine(AppText.BlobLinkNotRemoved, AppText.BlobBusy,
                            BlobResultTone.Warning));
                        break;
                    default:
                        SetBlobOutcome(AppText.BlobLinkNotRemovedResult(AppText.BlobLinkRemoveFailed));
                        break;
                }
            }
        }
        finally
        {
            IsWorking = false;
            // The status line follows the link file, not Remove's outcome alone
            RefreshKeyTexts();
        }
    }

    private async Task TestBlobLinkAsync()
    {
        if (!CanUseSavedBlobLink() || _blob is not { } blob)
        {
            return;
        }

        using IDisposable hold = _gate.Hold();
        IsWorking = true;
        SetTesting(true);
        try
        {
            BlobTestResult? result;
            try
            {
                result = await blob.TestAsync(_lifetime.Token);
            }
            catch (Exception)
            {
                result = null;
            }

            if (!_disposed)
            {
                SetBlobOutcome(result is null
                    ? new BlobResultLine(AppText.BlobTestFailedTitle, AppText.GenericOnSettings, BlobResultTone.Error)
                    : AppText.BlobTestResultLine(result), result is null || FoundByTest(result));
            }
        }
        finally
        {
            IsWorking = false;
            SetTesting(false);
            RefreshKeyTexts();
        }
    }

    private void SetTesting(bool testing)
    {
        if (_isTesting == testing)
        {
            return;
        }

        _isTesting = testing;
        OnPropertyChanged(nameof(IsTesting));
        OnPropertyChanged(nameof(TestButtonText));
        ShowBlobResult(_blob?.CurrentStatus);
    }

    private void SetBlobOutcome(BlobResultLine outcome, bool lasts = false)
    {
        _blobOutcome = outcome;
        _blobOutcomeLasts = lasts && outcome.Tone is BlobResultTone.Error or BlobResultTone.Warning;
        _blobOutcomeStatus = _blob?.CurrentStatus;
        ShowBlobResult(_blobOutcomeStatus);
    }

    private void SetReadLinkResult(string text, bool isError)
    {
        bool had = HasReadLinkResult;
        bool wasError = _isReadLinkResultError;
        _isReadLinkResultError = isError;
        if (SetProperty(ref _readLinkResult, text, nameof(ReadLinkResultText)) && had != HasReadLinkResult)
        {
            OnPropertyChanged(nameof(HasReadLinkResult));
        }

        if (wasError != isError)
        {
            OnPropertyChanged(nameof(IsReadLinkResultError));
        }
    }

    // A Test that didn't run for work under way found nothing
    private static bool FoundByTest(BlobTestResult? test) => test is { State: not BlobTestState.Busy };

    private BlobResultLine BlobLasting(BlobContainerStatus? status) =>
        AppText.BlobLastingResult(_blob is not null, _blob is { HasUploadLink: true }, status);

    private void ShowBlobResult(BlobContainerStatus? status)
    {
        BlobResultLine shown = _isTesting ? AppText.BlobTestingResult : _blobOutcome ?? BlobLasting(status);
        if (shown == _blobShown)
        {
            return;
        }

        _blobShown = shown;
        OnPropertyChanged(nameof(BlobResultTitle));
        OnPropertyChanged(nameof(BlobResultDetail));
        OnPropertyChanged(nameof(IsBlobResultSuccess));
        OnPropertyChanged(nameof(IsBlobResultWarning));
        OnPropertyChanged(nameof(IsBlobResultError));
    }

    private void SetSettingsResult(string text, bool isError)
    {
        _settingsResult = text;
        _isSettingsResultError = isError;
        RaiseSettingsStatus();
    }

    // An edit drops the last result, so the line then says the edits are unsaved
    private void SettingsChanged(object? sender, PropertyChangedEventArgs e) => EditChanged();

    private void ExceptionsChanged(object? sender, PropertyChangedEventArgs e) => EditChanged();

    private void EditChanged()
    {
        _settingsResult = "";
        _isSettingsResultError = false;
        RaiseSettingsStatus();
        OnPropertyChanged(nameof(HasUnsavedChanges));
        SaveCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
    }

    private void RaiseSettingsStatus()
    {
        OnPropertyChanged(nameof(SettingsStatusText));
        OnPropertyChanged(nameof(HasSettingsStatus));
        OnPropertyChanged(nameof(IsSettingsStatusError));
    }

    /// <summary>Raises the key lines and the expiry note again, so they read as of now. A page show calls it.</summary>
    internal void RefreshKeyTexts()
    {
        OnPropertyChanged(nameof(TokenStatusText));
        OnPropertyChanged(nameof(AbuseKeyStatusText));
        OnPropertyChanged(nameof(BlobLinkStatusText));
        OnPropertyChanged(nameof(HasBlobQueueElsewhere));
        OnPropertyChanged(nameof(BlobQueueText));
        BlobContainerStatus? status = _blob?.CurrentStatus;
        if (!_isTesting && _blobOutcome is not null && status != _blobOutcomeStatus)
        {
            _blobOutcome = null;
        }

        ShowBlobResult(status);
        // Both notes read the clock, and the read link's the upload record too; neither raises the form
        Settings.RefreshExpiry();
        UpdateReadLinkNote();

        RefreshCommands();
    }

    /// <summary>A page show drops the bar's last result unless a Test runs or it is what a Test found wrong.</summary>
    internal void PageShown()
    {
        if (!_isTesting && !_blobOutcomeLasts)
        {
            _blobOutcome = null;
        }

        SetReadLinkResult("", isError: false);
        RefreshKeyTexts();
    }

    // A token or key saved outside the page (a first-run or update prompt, Check AbuseIPDB's prompt) ends with a gate
    // flip or the prompt closing, so the key texts follow it here.
    private void GateChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(IsStarted));
        RefreshKeyTexts();
    }

    // The inputs' switch follows the same things as the commands: IsWorking, the gate and disposal
    private void RefreshCommands()
    {
        OnPropertyChanged(nameof(CanEditInputs));
        SaveCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
        ChooseFolderCommand.NotifyCanExecuteChanged();
        UseDefaultFolderCommand.NotifyCanExecuteChanged();
        AddExceptionCommand.NotifyCanExecuteChanged();
        ResetTokenCommand.NotifyCanExecuteChanged();
        SetAbuseKeyCommand.NotifyCanExecuteChanged();
        RemoveAbuseKeyCommand.NotifyCanExecuteChanged();
        SetBlobLinkCommand.NotifyCanExecuteChanged();
        RemoveBlobLinkCommand.NotifyCanExecuteChanged();
        TestBlobLinkCommand.NotifyCanExecuteChanged();
        SetReadLinkCommand.NotifyCanExecuteChanged();
        CopyExceptionNetworkCommand.NotifyCanExecuteChanged();
    }

    // A failure's line clears the last save line, as any feedback does; a success raises nothing on the editor
    private async Task CopyExceptionNetworkAsync(ExceptionRow? row)
    {
        if (row is null || _disposed)
        {
            return;
        }

        try
        {
            await _ui.CopyTextAsync(row.NetworkText);
        }
        catch (Exception)
        {
            if (!_disposed)
            {
                Exceptions.ShowCopyFailed();
            }

            return;
        }

        if (!_disposed)
        {
            Exceptions.ClearCopyFailed();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _gate.Changed -= GateChanged;
        if (_abuseKeys is not null)
        {
            _abuseKeys.IsOpenChanged -= GateChanged;
        }

        if (_blobLinks is not null)
        {
            _blobLinks.IsOpenChanged -= GateChanged;
        }

        Settings.PropertyChanged -= SettingsChanged;
        Exceptions.PropertyChanged -= ExceptionsChanged;
        RefreshCommands();
    }
}
