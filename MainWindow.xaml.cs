using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using WinRT.Interop;

namespace EricWorkHub;

public sealed partial class MainWindow : Window
{
    public ObservableCollection<RecentItemViewModel> RecentItems { get; } = new();
    private readonly DispatcherQueueTimer _timer;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly HubService _hub = new();
    private readonly OperationService _operations = new();
    private readonly List<PlatformTab> _platformTabs = [];
    private readonly IconService _icons = new();
    private readonly ForegroundRefreshPolicy _refresh = new();
    private readonly Windows.UI.ViewManagement.UISettings _animationSettings = new();
    private bool _closed, _applicationsLoaded;
    private PlatformTab? _selectedPlatformTab;
    private HashSet<string> _refreshWarnings = new(StringComparer.Ordinal);
    private XamlRoot? _titleBarXamlRoot;
    private Flyout? _settingsFlyout;
    private Storyboard? _applicationSwitchAnimation;
    private IntPtr _windowIcon;
    private WindowStateTracker? _windowState;

    private sealed record PlatformTab(IAppPlatform Platform, RadioButton Button, TextBlock Label, ListView List,
        ObservableCollection<ApplicationItemViewModel> Items, int Index);

    public MainWindow()
    {
        InitializeComponent();
        AnnouncementsControl.RefreshRequested += () => _ = RefreshCloudAsync();
        AnnouncementsControl.ReadFailed += () => ShowWarning(Text.T("AnnouncementReadFailed"));
        InitializePlatformTabs();
        DocumentPanel.ResizeRequested += DocumentPanel_ResizeRequested;
        InitializeTitleBar();
        LoadWindowState();
        AppWindow.Changed += WindowChanged;
        Activated += OnWindowActivated;
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = ForegroundRefreshPolicy.Interval;
        _timer.Tick += OnTimer;

        ApplyApps(_hub.Snapshot.Apps, false);
        ApplyApplicationTab();
    }

