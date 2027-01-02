using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PrinterShareOneClick.Models;
using PrinterShareOneClick.Services;

namespace PrinterShareOneClick;

public partial class MainWindow : Window
{
    private readonly PrinterService _printerService = new();
    private readonly PrinterFixService _fixService = new();
    private readonly AppUpdaterService _updaterService = new();

    private readonly ObservableCollection<PrinterItem> _printers = [];
    private readonly ObservableCollection<HealthCheckItem> _healthItems = [];
    private readonly ObservableCollection<RemotePrinterItem> _remotePrinters = [];
    private readonly StringBuilder _logBuffer = new();

    private bool _isBusy;

    public MainWindow()
    {
        InitializeComponent();
        PrintersListBox.ItemsSource = _printers;
        HealthItemsControl.ItemsSource = _healthItems;
        RemotePrintersListBox.ItemsSource = _remotePrinters;

        var ver = AppUpdaterService.GetCurrentVersion();
        VersionPillText.Text = $"v{ver}";
        FooterLicenseVersionText.Text = $"MIT License • v{ver}";
        UpdateHeaderHostInfo();
        UpdateAdminBadge();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        AppendLog(LogLevel.Info, $"Printer Share OneClick v{AppUpdaterService.GetCurrentVersion()} siap digunakan.");
        await RefreshPrintersAndHealthAsync();
        _ = CheckForUpdatesSilentlyAsync();
    }

    private void UpdateHeaderHostInfo()
    {
        PcNameText.Text = PrinterService.GetMachineName();
        LocalIpText.Text = PrinterService.GetLocalIpv4Address();
    }

