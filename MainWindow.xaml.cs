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
using System.Windows.Media;
using System.Windows.Threading;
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
    }

    private readonly List<double> _pingHistory = new();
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
        _saveResetTimer.Tick += (_, _) =>
        {
            _saveResetTimer.Stop();
            BtnSaveSettings.Content = "Сохранить";
            TxtSettingsHint.Text = "";
        };

        LoadSettingsFromDisk();
        ApplySettingsFromUi(logChanges: false, persist: false);
        AppendFullLog("Добро пожаловать. NetXray готов к работе");
    }

    private void LoadSettingsFromDisk()
    {
        try
        {
            if (!File.Exists(SettingsFilePath)) return;
            var json = File.ReadAllText(SettingsFilePath);
            var cfg = JsonSerializer.Deserialize<AppSettings>(json);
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
            ApplyThemeByIndex(CmbTheme.SelectedIndex);
        }
        catch (Exception ex)
        {
            AppendFullLog($"[SETTINGS ERR] Не удалось прочитать настройки: {ex.Message}");
        }
        finally
        {
            _isLoadingSettings = false;
        }
    }

    private void SaveSettingsToDisk()
    {
        var dir = Path.GetDirectoryName(SettingsFilePath)!;
        Directory.CreateDirectory(dir);

        var cfg = new AppSettings
        {
            Host = _appliedHost,
            Count = _appliedCount,
            IntervalMs = _appliedIntervalMs,
            PresetIndex = _appliedPresetIndex,
            DownUrls = TxtDownUrl.Text.Trim(),
            UpUrls = TxtUpUrl.Text.Trim(),
            SpeedSec = _appliedSpeedSec,
            ThemeIndex = Math.Max(0, CmbTheme.SelectedIndex)
        };

        var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(SettingsFilePath, json);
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

    private void ShowDiag_Click(object sender, RoutedEventArgs e)
    {
        PageDiag.Visibility = Visibility.Visible;
        PageSettings.Visibility = Visibility.Collapsed;
        PageLogs.Visibility = Visibility.Collapsed;
    }

    private void ShowSettings_Click(object sender, RoutedEventArgs e)
    {
        PageDiag.Visibility = Visibility.Collapsed;
        PageSettings.Visibility = Visibility.Visible;
        PageLogs.Visibility = Visibility.Collapsed;
    }

    private void ShowLogs_Click(object sender, RoutedEventArgs e)
    {
        PageDiag.Visibility = Visibility.Collapsed;
        PageSettings.Visibility = Visibility.Collapsed;
        PageLogs.Visibility = Visibility.Visible;
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        TxtFullLog.Text = "";
        TxtSummaryLog.Text = "";
    }

    private void SettingsField_Changed(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _isLoadingSettings) return;
        ResetSaveButtonState();
    }

    private void ResetSaveButtonState()
    {
        _saveResetTimer.Stop();
        BtnSaveSettings.Content = "Сохранить";
        TxtSettingsHint.Text = "Есть несохранённые изменения";
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        ApplySettingsFromUi(logChanges: true, persist: true);
        BtnSaveSettings.Content = "Применено";
        TxtSettingsHint.Text = "Сохранено и применено";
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

        if (persist)
        {
            try
            {
                SaveSettingsToDisk();
            }
            catch (Exception ex)
            {
                AppendFullLog($"[SETTINGS ERR] Ошибка записи файла: {ex.Message}");
            }
        }

        if (logChanges)
            AppendFullLog($"[SETTINGS] Применено: host={_appliedHost}, packets={_appliedCount}, speedSec={_appliedSpeedSec}s, uploadDefault={DefaultUploadUrl}");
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

    private async void OpenRouter_Click(object sender, RoutedEventArgs e)
    {
        BtnRouter.IsEnabled = false;
        TxtStatus.Text = "Поиск web-интерфейса роутера...";
        try
        {
            string? url = await ResolveRouterUrlAsync();
            if (url is not null)
            {
                OpenInBrowser(url);
                AppendFullLog($"[ROUTER] Открыт интерфейс: {url}");
                TxtStatus.Text = $"Открыт {url}";
            }
            else
            {
                AppendFullLog("[ROUTER] Web-интерфейс роутера не найден (проверь шлюз или доступ в админку)");
                TxtStatus.Text = "Роутер не найден";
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

        string[] domainCandidates =
        [
            "tplinkwifi.com",
            "mwlogin.net",
            "mykeenetic.com",
            "miwifi.com"
        ];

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

    private static void OpenInBrowser(string url)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true
        });
    }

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
        if (!_isLoadingSettings)
            ResetSaveButtonState();
    }

    private void PingStop_Click(object sender, RoutedEventArgs e) => _pingCts?.Cancel();
    private void SpeedStop_Click(object sender, RoutedEventArgs e) => _speedCts?.Cancel();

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
        TxtPingEmpty.Visibility = Visibility.Collapsed;
        PingProgress.Maximum = count;
        PingProgress.Value = 0;
        TxtStatus.Text = $"Пингуем {host} ({count} пак., {intervalMs} мс)...";
        AppendSummary("Запуск пинг-теста");
        AppendFullLog($"[PING START] host={host}, count={count}, interval={intervalMs}ms");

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
                try
                {
                    var reply = await ping.SendPingAsync(host, 2000);
                    sw.Stop();
                    if (reply.Status == IPStatus.Success)
                    {
                        double rtt = reply.RoundtripTime > 0 ? reply.RoundtripTime : Math.Max(0.1, sw.Elapsed.TotalMilliseconds);
                        rtts.Add(rtt);
                        _pingHistory.Add(rtt);
                    }
                    else
                    {
                        lost++;
                    }
                }
                catch
                {
                    lost++;
                }

                double lossPct = (double)lost / sent * 100.0;
                double avg = rtts.Count > 0 ? rtts.Average() : 0;
                double max = rtts.Count > 0 ? rtts.Max() : 0;
                double jitter = rtts.Count > 1
                    ? rtts.Zip(rtts.Skip(1), (a, b) => Math.Abs(a - b)).Average()
                    : 0;

                TxtPing.Text = rtts.Count > 0 ? $"{avg:F1} / {max:F1} мс" : "таймаут";
                TxtJitter.Text = $"{jitter:F1} мс";
                TxtLoss.Text = $"{lossPct:F1}% ({sent}/{count})";
                PingProgress.Value = sent;
                RedrawPingGraph(count);

                if (i < count - 1)
                {
                    int waitMs = Math.Max(50, intervalMs - (int)sw.ElapsedMilliseconds);
                    await Task.Delay(waitMs, ct);
                }
            }

            double finalLoss = sent > 0 ? (double)lost / sent * 100.0 : 0;
            string summaryResult = $"ср/макс {TxtPing.Text}, jitter {TxtJitter.Text}, потери {finalLoss:F1}%";
            AppendSummary($"Пинг-тест окончен: {summaryResult}");
            AppendFullLog($"[PING] {host}: отправлено={sent}, потери={lost} ({finalLoss:F1}%), {summaryResult}");
        }
        catch (OperationCanceledException)
        {
            AppendSummary($"Пинг-тест остановлен ({sent}/{count})");
            AppendFullLog($"[PING] Остановлено пользователем ({sent}/{count})");
        }
        finally
        {
            BtnPingStart.IsEnabled = true;
            BtnPingStop.IsEnabled = false;
            TxtStatus.Text = "Готово";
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

        var pts = new PointCollection();
        int denom = Math.Max(1, _pingHistory.Count - 1);
        for (int i = 0; i < _pingHistory.Count; i++)
        {
            double x = _pingHistory.Count == 1 ? 400.0 : i * (800.0 / denom);
            double normalized = Math.Clamp(_pingHistory[i] / maxVal, 0.0, 1.0);
            double y = 120.0 - normalized * 100.0;
            pts.Add(new Point(x, y));
        }
        PingLine.Points = pts;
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
                    if (!resp.IsSuccessStatusCode)
                        continue;
                    await using var stream = await resp.Content.ReadAsStreamAsync(ctsProbe.Token);
                    while (sw.ElapsedMilliseconds < 2000)
                    {
                        int read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ctsProbe.Token);
                        if (read <= 0) break;
                        bytes += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }

                sw.Stop();
                double sec = Math.Max(0.2, sw.Elapsed.TotalSeconds);
                double mbps = (bytes * 8.0) / (sec * 1_000_000.0);

                if (bytes > 0 && mbps > bestMbps)
                {
                    bestMbps = mbps;
                    bestUrl = url;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                AppendFullLog($"[PROBE SKIP] {url}: {ex.GetBaseException().Message}");
            }
        }

        if (bestUrl is not null)
            AppendFullLog($"[SPEED] Автовыбор Download: {bestUrl} (~{bestMbps:F1} Мбит/с)");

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
        TxtStatus.Text = "Идёт замер скорости...";
        AppendSummary("Запуск замера скорости");
        AppendFullLog($"[SPEED START] host={host}, duration={durationSec}s");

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
                AppendFullLog($"[SPEED] Режим по-умолчанию Download: {activeUrl}");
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
                TxtSpeedPhase.Text = "Не удалось подобрать источник Download (проверь лог / свой URL)";
                AppendSummary("Замер скорости окончен: скорость загрузки нет доступа");
                AppendFullLog("[SPEED ERR] Автоподбор не нашёл доступный источник Download.");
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
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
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
                        AppendFullLog($"[UPLOAD] Выбран узел: {candidateUp}");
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
                TxtSpeedPhase.Text = "Готово (публичные узлы Upload ограничили/отклонили запросы)";
                AppendSummary($"Замер скорости окончен: скорость загрузки {downText}");
                AppendFullLog($"[SPEED] Ping={TxtSpeedPing.Text}, Down={downText}, Up=лимит/нет узла");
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
                    catch
                    {
                        errors++;
                        if (errors >= 3) break;
                    }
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
            AppendFullLog($"[SPEED] Ping={TxtSpeedPing.Text}, Down={downText}, Up={upText}");
        }
        catch (OperationCanceledException)
        {
            TxtSpeedPhase.Text = "Остановлено";
            AppendSummary("Замер скорости остановлен");
            AppendFullLog("[SPEED] Замер остановлен");
        }
        catch (Exception ex)
        {
            TxtSpeedPhase.Text = "Ошибка замера";
            AppendSummary("Замер скорости окончен: ошибка");
            AppendFullLog($"[SPEED ERR] {ex.Message}");
        }
        finally
        {
            BtnSpeedStart.IsEnabled = true;
            BtnSpeedStop.IsEnabled = false;
            TxtStatus.Text = "Готово";
        }
    }

    private void AppendSummary(string message)
    {
        TxtSummaryLog.Text = $"[{DateTime.Now:HH:mm:ss}]: {message}\n" + TxtSummaryLog.Text;
    }

    private void AppendFullLog(string line)
    {
        TxtFullLog.Text = $"[{DateTime.Now:HH:mm:ss}] {line}\n" + TxtFullLog.Text;
    }
}
