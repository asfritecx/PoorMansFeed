using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PoorMansFeed.Core.BlobStorage;

namespace PoorMansFeed;

/// <summary>
/// What the Copy links dialog lists for one feed. A class, not a record, and the whole links are never public, because
/// each carries the read link's SAS.
/// </summary>
public sealed class CopyLinksPrompt
{
    public CopyLinksPrompt(string feedName, IReadOnlyList<(string Key, string Link)> links, string cautionText,
                           bool isCautionWarning)
    {
        ArgumentNullException.ThrowIfNull(feedName);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(cautionText);
        FeedName = feedName;
        Rows = [.. links.Select(link => new CopyLinksRow(link.Key, link.Link))];
        CautionText = cautionText;
        IsCautionWarning = isCautionWarning;
    }

    public string FeedName { get; }
    public IReadOnlyList<CopyLinksRow> Rows { get; }
    public string CautionText { get; }
    public bool IsCautionWarning { get; }

    public override string ToString() => AppText.CopyLinksTitle(FeedName);
}

/// <summary>One file in the Copy links dialog: shows its key, its family and its link without the query.</summary>
public sealed class CopyLinksRow
{
    internal CopyLinksRow(string key, string link)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(link);
        KeyText = key;
        Link = link;
        int query = link.IndexOf('?', StringComparison.Ordinal);
        TooltipText = query < 0 ? link : link[..query];
        DetailText = AppText.CopyLinkDetail(key, link.Length);
        IsTooLong = link.Length > BlobLinks.ConnectorLinkMaxLength;
        CopyName = AppText.CopyLinkName(key);
    }

    public string KeyText { get; }
    public string TooltipText { get; }
    public string DetailText { get; }
    public bool IsTooLong { get; }
    public string CopyName { get; }

    internal string Link { get; }

    public override string ToString() => KeyText;
}

/// <summary>Behind the Copy links dialog; holds no Avalonia types.</summary>
public sealed class CopyLinksModel : ObservableObject
{
    private readonly Func<string, Task> _copyText;
    private string _copyStatusText = "";

    public CopyLinksModel(CopyLinksPrompt prompt, Func<string, Task> copyText)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(copyText);
        _copyText = copyText;
        TitleText = AppText.CopyLinksTitle(prompt.FeedName);
        Rows = prompt.Rows;
        CautionText = prompt.CautionText;
        IsCautionWarning = prompt.IsCautionWarning;
        CopyCommand = new AsyncRelayCommand<CopyLinksRow>(CopyAsync, row => row is not null);
    }

    public string TitleText { get; }
    public string MessageText => AppText.CopyLinksMessage;
    public IReadOnlyList<CopyLinksRow> Rows { get; }
    public string CautionText { get; }
    public bool HasCaution => CautionText.Length > 0;
    public bool IsCautionWarning { get; }

    public string CopyStatusText
    {
        get => _copyStatusText;
        private set
        {
            if (SetProperty(ref _copyStatusText, value))
            {
                OnPropertyChanged(nameof(HasCopyStatus));
            }
        }
    }

    public bool HasCopyStatus => CopyStatusText.Length > 0;

    public IAsyncRelayCommand<CopyLinksRow> CopyCommand { get; }

    private async Task CopyAsync(CopyLinksRow? row)
    {
        if (row is null)
        {
            return;
        }

        try
        {
            await _copyText(row.Link);
            CopyStatusText = AppText.CopyLinkCopied(row.KeyText);
        }
        catch (Exception)
        {
            // Whatever the clipboard threw, the dialog says the copy failed and stays open
            CopyStatusText = AppText.CopyLinkCopyFailed;
        }
    }

    public override string ToString() => TitleText;
}