    private void UpdateAdminBadge()
    {
        var isAdmin = false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { /* ignore */ }

        if (isAdmin)
        {
            AdminBadgeText.Text = "ADMIN";
            AdminBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#064E3B"));
            AdminBadge.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));
        }
        else
        {
            AdminBadgeText.Text = "NON-ADMIN";
            AdminBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#7F1D1D"));
            AdminBadge.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444"));
        }
    }

    private void NavTab_Checked(object sender, RoutedEventArgs e)
    {
        if (ShareView is null || FixView is null || ClientView is null) return;

        ShareView.Visibility = TabShareRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        FixView.Visibility = TabFixRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ClientView.Visibility = TabClientRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshPrintersAndHealthAsync()
    {
        if (_isBusy) return;
        SetBusy(true, "Memuat daftar printer dan mengecek status sharing Windows...");
        try
        {
            UpdateHeaderHostInfo();
            var printersTask = _printerService.GetPrintersAsync();
            var healthTask = _fixService.RunHealthDiagnosticsAsync();
            await Task.WhenAll(printersTask, healthTask);

            var selectedName = (PrintersListBox.SelectedItem as PrinterItem)?.Name;
            _printers.Clear();
            foreach (var p in printersTask.Result) _printers.Add(p);

            PrinterCountLabel.Text = $"Daftar Printer Terpasang ({_printers.Count})";

            var toSelect = _printers.FirstOrDefault(p => p.Name == selectedName) ?? _printers.FirstOrDefault();
            if (toSelect is not null) PrintersListBox.SelectedItem = toSelect;

            _healthItems.Clear();
            foreach (var h in healthTask.Result) _healthItems.Add(h);

            var issues = _healthItems.Count(h => h.Status != HealthStatus.Ok);
            FooterStatusText.Text = issues == 0
                ? $"Semua siap! {_printers.Count} printer terdeteksi, 0 masalah konfigurasi sharing."
                : $"{_printers.Count} printer terdeteksi. Ditemukan {issues} item konfigurasi sharing yang disarankan untuk di-Fix.";
        }
        catch (Exception ex)
        {
            AppendLog(LogLevel.Error, $"Gagal memuat data: {ex.Message}");
            FooterStatusText.Text = "Terjadi kesalahan saat memuat daftar printer.";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void PrintersListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PrintersListBox.SelectedItem is not PrinterItem printer)
        {
            SelectedPrinterLabel.Text = "Pilih salah satu printer di daftar bawah";
            ShareNameInput.Text = string.Empty;
            ShareUncSummaryText.Text = "Pilih printer yang sudah dibagikan untuk melihat alamat akses jaringan.";
            return;
        }

        SelectedPrinterLabel.Text = printer.Name;
        ShareNameInput.Text = printer.IsShared && !string.IsNullOrWhiteSpace(printer.ShareName)
            ? printer.ShareName
            : PrinterService.SanitizeShareName(!string.IsNullOrWhiteSpace(printer.ShareName) ? printer.ShareName : printer.Name);

        ShareUncSummaryText.Text = printer.IsShared
            ? $"{printer.UncByIp}   atau   {printer.UncByName}"
            : $"Printer ini belum dibagikan. Klik '1-CLICK SHARE PRINTER' untuk membagikan sebagai \\\\{LocalIpText.Text}\\{ShareNameInput.Text}";
    }

    private async void OneClickShareSelected_Click(object sender, RoutedEventArgs e)
    {
        if (PrintersListBox.SelectedItem is not PrinterItem printer)
        {
            MessageBox.Show("Pilih printer yang ingin dibagikan terlebih dahulu.", "Pilih Printer", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await ExecuteSharePrinterAsync(printer, ShareNameInput.Text);
    }

    private async void UnshareSelected_Click(object sender, RoutedEventArgs e)
    {
        if (PrintersListBox.SelectedItem is not PrinterItem printer)
        {
            MessageBox.Show("Pilih printer terlebih dahulu.", "Pilih Printer", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await ExecuteUnsharePrinterAsync(printer);
    }

    private async void RowToggleShare_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PrinterItem printer) return;
        PrintersListBox.SelectedItem = printer;

        if (printer.IsShared)
            await ExecuteUnsharePrinterAsync(printer);
        else
            await ExecuteSharePrinterAsync(printer, PrinterService.SanitizeShareName(printer.Name));
    }

    private async Task ExecuteSharePrinterAsync(PrinterItem printer, string? customShareName)
    {
        if (_isBusy) return;
        SetBusy(true, $"Membagikan printer '{printer.Name}'...");
        var log = CreateLogProgress();
        try
        {
            var result = await _printerService.SharePrinterOneClickAsync(printer.Name, customShareName, log);
            if (result.Success)
            {
                FooterStatusText.Text = result.Message;
            }
            else
            {
                MessageBox.Show(
                    $"Gagal membagikan printer:\n{result.Message}\n\nTips: Klik tombol '1-Click Fix Error Sekarang' lalu coba share lagi.",
                    "Gagal Share Printer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        finally
        {
            SetBusy(false);
            await RefreshPrintersAndHealthAsync();
        }
    }

    private async Task ExecuteUnsharePrinterAsync(PrinterItem printer)
    {
        if (_isBusy) return;
        SetBusy(true, $"Menghentikan sharing '{printer.Name}'...");
        var log = CreateLogProgress();
        try
        {
            var result = await _printerService.UnsharePrinterAsync(printer.Name, log);
            FooterStatusText.Text = result.Message;
        }
        finally
        {
            SetBusy(false);
            await RefreshPrintersAndHealthAsync();
        }
    }

    private void RowCopyUnc_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PrinterItem printer) return;
        if (!printer.IsShared)
        {
            MessageBox.Show("Printer ini belum dibagikan. Klik 1-Click Share terlebih dahulu.", "Belum Dibagikan", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Clipboard.SetText(printer.UncByIp);
        AppendLog(LogLevel.Info, $"Alamat share disalin: {printer.UncByIp}");
        FooterStatusText.Text = $"Disalin ke clipboard: {printer.UncByIp}";
    }

    private async void RowTestPrint_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || (sender as FrameworkElement)?.Tag is not PrinterItem printer) return;
        SetBusy(true, $"Mengirim Test Page ke '{printer.Name}'...");
        var log = CreateLogProgress();
        try
        {
            var res = await _printerService.PrintTestPageAsync(printer.Name, log);
            FooterStatusText.Text = res.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void RowClearQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || (sender as FrameworkElement)?.Tag is not PrinterItem printer) return;
        SetBusy(true, $"Membersihkan antrean '{printer.Name}'...");
        var log = CreateLogProgress();
        try
        {
            var res = await _printerService.ClearPrinterQueueAsync(printer.Name, log);
            FooterStatusText.Text = res.Message;
        }
        finally
        {
            SetBusy(false);
            await RefreshPrintersAndHealthAsync();
        }
    }

    private void CopyIpUncBtn_Click(object sender, RoutedEventArgs e)
    {
        if (PrintersListBox.SelectedItem is PrinterItem p && p.IsShared)
        {
            Clipboard.SetText(p.UncByIp);
            FooterStatusText.Text = $"Disalin: {p.UncByIp}";
            AppendLog(LogLevel.Info, $"Disalin ke clipboard: {p.UncByIp}");
        }
    }

    private void CopyNameUncBtn_Click(object sender, RoutedEventArgs e)
    {
        if (PrintersListBox.SelectedItem is PrinterItem p && p.IsShared)
        {
            Clipboard.SetText(p.UncByName);
            FooterStatusText.Text = $"Disalin: {p.UncByName}";
            AppendLog(LogLevel.Info, $"Disalin ke clipboard: {p.UncByName}");
        }
    }

    private void HostInfoPill_Click(object sender, MouseButtonEventArgs e)
    {
        var ip = LocalIpText.Text;
        if (!string.IsNullOrWhiteSpace(ip) && ip != "-")
        {
            Clipboard.SetText(ip);
            FooterStatusText.Text = $"IP PC Host ({ip}) disalin ke clipboard.";
        }
    }

    // =============================================================
    // 1-CLICK FIX ENGINE ACTIONS
    // =============================================================

    private async void RunOneClickFix_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        TabFixRadio.IsChecked = true;

        var options = new FixOptions
        {
            FixError0x11b = ChkFix11b.IsChecked == true,
            FixError0x709 = ChkFix709.IsChecked == true,
            FixError0xbcb = ChkFixBcb.IsChecked == true,
            FixWin11SmbGuest = ChkFixSmb24h2.IsChecked == true,
            DisablePasswordProtectedSharing = ChkNoPassword.IsChecked == true,
            FixNetworkAndFirewall = ChkFirewall.IsChecked == true,
            FixServicesAndSpooler = ChkServices.IsChecked == true,
            ClearStuckSpoolerFiles = ChkClearSpool.IsChecked == true
        };

        SetBusy(true, "Menjalankan 1-Click Fix Printer Sharing...");
        var log = CreateLogProgress();
        try
        {
            var result = await _fixService.RunOneClickFixAsync(options, log);
            FooterStatusText.Text = result.Summary;
            MessageBox.Show(
                result.Summary + "\n\nCatatan: Untuk hasil maksimal di jaringan LAN, jalankan juga 1-Click Fix di PC Client jika sebelumnya muncul error 0x0000011b / 0x00000709.",
                "1-Click Fix Selesai",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog(LogLevel.Error, $"1-Click Fix gagal: {ex.Message}");
            MessageBox.Show($"Terjadi kesalahan saat menjalankan 1-Click Fix:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            await RefreshPrintersAndHealthAsync();
        }
    }

    private async void RestartSpoolerOnly_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true, "Me-restart Print Spooler & membersihkan antrean macet...");
        var log = CreateLogProgress();
        try
        {
            var res = await _fixService.RestartSpoolerAndClearQueueAsync(ChkClearSpool.IsChecked == true, log);
            FooterStatusText.Text = res.Message;
        }
        finally
        {
            SetBusy(false);
            await RefreshPrintersAndHealthAsync();
        }
    }

    private async void RestoreDefaultRegistry_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var confirm = MessageBox.Show(
            "Kembalikan semua pengaturan registry printer sharing ke kondisi awal sebelum 1-Click Fix dijalankan?",
            "Konfirmasi Restore Default",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        SetBusy(true, "Mengembalikan pengaturan registry awal...");
        var log = CreateLogProgress();
        try
        {
            var res = await _fixService.RestoreDefaultRegistryAsync(log);
            FooterStatusText.Text = res.Message;
        }
        finally
        {
            SetBusy(false);
            await RefreshPrintersAndHealthAsync();
        }
    }

    private async void RecheckHealth_Click(object sender, RoutedEventArgs e)
    {
        await RefreshPrintersAndHealthAsync();
    }

    // =============================================================
    // CLIENT CONNECT ACTIONS
    // =============================================================

    private async void TestHostConnectivity_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var host = RemoteHostInput.Text;
        SetBusy(true, $"Menguji koneksi ke {host} (Ping & Port 445)...");
        try
        {
            var res = await _printerService.TestHostConnectivityAsync(host);
            HostStatusText.Text = res.Summary;
            HostStatusBanner.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                res.SmbPort445Open ? "#10B981" : (res.PingSuccess ? "#F59E0B" : "#EF4444")));
            AppendLog(res.SmbPort445Open ? LogLevel.Success : LogLevel.Warning, $"[{res.Host}] {res.Summary}");
            FooterStatusText.Text = res.Summary;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void ScanRemotePrinters_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var host = RemoteHostInput.Text;
        var user = RemoteUserInput.Text;
        var pass = RemotePassInput.Password;

        SetBusy(true, $"Mencari printer dibagikan di {host}...");
        var log = CreateLogProgress();
        try
        {
            var (printers, message) = await _printerService.DiscoverRemotePrintersAsync(host, user, pass, log);
            _remotePrinters.Clear();
            foreach (var p in printers) _remotePrinters.Add(p);

            RemotePrintersHeader.Text = $"Printer yang Ditemukan di PC Host ({_remotePrinters.Count})";
            HostStatusText.Text = message;
            HostStatusBanner.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                printers.Count > 0 ? "#10B981" : "#F59E0B"));
            FooterStatusText.Text = message;

            if (printers.Count > 0 && string.IsNullOrWhiteSpace(DirectUncInput.Text))
            {
                DirectUncInput.Text = printers[0].UncPath;
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void ConnectDiscoveredPrinter_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || (sender as FrameworkElement)?.Tag is not RemotePrinterItem remote) return;
        DirectUncInput.Text = remote.UncPath;
        await ExecuteConnectRemotePrinterAsync(remote.UncPath);
    }

    private async void ConnectDirectUnc_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        await ExecuteConnectRemotePrinterAsync(DirectUncInput.Text);
    }

    private async Task ExecuteConnectRemotePrinterAsync(string uncPath)
    {
        if (string.IsNullOrWhiteSpace(uncPath))
        {
            MessageBox.Show(@"Masukkan alamat printer jaringan (contoh: \\192.168.1.10\Epson_L3210).", "Alamat Kosong", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SetBusy(true, $"Menyambungkan ke {uncPath}...");
        var log = CreateLogProgress();
        try
        {
            var res = await _printerService.ConnectRemotePrinterAsync(
                uncPath,
                RemoteUserInput.Text,
                RemotePassInput.Password,
                ChkSetDefaultOnConnect.IsChecked == true,
                log);

            FooterStatusText.Text = res.Message;
            if (res.Success)
            {
                MessageBox.Show(res.Message, "Berhasil Tersambung", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(
                    $"Gagal menyambungkan printer:\n{res.Message}\n\nSolusi: Klik tombol '1-Click Fix Error Sekarang' di kanan atas, lalu coba sambungkan kembali.",
                    "Gagal Menyambungkan",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        finally
        {
            SetBusy(false);
            await RefreshPrintersAndHealthAsync();
        }
    }

    private void OpenWindowsPrinters_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "control.exe",
                Arguments = "printers",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppendLog(LogLevel.Error, $"Gagal membuka Control Panel Printers: {ex.Message}");
        }
    }

    // =============================================================
    // AUTO-UPDATE (GITHUB RELEASES + UPDATE.JSON FALLBACK)
    // =============================================================

    private async Task CheckForUpdatesSilentlyAsync()
    {
        try
        {
            var update = await _updaterService.CheckForUpdateAsync();
            if (update is not null)
            {
                AppendLog(LogLevel.Info, $"Pembaruan versi v{update.VersionName} tersedia di GitHub Releases!");
                Dispatcher.Invoke(() =>
                {
                    var dialog = new UpdateWindow(_updaterService, update) { Owner = this };
                    dialog.ShowDialog();
                });
            }
        }
        catch
        {
            // Silent check ignores offline/network errors
        }
    }

    private async void CheckUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        CheckUpdateBtn.IsEnabled = false;
        FooterStatusText.Text = "Memeriksa pembaruan terbaru dari GitHub Releases...";
        try
        {
            var update = await _updaterService.CheckForUpdateAsync();
            if (update is not null)
            {
                AppendLog(LogLevel.Success, $"Pembaruan tersedia: v{update.VersionName}");
                var dialog = new UpdateWindow(_updaterService, update) { Owner = this };
                dialog.ShowDialog();
            }
            else
            {
                var cur = AppUpdaterService.GetCurrentVersion();
                FooterStatusText.Text = $"Aplikasi sudah versi terbaru (v{cur}).";
                AppendLog(LogLevel.Info, $"Cek pembaruan: Sudah versi terbaru (v{cur}).");
                MessageBox.Show(
                    $"Printer Share OneClick sudah menggunakan versi terbaru (v{cur}).",
                    "Sudah Versi Terbaru",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            AppendLog(LogLevel.Warning, $"Gagal memeriksa pembaruan: {ex.Message}");
            MessageBox.Show($"Gagal memeriksa pembaruan:\n{ex.Message}", "Cek Pembaruan", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
        }
    }

    private async void RefreshAllBtn_Click(object sender, RoutedEventArgs e)
    {
        await RefreshPrintersAndHealthAsync();
    }

    private void CopyLogBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_logBuffer.Length > 0)
        {
            Clipboard.SetText(_logBuffer.ToString());
            FooterStatusText.Text = "Log aktivitas disalin ke clipboard.";
        }
    }

    private void ClearLogBtn_Click(object sender, RoutedEventArgs e)
    {
        _logBuffer.Clear();
        LogTextBox.Clear();
    }

    private IProgress<OperationLogEntry> CreateLogProgress() =>
        new Progress<OperationLogEntry>(entry => AppendLog(entry.Level, entry.Message));

    private void AppendLog(LogLevel level, string message)
    {
        var entry = new OperationLogEntry { Level = level, Message = message };
        _logBuffer.AppendLine(entry.Formatted);
        LogTextBox.Text = _logBuffer.ToString();
        LogTextBox.ScrollToEnd();
    }

    private void SetBusy(bool busy, string? statusMessage = null)
    {
        _isBusy = busy;
        BusyProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RefreshAllBtn.IsEnabled = !busy;
        QuickHeaderFixBtn.IsEnabled = !busy;
        OneClickShareBtn.IsEnabled = !busy;
        OneClickUnshareBtn.IsEnabled = !busy;
        HeroFixBtn.IsEnabled = !busy;
        if (!string.IsNullOrWhiteSpace(statusMessage))
        {
            FooterStatusText.Text = statusMessage;
        }
    }

    private void OpenDeveloperGitHub_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com/xdavion")
            {
                UseShellExecute = true
            });
        }
        catch { }
    }
}
