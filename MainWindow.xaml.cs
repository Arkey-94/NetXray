using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace NetXray;

public partial class MainWindow : FluentWindow
{
    private const string DefaultDownloadUrl =
        "https://mirror.yandex.ru/centos-stream/9-stream/BaseOS/x86_64/iso/CentOS-Stream-9-latest-x86_64-dvd1.iso";

    private const string DefaultUploadUrl = "https://yandex.ru";

    private static readonly string SettingsFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NetXray",
        "settings.json");

    private sealed class AppSettings
    {
        public string Host { get; set; } = "yandex.ru";
        public int Count { get; set; } = 100;
        public int IntervalMs { get; set; } = 1000;
        public int PresetIndex { get; set; } = 0;
        public string DownUrls { get; set; } = "";
        public string UpUrls { get; set; } = "";
        public int SpeedSec { get; set; } = 15;
        public int ThemeIndex { get; set; } = 0;
        public int AccentIndex { get; set; } = 0;
        public double Opacity { get; set; } = 1.0;
        public bool AutoScrollLogs { get; set; } = true;
    }

    private sealed record LogEntry(DateTime Time, string Category, string Message)
    {
        public override string ToString() => $"[{Time:HH:mm:ss}] [{Category}] {Message}";
    }

    private readonly List<double> _pingHistory = new();
    private readonly List<LogEntry> _logEntries = new();
    private CancellationTokenSource? _pingCts;
    private CancellationTokenSource? _speedCts;
    private int _pingIntervalMs = 1000;
    private bool _isLoadingSettings;
    private static readonly HttpClient _http = CreateHttpClient();

    private string _appliedHost = "yandex.ru";
    private int _appliedCount = 100;
    private int _appliedIntervalMs = 1000;
    private int _appliedPresetIndex = 0;
    private string[] _appliedCustomDownUrls = Array.Empty<string>();
    private string[] _appliedCustomUpUrls = Array.Empty<string>();
    private int _appliedSpeedSec = 15;
    private readonly DispatcherTimer _saveResetTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };

    private static readonly string[] AutoDownloadCandidates =
    [
        DefaultDownloadUrl,
        "https://speedtest.selectel.ru/100MB",
        "https://mirror.yandex.ru/ubuntu-releases/noble/ubuntu-24.04-desktop-amd64.iso",
        "https://mirror.selectel.ru/ubuntu-releases/noble/ubuntu-24.04-desktop-amd64.iso",
        "https://ru.repo.mysql.com/mysql-apt-config_0.8.32-1_all.deb",
        "https://ash-speed.hetzner.com/100MB.bin",
        "https://fsn1-speed.hetzner.com/100MB.bin",
        "https://hel1-speed.hetzner.com/100MB.bin"
    ];

    private static readonly string[] AutoUploadCandidates =
    [
        DefaultUploadUrl,
        "https://speed.cloudflare.com/__up",
        "https://eu.httpbin.org/post",
        "https://httpbin.org/post"
    ];

    public MainWindow()
    {
        InitializeComponent();
        TxtSettingsPath.Text = SettingsFilePath;

        _saveResetTimer.Tick += (_, _) =>
        {
            _saveResetTimer.Stop();
            BtnSaveSettings.Content = "Сохранить";
            TxtSettingsHint.Text = "";
        };

        LoadSettingsFromDisk();
        ApplySettingsFromUi(logChanges: false, persist: false);
        SetStatusBadge("Готов к работе", "#22C55E");
        AppendSummary("Добро пожаловать. NetXray готов к работе");
        AppendFullLog("INFO", "Добро пожаловать. NetXray готов к работе");
    }

    private void SetStatusBadge(string text, string hexColor)
    {
        TxtStatus.Text = text;
        StatusDot.Fill = (Brush)new BrushConverter().ConvertFromString(hexColor)!;
    }

    private void LoadSettingsFromDisk()
    {
        try
        {
            if (!File.Exists(SettingsFilePath)) return;
            var cfg = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsFilePath));
            if (cfg is null) return;

            _isLoadingSettings = true;
            TxtHost.Text = string.IsNullOrWhiteSpace(cfg.Host) ? "yandex.ru" : cfg.Host;
            TxtCount.Text = Math.Clamp(cfg.Count, 1, 5000).ToString();
            TxtInterval.Text = Math.Clamp(cfg.IntervalMs, 100, 60000).ToString();
            CmbPreset.SelectedIndex = Math.Clamp(cfg.PresetIndex, 0, CmbPreset.Items.Count - 1);
            TxtDownUrl.Text = cfg.DownUrls ?? "";
            TxtUpUrl.Text = cfg.UpUrls ?? "";
            TxtSpeedSec.Text = Math.Clamp(cfg.SpeedSec, 5, 60).ToString();
            CmbTheme.SelectedIndex = Math.Clamp(cfg.ThemeIndex, 0, CmbTheme.Items.Count - 1);
            CmbAccent.SelectedIndex = Math.Clamp(cfg.AccentIndex, 0, CmbAccent.Items.Count - 1);
            SldOpacity.Value = Math.Clamp(cfg.Opacity, 0.70, 1.0);
            ChkAutoScrollLogs.IsChecked = cfg.AutoScrollLogs;

            ApplyThemeByIndex(CmbTheme.SelectedIndex);
            ApplyAccentByIndex(CmbAccent.SelectedIndex);
            ApplyOpacity(SldOpacity.Value);
        }
        catch (Exception ex)
        {
            AppendFullLog("ERR", $"Не удалось прочитать настройки: {ex.Message}");
        }
        finally
        {
            _isLoadingSettings = false;
        }
    }

    private void SaveSettingsToDisk()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFilePath)!);

        var cfg = new AppSettings
        {
            Host = _appliedHost,
            Count = _appliedCount,
            IntervalMs = _appliedIntervalMs,
            PresetIndex = _appliedPresetIndex,
            DownUrls = TxtDownUrl.Text.Trim(),
            UpUrls = TxtUpUrl.Text.Trim(),
            SpeedSec = _appliedSpeedSec,
            ThemeIndex = Math.Max(0, CmbTheme.SelectedIndex),
            AccentIndex = Math.Max(0, CmbAccent.SelectedIndex),
            Opacity = SldOpacity.Value,
            AutoScrollLogs = ChkAutoScrollLogs.IsChecked == true
        };

        File.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 32,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) NetXray/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

    private void UpdateNavAppearances(string activeTab)
    {
        BtnDiag.Appearance = activeTab == "diag" ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnSettings.Appearance = activeTab == "settings" ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnLogs.Appearance = activeTab == "logs" ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private void ShowDiag_Click(object sender, RoutedEventArgs e)
    {
        PageDiag.Visibility = Visibility.Visible;
        PageSettings.Visibility = Visibility.Collapsed;
        PageLogs.Visibility = Visibility.Collapsed;
        UpdateNavAppearances("diag");
    }

    private void ShowSettings_Click(object sender, RoutedEventArgs e)
    {
        PageDiag.Visibility = Visibility.Collapsed;
        PageSettings.Visibility = Visibility.Visible;
        PageLogs.Visibility = Visibility.Collapsed;
        UpdateNavAppearances("settings");
    }

    private void ShowLogs_Click(object sender, RoutedEventArgs e)
    {
        PageDiag.Visibility = Visibility.Collapsed;
        PageSettings.Visibility = Visibility.Collapsed;
        PageLogs.Visibility = Visibility.Visible;
        UpdateNavAppearances("logs");
        RenderFilteredLogs();
    }

    private void SettingsField_Changed(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _isLoadingSettings) return;
        ResetSaveButtonState();
    }

    private void SettingsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isLoadingSettings) return;
        ResetSaveButtonState();
    }

    private void SldOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        ApplyOpacity(e.NewValue);
        if (!_isLoadingSettings)
            ResetSaveButtonState();
    }

    private void ApplyOpacity(double value)
    {
        Opacity = Math.Clamp(value, 0.70, 1.0);
        TxtOpacityLabel.Text = $"Прозрачность окна: {(int)Math.Round(Opacity * 100)}%";
    }

    private void ResetSaveButtonState()
    {
        _saveResetTimer.Stop();
        BtnSaveSettings.Content = "Сохранить";
        TxtSettingsHint.Text = "Есть несохранённые изменения";
        SetStatusBadge("Не сохранено", "#F59E0B");
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        ApplySettingsFromUi(logChanges: true, persist: true);
        BtnSaveSettings.Content = "Применено";
        TxtSettingsHint.Text = "Сохранено и применено";
        SetStatusBadge("Готов к работе", "#22C55E");
        _saveResetTimer.Stop();
        _saveResetTimer.Start();
    }

    private void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        _isLoadingSettings = true;
        TxtHost.Text = "yandex.ru";
        TxtCount.Text = "100";
        TxtInterval.Text = "1000";
        CmbPreset.SelectedIndex = 0;
        TxtDownUrl.Text = "";
        TxtUpUrl.Text = "";
        TxtSpeedSec.Text = "15";
        CmbTheme.SelectedIndex = 0;
        CmbAccent.SelectedIndex = 0;
        SldOpacity.Value = 1.0;
        ChkAutoScrollLogs.IsChecked = true;
        _isLoadingSettings = false;

        ApplyThemeByIndex(0);
        ApplyAccentByIndex(0);
        ApplyOpacity(1.0);
        ApplySettingsFromUi(logChanges: true, persist: true);
        BtnSaveSettings.Content = "Применено";
        TxtSettingsHint.Text = "Сброшено к значениям по умолчанию";
        _saveResetTimer.Stop();
        _saveResetTimer.Start();
    }

    private void ApplySettingsFromUi(bool logChanges, bool persist)
    {
        _appliedHost = string.IsNullOrWhiteSpace(TxtHost.Text) ? "yandex.ru" : TxtHost.Text.Trim();
        _appliedCount = int.TryParse(TxtCount.Text, out int c) ? Math.Clamp(c, 1, 5000) : 100;
        _appliedIntervalMs = int.TryParse(TxtInterval.Text, out int ms) ? Math.Clamp(ms, 100, 60000) : 1000;
        _appliedPresetIndex = Math.Max(0, CmbPreset.SelectedIndex);
        _appliedCustomDownUrls = ParseCsvUrls(TxtDownUrl.Text);
        _appliedCustomUpUrls = ParseCsvUrls(TxtUpUrl.Text);
        _appliedSpeedSec = int.TryParse(TxtSpeedSec.Text, out int s) ? Math.Clamp(s, 5, 60) : 15;

        TxtPingTargetBadge.Text = $"• {_appliedHost}";
        TxtSpeedSourceBadge.Text = _appliedPresetIndex switch
        {
            0 => "• CentOS 9 Yandex",
            1 => "• Автоподбор",
            2 => "• Встроенные CDN",
            _ => "• Свой список"
        };
        TxtFooterPreset.Text = _appliedPresetIndex == 0 ? "Default: CentOS 9 Yandex" : $"Preset #{_appliedPresetIndex + 1}";

        if (persist)
        {
            try
            {
                SaveSettingsToDisk();
            }
            catch (Exception ex)
            {
                AppendFullLog("ERR", $"Ошибка записи файла: {ex.Message}");
            }
        }

        if (logChanges)
            AppendFullLog("INFO", $"Применено: host={_appliedHost}, packets={_appliedCount}, speedSec={_appliedSpeedSec}s");
    }

    private static void ApplyThemeByIndex(int index)
    {
        switch (index)
        {
            case 1: ApplicationThemeManager.Apply(ApplicationTheme.Dark); break;
            case 2: ApplicationThemeManager.Apply(ApplicationTheme.Light); break;
            default: ApplicationThemeManager.ApplySystemTheme(); break;
        }
    }

    private void ApplyAccentByIndex(int index)
    {
        string hex = index switch
        {
            1 => "#10B981",
            2 => "#8B5CF6",
            3 => "#F59E0B",
            _ => "#3B82F6"
        };

        var color = (Color)ColorConverter.ConvertFromString(hex);
        Resources["AccentBrush"] = new SolidColorBrush(color);
        Resources["PingAreaFillBrush"] = new LinearGradientBrush(
            Color.FromArgb(0x55, color.R, color.G, color.B),
            Color.FromArgb(0x06, color.R, color.G, color.B),
            new Point(0, 0),
            new Point(0, 1));
    }

    private async void OpenRouter_Click(object sender, RoutedEventArgs e)
    {
        BtnRouter.IsEnabled = false;
        SetStatusBadge("Поиск шлюза...", "#3B82F6");
        try
        {
            string? url = await ResolveRouterUrlAsync();
            if (url is not null)
            {
                OpenInBrowser(url);
                AppendFullLog("NET", $"Открыт интерфейс роутера: {url}");
                SetStatusBadge($"Шлюз: {new Uri(url).Host}", "#22C55E");
            }
            else
            {
                AppendFullLog("ERR", "Web-интерфейс роутера не найден");
                SetStatusBadge("Роутер не найден", "#F59E0B");
            }
        }
        finally
        {
            BtnRouter.IsEnabled = true;
        }
    }

    private static async Task<string?> ResolveRouterUrlAsync(CancellationToken ct = default)
    {
        var ipCandidates = new List<string>();

        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            var gw = ni.GetIPProperties().GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork);

            if (gw is not null && !ipCandidates.Contains(gw.ToString()))
                ipCandidates.Add(gw.ToString());
        }

        foreach (var fallback in new[] { "192.168.1.1", "192.168.0.1", "192.168.3.1", "192.168.88.1", "10.0.0.1" })
            if (!ipCandidates.Contains(fallback))
                ipCandidates.Add(fallback);

        string[] domainCandidates = ["tplinkwifi.com", "mwlogin.net", "mykeenetic.com", "miwifi.com"];

        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(600) };

        foreach (var host in ipCandidates.Concat(domainCandidates))
        {
            foreach (var scheme in new[] { "http", "https" })
            {
                var url = $"{scheme}://{host}/";
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Head, url);
                    using var resp = await client.SendAsync(req, ct);
                    if ((int)resp.StatusCode is >= 200 and < 500)
                        return url;
                }
                catch { }
            }
        }

        return null;
    }

    private static void OpenInBrowser(string url) =>
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });

    private void CmbPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || TxtDownUrl is null || _isLoadingSettings) return;
        if (CmbPreset.SelectedIndex == 2)
            TxtDownUrl.Text = "";
        ResetSaveButtonState();
    }

    private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyThemeByIndex(CmbTheme.SelectedIndex);
        if (!_isLoadingSettings) ResetSaveButtonState();
    }

    private void CmbAccent_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyAccentByIndex(CmbAccent.SelectedIndex);
        if (!_isLoadingSettings) ResetSaveButtonState();
    }

    private void PingStop_Click(object sender, RoutedEventArgs e) => _pingCts?.Cancel();
    private void SpeedStop_Click(object sender, RoutedEventArgs e) => _speedCts?.Cancel();

    private void LogSplitter_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double nextHeight = Math.Max(152.0, LogCard.ActualHeight + e.VerticalChange);
        LogCard.Height = nextHeight;
        TxtSummaryLog.MinHeight = Math.Max(132.0, nextHeight - 44.0);
    }

    private void CopySummary_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtSummaryLog.Text))
            Clipboard.SetText(TxtSummaryLog.Text.Trim());
    }

    private void CmbLogFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RenderFilteredLogs();
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _logEntries.Clear();
        TxtFullLog.Text = "";
        TxtSummaryLog.Text = "";
    }

    private void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = $"netxray-logs-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
            File.WriteAllText(dialog.FileName, TxtFullLog.Text);
    }

    private void RenderFilteredLogs()
    {
        string filter = CmbLogFilter.SelectedIndex switch
        {
            1 => "ERR",
            2 => "NET",
            _ => "ALL"
        };

        var lines = _logEntries
            .Where(x => filter == "ALL" || x.Category == filter)
            .Select(x => x.ToString());

        TxtFullLog.Text = string.Join(Environment.NewLine, lines);
        if (ChkAutoScrollLogs.IsChecked == true)
            TxtFullLog.ScrollToEnd();
    }

    private async void Ping_Click(object sender, RoutedEventArgs e)
    {
        _pingCts?.Cancel();
        _pingCts = new CancellationTokenSource();
        var ct = _pingCts.Token;

        string host = _appliedHost;
        int count = _appliedCount;
        int intervalMs = _appliedIntervalMs;
        _pingIntervalMs = intervalMs;

        BtnPingStart.IsEnabled = false;
        BtnPingStop.IsEnabled = true;
        _pingHistory.Clear();
        PingLine.Points = new PointCollection();
        PingArea.Points = new PointCollection();
        PingLastDot.Visibility = Visibility.Collapsed;
        TxtPingEmpty.Visibility = Visibility.Collapsed;
        PingProgress.Maximum = count;
        PingProgress.Value = 0;
        SetStatusBadge($"Пинг: {host}", "#3B82F6");
        AppendSummary("Запуск пинг-теста");
        AppendFullLog("NET", $"Ping start -> {host} ({count} pkts, {intervalMs} ms)");

        var rtts = new List<double>();
        int lost = 0;
        int sent = 0;

        try
        {
            using var ping = new Ping();
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                sent++;
                var sw = Stopwatch.StartNew();
                double lastRtt = 0;
                bool ok = false;
                try
                {
                    var reply = await ping.SendPingAsync(host, 2000);
                    sw.Stop();
                    if (reply.Status == IPStatus.Success)
                    {
                        lastRtt = reply.RoundtripTime > 0 ? reply.RoundtripTime : Math.Max(0.1, sw.Elapsed.TotalMilliseconds);
                        rtts.Add(lastRtt);
                        _pingHistory.Add(lastRtt);
                        ok = true;
                    }
                    else lost++;
                }
                catch { lost++; }

                double lossPct = (double)lost / sent * 100.0;
                double avg = rtts.Count > 0 ? rtts.Average() : 0;
                double max = rtts.Count > 0 ? rtts.Max() : 0;
                double jitter = rtts.Count > 1
                    ? rtts.Zip(rtts.Skip(1), (a, b) => Math.Abs(a - b)).Average()
                    : 0;

                TxtPing.Text = rtts.Count > 0 ? $"{avg:F1} / {max:F1} мс" : "таймаут";
                TxtJitter.Text = $"{jitter:F1} мс";
                TxtLoss.Text = $"{lossPct:F1}% ({sent}/{count})";
                TxtGraphOverlay.Text = $"Последний: {(ok ? $"{lastRtt:F1} мс" : "loss")} • Потери: {lossPct:F1}%";
                PingProgress.Value = sent;
                RedrawPingGraph(count);

                if (i < count - 1)
                    await Task.Delay(Math.Max(50, intervalMs - (int)sw.ElapsedMilliseconds), ct);
            }

            double finalLoss = sent > 0 ? (double)lost / sent * 100.0 : 0;
            string summaryResult = $"ср/макс {TxtPing.Text}, jitter {TxtJitter.Text}, потери {finalLoss:F1}%";
            AppendSummary($"Пинг-тест окончен: {summaryResult}");
            AppendFullLog("NET", $"Ping finished: {summaryResult}");
        }
        catch (OperationCanceledException)
        {
            AppendSummary($"Пинг-тест остановлен ({sent}/{count})");
            AppendFullLog("NET", $"Ping stopped ({sent}/{count})");
        }
        finally
        {
            BtnPingStart.IsEnabled = true;
            BtnPingStop.IsEnabled = false;
            SetStatusBadge("Готов к работе", "#22C55E");
        }
    }

    private void RedrawPingGraph(int plannedCount = 0)
    {
        if (_pingHistory.Count == 0)
        {
            TxtScaleMax.Text = "— мс";
            TxtScaleMid.Text = "— мс";
            TxtTimeMid.Text = "—";
            TxtTimeEnd.Text = "—";
            TxtPingEmpty.Visibility = Visibility.Visible;
            PingLastDot.Visibility = Visibility.Collapsed;
            return;
        }

        TxtPingEmpty.Visibility = Visibility.Collapsed;
        double maxVal = Math.Max(10.0, _pingHistory.Max() * 1.2);
        TxtScaleMax.Text = $"{maxVal:F0} мс";
        TxtScaleMid.Text = $"{maxVal * 0.5:F0} мс";

        int totalSlots = Math.Max(plannedCount, _pingHistory.Count);
        double totalSec = (totalSlots * _pingIntervalMs) / 1000.0;
        double elapsedSec = (_pingHistory.Count * _pingIntervalMs) / 1000.0;
        TxtTimeStart.Text = "0s";
        TxtTimeMid.Text = $"{totalSec * 0.5:F0}s";
        TxtTimeEnd.Text = totalSlots > _pingHistory.Count ? $"{elapsedSec:F0}s / {totalSec:F0}s" : $"{totalSec:F0}s";

        var linePts = new PointCollection();
        var areaPts = new PointCollection();
        int denom = Math.Max(1, _pingHistory.Count - 1);

        for (int i = 0; i < _pingHistory.Count; i++)
        {
            double x = _pingHistory.Count == 1 ? 400.0 : i * (800.0 / denom);
            double normalized = Math.Clamp(_pingHistory[i] / maxVal, 0.0, 1.0);
            double y = 120.0 - normalized * 100.0;
            var pt = new Point(x, y);
            linePts.Add(pt);
            areaPts.Add(pt);
        }

        if (areaPts.Count > 0)
        {
            areaPts.Add(new Point(areaPts[^1].X, 140.0));
            areaPts.Insert(0, new Point(areaPts[0].X, 140.0));

            var last = linePts[^1];
            Canvas.SetLeft(PingLastDot, last.X - 4);
            Canvas.SetTop(PingLastDot, last.Y - 4);
            PingLastDot.Visibility = Visibility.Visible;
        }

        PingLine.Points = linePts;
        PingArea.Points = areaPts;
    }

    private async Task<string?> PickFastestDownloadUrlAsync(string[] candidates, CancellationToken ct)
    {
        string? bestUrl = null;
        double bestMbps = 0;

        foreach (var url in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var ctsProbe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ctsProbe.CancelAfter(TimeSpan.FromSeconds(4));

                var sw = Stopwatch.StartNew();
                long bytes = 0;
                byte[] buf = ArrayPool<byte>.Shared.Rent(131072);
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Range = new RangeHeaderValue(0, 16 * 1024 * 1024);
                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctsProbe.Token);
                    if (!resp.IsSuccessStatusCode) continue;
                    await using var stream = await resp.Content.ReadAsStreamAsync(ctsProbe.Token);
                    while (sw.ElapsedMilliseconds < 2000)
                    {
                        int read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ctsProbe.Token);
                        if (read <= 0) break;
                        bytes += read;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buf); }

                sw.Stop();
                double mbps = (bytes * 8.0) / (Math.Max(0.2, sw.Elapsed.TotalSeconds) * 1_000_000.0);
                if (bytes > 0 && mbps > bestMbps) { bestMbps = mbps; bestUrl = url; }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { AppendFullLog("ERR", $"Probe skip {url}: {ex.GetBaseException().Message}"); }
        }

        if (bestUrl is not null)
            AppendFullLog("NET", $"Auto download: {bestUrl} (~{bestMbps:F1} Mbps)");

        return bestUrl;
    }

    private static string[] ParseCsvUrls(string? raw) =>
        (raw ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct()
            .ToArray();

    private async void Speed_Click(object sender, RoutedEventArgs e)
    {
        _speedCts?.Cancel();
        _speedCts = new CancellationTokenSource();
        var ct = _speedCts.Token;

        var customDownUrls = _appliedCustomDownUrls;
        var customUpUrls = _appliedCustomUpUrls;

        string[] candidates = _appliedPresetIndex switch
        {
            0 => customDownUrls.Length > 0 ? customDownUrls.Concat([DefaultDownloadUrl]).Distinct().ToArray() : [DefaultDownloadUrl],
            2 => AutoDownloadCandidates,
            3 => customDownUrls.Length > 0 ? customDownUrls : AutoDownloadCandidates,
            _ => customDownUrls.Concat(AutoDownloadCandidates).Distinct().ToArray()
        };

        string[] uploadCandidates = _appliedPresetIndex == 0 && customUpUrls.Length == 0
            ? [DefaultUploadUrl]
            : customUpUrls.Concat(AutoUploadCandidates).Distinct().ToArray();

        string host = _appliedHost;
        int durationSec = _appliedSpeedSec;

        BtnSpeedStart.IsEnabled = false;
        BtnSpeedStop.IsEnabled = true;
        SpeedProgress.Value = 0;
        TxtSpeedPing.Text = "— мс";
        TxtDownload.Text = "— Мбит/с";
        TxtUpload.Text = "— Мбит/с";
        SetStatusBadge("Замер скорости", "#3B82F6");
        AppendSummary("Запуск замера скорости");
        AppendFullLog("NET", $"Speedtest start -> host={host}, duration={durationSec}s");

        try
        {
            TxtSpeedPhase.Text = "Шаг 1/3: замер пинга...";
            var pings = new List<double>();
            using (var p = new Ping())
            {
                for (int i = 0; i < 4; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        var r = await p.SendPingAsync(host, 1500);
                        sw.Stop();
                        if (r.Status == IPStatus.Success)
                            pings.Add(r.RoundtripTime > 0 ? r.RoundtripTime : Math.Max(0.1, sw.Elapsed.TotalMilliseconds));
                    }
                    catch { }
                    SpeedProgress.Value = (i + 1) * 2;
                    await Task.Delay(150, ct);
                }
            }
            TxtSpeedPing.Text = pings.Count > 0 ? $"{pings.Average():F1} мс" : "—";

            string? activeUrl;
            if (_appliedPresetIndex == 0 && customDownUrls.Length == 0)
            {
                activeUrl = DefaultDownloadUrl;
                AppendFullLog("NET", $"Default Download: {activeUrl}");
            }
            else
            {
                TxtSpeedPhase.Text = "Шаг 2/3: автоподбор самого быстрого Download...";
                activeUrl = await PickFastestDownloadUrlAsync(candidates, ct);
            }

            if (activeUrl is null)
            {
                TxtDownload.Text = "нет доступа";
                TxtUpload.Text = "нет узла";
                TxtSpeedPhase.Text = "Не удалось подобрать источник Download";
                AppendSummary("Замер скорости окончен: скорость загрузки нет доступа");
                AppendFullLog("ERR", "Download source not found.");
                return;
            }

            TxtSpeedPhase.Text = $"Шаг 2/3: замер входящей ({durationSec} сек, 8 потоков)...";
            var downDuration = TimeSpan.FromSeconds(durationSec);
            var downSw = Stopwatch.StartNew();
            long totalDown = 0;

            var uiTimer = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && downSw.Elapsed < downDuration)
                {
                    double sec = Math.Max(0.3, downSw.Elapsed.TotalSeconds);
                    double mbps = (Interlocked.Read(ref totalDown) * 8.0) / (sec * 1_000_000.0);
                    double pct = 10 + Math.Min(1.0, sec / downDuration.TotalSeconds) * 55.0;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        TxtDownload.Text = $"{mbps:F1} Мбит/с";
                        SpeedProgress.Value = pct;
                    });
                    await Task.Delay(200, ct);
                }
            }, ct);

            var downTasks = Enumerable.Range(0, 8).Select(async _ =>
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent(524288);
                try
                {
                    while (downSw.Elapsed < downDuration && !ct.IsCancellationRequested)
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, activeUrl);
                        req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                        if (!resp.IsSuccessStatusCode) break;
                        await using var stream = await resp.Content.ReadAsStreamAsync(ct);

                        int read;
                        while ((read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0 && downSw.Elapsed < downDuration)
                            Interlocked.Add(ref totalDown, read);
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buf); }
            });

            await Task.WhenAll(downTasks);
            downSw.Stop();
            try { await uiTimer; } catch { }

            double finalDown = (totalDown * 8.0) / (Math.Max(0.3, downSw.Elapsed.TotalSeconds) * 1_000_000.0);
            string downText = totalDown > 0 ? $"{finalDown:F1} Мбит/с" : "ошибка";
            TxtDownload.Text = downText;

            TxtSpeedPhase.Text = $"Шаг 3/3: подбор узла и замер исходящей ({durationSec} сек)...";
            string? activeUp = null;
            foreach (var candidateUp in uploadCandidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var probeContent = new ByteArrayContent(new byte[65536]);
                    using var probeResp = await _http.PostAsync(candidateUp, probeContent, ct);
                    if (probeResp.IsSuccessStatusCode)
                    {
                        activeUp = candidateUp;
                        AppendFullLog("NET", $"Upload node: {candidateUp}");
                        break;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            if (activeUp is null)
            {
                TxtUpload.Text = "лимит / нет узла";
                SpeedProgress.Value = 100;
                TxtSpeedPhase.Text = "Готово (публичные узлы Upload ограничили запросы)";
                AppendSummary($"Замер скорости окончен: скорость загрузки {downText}");
                AppendFullLog("NET", $"Speed finished: Ping={TxtSpeedPing.Text}, Down={downText}, Up=limit");
                return;
            }

            var upDuration = TimeSpan.FromSeconds(durationSec);
            var upSw = Stopwatch.StartNew();
            long totalUp = 0;

            var upUiTimer = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && upSw.Elapsed < upDuration)
                {
                    double sec = Math.Max(0.3, upSw.Elapsed.TotalSeconds);
                    double mbps = (Interlocked.Read(ref totalUp) * 8.0) / (sec * 1_000_000.0);
                    double pct = 65.0 + Math.Min(1.0, sec / upDuration.TotalSeconds) * 35.0;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        TxtUpload.Text = totalUp > 0 ? $"{mbps:F1} Мбит/с" : "— Мбит/с";
                        SpeedProgress.Value = pct;
                    });
                    await Task.Delay(200, ct);
                }
            }, ct);

            byte[] payload = new byte[1024 * 1024];
            var upTasks = Enumerable.Range(0, 6).Select(async _ =>
            {
                int errors = 0;
                while (upSw.Elapsed < upDuration && !ct.IsCancellationRequested)
                {
                    try
                    {
                        using var content = new ByteArrayContent(payload);
                        using var resp = await _http.PostAsync(activeUp, content, ct);
                        if (!resp.IsSuccessStatusCode)
                        {
                            errors++;
                            if (errors >= 3) break;
                            await Task.Delay(400, ct);
                            continue;
                        }
                        errors = 0;
                        Interlocked.Add(ref totalUp, payload.Length);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { errors++; if (errors >= 3) break; }
                }
            });

            await Task.WhenAll(upTasks);
            upSw.Stop();
            try { await upUiTimer; } catch { }

            double finalUp = (totalUp * 8.0) / (Math.Max(0.3, upSw.Elapsed.TotalSeconds) * 1_000_000.0);
            string upText = totalUp > 0 ? $"{finalUp:F1} Мбит/с" : "лимит / отказ";
            TxtUpload.Text = upText;
            SpeedProgress.Value = 100;
            TxtSpeedPhase.Text = "Замер завершён";
            AppendSummary($"Замер скорости окончен: скорость загрузки {downText}");
            AppendFullLog("NET", $"Speed finished: Ping={TxtSpeedPing.Text}, Down={downText}, Up={upText}");
        }
        catch (OperationCanceledException)
        {
            TxtSpeedPhase.Text = "Остановлено";
            AppendSummary("Замер скорости остановлен");
            AppendFullLog("NET", "Speedtest stopped");
        }
        catch (Exception ex)
        {
            TxtSpeedPhase.Text = "Ошибка замера";
            AppendSummary("Замер скорости окончен: ошибка");
            AppendFullLog("ERR", ex.Message);
        }
        finally
        {
            BtnSpeedStart.IsEnabled = true;
            BtnSpeedStop.IsEnabled = false;
            SetStatusBadge("Готов к работе", "#22C55E");
        }
    }

    private void AppendSummary(string message) =>
        TxtSummaryLog.Text = $"[{DateTime.Now:HH:mm:ss}]: {message}\n" + TxtSummaryLog.Text;

    private void AppendFullLog(string category, string message)
    {
        _logEntries.Add(new LogEntry(DateTime.Now, category, message));
        if (PageLogs.Visibility == Visibility.Visible)
            RenderFilteredLogs();
    }
}
