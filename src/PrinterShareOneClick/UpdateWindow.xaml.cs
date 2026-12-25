using System.Diagnostics;
using System.Windows;
using PrinterShareOneClick.Services;

namespace PrinterShareOneClick;

public partial class UpdateWindow : Window
{
    private readonly AppUpdaterService _updater;
    private readonly ReleaseUpdateInfo _info;
    private CancellationTokenSource? _cts;
    private bool _isDownloading;

    public UpdateWindow(AppUpdaterService updater, ReleaseUpdateInfo info)
    {
        InitializeComponent();
        _updater = updater;
        _info = info;

        var current = AppUpdaterService.GetCurrentVersion();
        VersionBadgeText.Text = $"v{current}  ->  v{info.VersionName}";
        ChangelogText.Text = info.Changelog;
    }

    private async void DownloadInstallBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading) return;
        _isDownloading = true;
        DownloadInstallBtn.IsEnabled = false;
        LaterBtn.Content = "Batal";
        _cts = new CancellationTokenSource();

        try
        {
            StatusText.Text = $"Mengunduh {_info.FileName}...";
            var progress = new Progress<(long Downloaded, long Total)>(p =>
            {
                var dlMb = p.Downloaded / 1024d / 1024d;
                if (p.Total > 0)
                {
                    var totalMb = p.Total / 1024d / 1024d;
                    var pct = Math.Clamp((double)p.Downloaded * 100d / p.Total, 0, 100);
                    DownloadProgressBar.IsIndeterminate = false;
                    DownloadProgressBar.Value = pct;
                    ProgressPercentText.Text = $"{pct:0}%";
                    StatusText.Text = $"Mengunduh: {dlMb:0.0} MB / {totalMb:0.0} MB";
                }
                else
                {
                    DownloadProgressBar.IsIndeterminate = true;
                    StatusText.Text = $"Mengunduh: {dlMb:0.0} MB...";
                }
            });

            var downloadedPath = await _updater.DownloadUpdateAsync(_info, progress, _cts.Token);
            StatusText.Text = "Memasang pembaruan & memulai ulang aplikasi...";
            DownloadProgressBar.Value = 100;
            ProgressPercentText.Text = "100%";

            var isInstaller = _info.FileName.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
                              _info.FileName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
            _updater.ApplyUpdateAndRestart(downloadedPath, isInstaller);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Unduhan dibatalkan.";
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 0;
            ProgressPercentText.Text = "";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Gagal mengunduh: {ex.Message}";
            DownloadProgressBar.IsIndeterminate = false;
            MessageBox.Show(
                $"Gagal mengunduh pembaruan:\n{ex.Message}\n\nAnda dapat mengunduh manual lewat tombol 'Buka di Browser'.",
                "Gagal Memperbarui",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            _isDownloading = false;
            DownloadInstallBtn.IsEnabled = true;
            LaterBtn.Content = "Nanti";
        }
    }

    private void BrowserBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _info.ReleasePageUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Tidak dapat membuka browser: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LaterBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
        {
            _cts?.Cancel();
            return;
        }

        Close();
    }
}
