using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using PoorMansFeed.Core;

namespace PoorMansFeed;

/// <summary>The kit's About box with where to report a problem added. The kit's own stays as it was copied, unopened.</summary>
public sealed partial class AboutAppDialog : Window
{
    private readonly Func<WebPage, Task>? _openPage;

    public AboutAppDialog() => InitializeComponent();

    internal AboutAppDialog(Func<WebPage, Task> openPage) : this()
    {
        ArgumentNullException.ThrowIfNull(openPage);
        _openPage = openPage;
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private async void OpenClicked(object? sender, RoutedEventArgs e)
    {
        if (_openPage is null)
        {
            return;
        }

        ShowStatus("");
        try
        {
            await _openPage(WebPage.GitHubIssues);
        }
        catch (Exception)
        {
            // A launched browser proves nothing, so only a failure gets a line; nothing escapes the handler
            ShowStatus(AppText.WebPageOpenFailed);
        }
    }

    private void ShowStatus(string line)
    {
        TextBlock status = this.FindControl<TextBlock>("StatusText")!;
        status.Text = line;
        status.Classes.Set("placeholder", string.IsNullOrEmpty(line));
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
