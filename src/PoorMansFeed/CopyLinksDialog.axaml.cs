using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace PoorMansFeed;

/// <summary>Lists a saved feed's FortiGate files, each with its own Copy.</summary>
public sealed partial class CopyLinksDialog : Window
{
    public CopyLinksDialog() => InitializeComponent();

    internal CopyLinksDialog(CopyLinksModel model) : this()
    {
        ArgumentNullException.ThrowIfNull(model);
        DataContext = model;
        Title = model.TitleText;
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
