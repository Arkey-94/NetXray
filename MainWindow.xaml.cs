using System.Diagnostics;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace NetXray;

public partial class MainWindow : FluentWindow
{
    private readonly List<double> _pingHistory = new();
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };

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

    private async void Ping_Click(object sender, RoutedEventArgs e)
    {
        string host = TxtHost.Text.Trim();
        int count = int.TryParse(TxtCount.Text, out int c) ? Math.Clamp(c, 1, 100) : 10;

        TxtStatus.Text = $"Пингуем {host}...";
        var rtts = new List<double>();
        int lost = 0;

        using var ping = new Ping();
        for (int i = 0; i < count; i++)
        {
            try
            {
                var reply = await ping.SendPingAsync(host, 1500);
                if (reply.Status == IPStatus.Success)
                {
                    rtts.Add(reply.RoundtripTime);
                    _pingHistory.Add(reply.RoundtripTime);
                }
                else lost++;
            }
            catch { lost++; }

            if (_pingHistory.Count > 60) _pingHistory.RemoveAt(0);
            RedrawPingGraph();
        }

        double lossPct = (double)lost / count * 100.0;
        double avg = rtts.Count > 0 ? rtts.Average() : 0;
        double jitter = rtts.Count > 1
            ? rtts.Zip(rtts.Skip(1), (a, b) => Math.Abs(a - b)).Average()
            : 0;

        TxtPing.Text = rtts.Count > 0 ? $"{avg:F1} / {jitter:F1} мс" : "таймаут";
        TxtLoss.Text = $"{lossPct:F1} %";
        AppendLog($"[PING] {host}: avg={avg:F1}ms, jitter={jitter:F1}ms, loss={lossPct:F1}%");
        TxtStatus.Text = "Готово";
    }

    private void RedrawPingGraph()
    {
        if (_pingHistory.Count < 2) return;
        double maxVal = Math.Max(10, _pingHistory.Max());
        var pts = new PointCollection();
        for (int i = 0; i < _pingHistory.Count; i++)
        {
            double x = i * (800.0 / Math.Max(1, _pingHistory.Count - 1));
            double y = 170 - (_pingHistory[i] / maxVal) * 150;
            pts.Add(new Point(x, Math.Clamp(y, 8, 172)));
        }
        PingLine.Points = pts;
    }

    private async void Speed_Click(object sender, RoutedEventArgs e)
    {
        string url = TxtSpeedUrl.Text.Trim();
        TxtStatus.Text = "Замеряем скорость...";
        try
        {
            var sw = Stopwatch.StartNew();
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync();

            byte[] buffer = new byte[65536];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
                total += read;

            sw.Stop();
            double mbps = (total * 8.0) / (sw.Elapsed.TotalSeconds * 1_000_000.0);
            TxtSpeed.Text = $"{mbps:F1} Мбит/с";
            AppendLog($"[SPEED] {mbps:F1} Mbps ({total / 1_048_576.0:F1} MB за {sw.Elapsed.TotalSeconds:F1}s)");
        }
        catch (Exception ex)
        {
            AppendLog($"[SPEED ERR] {ex.Message}");
        }
        TxtStatus.Text = "Готово";
    }

    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Цель: {TxtHost.Text}");
        sb.AppendLine($"Пинг/Jitter: {TxtPing.Text} | Потери: {TxtLoss.Text} | Скорость: {TxtSpeed.Text}");
        sb.AppendLine(TxtLog.Text);
        Clipboard.SetText(sb.ToString());
        TxtStatus.Text = "Отчёт скопирован в буфер";
    }

    private void AppendLog(string line)
    {
        TxtLog.Text = $"[{DateTime.Now:HH:mm:ss}] {line}\n" + TxtLog.Text;
    }
}