    private void InitializePlatformTabs()
    {
        foreach (var platform in _hub.Platforms)
        {
            int index = _platformTabs.Count;
            string name = platform.Info.Label;
            var label = new TextBlock
            {
                Text = name, FontSize = 13, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var button = new RadioButton
            {
                GroupName = "ApplicationTabs", Style = (Style)Application.Current.Resources["ApplicationSwitchSegmentStyle"], Content = label
            };
            AutomationProperties.SetName(button, name);
            button.Click += ApplicationTab_Click;
            button.ContextRequested += ApplicationTab_ContextRequested;
            button.PreviewKeyDown += ApplicationTab_KeyDown;

            var items = new ObservableCollection<ApplicationItemViewModel>();
            var list = new ListView
            {
                Style = (Style)ApplicationPanel.Resources["ApplicationListStyle"],
                ItemTemplate = (DataTemplate)ApplicationPanel.Resources["ApplicationItemTemplate"],
                ItemsSource = items, ItemContainerTransitions = new TransitionCollection(), Visibility = Visibility.Collapsed
            };
            list.ItemClick += ApplicationList_ItemClick;
            var tab = new PlatformTab(platform, button, label, list, items, index);
            button.Tag = tab;
            ApplicationSegments.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(button, index);
            ApplicationSegments.Children.Add(button);
            ApplicationLists.Children.Add(list);
            _platformTabs.Add(tab);
        }
        _selectedPlatformTab = _platformTabs.FirstOrDefault();
        ApplicationSwitch.Visibility = _selectedPlatformTab == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void InitializeTitleBar()
    {
        if (Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported()) SystemBackdrop = new DesktopAcrylicBackdrop();
        ExtendsContentIntoTitleBar = true;
        Title = "EricWorkHub";
        TitleBarText.Text = Title;
        SetTitleBar(TitleBarDragRegion);
        TitleBarGrid.Loaded += TitleBarGrid_Loaded;
        TitleBarGrid.SizeChanged += TitleBarGrid_SizeChanged;
        VersionText.Text = AppVersion.DisplayVersion;
        AppWindow.TitleBar.ButtonBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
        try
        {
            _windowIcon = AppIconService.GetDefaultIconHandle();
            if (_windowIcon != IntPtr.Zero)
            {
                IntPtr window = WindowNative.GetWindowHandle(this);
                SendMessage(window, 0x0080, (IntPtr)1, _windowIcon);
                SendMessage(window, 0x0080, IntPtr.Zero, _windowIcon);
            }
            TitleBarIcon.Source = AppIconService.GetBitmapImage();
        }
        catch (Exception ex) { LogService.Write("Window", "Window icon unavailable", ex, level: LogService.LogLevel.Warn); }
    }

    private void TitleBarGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (_titleBarXamlRoot != null) _titleBarXamlRoot.Changed -= TitleBarXamlRoot_Changed;
        _titleBarXamlRoot = TitleBarGrid.XamlRoot;
        if (_titleBarXamlRoot != null) _titleBarXamlRoot.Changed += TitleBarXamlRoot_Changed;
        UpdateTitleBarInsets();
    }

    private void TitleBarGrid_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarInsets();
    private void TitleBarXamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateTitleBarInsets();
    private void UpdateTitleBarInsets()
    {
        if (TitleBarGrid.XamlRoot == null || _closed) return;
        try
        {
            double scale = TitleBarGrid.XamlRoot.RasterizationScale;
            if (scale <= 0) return;
            double right = AppWindow.TitleBar.RightInset / scale + 12;
            if (Math.Abs(TitleBarActionsPanel.Margin.Right - right) < 0.1) return;
            TitleBarActionsPanel.Margin = new Thickness(0, 0, right, 0);
            LogService.Write("UI", $"Title bar caption inset updated right={right:F1} scale={scale:F2}");
        }
        catch (Exception ex) { LogService.Write("UI", "Title bar caption inset update failed", ex, level: LogService.LogLevel.Warn); }
    }

    private void MenuAuthorIcon_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image image) image.Source = AppIconService.GetBitmapImage();
    }
    private void MenuVersionText_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock text) text.Text = AppVersion.DisplayVersion;
    }
    private void AuthorText_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock text) text.Text = Text.T("Author");
    }
    private async void StorePage_Click(object sender, RoutedEventArgs e) => RenderOperation(await _operations.OpenStorePageAsync());
    private async void ProjectLink_Click(object sender, RoutedEventArgs e) => RenderOperation(await _operations.OpenProjectAsync(false));
    private async void NewIssue_Click(object sender, RoutedEventArgs e) => RenderOperation(await _operations.OpenNewIssueAsync());
    private async void ReleasesLink_Click(object sender, RoutedEventArgs e) => RenderOperation(await _operations.OpenProjectAsync(true));

    private async void Privacy_Click(object sender, RoutedEventArgs e)
    {
        using var operation = LogService.StartOperation("UI", "Open privacy and permissions dialog");
        try
        {
            await _dialogGate.WaitAsync(_shutdown.Token);
            try
            {
                if (_closed || Content is not FrameworkElement { XamlRoot: { } root }) return;
                var scroll = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollMode = ScrollMode.Enabled,
                    HorizontalScrollMode = ScrollMode.Disabled,
                    MaxHeight = Math.Clamp(root.Size.Height - 140, 80, 400),
                    Content = new StackPanel
                    {
                        Margin = new Thickness(0, 0, 16, 0),
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = Text.T(Distribution.IsStoreBuild ? "StorePrivacyContent" : "PrivacyContent"),
                                TextWrapping = TextWrapping.Wrap,
                                IsTextSelectionEnabled = true
                            },
                            new HyperlinkButton
                            {
                                Content = Text.T("PrivacyPolicyLink"),
                                NavigateUri = new Uri("https://ericzhang233.github.io/EricWorkHub/"),
                                Padding = new Thickness(0)
                            }
                        }
                    }
                };
                await new ContentDialog
                {
                    Title = Text.T("PrivacyTitle"),
                    Content = scroll,
                    CloseButtonText = Text.T("UpdateClose"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = root,
                    FullSizeDesired = false
                }.ShowAsync();
            }
            finally { _dialogGate.Release(); }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex) { LogService.Write("UI", "Privacy and permissions dialog failed", ex, level: LogService.LogLevel.Warn); }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        _settingsFlyout ??= CreateSettingsFlyout();
        ((SettingsFlyoutControl)_settingsFlyout.Content).Sync(ConfigService.DocumentOpening, GitHubCredentials.Token.Length != 0);
        MoreMenuFlyout.Hide();
        _settingsFlyout.ShowAt(BtnMore);
        LogService.Write("UI", "Settings opened");
    }

    private Flyout CreateSettingsFlyout()
    {
        var settings = new SettingsFlyoutControl();
        settings.DocumentOpeningRequested += mode =>
        {
            if (ConfigService.TrySaveDocumentOpening(mode)) return;
            settings.Sync(ConfigService.DocumentOpening, GitHubCredentials.Token.Length != 0);
            ShowWarning(Text.T("SettingsSaveFailed"));
        };
        settings.OpenCacheRequested += async () => RenderOperation(await _operations.OpenCacheAsync());
        settings.GitHubTokenRequested += value =>
        {
            if (!GitHubCredentials.IsValid(value)) { ShowWarning(Text.T("GitHubTokenInvalid")); return; }
            if (GitHubCredentials.TrySave(value)) settings.SyncToken(value.Length != 0);
            else ShowWarning(Text.T("SettingsSaveFailed"));
        };
        var flyout = new Flyout { Content = settings, Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        flyout.Closed += (_, _) => settings.ResetTokenEditor();
        return flyout;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr parameter, IntPtr value);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(IntPtr icon);

    private void OnTimer(DispatcherQueueTimer sender, object args)
    {
        if (!_refresh.RunTimer || _closed) return;
        _ = RefreshAsync();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        bool gained = _refresh.SetActive(args.WindowActivationState != WindowActivationState.Deactivated);
        if (_refresh.RunTimer) _timer.Start();
        else _timer.Stop();
        if (gained)
        {
            _ = RefreshAsync();
            _ = StartUpdateCheckAsync();
        }
    }

    private async Task RefreshAsync()
    {
        if (!_refresh.TryBegin()) return;
        BusyIndicator.IsActive = true;
        try
        {
            var snapshot = await _hub.RefreshAsync(true, _shutdown.Token, ready =>
            {
                if (_closed) return;
                _applicationsLoaded = true;
                ApplyApps(ready.Apps, false);
                ApplyRecent(ready.Documents);
                UpdateAppsEmptyState();
            });
            if (!_closed && snapshot != null)
            {
                ApplyRecent(snapshot.Documents);
                var newWarnings = snapshot.Warnings.Where(warning => !_refreshWarnings.Contains(warning)).ToArray();
                _refreshWarnings = snapshot.Warnings.ToHashSet(StringComparer.Ordinal);
                if (newWarnings.Length != 0) ShowWarning(string.Join(Text.T("MessageSeparator"), newWarnings));
                UpdateAppsEmptyState();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        finally
        {
            bool again = _refresh.Complete();
            if (!_closed) BusyIndicator.IsActive = false;
            if (again) _ = RefreshAsync();
        }
    }

    private void ApplyApps(IReadOnlyList<DetectedApp> apps, bool force)
    {
        _icons.SetApplications(apps, force);
        var byPlatform = apps.ToLookup(app => app.PlatformId, StringComparer.Ordinal);
        foreach (var tab in _platformTabs)
            ApplyApplicationList(tab.Items, byPlatform[tab.Platform.Info.Id].ToArray(), force);
    }

    private void ApplyApplicationList(ObservableCollection<ApplicationItemViewModel> items, IReadOnlyList<DetectedApp> apps, bool force)
    {
        StableList.Apply(items, apps, item => item.Model.Key, app => app.Key, app =>
        {
            var item = new ApplicationItemViewModel(app);
            _ = LoadAppIconAsync(item);
            return item;
        }, (item, app) =>
        {
            bool reload = force || item.Icon == null || !item.Model.Targets.SequenceEqual(app.Targets);
            item.Update(app);
            if (reload) _ = LoadAppIconAsync(item);
        });
    }

    private async Task LoadAppIconAsync(ApplicationItemViewModel item)
    {
        int request = ++item.IconRequest;
        try
        {
            var app = item.Model;
            var icon = await _icons.ForAppAsync(app, _shutdown.Token);
            if (!_closed && item.IconRequest == request && ReferenceEquals(item.Model, app)) item.Icon = icon;
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex) { LogService.Write("Icon", "Application icon failed", ex, level: LogService.LogLevel.Warn); }
    }

    private void ApplyRecent(IReadOnlyList<RecentItem> items)
    {
        StableList.Apply(RecentItems, items, item => item.Model.Identity, item => item.Identity,
            item => new RecentItemViewModel(item), (view, model) => view.Update(model));
        foreach (var item in RecentItems)
            if (RecentList.ContainerFromItem(item) is ListViewItem) _ = LoadDocumentIconAsync(item);
    }

    private void UpdateAppsEmptyState()
    {
        string? key = _applicationsLoaded && _selectedPlatformTab is { Items.Count: 0 } tab ? tab.Platform.Info.EmptyTextKey : null;
        if (key != null) AppsEmpty.Text = Text.T(key);
        AppsEmpty.Visibility = key == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyApplicationTab(PlatformTab? previous = null)
    {
        if (_selectedPlatformTab is { } selectedTab)
        {
            Grid.SetColumn(ApplicationSwitchSelection, selectedTab.Index);
            if (previous != null) AnimateApplicationSwitch(previous.Index, selectedTab.Index);
        }
        foreach (var tab in _platformTabs)
        {
            bool selected = ReferenceEquals(tab, _selectedPlatformTab);
            tab.Button.IsChecked = selected;
            string tooltip = tab.Platform.Info.Tooltip(selected);
            ToolTipService.SetToolTip(tab.Button, new TextBlock { Text = tooltip, TextWrapping = TextWrapping.Wrap, MaxWidth = 300 });
            AutomationProperties.SetHelpText(tab.Button, tooltip);
            tab.Label.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            tab.Label.Opacity = selected ? 1 : 0.6;
            tab.List.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateAppsEmptyState();
    }

    private void SelectApplicationTab(PlatformTab tab)
    {
        var previous = _selectedPlatformTab;
        if (ReferenceEquals(previous, tab)) return;
        _selectedPlatformTab = tab;
        ApplyApplicationTab(previous);
        LogService.Write("UI", $"Application tab selected platform={tab.Platform.Info.Id}");
    }

    private void AnimateApplicationSwitch(int previous, int current)
    {
        double offset = ApplicationSwitchOffset.X + (previous - current) * ApplicationSwitchSelection.ActualWidth;
        _applicationSwitchAnimation?.Stop();
        if (!_animationSettings.AnimationsEnabled || Math.Abs(offset) < 0.5) return;

        var slide = new DoubleAnimation
        {
            From = offset,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        Storyboard.SetTarget(slide, ApplicationSwitchOffset);
        Storyboard.SetTargetProperty(slide, nameof(TranslateTransform.X));
        _applicationSwitchAnimation = new Storyboard();
        _applicationSwitchAnimation.Children.Add(slide);
        _applicationSwitchAnimation.Begin();
    }

    private async void ApplicationTab_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || sender is not RadioButton { Tag: PlatformTab tab }) return;
        if (ReferenceEquals(tab, _selectedPlatformTab)) await OpenApplicationManagerAsync(tab.Platform);
        else SelectApplicationTab(tab);
    }

    private async void ApplicationTab_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        args.Handled = true;
        if (sender is RadioButton { Tag: PlatformTab tab }) await OpenApplicationManagerAsync(tab.Platform);
    }

    private void ApplicationTab_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (sender is not RadioButton { Tag: PlatformTab tab }) return;
        int? index = args.Key switch
        {
            Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Up => Math.Max(0, tab.Index - 1),
            Windows.System.VirtualKey.Right or Windows.System.VirtualKey.Down => Math.Min(_platformTabs.Count - 1, tab.Index + 1),
            Windows.System.VirtualKey.Home => 0,
            Windows.System.VirtualKey.End => _platformTabs.Count - 1,
            _ => null
        };
        if (!index.HasValue) return;
        var selected = _platformTabs[index.Value];
        SelectApplicationTab(selected);
        selected.Button.Focus(FocusState.Keyboard);
        args.Handled = true;
    }

    private async void RecentList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not RecentItemViewModel item) return;
        await LoadDocumentIconAsync(item);
    }

    private async Task LoadDocumentIconAsync(RecentItemViewModel item)
    {
        if (!item.Preview.TryBegin(out int request)) return;
        try
        {
            var icon = await _icons.ForDocumentAsync(item.Model, _shutdown.Token);
            if (item.Preview.Complete(request, icon != null) && !_closed) item.Icon = icon;
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { item.Preview.Complete(request, false); }
        catch (Exception ex) { item.Preview.Complete(request, false); LogService.Write("Icon", "Visible document icon failed", ex, level: LogService.LogLevel.Warn); }
    }

    private void Document_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement element || element.DataContext is not RecentItemViewModel item) return;
        args.Handled = true;
        var target = DocumentActions.Menu(item.Model);
        var menu = new MenuFlyout();
        var reveal = new MenuFlyoutItem { Text = Text.T(target.IsWeb ? "OpenWebLocation" : "RevealDocument"), Icon = new FontIcon { Glyph = "\uE838" } };
        var copy = new MenuFlyoutItem { Text = Text.T(target.IsLink ? "CopyLink" : "CopyPath"), Icon = new FontIcon { Glyph = "\uE8C8" } };
        reveal.Click += async (_, _) => RenderOperation(await _operations.OpenContainingLocationAsync(item.Model));
        copy.Click += (_, _) =>
        {
            try
            {
                var content = new Windows.ApplicationModel.DataTransfer.DataPackage();
                content.SetText(target.CopyText);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(content);
                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                LogService.Write("Document", "Document target copied to clipboard");
            }
            catch (Exception ex) { LogService.Write("Document", "Copy target failed", ex, level: LogService.LogLevel.Warn); ShowWarning(Text.T("CopyFailed")); }
        };
        menu.Items.Add(reveal);
        menu.Items.Add(copy);
        if (args.TryGetPosition(element, out var position)) menu.ShowAt(element, new FlyoutShowOptions { Position = position });
        else menu.ShowAt(element);
    }
    private async void ApplicationList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ApplicationItemViewModel app) return;
        RenderOperation(await _operations.OpenAppAsync(app.Model));
    }

    private async Task OpenApplicationManagerAsync(IAppPlatform platform)
    {
        if (_closed) return;
        NotificationMessage? status = null;
        bool complete = false;
        var progress = new Progress<AppPlatformProgress>(update =>
        {
            if (_closed || complete) return;
            string message = update.Percent is { } percent ? Text.F("ManagerPercent", update.Message, percent) : update.Message;
            if (status == null) status = Notifications.BeginProgress(message, update.Percent);
            else status.UpdateProgress(message, update.Percent);
        });
        try
        {
            var result = await platform.OpenManagerAsync(_shutdown.Token, progress);
            if (result.Message != null)
                Notify(result.Message, result.Kind switch
                {
                    AppPlatformMessageKind.Success => NotificationLevel.Success,
                    AppPlatformMessageKind.Error => NotificationLevel.Error,
                    _ => NotificationLevel.Info
                });
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex)
        {
            LogService.Write("UI", $"Platform manager failed platform={platform.Info.Id}", ex, level: LogService.LogLevel.Warn);
            ShowWarning(Text.F("PlatformManagerFailed", platform.Info.Label));
        }
        finally
        {
            complete = true;
            if (!_closed) Notifications.EndProgress(status);
        }
    }

    private async void RecentList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is RecentItemViewModel item)
            RenderOperation(await _operations.OpenDocumentAsync(item.Model, _selectedPlatformTab?.Platform, _hub.Snapshot.Apps,
                ConfigService.DocumentOpening));
    }
    private void RenderOperation(string? error) { if (error != null) ShowWarning(error); }
    private void ShowWarning(string message) => Notify(message, NotificationLevel.Error);
    private void Notify(string message, NotificationLevel level) { if (!_closed) Notifications.Notify(message, level); }

    private void DocumentPanel_ResizeRequested(object? sender, double delta) => SetColumnWidth(LeftColumn.Width.Value + delta);
    private void SetColumnWidth(double width) => LeftColumn.Width = new GridLength(Math.Clamp(width, LeftColumn.MinWidth, LeftColumn.MaxWidth));

    private void LoadWindowState()
    {
        try
        {
            var areas = DisplayArea.FindAll();
            var displays = new List<WindowBounds>();
            for (int index = 0; index < areas.Count; index++)
            {
                var work = areas[index].WorkArea;
                displays.Add(new(work.X, work.Y, work.Width, work.Height));
            }
            if (displays.Count == 0) throw new InvalidOperationException("No display work area available");
            var state = WindowStateService.Load(new(AppWindow.Position.X, AppWindow.Position.Y, 900, 650), displays);
            var bounds = WindowPlacement.Fit(state.Bounds, displays);
            AppWindow.MoveAndResize(new(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            uint dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this));
            bounds = WindowPlacement.Restore(state.Bounds, state.Dpi, dpi, displays);
            AppWindow.MoveAndResize(new(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            _windowState = new(state with { Bounds = bounds, Dpi = dpi });
            SetColumnWidth(state.ColumnWidth);
            if (state.Maximized && AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();
        }
        catch (Exception ex) { LogService.Write("Window", "Window bounds restore failed", ex, level: LogService.LogLevel.Warn); }
    }

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_closed || _windowState == null || sender.Presenter is not OverlappedPresenter presenter) return;
        WindowMode mode = presenter.State switch
        {
            OverlappedPresenterState.Maximized => WindowMode.Maximized,
            OverlappedPresenterState.Minimized => WindowMode.Minimized,
            _ => WindowMode.Normal
        };
        _windowState.Observe(mode, new(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height), GetDpiForWindow(WindowNative.GetWindowHandle(this)));
        if (mode == WindowMode.Minimized) { _refresh.SetActive(false); _timer.Stop(); }
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        WindowChanged(AppWindow, null!);
        _closed = true;
        _applicationSwitchAnimation?.Stop();
        Notifications.Clear();
        DocumentPanel.ResizeRequested -= DocumentPanel_ResizeRequested;
        _refresh.Close();
        AppWindow.Changed -= WindowChanged;
        _timer.Stop();
        _timer.Tick -= OnTimer;
        Activated -= OnWindowActivated;
        _shutdown.Cancel();
        TitleBarGrid.Loaded -= TitleBarGrid_Loaded;
        TitleBarGrid.SizeChanged -= TitleBarGrid_SizeChanged;
        if (_titleBarXamlRoot != null) _titleBarXamlRoot.Changed -= TitleBarXamlRoot_Changed;
        if (_windowIcon != IntPtr.Zero) { DestroyIcon(_windowIcon); _windowIcon = IntPtr.Zero; }
        if (_windowState != null) WindowStateService.Save(_windowState.State with { ColumnWidth = LeftColumn.Width.Value });
        LogService.Write("App", "Main window closed; refresh cancelled");
        LogService.FlushAndStop();
    }
}
