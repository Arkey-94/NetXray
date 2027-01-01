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

    public MainWindow()
    {
        InitializeComponent();
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 32
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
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
                TxtDownUrl.Text = "https://mirror.selectel.ru/ubuntu-releases/24.04/ubuntu-24.04.1-desktop-amd64.iso";
                TxtUpUrl.Text = "";
                break;
            case 1:
                TxtDownUrl.Text = "https://mirror.yandex.ru/ubuntu-releases/24.04/ubuntu-24.04.1-desktop-amd64.iso";
                TxtUpUrl.Text = "";
                break;
            case 2:
                TxtDownUrl.Text = "https://ash-speed.hetzner.com/100MB.bin";
                TxtUpUrl.Text = "https://speed.cloudflare.com/__up";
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

    private async void Speed_Click(object sender, RoutedEventArgs e)
    {
        _speedCts?.Cancel();
        _speedCts = new CancellationTokenSource();
        var ct = _speedCts.Token;

        string downUrl = TxtDownUrl.Text.Trim();
        string upUrl = TxtUpUrl.Text.Trim();
        string host = string.IsNullOrWhiteSpace(TxtHost.Text) ? "yandex.ru" : TxtHost.Text.Trim();

        BtnSpeedStart.IsEnabled = false;
        BtnSpeedStop.IsEnabled = true;
        SpeedProgress.Value = 0;
        TxtSpeedPing.Text = "— мс";
        TxtDownload.Text = "— Мбит/с";
        TxtUpload.Text = "— Мбит/с";
        TxtStatus.Text = "Идёт замер скорости...";

        try
        {
            // 1. Пинг до цели
            TxtSpeedPhase.Text = "Шаг 1/3: замер пинга...";
            var pings = new List<double>();
            using (var p = new Ping())
            {
                for (int i = 0; i < 5; i++)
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
                    await Task.Delay(200, ct);
                }
            }
            double sPing = pings.Count > 0 ? pings.Average() : 0;
            TxtSpeedPing.Text = pings.Count > 0 ? $"{sPing:F1} мс" : "—";

            // 2. Входящая (12 потоков, 15 сек)
            TxtSpeedPhase.Text = "Шаг 2/3: замер входящей скорости (15 сек, 12 потоков)...";
            var downDuration = TimeSpan.FromSeconds(15);
            var downSw = Stopwatch.StartNew();
            long totalDown = 0;
            const int streamsCount = 12;

            var uiTimer = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && downSw.Elapsed < downDuration)
                {
                    double sec = Math.Max(0.3, downSw.Elapsed.TotalSeconds);
                    double mbps = (Interlocked.Read(ref totalDown) * 8.0) / (sec * 1_000_000.0);
                    double pct = 10 + Math.Min(1.0, sec / downDuration.TotalSeconds) * 50.0;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        TxtDownload.Text = $"{mbps:F1} Мбит/с";
                        SpeedProgress.Value = pct;
                    });
                    await Task.Delay(200, ct);
                }
            }, ct);

            var downTasks = Enumerable.Range(0, streamsCount).Select(async _ =>
            {
                byte[] buf = new byte[262144];
                while (downSw.Elapsed < downDuration && !ct.IsCancellationRequested)
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, downUrl);
                        req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                        if (!resp.IsSuccessStatusCode)
                        {
                            await Task.Delay(500, ct);
                            continue;
                        }
                        await using var stream = await resp.Content.ReadAsStreamAsync(ct);

                        int read;
                        while ((read = await stream.ReadAsync(buf, ct)) > 0 && downSw.Elapsed < downDuration)
                            Interlocked.Add(ref totalDown, read);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { await Task.Delay(300, ct); }
                }
            });

            await Task.WhenAll(downTasks);
            downSw.Stop();
            try { await uiTimer; } catch { }

            double finalDown = (totalDown * 8.0) / (Math.Max(0.3, downSw.Elapsed.TotalSeconds) * 1_000_000.0);
            TxtDownload.Text = $"{finalDown:F1} Мбит/с";

            // 3. Исходящая (если URL задан)
            if (string.IsNullOrWhiteSpace(upUrl))
            {
                TxtUpload.Text = "нет URL";
                SpeedProgress.Value = 100;
                TxtSpeedPhase.Text = "Замер завершён (Upload URL не задан)";
                AppendLog($"[SPEED] Ping={TxtSpeedPing.Text}, Down={finalDown:F1} Мбит/с, Up=не задан");
                return;
            }

            TxtSpeedPhase.Text = "Шаг 3/3: замер исходящей скорости (15 сек)...";
            var upDuration = TimeSpan.FromSeconds(15);
            var upSw = Stopwatch.StartNew();
            long totalUp = 0;
            int rateLimited = 0;

            var upUiTimer = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && upSw.Elapsed < upDuration)
                {
                    double sec = Math.Max(0.3, upSw.Elapsed.TotalSeconds);
                    double mbps = (Interlocked.Read(ref totalUp) * 8.0) / (sec * 1_000_000.0);
                    double pct = 60.0 + Math.Min(1.0, sec / upDuration.TotalSeconds) * 40.0;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        TxtUpload.Text = totalUp > 0 ? $"{mbps:F1} Мбит/с" : (rateLimited > 0 ? "лимит 429" : "— Мбит/с");
                        SpeedProgress.Value = pct;
                    });
                    await Task.Delay(200, ct);
                }
            }, ct);

            byte[] payload = new byte[512 * 1024];
            var upTasks = Enumerable.Range(0, 2).Select(async _ =>
            {
                int consecutiveLimits = 0;
                while (upSw.Elapsed < upDuration && !ct.IsCancellationRequested)
                {
                    try
                    {
                        using var content = new ByteArrayContent(payload);
                        using var resp = await _http.PostAsync(upUrl, content, ct);
                        int code = (int)resp.StatusCode;
                        if (code == 429 || code == 403 || code == 405)
                        {
                            Interlocked.Increment(ref rateLimited);
                            consecutiveLimits++;
                            if (consecutiveLimits >= 2) break;
                            await Task.Delay(1500, ct);
                            continue;
                        }
                        if (!resp.IsSuccessStatusCode)
                        {
                            Interlocked.Increment(ref rateLimited);
                            break;
                        }
                        consecutiveLimits = 0;
                        Interlocked.Add(ref totalUp, payload.Length);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        Interlocked.Increment(ref rateLimited);
                        break;
                    }
                }
            });

            await Task.WhenAll(upTasks);
            upSw.Stop();
            try { await upUiTimer; } catch { }

            double finalUp = (totalUp * 8.0) / (Math.Max(0.3, upSw.Elapsed.TotalSeconds) * 1_000_000.0);
            TxtUpload.Text = totalUp > 0 ? $"{finalUp:F1} Мбит/с" : "лимит 429";
            SpeedProgress.Value = 100;

            if (totalUp == 0 && rateLimited > 0)
            {
                TxtSpeedPhase.Text = "Завершено (Upload ограничен сервером)";
                AppendLog($"[SPEED] Ping={TxtSpeedPing.Text}, Down={finalDown:F1} Мбит/с, Up=лимит");
            }
            else
            {
                TxtSpeedPhase.Text = "Замер завершён";
                AppendLog($"[SPEED] Ping={TxtSpeedPing.Text}, Down={finalDown:F1} Мбит/с, Up={finalUp:F1} Мбит/с");
            }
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
