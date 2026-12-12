using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using PoorMansFeed.Core.BlobStorage;
using PoorMansFeed.Core.ModSecurity;

namespace PoorMansFeed;

/// <summary>What the read link prompt shows for a text: the note, its tone, and whether Save may take it.</summary>
internal sealed record ReadLinkPromptState(string NoteText, bool IsError, bool IsCaution, bool CanSave);

/// <summary>
/// Judges the read link prompt's text by the Settings page's rule: a changed link the rule refuses can't be saved,
/// while the saved value as it is always can, so the prompt never blocks keeping what is already there.
/// </summary>
internal sealed class ReadLinkPromptModel(string savedReadLink, Func<BlobReadLink, bool>? isUploadLink, TimeProvider time)
{
    public string Saved { get; } = (savedReadLink ?? "").Trim();

    public ReadLinkPromptState Judge(string? text)
    {
        string trimmed = (text ?? "").Trim();
        BlobReadLinkNote note = AppText.BlobReadLinkNoteFor(trimmed, time.GetUtcNow(), isUploadLink);
        bool error = note.IsRefused || note.Nearness == SasExpiryNearness.Passed;
        bool caution = !error && (note.Nearness == SasExpiryNearness.Soon || note.RightsUnseen);
        bool canSave = !note.IsRefused || string.Equals(trimmed, Saved, StringComparison.Ordinal);
        return new ReadLinkPromptState(note.Text, error, caution, canSave);
    }
}

/// <summary>Asks for the Blob Storage read link, filled with the saved one. Returns the trimmed text, or null when cancelled.</summary>
public sealed partial class ReadLinkDialog : Window
{
    private readonly ReadLinkPromptModel? _model;

    public ReadLinkDialog() => InitializeComponent();

    internal ReadLinkDialog(string savedReadLink, Func<BlobReadLink, bool>? isUploadLink, TimeProvider time) : this()
    {
        ArgumentNullException.ThrowIfNull(time);
        _model = new ReadLinkPromptModel(savedReadLink, isUploadLink, time);
        var box = this.FindControl<TextBox>("ReadLinkBox")!;
        box.Text = _model.Saved;
        // TextChanged is raised later, through the dispatcher; the property change keeps Save in step at once
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                Update();
            }
        };
        Update();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        var box = this.FindControl<TextBox>("ReadLinkBox")!;
        box.Focus();
        box.SelectAll();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void Update()
    {
        if (_model is null)
        {
            return;
        }

        ReadLinkPromptState state = _model.Judge(this.FindControl<TextBox>("ReadLinkBox")!.Text);
        var note = this.FindControl<TextBlock>("ReadLinkNote")!;
        note.Text = state.NoteText;
        note.Classes.Set("critical", state.IsError);
        note.Classes.Set("caution", state.IsCaution);
        note.Classes.Set("placeholder", state.NoteText.Length == 0);
        ToolTip.SetTip(note, state.NoteText.Length == 0 ? null : state.NoteText);
        this.FindControl<Button>("SaveButton")!.IsEnabled = state.CanSave;
    }

    private void SaveClicked(object? sender, RoutedEventArgs e)
    {
        if (_model is null)
        {
            return;
        }

        string text = this.FindControl<TextBox>("ReadLinkBox")!.Text ?? "";
        if (_model.Judge(text).CanSave)
        {
            Close(text.Trim());
        }
    }

    private void CancelClicked(object? sender, RoutedEventArgs e) => Close(null);
}
