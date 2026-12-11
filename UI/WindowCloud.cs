namespace EricWorkHub;

public sealed partial class MainWindow
{
    private readonly CloudConfig _cloud = new();
    private readonly SemaphoreSlim _dialogGate = new(1);

    private async Task<CloudSnapshot?> RefreshCloudAsync()
    {
        try
        {
            var snapshot = await _cloud.RefreshAsync(_shutdown.Token);
            if (!_closed) AnnouncementsControl.Show(_cloud, snapshot);
            return snapshot;
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            LogService.Write("Cloud", "Could not refresh the cloud interface", ex, level: LogService.LogLevel.Warn);
            return null;
        }
    }
}
