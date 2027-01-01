using System.Diagnostics;
using System.Net.Http;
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
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public MainWindow()
    {
        InitializeComponent();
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

        string host = TxtHost.Text.Trim();
        int count = int.TryParse(TxtCount.Text, out int c) ? Math.Clamp(c, 1, 1000) : 100;

        BtnPingStart.IsEnabled = false;
        BtnPingStop.IsEnabled = true;
        _pingHistory.Clear();
        PingLine.Points = new PointCollection();
        PingProgress.Maximum = count;
        PingProgress.Value = 0;
        TxtStatus.Text = $"Пингуем {host} ({count} пакетов)...";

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
                try
                {
                    var reply = await ping.SendPingAsync(host, 1500);
                    if (reply.Status == IPStatus.Success)
                    {
                        double rtt = Math.Max(0.1, reply.RoundtripTime);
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

                await Task.Delay(200, ct);
            }

            AppendLog($"[PING] {host}: отправлено={sent}, потери={lost} ({(double)lost / sent * 100:F1}%), ср={TxtPing.Text}, jitter={TxtJitter.Text}");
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
            double y = 152 - (_pingHistory[i] / maxVal) * 140;
            pts.Add(new Point(x, Math.Clamp(y, 6, 154)));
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
        string host = TxtHost.Text.Trim();

        BtnSpeedStart.IsEnabled = false;
        BtnSpeedStop.IsEnabled = true;
        SpeedProgress.Value = 0;
        TxtSpeedPing.Text = "— мс";
        TxtDownload.Text = "— Мбит/с";
        TxtUpload.Text = "— Мбит/с";
        TxtStatus.Text = "Идёт замер скорости...";

        try
        {
            // 1. Пинг до сервера
            TxtSpeedPhase.Text = "Шаг 1/3: замер пинга...";
            var pings = new List<double>();
            using (var p = new Ping())
            {
                for (int i = 0; i < 5; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var r = await p.SendPingAsync(host, 1000);
                        if (r.Status == IPStatus.Success) pings.Add(r.RoundtripTime);
                    }
                    catch { }
                    SpeedProgress.Value = (i + 1) * 3;
                    await Task.Delay(120, ct);
                }
            }
            double sPing = pings.Count > 0 ? pings.Average() : 0;
            TxtSpeedPing.Text = pings.Count > 0 ? $"{sPing:F1} мс" : "—";

            // 2. Входящая (честные ~8 секунд с живым обновлением)
            TxtSpeedPhase.Text = "Шаг 2/3: замер входящей скорости (Download)...";
            var downDuration = TimeSpan.FromSeconds(8);
            var downSw = Stopwatch.StartNew();
            long totalDown = 0;
            byte[] buf = new byte[65536];

            while (downSw.Elapsed < downDuration)
            {
                ct.ThrowIfCancellationRequested();
                using var resp = await _http.GetAsync(downUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);

                int read;
                while ((read = await stream.ReadAsync(buf, ct)) > 0 && downSw.Elapsed < downDuration)
                {
                    totalDown += read;
                    double sec = Math.Max(0.1, downSw.Elapsed.TotalSeconds);
                    double mbps = (totalDown * 8.0) / (sec * 1_000_000.0);
                    TxtDownload.Text = $"{mbps:F1} Мбит/с";
                    SpeedProgress.Value = 15 + (downSw.Elapsed.TotalSeconds / downDuration.TotalSeconds) * 42.5;
                }
            }
            downSw.Stop();
            double finalDown = (totalDown * 8.0) / (Math.Max(0.1, downSw.Elapsed.TotalSeconds) * 1_000_000.0);
            TxtDownload.Text = $"{finalDown:F1} Мбит/с";

            // 3. Исходящая (честные ~8 секунд с живым обновлением)
            TxtSpeedPhase.Text = "Шаг 3/3: замер исходящей скорости (Upload)...";
            var upDuration = TimeSpan.FromSeconds(8);
            var upSw = Stopwatch.StartNew();
            long totalUp = 0;
            byte[] payload = new byte[2 * 1024 * 1024]; // 2 МБ куски

            while (upSw.Elapsed < upDuration)
            {
                ct.ThrowIfCancellationRequested();
                using var content = new ByteArrayContent(payload);
                using var resp = await _http.PostAsync(upUrl, content, ct);
                totalUp += payload.Length;
                double sec = Math.Max(0.1, upSw.Elapsed.TotalSeconds);
                double mbps = (totalUp * 8.0) / (sec * 1_000_000.0);
                TxtUpload.Text = $"{mbps:F1} Мбит/с";
                SpeedProgress.Value = 57.5 + Math.Min(1.0, upSw.Elapsed.TotalSeconds / upDuration.TotalSeconds) * 42.5;
            }
            upSw.Stop();
            double finalUp = (totalUp * 8.0) / (Math.Max(0.1, upSw.Elapsed.TotalSeconds) * 1_000_000.0);
            TxtUpload.Text = $"{finalUp:F1} Мбит/с";
            SpeedProgress.Value = 100;
            TxtSpeedPhase.Text = "Замер завершён";

            AppendLog($"[SPEED] Ping={TxtSpeedPing.Text}, Down={finalDown:F1} Мбит/с, Up={finalUp:F1} Мбит/с");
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
