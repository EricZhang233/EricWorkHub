using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EricWorkHub;

public sealed partial class MainWindow
{
    private readonly UpdateService _updates = new();
    private bool _updateStarted, _checkingUpdate;

    private async Task StartUpdateCheckAsync()
    {
        if (_updateStarted) return;
        _updateStarted = true;
        bool installed = UpdateService.IsInstalled();
        if (installed) _ = Task.Run(UpdateService.CleanStaging);
        if (installed && UpdateService.TakeResult() is { } result)
        {
            if (result.Code == 0 && result.Version == AppVersion.Version)
                Notify(Text.F(result.Action == InstallOperation.Reinstall ? "UpdateReinstallCompleted" : "UpdateCompleted", result.Version), NotificationLevel.Success);
            else
                Notify(Text.F(result.Action == InstallOperation.Reinstall ? "UpdateReinstallFailed" : "UpdateInstallFailed", result.Code), NotificationLevel.Error);
        }
        if (installed) await CheckForUpdatesAsync(manual: false);
        else await RefreshCloudAsync();
    }

    private async void UpdateCheck_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(manual: true);

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (Distribution.IsStoreBuild)
        {
            if (manual) RenderOperation(await _operations.OpenStorePageAsync());
            return;
        }
        if (manual && _checkingUpdate) return;
        if (manual && !UpdateService.IsInstalled())
        {
            Notify(Text.T("UpdateInstallRequired"), NotificationLevel.Info);
            return;
        }
        NotificationMessage? status = null;
        if (manual)
        {
            _checkingUpdate = true;
            CheckForUpdatesItem.IsEnabled = false;
            status = Notifications.BeginProgress(Text.T("UpdateChecking"), null);
        }
        try
        {
            var cloud = RefreshCloudAsync();
            var releases = await _updates.GetHistoryAsync(manual, _shutdown.Token);
            var policy = await cloud;
            if (_closed) return;
            var check = UpdateService.Check(releases, UpdateService.CurrentVersion);
            if (status != null)
            {
                Notifications.EndProgress(status);
                status = null;
            }
            var update = check.Release;
            ShowUpdateIndicator(update);
            bool required = policy?.RequiresUpdate(UpdateService.CurrentVersion, update?.Package) == true;
            if (required && (manual || !_checkingUpdate) && update is { Package: { } requiredPackage })
            {
                await ShowRequiredUpdateAsync(update, requiredPackage);
                return;
            }
            if (!manual)
            {
                if (update != null && !_checkingUpdate) Notify(Text.F("UpdateAvailableHint", update.Version), NotificationLevel.Info);
                return;
            }

            bool upgrading = update != null;
            var release = update ?? check.CurrentRelease;
            var package = release?.Package;
            var details = new StackPanel { Spacing = 12 };
            string summary = upgrading ? Text.F("UpdateConfirm", AppVersion.Version, update!.Version)
                : Text.T(check.PackageUnavailable ? "UpdatePackageUnavailable" : "UpdateUpToDate");
            details.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap });
            if (!upgrading && package != null)
                details.Children.Add(new TextBlock { Text = Text.F("UpdateReinstallConfirm", package.Version), TextWrapping = TextWrapping.Wrap });
            if (release != null)
            {
                details.Children.Add(new ScrollViewer
                {
                    MaxHeight = 220,
                    Content = UpdateHistoryOverlayControl.CreateNotes(release),
                    HorizontalScrollMode = ScrollMode.Disabled,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                });
            }
            var dialog = new ContentDialog
            {
                XamlRoot = ((FrameworkElement)Content).XamlRoot,
                Title = upgrading ? Text.F("UpdateAvailable", update!.Version) : Text.F("UpdateCurrent", $"v{AppVersion.Version}"),
                Content = details,
                PrimaryButtonText = package == null ? "" : Text.T(upgrading ? "UpdateInstall" : "UpdateReinstall"),
                SecondaryButtonText = Text.T("UpdateHistory"),
                CloseButtonText = Text.T(upgrading ? "UpdateLater" : "UpdateClose"),
                DefaultButton = upgrading ? ContentDialogButton.Primary : ContentDialogButton.Close
            };
            await _dialogGate.WaitAsync(_shutdown.Token);
            ContentDialogResult action;
            try { action = await dialog.ShowAsync(); }
            finally { _dialogGate.Release(); }
            if (_closed) return;
            if (action == ContentDialogResult.Secondary)
            {
                _ = UpdateHistory.ShowAsync(_updates, release?.Version, _shutdown.Token);
                return;
            }
            if (action != ContentDialogResult.Primary || package == null) return;

            status = Notifications.BeginProgress(Text.T("UpdateDownloading"), 0);
            NotificationMessage? downloading = status;
            var progress = new Progress<(string Key, double? Percent)>(step =>
            {
                if (!_closed) downloading?.UpdateProgress(Text.T(step.Key), step.Percent);
            });
            await _updates.HandOffAsync(package, upgrading ? InstallOperation.Upgrade : InstallOperation.Reinstall, progress, _shutdown.Token);
            if (!_closed) Close();
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex)
        {
            LogService.Write("Update", "Check or installation preparation failed", ex, level: LogService.LogLevel.Warn);
            if (manual) ShowWarning(Text.T(ex is InvalidDataException ? "UpdateVerificationFailed" : "UpdateFailed"));
        }
        finally
        {
            if (!_closed && status != null) Notifications.EndProgress(status);
            if (manual)
            {
                _checkingUpdate = false;
                if (!_closed) CheckForUpdatesItem.IsEnabled = true;
            }
        }
    }

    private async Task ShowRequiredUpdateAsync(ReleaseEntry release, UpdatePackage package)
    {
        await _dialogGate.WaitAsync(_shutdown.Token);
        try
        {
            if (_closed) return;
            var state = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = Text.F("UpdateRequiredMessage", AppVersion.Version, package.Version) };
            var bar = new ProgressBar { Visibility = Visibility.Collapsed, Maximum = 100 };
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(state);
            content.Children.Add(bar);
            content.Children.Add(new ScrollViewer { Content = UpdateHistoryOverlayControl.CreateNotes(release), MaxHeight = 220 });
            var dialog = new ContentDialog
            {
                XamlRoot = ((FrameworkElement)Content).XamlRoot,
                Title = Text.T("UpdateRequired"),
                Content = content,
                PrimaryButtonText = Text.T("UpdateInstall"),
                CloseButtonText = Text.T("UpdateExit"),
                DefaultButton = ContentDialogButton.Primary
            };
            bool installing = false, handedOff = false;
            dialog.Closing += (_, args) => args.Cancel = installing && !handedOff && !_closed;
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;
                if (installing) return;
                var deferral = args.GetDeferral();
                installing = true;
                dialog.IsPrimaryButtonEnabled = false;
                dialog.CloseButtonText = "";
                bar.Visibility = Visibility.Visible;
                var progress = new Progress<(string Key, double? Percent)>(step =>
                {
                    if (!installing || _closed) return;
                    state.Text = Text.T(step.Key);
                    bar.IsIndeterminate = step.Percent == null;
                    bar.Value = step.Percent ?? 0;
                });
                try
                {
                    await _updates.HandOffAsync(package, InstallOperation.Upgrade, progress, _shutdown.Token);
                    handedOff = true;
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    LogService.Write("Update", "Required update preparation failed", ex, level: LogService.LogLevel.Warn);
                    state.Text = Text.T(ex is InvalidDataException ? "UpdateVerificationFailed" : "UpdateFailed");
                    bar.Visibility = Visibility.Collapsed;
                    dialog.IsPrimaryButtonEnabled = true;
                    dialog.CloseButtonText = Text.T("UpdateExit");
                }
                finally { installing = false; deferral.Complete(); }
                if (handedOff && !_closed) DispatcherQueue.TryEnqueue(dialog.Hide);
            };
            await dialog.ShowAsync();
            if (!_closed) Close();
        }
        finally { _dialogGate.Release(); }
    }

    private void ShowUpdateIndicator(ReleaseEntry? update)
    {
        UpdateVersionLink.Visibility = update == null ? Visibility.Collapsed : Visibility.Visible;
        VersionText.Visibility = update == null ? Visibility.Visible : Visibility.Collapsed;
        if (update == null) return;
        UpdateVersionLink.Content = AppVersion.DisplayVersion + " ↑";
        string label = Text.F("UpdateAvailable", update.Version);
        ToolTipService.SetToolTip(UpdateVersionLink, label);
        AutomationProperties.SetName(UpdateVersionLink, label);
    }

    private async void UpdateHistory_Click(object sender, RoutedEventArgs e) =>
        await UpdateHistory.ShowAsync(_updates, null, _shutdown.Token);
}
