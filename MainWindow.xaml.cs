using System.Buffers;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace NetXray;

public partial class MainWindow : FluentWindow
{
    private readonly List<double> _pingHistory = new();
    private CancellationTokenSource? _pingCts;
    private CancellationTokenSource? _speedCts;
    private static readonly HttpClient _http = CreateHttpClient();

    private static readonly string[] FallbackDownloadUrls =
    [
        "https://ash-speed.hetzner.com/100MB.bin",
        "https://fsn1-speed.hetzner.com/100MB.bin",
        "https://hel1-speed.hetzner.com/100MB.bin",
        "https://mirror.yandex.ru/ubuntu-releases/noble/ubuntu-24.04-desktop-amd64.iso",
        "https://mirror.selectel.ru/ubuntu-releases/noble/ubuntu-24.04-desktop-amd64.iso"
    ];

    public MainWindow()
    {
        InitializeComponent();
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 24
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
    }

    private void ShowSettings_Click(object sender, RoutedEventArgs e)
    {
        PageDiag.Visibility = Visibility.Collapsed;
        PageSettings.Visibility = Visibility.Visible;
    }

    private void CmbPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || TxtDownUrl is null || TxtUpUrl is null) return;
        switch (CmbPreset.SelectedIndex)
        {
            case 0:
                TxtDownUrl.Text = "https://ash-speed.hetzner.com/100MB.bin,https://fsn1-speed.hetzner.com/100MB.bin,https://mirror.yandex.ru/ubuntu-releases/noble/ubuntu-24.04-desktop-amd64.iso";
                break;
            case 1:
                TxtDownUrl.Text = "https://ash-speed.hetzner.com/100MB.bin,https://fsn1-speed.hetzner.com/100MB.bin,https://hel1-speed.hetzner.com/100MB.bin";
                break;
            case 2:
                TxtDownUrl.Text = "https://mirror.yandex.ru/ubuntu-releases/noble/ubuntu-24.04-desktop-amd64.iso,https://mirror.selectel.ru/ubuntu-releases/noble/ubuntu-24.04-desktop-amd64.iso";
                break;
        }
    }

    private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        switch (CmbTheme.SelectedIndex)
        {
            case 1: ApplicationThemeManager.Apply(ApplicationTheme.Dark); break;
            case 2: ApplicationThemeManager.Apply(ApplicationTheme.Light); break;
            default: ApplicationThemeManager.ApplySystemTheme(); break;
        }
    }

    private void PingStop_Click(object sender, RoutedEventArgs e) => _pingCts?.Cancel();
    private void SpeedStop_Click(object sender, RoutedEventArgs e) => _speedCts?.Cancel();

    private async void Ping_Click(object sender, RoutedEventArgs e)
    {
        _pingCts?.Cancel();
        _pingCts = new CancellationTokenSource();
        var ct = _pingCts.Token;

        string host = string.IsNullOrWhiteSpace(TxtHost.Text) ? "yandex.ru" : TxtHost.Text.Trim();
        int count = int.TryParse(TxtCount.Text, out int c) ? Math.Clamp(c, 1, 5000) : 100;
        int intervalMs = int.TryParse(TxtInterval.Text, out int ms) ? Math.Clamp(ms, 100, 60000) : 1000;

        BtnPingStart.IsEnabled = false;
        BtnPingStop.IsEnabled = true;
        _pingHistory.Clear();
        PingLine.Points = new PointCollection();
        PingProgress.Maximum = count;
        PingProgress.Value = 0;
        TxtStatus.Text = $"Пингуем {host} ({count} пак., {intervalMs} мс)...";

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
                RedrawPingGraph();

                if (i < count - 1)
                {
                    int waitMs = Math.Max(50, intervalMs - (int)sw.ElapsedMilliseconds);
                    await Task.Delay(waitMs, ct);
                }
            }

            AppendLog($"[PING] {host}: отправлено={sent}, потери={lost} ({(double)lost / sent * 100:F1}%), ср/макс={TxtPing.Text}, jitter={TxtJitter.Text}");
        }
        catch (OperationCanceledException)
        {
            AppendLog($"[PING] Остановлено пользователем ({sent}/{count})");
        }
        finally
        {
            BtnPingStart.IsEnabled = true;
            BtnPingStop.IsEnabled = false;
            TxtStatus.Text = "Готово";
        }
    }

    private void RedrawPingGraph()
    {
        if (_pingHistory.Count < 2) return;
        double maxVal = Math.Max(5, _pingHistory.Max() * 1.15);
        var pts = new PointCollection();
        for (int i = 0; i < _pingHistory.Count; i++)
        {
            double x = i * (800.0 / Math.Max(1, _pingHistory.Count - 1));
            double y = 132 - (_pingHistory[i] / maxVal) * 120;
            pts.Add(new Point(x, Math.Clamp(y, 6, 134)));
        }
        PingLine.Points = pts;
    }

    private async Task<string?> FindWorkingDownloadUrlAsync(string[] candidates, CancellationToken ct)
    {
        foreach (var url in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.IsSuccessStatusCode)
                {
                    AppendLog($"[SPEED] Рабочий источник: {url} (HTTP {(int)resp.StatusCode})");
                    return url;
                }
                AppendLog($"[SPEED] Пропуск {url}: HTTP {(int)resp.StatusCode}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppendLog($"[SPEED] Пропуск {url}: {ex.Message}");
            }
        }
        return null;
    }

    private async void Speed_Click(object sender, RoutedEventArgs e)
    {
        _speedCts?.Cancel();
        _speedCts = new CancellationTokenSource();
        var ct = _speedCts.Token;

        var customUrls = TxtDownUrl.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct()
            .ToArray();
        var candidates = customUrls.Concat(FallbackDownloadUrls).Distinct().ToArray();

        string upUrl = TxtUpUrl.Text.Trim();
        string host = string.IsNullOrWhiteSpace(TxtHost.Text) ? "yandex.ru" : TxtHost.Text.Trim();
        int durationSec = int.TryParse(TxtSpeedSec.Text, out int s) ? Math.Clamp(s, 5, 60) : 12;

        BtnSpeedStart.IsEnabled = false;
        BtnSpeedStop.IsEnabled = true;
        SpeedProgress.Value = 0;
        TxtSpeedPing.Text = "— мс";
        TxtDownload.Text = "— Мбит/с";
        TxtUpload.Text = "— Мбит/с";
        TxtStatus.Text = "Идёт замер скорости...";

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
                    SpeedProgress.Value = (i + 1) * 3;
                    await Task.Delay(150, ct);
                }
            }
            TxtSpeedPing.Text = pings.Count > 0 ? $"{pings.Average():F1} мс" : "—";

            TxtSpeedPhase.Text = "Шаг 2/3: поиск рабочего источника Download...";
            string? activeUrl = await FindWorkingDownloadUrlAsync(candidates, ct);
            if (activeUrl is null)
            {
                TxtDownload.Text = "нет доступа";
                TxtUpload.Text = string.IsNullOrWhiteSpace(upUrl) ? "нет URL" : "—";
                TxtSpeedPhase.Text = "Ни один источник Download не ответил";
                AppendLog("[SPEED ERR] Все источники Download недоступны.");
                return;
            }

            TxtSpeedPhase.Text = $"Шаг 2/3: замер входящей ({durationSec} сек, 6 потоков)...";
            var downDuration = TimeSpan.FromSeconds(durationSec);
            var downSw = Stopwatch.StartNew();
            long totalDown = 0;

            var uiTimer = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && downSw.Elapsed < downDuration)
                {
                    double sec = Math.Max(0.3, downSw.Elapsed.TotalSeconds);
                    double mbps = (Interlocked.Read(ref totalDown) * 8.0) / (sec * 1_000_000.0);
                    double pct = 12 + Math.Min(1.0, sec / downDuration.TotalSeconds) * 53.0;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        TxtDownload.Text = $"{mbps:F1} Мбит/с";
                        SpeedProgress.Value = pct;
                    });
                    await Task.Delay(200, ct);
                }
            }, ct);

            var downTasks = Enumerable.Range(0, 6).Select(async _ =>
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent(262144);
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
            TxtDownload.Text = totalDown > 0 ? $"{finalDown:F1} Мбит/с" : "ошибка";

            if (string.IsNullOrWhiteSpace(upUrl))
            {
                TxtUpload.Text = "нет URL";
                SpeedProgress.Value = 100;
                TxtSpeedPhase.Text = "Готово (для Upload укажите свой сервер в настройках)";
                AppendLog($"[SPEED] Ping={TxtSpeedPing.Text}, Down={finalDown:F1} Мбит/с, Up=не задан");
                return;
            }

            TxtSpeedPhase.Text = $"Шаг 3/3: замер исходящей ({durationSec} сек)...";
            var upDuration = TimeSpan.FromSeconds(durationSec);
            var upSw = Stopwatch.StartNew();
            long totalUp = 0;

            byte[] payload = new byte[1024 * 1024];
            var upTasks = Enumerable.Range(0, 4).Select(async _ =>
            {
                int errors = 0;
                while (upSw.Elapsed < upDuration && !ct.IsCancellationRequested)
                {
                    try
                    {
                        using var content = new ByteArrayContent(payload);
                        using var resp = await _http.PostAsync(upUrl, content, ct);
                        if (!resp.IsSuccessStatusCode)
                        {
                            errors++;
                            if (errors >= 2) break;
                            await Task.Delay(500, ct);
                            continue;
                        }
                        errors = 0;
                        Interlocked.Add(ref totalUp, payload.Length);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        errors++;
                        if (errors >= 2) break;
                    }
                }
            });

            await Task.WhenAll(upTasks);
            upSw.Stop();

            double finalUp = (totalUp * 8.0) / (Math.Max(0.3, upSw.Elapsed.TotalSeconds) * 1_000_000.0);
            TxtUpload.Text = totalUp > 0 ? $"{finalUp:F1} Мбит/с" : "отказ";
            SpeedProgress.Value = 100;
            TxtSpeedPhase.Text = "Замер завершён";
            AppendLog($"[SPEED] Ping={TxtSpeedPing.Text}, Down={finalDown:F1} Мбит/с, Up={(totalUp > 0 ? $"{finalUp:F1} Мбит/с" : "отказ")}");
        }
        catch (OperationCanceledException)
        {
            TxtSpeedPhase.Text = "Остановлено";
            AppendLog("[SPEED] Замер остановлен");
        }
        catch (Exception ex)
        {
            TxtSpeedPhase.Text = "Ошибка замера";
            AppendLog($"[SPEED ERR] {ex.Message}");
        }
        finally
        {
            BtnSpeedStart.IsEnabled = true;
            BtnSpeedStop.IsEnabled = false;
            TxtStatus.Text = "Готово";
        }
    }

    private void AppendLog(string line)
    {
        TxtLog.Text = $"[{DateTime.Now:HH:mm:ss}] {line}\n" + TxtLog.Text;
    }
}
