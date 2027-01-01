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
using System.Windows.Input;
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
        public int LossStreakStop { get; set; } = 5;
        public int PresetIndex { get; set; } = 0;
        public string DownUrls { get; set; } = "";
        public string UpUrls { get; set; } = "";
        public int SpeedSec { get; set; } = 15;
        public int ThemeIndex { get; set; } = 0;
        public int AccentIndex { get; set; } = 0;
        public int SpeedUnitIndex { get; set; } = 0;
        public int CardStyleIndex { get; set; } = 0;
        public int BorderStyleIndex { get; set; } = 1;
        public int GraphStyleIndex { get; set; } = 0;
        public int TimeFormatIndex { get; set; } = 0;
        public int LogOrderIndex { get; set; } = 0;
        public int SummaryContextIndex { get; set; } = 0;
        public int HotkeyPingIndex { get; set; } = 0;
        public int HotkeySpeedIndex { get; set; } = 0;
        public int HotkeyStopIndex { get; set; } = 0;
        public bool AutoScrollLogs { get; set; } = true;
        public double SummaryHeight { get; set; } = 168.0;
    }

    private sealed record LogEntry(DateTime Time, string Category, string Message);

    private readonly List<double> _pingHistory = new();
    private readonly List<string> _summaryLines = new();
    private readonly List<LogEntry> _logEntries = new();
    private CancellationTokenSource? _pingCts;
    private CancellationTokenSource? _speedCts;
    private CancellationTokenSource? _autoCts;
    private int _pingIntervalMs = 1000;
    private bool _isLoadingSettings;
    private bool _isPingRunning;
    private bool _isSpeedRunning;
    private Color _currentAccent = Color.FromRgb(0x3B, 0x82, 0xF6);
    private static readonly HttpClient _http = CreateHttpClient();

    private string _appliedHost = "yandex.ru";
    private int _appliedCount = 100;
    private int _appliedIntervalMs = 1000;
    private int _appliedLossStreakStop = 5;
    private int _appliedPresetIndex = 0;
    private string[] _appliedCustomDownUrls = Array.Empty<string>();
    private string[] _appliedCustomUpUrls = Array.Empty<string>();
    private int _appliedSpeedSec = 15;
    private double _lastDownloadMbps;
    private double _lastUploadMbps;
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
        ApplyVisualStyles();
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
            TxtLossStreakStop.Text = Math.Clamp(cfg.LossStreakStop, 0, 1000).ToString();
            CmbPreset.SelectedIndex = Math.Clamp(cfg.PresetIndex, 0, CmbPreset.Items.Count - 1);
            TxtDownUrl.Text = cfg.DownUrls ?? "";
            TxtUpUrl.Text = cfg.UpUrls ?? "";
            TxtSpeedSec.Text = Math.Clamp(cfg.SpeedSec, 5, 60).ToString();
            CmbTheme.SelectedIndex = Math.Clamp(cfg.ThemeIndex, 0, CmbTheme.Items.Count - 1);
            CmbAccent.SelectedIndex = Math.Clamp(cfg.AccentIndex, 0, CmbAccent.Items.Count - 1);
            CmbSpeedUnit.SelectedIndex = Math.Clamp(cfg.SpeedUnitIndex, 0, CmbSpeedUnit.Items.Count - 1);
            CmbCardStyle.SelectedIndex = Math.Clamp(cfg.CardStyleIndex, 0, CmbCardStyle.Items.Count - 1);
            CmbBorderStyle.SelectedIndex = Math.Clamp(cfg.BorderStyleIndex, 0, CmbBorderStyle.Items.Count - 1);
            CmbGraphStyle.SelectedIndex = Math.Clamp(cfg.GraphStyleIndex, 0, CmbGraphStyle.Items.Count - 1);
            CmbTimeFormat.SelectedIndex = Math.Clamp(cfg.TimeFormatIndex, 0, CmbTimeFormat.Items.Count - 1);
            CmbLogOrder.SelectedIndex = Math.Clamp(cfg.LogOrderIndex, 0, CmbLogOrder.Items.Count - 1);
            CmbSummaryContext.SelectedIndex = Math.Clamp(cfg.SummaryContextIndex, 0, CmbSummaryContext.Items.Count - 1);
            CmbHotkeyPing.SelectedIndex = Math.Clamp(cfg.HotkeyPingIndex, 0, CmbHotkeyPing.Items.Count - 1);
            CmbHotkeySpeed.SelectedIndex = Math.Clamp(cfg.HotkeySpeedIndex, 0, CmbHotkeySpeed.Items.Count - 1);
            CmbHotkeyStop.SelectedIndex = Math.Clamp(cfg.HotkeyStopIndex, 0, CmbHotkeyStop.Items.Count - 1);
            ChkAutoScrollLogs.IsChecked = cfg.AutoScrollLogs;

            if (cfg.SummaryHeight >= 168.0)
                PageDiag.RowDefinitions[2].Height = new GridLength(cfg.SummaryHeight);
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
            LossStreakStop = _appliedLossStreakStop,
            PresetIndex = _appliedPresetIndex,
            DownUrls = TxtDownUrl.Text.Trim(),
            UpUrls = TxtUpUrl.Text.Trim(),
            SpeedSec = _appliedSpeedSec,
            ThemeIndex = Math.Max(0, CmbTheme.SelectedIndex),
            AccentIndex = Math.Max(0, CmbAccent.SelectedIndex),
            SpeedUnitIndex = Math.Max(0, CmbSpeedUnit.SelectedIndex),
            CardStyleIndex = Math.Max(0, CmbCardStyle.SelectedIndex),
            BorderStyleIndex = Math.Max(0, CmbBorderStyle.SelectedIndex),
            GraphStyleIndex = Math.Max(0, CmbGraphStyle.SelectedIndex),
            TimeFormatIndex = Math.Max(0, CmbTimeFormat.SelectedIndex),
            LogOrderIndex = Math.Max(0, CmbLogOrder.SelectedIndex),
            SummaryContextIndex = Math.Max(0, CmbSummaryContext.SelectedIndex),
            HotkeyPingIndex = Math.Max(0, CmbHotkeyPing.SelectedIndex),
            HotkeySpeedIndex = Math.Max(0, CmbHotkeySpeed.SelectedIndex),
            HotkeyStopIndex = Math.Max(0, CmbHotkeyStop.SelectedIndex),
            AutoScrollLogs = ChkAutoScrollLogs.IsChecked == true,
            SummaryHeight = PageDiag.RowDefinitions[2].Height.Value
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

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && PageSettings.Visibility == Visibility.Visible)
        {
            SaveSettings_Click(sender, e);
            e.Handled = true;
            return;
        }

        if (Keyboard.FocusedElement is TextBoxBase)
            return;

        if (MatchesHotkey(key, CmbHotkeyStop.SelectedIndex, Key.Escape, Key.F7))
        {
            _autoCts?.Cancel();
            _pingCts?.Cancel();
            _speedCts?.Cancel();
            e.Handled = true;
        }
        else if (MatchesHotkey(key, CmbHotkeyPing.SelectedIndex, Key.Space, Key.F5))
        {
            if (!_isPingRunning) Ping_Click(sender, e);
            e.Handled = true;
        }
        else if (MatchesHotkey(key, CmbHotkeySpeed.SelectedIndex, Key.Return, Key.F6))
        {
            if (!_isSpeedRunning) Speed_Click(sender, e);
            e.Handled = true;
        }
    }

    private static bool MatchesHotkey(Key key, int selectedIndex, Key primary, Key secondary) => selectedIndex switch
    {
        0 => key == primary,
        1 => key == secondary,
        _ => false
    };

    private void UpdateNavAppearances(string activeTab)
    {
        BtnDiag.Appearance = activeTab == "diag" ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnSettings.Appearance = activeTab == "settings" ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnLogs.Appearance = activeTab == "logs" ? ControlAppearance.Primary : ControlAppearance.Secondary;
        ApplyAccentToButtons();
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

    private void TogTopmost_Click(object sender, RoutedEventArgs e) => Topmost = TogTopmost.IsChecked == true;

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
        ApplyVisualStyles();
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
        TxtLossStreakStop.Text = "5";
        CmbPreset.SelectedIndex = 0;
        TxtDownUrl.Text = "";
        TxtUpUrl.Text = "";
        TxtSpeedSec.Text = "15";
        CmbTheme.SelectedIndex = 0;
        CmbAccent.SelectedIndex = 0;
        CmbSpeedUnit.SelectedIndex = 0;
        CmbCardStyle.SelectedIndex = 0;
        CmbBorderStyle.SelectedIndex = 1;
        CmbGraphStyle.SelectedIndex = 0;
        CmbTimeFormat.SelectedIndex = 0;
        CmbLogOrder.SelectedIndex = 0;
        CmbSummaryContext.SelectedIndex = 0;
        CmbHotkeyPing.SelectedIndex = 0;
        CmbHotkeySpeed.SelectedIndex = 0;
        CmbHotkeyStop.SelectedIndex = 0;
        ChkAutoScrollLogs.IsChecked = true;
        PageDiag.RowDefinitions[2].Height = new GridLength(168.0);
        _isLoadingSettings = false;

        ApplySettingsFromUi(logChanges: true, persist: true);
        ApplyVisualStyles();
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
        _appliedLossStreakStop = int.TryParse(TxtLossStreakStop.Text, out int ls) ? Math.Clamp(ls, 0, 1000) : 5;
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

        RefreshSpeedUnitLabels();
        RenderSummary();
        RenderFilteredLogs();

        if (persist)
        {
            try { SaveSettingsToDisk(); }
            catch (Exception ex) { AppendFullLog("ERR", $"Ошибка записи файла: {ex.Message}"); }
        }

        if (logChanges)
            AppendFullLog("INFO", $"Применено: host={_appliedHost}, packets={_appliedCount}, lossStop={_appliedLossStreakStop}");
    }

    private void ApplyAccentToButtons()
    {
        var accentBrush = new SolidColorBrush(_currentAccent);
        var hoverBrush = new SolidColorBrush(Color.FromArgb(0xEE, _currentAccent.R, _currentAccent.G, _currentAccent.B));

        ApplicationAccentColorManager.Apply(_currentAccent, ApplicationThemeManager.GetAppTheme());
        Application.Current.Resources["SystemAccentColorPrimaryBrush"] = accentBrush;
        Application.Current.Resources["SystemAccentColorBrush"] = accentBrush;
        Application.Current.Resources["AccentButtonBackground"] = accentBrush;
        Application.Current.Resources["AccentButtonMouseOverBackground"] = hoverBrush;

        foreach (var btn in new[] { BtnAutoStart, BtnPingStart, BtnSpeedStart })
        {
            if (btn.Appearance == ControlAppearance.Primary)
            {
                btn.Background = accentBrush;
                btn.BorderBrush = accentBrush;
            }
        }

        BtnDiag.Background = BtnDiag.Appearance == ControlAppearance.Primary ? accentBrush : Brushes.Transparent;
        BtnSettings.Background = BtnSettings.Appearance == ControlAppearance.Primary ? accentBrush : Brushes.Transparent;
        BtnLogs.Background = BtnLogs.Appearance == ControlAppearance.Primary ? accentBrush : Brushes.Transparent;

        PingLine.Stroke = accentBrush;
        PingLastDot.Fill = accentBrush;
        PingProgress.Foreground = accentBrush;
        SpeedProgress.Foreground = accentBrush;
        PingArea.Fill = new SolidColorBrush(Color.FromArgb(0x44, _currentAccent.R, _currentAccent.G, _currentAccent.B));
    }

    private void ApplyVisualStyles()
    {
        switch (CmbTheme.SelectedIndex)
        {
            case 1: ApplicationThemeManager.Apply(ApplicationTheme.Dark); break;
            case 2: ApplicationThemeManager.Apply(ApplicationTheme.Light); break;
            default: ApplicationThemeManager.ApplySystemTheme(); break;
        }

        _currentAccent = CmbAccent.SelectedIndex switch
        {
            1 => Color.FromRgb(0x10, 0xB9, 0x81),
            2 => Color.FromRgb(0x8B, 0x5C, 0xF6),
            3 => Color.FromRgb(0xF5, 0x9E, 0x0B),
            _ => Color.FromRgb(0x3B, 0x82, 0xF6)
        };

        WindowBackdropType = WindowBackdropType.Acrylic;
        ApplyAccentToButtons();

        Brush cardBg = CmbCardStyle.SelectedIndex switch
        {
            1 => new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF)),
            2 => new SolidColorBrush(Color.FromRgb(0x12, 0x14, 0x18)),
            _ => new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF))
        };

        CardPing.Background = cardBg;
        CardSpeed.Background = cardBg;
        LogCard.Background = cardBg;
        PageLogs.Background = cardBg;

        UpdateActiveCardHighlight();
        RedrawPingGraph(_appliedCount);
    }

    private void UpdateActiveCardHighlight()
    {
        Thickness thickness = CmbBorderStyle.SelectedIndex == 0 ? new Thickness(0) : new Thickness(1);
        Brush idleBorder = CmbBorderStyle.SelectedIndex == 0
            ? Brushes.Transparent
            : new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        Brush activeBorder = new SolidColorBrush(_currentAccent);

        CardPing.BorderThickness = thickness;
        CardSpeed.BorderThickness = thickness;
        LogCard.BorderThickness = thickness;
        PageLogs.BorderThickness = thickness;

        CardPing.BorderBrush = _isPingRunning && CmbBorderStyle.SelectedIndex == 2 ? activeBorder : idleBorder;
        CardSpeed.BorderBrush = _isSpeedRunning && CmbBorderStyle.SelectedIndex == 2 ? activeBorder : idleBorder;
        LogCard.BorderBrush = idleBorder;
        PageLogs.BorderBrush = idleBorder;
    }

    private string FormatSpeed(double mbps) => CmbSpeedUnit.SelectedIndex switch
    {
        1 => $"{mbps / 8.0:F1} МБ/с",
        2 => $"{mbps:F1} Мбит/с ({mbps / 8.0:F1} МБ/с)",
        _ => $"{mbps:F1} Мбит/с"
    };

    private void RefreshSpeedUnitLabels()
    {
        if (_lastDownloadMbps > 0)
        {
            TxtDownload.Text = FormatSpeed(_lastDownloadMbps);
            TxtDownloadSub.Text = CmbSpeedUnit.SelectedIndex == 0 ? $"{_lastDownloadMbps / 8.0:F1} МБ/с" : "";
        }
        if (_lastUploadMbps > 0)
        {
            TxtUpload.Text = FormatSpeed(_lastUploadMbps);
            TxtUploadSub.Text = CmbSpeedUnit.SelectedIndex == 0 ? $"{_lastUploadMbps / 8.0:F1} МБ/с" : "";
        }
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
        finally { BtnRouter.IsEnabled = true; }
    }

    private static async Task<string?> ResolveRouterUrlAsync(CancellationToken ct = default)
    {
        var ipCandidates = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var gw = ni.GetIPProperties().GatewayAddresses.Select(g => g.Address).FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork);
            if (gw is not null && !ipCandidates.Contains(gw.ToString())) ipCandidates.Add(gw.ToString());
        }
        foreach (var fallback in new[] { "192.168.1.1", "192.168.0.1", "192.168.3.1", "192.168.88.1", "10.0.0.1" })
            if (!ipCandidates.Contains(fallback)) ipCandidates.Add(fallback);

        string[] domainCandidates = ["tplinkwifi.com", "mwlogin.net", "mykeenetic.com", "miwifi.com"];
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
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
                    if ((int)resp.StatusCode is >= 200 and < 500) return url;
                }
                catch { }
            }
        }
        return null;
    }

    private static void OpenInBrowser(string url) => Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });

    private void CmbPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || TxtDownUrl is null || _isLoadingSettings) return;
        if (CmbPreset.SelectedIndex == 2) TxtDownUrl.Text = "";
        ResetSaveButtonState();
    }

    private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { ApplyVisualStyles(); if (!_isLoadingSettings) ResetSaveButtonState(); } }
    private void CmbAccent_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { ApplyVisualStyles(); if (!_isLoadingSettings) ResetSaveButtonState(); } }
    private void CmbCardStyle_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { ApplyVisualStyles(); if (!_isLoadingSettings) ResetSaveButtonState(); } }
    private void CmbBorderStyle_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { ApplyVisualStyles(); if (!_isLoadingSettings) ResetSaveButtonState(); } }
    private void CmbGraphStyle_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { RedrawPingGraph(_appliedCount); if (!_isLoadingSettings) ResetSaveButtonState(); } }
    private void CmbSpeedUnit_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { RefreshSpeedUnitLabels(); if (!_isLoadingSettings) ResetSaveButtonState(); } }
    private void CmbTimeFormat_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { RenderSummary(); RenderFilteredLogs(); if (!_isLoadingSettings) ResetSaveButtonState(); } }
    private void CmbLogOrder_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { RenderSummary(); RenderFilteredLogs(); if (!_isLoadingSettings) ResetSaveButtonState(); } }
    private void CmbSummaryContext_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) { if (!_isLoadingSettings) ResetSaveButtonState(); } }

    private void PingStop_Click(object sender, RoutedEventArgs e) => _pingCts?.Cancel();
    private void SpeedStop_Click(object sender, RoutedEventArgs e) => _speedCts?.Cancel();

    private void LogSplitter_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double nextHeight = Math.Max(168.0, PageDiag.RowDefinitions[2].Height.Value + e.VerticalChange);
        PageDiag.RowDefinitions[2].Height = new GridLength(nextHeight);
    }

    private void CopySummary_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtSummaryLog.Text))
            Clipboard.SetText(TxtSummaryLog.Text.Trim());
    }

    private void CmbLogFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (IsLoaded) RenderFilteredLogs(); }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _logEntries.Clear();
        _summaryLines.Clear();
        TxtFullLog.Text = "";
        TxtSummaryLog.Text = "";
    }

    private void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { FileName = $"netxray-logs-{DateTime.Now:yyyyMMdd-HHmmss}.txt", Filter = "Text files (*.txt)|*.txt" };
        if (dialog.ShowDialog() == true) File.WriteAllText(dialog.FileName, TxtFullLog.Text);
    }

    private async void AutoSequence_Click(object sender, RoutedEventArgs e)
    {
        _autoCts?.Cancel();
        _autoCts = new CancellationTokenSource();
        var ct = _autoCts.Token;
        BtnAutoStart.IsEnabled = false;

        try
        {
            var pingResult = await RunPingCoreAsync(ct);
            if (pingResult is null) return;

            var speedResult = await RunSpeedCoreAsync(ct);
            if (speedResult is null) return;

            bool noLoss = pingResult.Value.Lost == 0;
            bool goodPing = pingResult.Value.AvgRtt > 0 && pingResult.Value.AvgRtt < 20.0;
            bool goodSpeed = speedResult.Value.DownloadMbps > 80.0;

            string verdict;
            if (noLoss && goodPing && goodSpeed)
                verdict = $"Сеть в порядке (пинг {pingResult.Value.AvgRtt:F1} мс, потери 0, загрузка {speedResult.Value.DownloadMbps:F1} Мбит/с)";
            else if (!noLoss && !goodSpeed)
                verdict = $"Потери: {pingResult.Value.Lost}, загрузка: {speedResult.Value.DownloadMbps:F1} Мбит/с. ВНИМАНИЕ! Есть потеря пакетов. Низкая скорость";
            else if (!noLoss)
                verdict = $"Потери: {pingResult.Value.Lost}. ВНИМАНИЕ! Есть потеря пакетов.";
            else
                verdict = $"Загрузка: {speedResult.Value.DownloadMbps:F1} Мбит/с. ВНИМАНИЕ! Низкая скорость.";

            AppendSummary(verdict);
            AppendFullLog("INFO", verdict);
        }
        catch (OperationCanceledException) { AppendSummary("Авто-проверка остановлена"); }
        finally { BtnAutoStart.IsEnabled = true; }
    }

    private async void Ping_Click(object sender, RoutedEventArgs e)
    {
        try { await RunPingCoreAsync(CancellationToken.None); }
        catch (OperationCanceledException) { }
    }

    private async Task<(double AvgRtt, int Lost)?> RunPingCoreAsync(CancellationToken externalCt)
    {
        _pingCts?.Cancel();
        _pingCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = _pingCts.Token;

        string host = _appliedHost;
        int count = _appliedCount;
        int intervalMs = _appliedIntervalMs;
        int lossStreakLimit = _appliedLossStreakStop;
        _pingIntervalMs = intervalMs;

        _isPingRunning = true;
        UpdateActiveCardHighlight();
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

        string ctx = CmbSummaryContext.SelectedIndex == 1 ? $" ({host})" : "";
        AppendSummary($"Запуск пинг-теста{ctx}");
        AppendFullLog("NET", $"Ping start -> {host} ({count} pkts, {intervalMs} ms)");

        var rtts = new List<double>();
        int lost = 0, sent = 0, lossStreak = 0;
        bool stoppedByStreak = false;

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
                        lossStreak = 0;
                        ok = true;
                    }
                    else { lost++; lossStreak++; }
                }
                catch { lost++; lossStreak++; }

                double lossPct = (double)lost / sent * 100.0;
                double avg = rtts.Count > 0 ? rtts.Average() : 0;
                double max = rtts.Count > 0 ? rtts.Max() : 0;
                double jitter = rtts.Count > 1 ? rtts.Zip(rtts.Skip(1), (a, b) => Math.Abs(a - b)).Average() : 0;

                TxtPing.Text = rtts.Count > 0 ? $"{avg:F1} / {max:F1} мс" : "таймаут";
                TxtJitter.Text = $"{jitter:F1} мс";
                TxtLoss.Text = $"{lossPct:F1}% ({sent}/{count})";

                bool pingAlert = avg > 50.0 || lastRtt > 50.0;
                bool lossAlert = lossPct >= 0.1;
                var redBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                var normalBrush = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6));

                TxtPing.Foreground = pingAlert ? redBrush : normalBrush;
                TxtLoss.Foreground = lossAlert ? redBrush : normalBrush;
                SubCardPing.BorderBrush = pingAlert ? redBrush : Brushes.Transparent;
                SubCardLoss.BorderBrush = lossAlert ? redBrush : Brushes.Transparent;

                Brush activeStroke = (pingAlert || lossAlert) ? redBrush : new SolidColorBrush(_currentAccent);
                PingLine.Stroke = activeStroke;
                PingLastDot.Fill = activeStroke;
                Color areaBase = (pingAlert || lossAlert) ? Color.FromRgb(0xEF, 0x44, 0x44) : _currentAccent;
                PingArea.Fill = new SolidColorBrush(Color.FromArgb(0x44, areaBase.R, areaBase.G, areaBase.B));

                TxtGraphOverlay.Text = $"Последний: {(ok ? $"{lastRtt:F1} мс" : "loss")} • Потери: {lossPct:F1}%";
                PingProgress.Value = sent;
                RedrawPingGraph(count);

                if (lossStreakLimit > 0 && lossStreak >= lossStreakLimit)
                {
                    stoppedByStreak = true;
                    break;
                }

                if (i < count - 1)
                    await Task.Delay(Math.Max(50, intervalMs - (int)sw.ElapsedMilliseconds), ct);
            }

            double finalAvg = rtts.Count > 0 ? rtts.Average() : 0;
            double finalLoss = sent > 0 ? (double)lost / sent * 100.0 : 0;
            string summaryResult = $"ср/макс {TxtPing.Text}, jitter {TxtJitter.Text}, потери {finalLoss:F1}%";

            if (stoppedByStreak)
            {
                AppendSummary($"Пинг-тест остановлен (авто-стоп: {lossStreak} потерь подряд): {summaryResult}");
                AppendFullLog("ERR", $"Ping auto-stopped after {lossStreak} consecutive losses");
            }
            else
            {
                AppendSummary($"Пинг-тест окончен: {summaryResult}");
                AppendFullLog("NET", $"Ping finished: {summaryResult}");
            }

            return (finalAvg, lost);
        }
        catch (OperationCanceledException)
        {
            AppendSummary($"Пинг-тест остановлен ({sent}/{count})");
            AppendFullLog("NET", $"Ping stopped ({sent}/{count})");
            return null;
        }
        finally
        {
            _isPingRunning = false;
            UpdateActiveCardHighlight();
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
            PingArea.Points = new PointCollection();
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
        int graphStyle = CmbGraphStyle.SelectedIndex;

        for (int i = 0; i < _pingHistory.Count; i++)
        {
            double x = _pingHistory.Count == 1 ? 400.0 : i * (800.0 / denom);
            double normalized = Math.Clamp(_pingHistory[i] / maxVal, 0.0, 1.0);
            double y = 120.0 - normalized * 100.0;

            if (graphStyle == 2 && i > 0)
            {
                double prevY = linePts[^1].Y;
                var stepPt = new Point(x, prevY);
                linePts.Add(stepPt);
                areaPts.Add(stepPt);
            }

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
        PingArea.Points = graphStyle == 0 ? areaPts : new PointCollection();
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

        if (bestUrl is not null) AppendFullLog("NET", $"Auto download: {bestUrl} (~{bestMbps:F1} Mbps)");
        return bestUrl;
    }

    private static string[] ParseCsvUrls(string? raw) =>
        (raw ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();

    private async void Speed_Click(object sender, RoutedEventArgs e)
    {
        try { await RunSpeedCoreAsync(CancellationToken.None); }
        catch (OperationCanceledException) { }
    }

    private async Task<(double DownloadMbps, double UploadMbps)?> RunSpeedCoreAsync(CancellationToken externalCt)
    {
        _speedCts?.Cancel();
        _speedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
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

        _isSpeedRunning = true;
        UpdateActiveCardHighlight();
        BtnSpeedStart.IsEnabled = false;
        BtnSpeedStop.IsEnabled = true;
        SpeedProgress.Value = 0;
        TxtSpeedPing.Text = "— мс";
        TxtDownload.Text = "— Мбит/с";
        TxtDownloadSub.Text = "";
        TxtUpload.Text = "— Мбит/с";
        TxtUploadSub.Text = "";
        SetStatusBadge("Замер скорости", "#3B82F6");

        string ctx = CmbSummaryContext.SelectedIndex == 1 ? $" ({TxtSpeedSourceBadge.Text.Trim('•', ' ')})" : "";
        AppendSummary($"Запуск замера скорости{ctx}");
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
                        if (r.Status == IPStatus.Success) pings.Add(r.RoundtripTime > 0 ? r.RoundtripTime : Math.Max(0.1, sw.Elapsed.TotalMilliseconds));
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
                AppendSummary($"Замер скорости окончен: скорость загрузки нет доступа{ctx}");
                AppendFullLog("ERR", "Download source not found.");
                return (0, 0);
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
                        _lastDownloadMbps = mbps;
                        TxtDownload.Text = FormatSpeed(mbps);
                        TxtDownloadSub.Text = CmbSpeedUnit.SelectedIndex == 0 ? $"{mbps / 8.0:F1} МБ/с" : "";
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
            _lastDownloadMbps = finalDown;
            string downText = totalDown > 0 ? FormatSpeed(finalDown) : "ошибка";
            TxtDownload.Text = downText;
            TxtDownloadSub.Text = totalDown > 0 && CmbSpeedUnit.SelectedIndex == 0 ? $"{finalDown / 8.0:F1} МБ/с" : "";

            TxtSpeedPhase.Text = $"Шаг 3/3: подбор узла и замер исходящей ({durationSec} сек)...";
            string? activeUp = null;
            foreach (var candidateUp in uploadCandidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var probeContent = new ByteArrayContent(new byte[65536]);
                    using var probeResp = await _http.PostAsync(candidateUp, probeContent, ct);
                    if (probeResp.IsSuccessStatusCode) { activeUp = candidateUp; AppendFullLog("NET", $"Upload node: {candidateUp}"); break; }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            if (activeUp is null)
            {
                TxtUpload.Text = "лимит / нет узла";
                SpeedProgress.Value = 100;
                TxtSpeedPhase.Text = "Готово (публичные узлы Upload ограничили запросы)";
                AppendSummary($"Замер скорости окончен: скорость загрузки {downText}{ctx}");
                AppendFullLog("NET", $"Speed finished: Ping={TxtSpeedPing.Text}, Down={downText}, Up=limit");
                return (finalDown, 0);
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
                        _lastUploadMbps = mbps;
                        TxtUpload.Text = totalUp > 0 ? FormatSpeed(mbps) : "— Мбит/с";
                        TxtUploadSub.Text = totalUp > 0 && CmbSpeedUnit.SelectedIndex == 0 ? $"{mbps / 8.0:F1} МБ/с" : "";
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
                        if (!resp.IsSuccessStatusCode) { errors++; if (errors >= 3) break; await Task.Delay(400, ct); continue; }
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
            _lastUploadMbps = finalUp;
            string upText = totalUp > 0 ? FormatSpeed(finalUp) : "лимит / отказ";
            TxtUpload.Text = upText;
            TxtUploadSub.Text = totalUp > 0 && CmbSpeedUnit.SelectedIndex == 0 ? $"{finalUp / 8.0:F1} МБ/с" : "";
            SpeedProgress.Value = 100;
            TxtSpeedPhase.Text = "Замер завершён";
            AppendSummary($"Замер скорости окончен: скорость загрузки {downText}{ctx}");
            AppendFullLog("NET", $"Speed finished: Ping={TxtSpeedPing.Text}, Down={downText}, Up={upText}");
            return (finalDown, finalUp);
        }
        catch (OperationCanceledException)
        {
            TxtSpeedPhase.Text = "Остановлено";
            AppendSummary("Замер скорости остановлен");
            AppendFullLog("NET", "Speedtest stopped");
            return null;
        }
        catch (Exception ex)
        {
            TxtSpeedPhase.Text = "Ошибка замера";
            AppendSummary("Замер скорости окончен: ошибка");
            AppendFullLog("ERR", ex.Message);
            return null;
        }
        finally
        {
            _isSpeedRunning = false;
            UpdateActiveCardHighlight();
            BtnSpeedStart.IsEnabled = true;
            BtnSpeedStop.IsEnabled = false;
            SetStatusBadge("Готов к работе", "#22C55E");
        }
    }

    private string FormatTimestamp(DateTime dt) =>
        CmbTimeFormat.SelectedIndex == 1 ? dt.ToString("HH:mm:ss.fff") : dt.ToString("HH:mm:ss");

    private void AppendSummary(string message)
    {
        _summaryLines.Add($"[{FormatTimestamp(DateTime.Now)}]: {message}");
        RenderSummary();
    }

    private void RenderSummary()
    {
        IEnumerable<string> ordered = CmbLogOrder.SelectedIndex == 1 ? _summaryLines : _summaryLines.AsEnumerable().Reverse();
        TxtSummaryLog.Text = string.Join(Environment.NewLine, ordered);
        if (ChkAutoScrollLogs.IsChecked == true)
        {
            if (CmbLogOrder.SelectedIndex == 1) TxtSummaryLog.ScrollToEnd();
            else TxtSummaryLog.ScrollToHome();
        }
    }

    private void AppendFullLog(string category, string message)
    {
        _logEntries.Add(new LogEntry(DateTime.Now, category, message));
        if (PageLogs.Visibility == Visibility.Visible) RenderFilteredLogs();
    }

    private void RenderFilteredLogs()
    {
        string filter = CmbLogFilter.SelectedIndex switch { 1 => "ERR", 2 => "NET", _ => "ALL" };
        var filtered = _logEntries.Where(x => filter == "ALL" || x.Category == filter);
        if (CmbLogOrder.SelectedIndex == 0) filtered = filtered.Reverse();

        TxtFullLog.Text = string.Join(Environment.NewLine, filtered.Select(x => $"[{FormatTimestamp(x.Time)}] [{x.Category}] {x.Message}"));
        if (ChkAutoScrollLogs.IsChecked == true)
        {
            if (CmbLogOrder.SelectedIndex == 1) TxtFullLog.ScrollToEnd();
            else TxtFullLog.ScrollToHome();
        }
    }
}
