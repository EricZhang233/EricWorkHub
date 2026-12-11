using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace EricWorkHub;

public sealed partial class AnnouncementFlyoutControl : UserControl
{
    private readonly ObservableCollection<Expander> _entries = [];
    private readonly SolidColorBrush _unreadBrush = new(Windows.UI.Color.FromArgb(255, 196, 43, 28));
    private sealed record RowState(Announcement Item, Ellipse Marker);
    private CloudConfig? _source;
    internal event Action? RefreshRequested;
    internal event Action? ReadFailed;

    public AnnouncementFlyoutControl()
    {
        InitializeComponent();
        Entries.ItemsSource = _entries;
        StateText.Text = Text.T("AnnouncementsLoading");
    }

    internal void Show(CloudConfig source, CloudSnapshot snapshot)
    {
        _source = source;
        StableList.Apply(_entries, snapshot.Announcements, row => ((RowState)row.Tag).Item.Id, item => item.Id,
            item => { var row = new Expander { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 4) }; Bind(row, item); row.Expanding += OnExpanding; return row; },
            (row, item) => { if (((RowState)row.Tag).Item != item) Bind(row, item); });
        StateText.Text = snapshot.FetchedAt != null ? Text.T("AnnouncementsEmpty")
            : Text.T(snapshot.HasData ? "AnnouncementsCached" : "AnnouncementsUnavailable");
        StateText.Visibility = snapshot.Announcements.Count == 0 || snapshot.FetchedAt == null ? Visibility.Visible : Visibility.Collapsed;
        UpdateBell();
    }

    private void Bind(Expander row, Announcement item)
    {
        var header = new StackPanel { Spacing = 2 };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var marker = new Ellipse { Width = 6, Height = 6, Fill = _unreadBrush,
            VerticalAlignment = VerticalAlignment.Center, Visibility = _source!.IsRead(item.Id) ? Visibility.Collapsed : Visibility.Visible };
        heading.Children.Add(marker);
        heading.Children.Add(new TextBlock { Text = item.Title, MaxWidth = 255, TextWrapping = TextWrapping.Wrap });
        header.Children.Add(heading);
        if (item.Time is { } date) header.Children.Add(new TextBlock { Text = date.ToLocalTime().ToString("g"), FontSize = 11, Opacity = 0.7 });
        row.Header = header;
        row.Content = CreateBody(item.Body);
        row.Tag = new RowState(item, marker);
    }

    private void OnExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        foreach (var entry in _entries)
            if (!ReferenceEquals(entry, sender)) entry.IsExpanded = false;
        if (sender.Tag is not RowState row || _source == null) return;
        if (!_source.MarkRead(row.Item.Id)) { ReadFailed?.Invoke(); return; }
        row.Marker.Visibility = Visibility.Collapsed;
        UpdateBell();
    }

    private void UpdateBell()
    {
        bool unread = _entries.Any(row => !_source!.IsRead(((RowState)row.Tag).Item.Id));
        if (unread) BellIcon.Foreground = _unreadBrush;
        else BellIcon.ClearValue(IconElement.ForegroundProperty);
        AutomationProperties.SetName(Bell, Text.T(unread ? "AnnouncementsUnread" : "Announcements"));
    }

    private void OnOpened(object sender, object e) => RefreshRequested?.Invoke();

    private static RichTextBlock CreateBody(string body)
    {
        var rich = new RichTextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var paragraph = new Paragraph();
        var lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0) paragraph.Inlines.Add(new LineBreak());
            string line = lines[i];
            if (line.StartsWith("- ") || line.StartsWith("* ")) line = "• " + line[2..];
            int end = 0;
            foreach (Match match in Regex.Matches(line, @"\[([^\]]+)\]\((https?://[^\s<>]+?)\)|https?://[^\s<>]+", RegexOptions.IgnoreCase))
            {
                AddText(line[end..match.Index]);
                string url = match.Groups[2].Success ? match.Groups[2].Value : match.Value;
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0)
                {
                    var link = new Hyperlink { NavigateUri = uri };
                    link.Inlines.Add(new Run { Text = match.Groups[1].Success ? match.Groups[1].Value : match.Value });
                    paragraph.Inlines.Add(link);
                }
                else AddText(match.Value);
                end = match.Index + match.Length;
            }
            AddText(line[end..]);
        }
        rich.Blocks.Add(paragraph);
        return rich;

        void AddText(string text)
        {
            if (text.Length != 0) paragraph.Inlines.Add(new Run { Text = text.Replace("**", "").Replace("`", "") });
        }
    }
}
