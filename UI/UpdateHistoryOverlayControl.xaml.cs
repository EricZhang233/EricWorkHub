using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.UI.Text;

namespace EricWorkHub;

public sealed partial class UpdateHistoryOverlayControl : UserControl
{
    private CancellationTokenSource? _request;

    public UpdateHistoryOverlayControl() => InitializeComponent();

    internal async Task ShowAsync(UpdateService updates, Version? selected, CancellationToken token)
    {
        _request?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        _request = request;
        Visibility = Visibility.Visible;
        CloseButton.Focus(FocusState.Programmatic);
        VersionList.Items.Clear();
        ReleaseNotes.Content = null;
        ShowState(null, loading: true);
        try
        {
            var releases = await updates.GetHistoryAsync(false, request.Token);
            if (request.IsCancellationRequested) return;
            if (releases.Count == 0) { ShowState(Text.T("UpdateHistoryEmpty")); return; }
            foreach (var release in releases)
            {
                string title = $"v{release.Version}";
                if (release.Preview) title = Text.F("UpdatePreview", title);
                if (release.Version == UpdateService.CurrentVersion) title = Text.F("UpdateCurrent", title);
                var label = new StackPanel { Spacing = 2, Margin = new Thickness(0, 5, 0, 5) };
                label.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                if (release.PublishedAt is { } date)
                    label.Children.Add(new TextBlock { Text = date.ToLocalTime().ToString("d", CultureInfo.CurrentCulture), FontSize = 11 });
                VersionList.Items.Add(new ListViewItem { Content = label, Tag = release });
            }
            ShowState(null);
            VersionList.SelectedItem = VersionList.Items.OfType<ListViewItem>()
                .FirstOrDefault(item => ((ReleaseEntry)item.Tag).Version == selected) ?? VersionList.Items[0];
            VersionList.ScrollIntoView(VersionList.SelectedItem);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            LogService.Write("Update", "Release history unavailable", ex, level: LogService.LogLevel.Warn);
            if (!request.IsCancellationRequested) ShowState(Text.T("UpdateHistoryFailed"));
        }
        finally { if (_request == request) _request = null; }
    }

    private void ShowState(string? status, bool loading = false)
    {
        LoadingRing.IsActive = loading;
        LoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = status ?? "";
        StatusText.Visibility = status == null ? Visibility.Collapsed : Visibility.Visible;
        VersionPanel.Visibility = NotesScroll.Visibility = loading || status != null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Version_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VersionList.SelectedItem is not ListViewItem { Tag: ReleaseEntry release }) return;
        ReleaseNotes.Content = CreateNotes(release);
        NotesScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    internal static RichTextBlock CreateNotes(ReleaseEntry release)
    {
        var content = new RichTextBlock { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        AddParagraph(release.Name, 20, true);
        string notes = string.IsNullOrWhiteSpace(release.Notes) ? Text.T("UpdateNotesEmpty") : release.Notes;
        foreach (string raw in notes.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            bool heading = line.StartsWith('#');
            if (heading) line = line.TrimStart('#', ' ');
            if (line.StartsWith("- ") || line.StartsWith("* ")) line = "• " + line[2..];
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]+\)", "$1");
            AddParagraph(line.Replace("**", "").Replace("`", ""), heading ? 16 : 14, heading);
        }
        return content;

        void AddParagraph(string text, double size, bool heading)
        {
            var paragraph = new Paragraph { FontSize = size, Margin = new Thickness(0, heading ? 8 : 2, 0, 4) };
            if (heading) paragraph.FontWeight = FontWeights.SemiBold;
            paragraph.Inlines.Add(new Run { Text = text });
            content.Blocks.Add(paragraph);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        _request?.Cancel();
        Visibility = Visibility.Collapsed;
    }
}
