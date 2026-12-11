using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EricWorkHub;

public sealed partial class SettingsFlyoutControl : UserControl
{
    private bool _synchronizing = true;
    internal event Action<DocumentOpeningMode>? DocumentOpeningRequested;
    internal event Action? OpenCacheRequested;
    internal event Action<string>? GitHubTokenRequested;

    public SettingsFlyoutControl()
    {
        InitializeComponent();
        _synchronizing = false;
    }

    internal void Sync(DocumentOpeningMode mode, bool tokenConfigured)
    {
        _synchronizing = true;
        DocumentOpeningSelector.SelectedIndex = (int)mode;
        SyncToken(tokenConfigured);
        _synchronizing = false;
    }

    private void DocumentOpening_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_synchronizing && DocumentOpeningSelector.SelectedIndex >= 0)
            DocumentOpeningRequested?.Invoke((DocumentOpeningMode)DocumentOpeningSelector.SelectedIndex);
    }

    private void OpenCache_Click(object sender, RoutedEventArgs args) => OpenCacheRequested?.Invoke();

    internal void SyncToken(bool configured)
    {
        ResetTokenEditor();
        TokenStatus.Text = Text.T(configured ? "GitHubTokenConfigured" : "GitHubTokenNotConfigured");
        ClearTokenButton.IsEnabled = configured;
    }

    internal void ResetTokenEditor()
    {
        TokenBox.Password = "";
        TokenEditor.Visibility = Visibility.Collapsed;
        EditTokenButton.IsEnabled = true;
    }

    private void EditToken_Click(object sender, RoutedEventArgs e)
    {
        EditTokenButton.IsEnabled = false;
        TokenEditor.Visibility = Visibility.Visible;
        TokenBox.Focus(FocusState.Programmatic);
    }

    private void SaveToken_Click(object sender, RoutedEventArgs e) => GitHubTokenRequested?.Invoke(TokenBox.Password.Trim());
    private void ClearToken_Click(object sender, RoutedEventArgs e) => GitHubTokenRequested?.Invoke("");
    private void CancelToken_Click(object sender, RoutedEventArgs e) => ResetTokenEditor();
}
