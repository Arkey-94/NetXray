    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            MaxConnectionsPerServer = 16
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) NetXray/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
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
                    SpeedProgress.Value = (i + 1) * 3;
                    await Task.Delay(200, ct);
                }
            }
            double sPing = pings.Count > 0 ? pings.Average() : 0;
            TxtSpeedPing.Text = pings.Count > 0 ? $"{sPing:F1} мс" : "—";

            // 2. Входящая (6 параллельных потоков, ~8 секунд)
            TxtSpeedPhase.Text = "Шаг 2/3: замер входящей скорости (6 потоков)...";
            var downDuration = TimeSpan.FromSeconds(8);
            var downSw = Stopwatch.StartNew();
            long totalDown = 0;
            const int streamsCount = 6;

            var uiTimer = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && downSw.Elapsed < downDuration)
                {
                    double sec = Math.Max(0.2, downSw.Elapsed.TotalSeconds);
                    double mbps = (Interlocked.Read(ref totalDown) * 8.0) / (sec * 1_000_000.0);
                    double pct = 15 + Math.Min(1.0, sec / downDuration.TotalSeconds) * 42.5;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        TxtDownload.Text = $"{mbps:F1} Мбит/с";
                        SpeedProgress.Value = pct;
                    });
                    await Task.Delay(150, ct);
                }
            }, ct);

            var downTasks = Enumerable.Range(0, streamsCount).Select(async _ =>
            {
                byte[] buf = new byte[131072];
                while (downSw.Elapsed < downDuration && !ct.IsCancellationRequested)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, downUrl);
                    req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    resp.EnsureSuccessStatusCode();
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct);

                    int read;
                    while ((read = await stream.ReadAsync(buf, ct)) > 0 && downSw.Elapsed < downDuration)
                        Interlocked.Add(ref totalDown, read);
                }
            });

            await Task.WhenAll(downTasks);
            downSw.Stop();
            try { await uiTimer; } catch { }

            double finalDown = (totalDown * 8.0) / (Math.Max(0.2, downSw.Elapsed.TotalSeconds) * 1_000_000.0);
            TxtDownload.Text = $"{finalDown:F1} Мбит/с";

            // 3. Исходящая (4 параллельных потока, ~8 секунд, устойчиво к 429)
            TxtSpeedPhase.Text = "Шаг 3/3: замер исходящей скорости (Upload)...";
            var upDuration = TimeSpan.FromSeconds(8);
            var upSw = Stopwatch.StartNew();
            long totalUp = 0;
            int rateLimited = 0;

            var upUiTimer = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && upSw.Elapsed < upDuration)
                {
                    double sec = Math.Max(0.2, upSw.Elapsed.TotalSeconds);
                    double mbps = (Interlocked.Read(ref totalUp) * 8.0) / (sec * 1_000_000.0);
                    double pct = 57.5 + Math.Min(1.0, sec / upDuration.TotalSeconds) * 42.5;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        TxtUpload.Text = $"{mbps:F1} Мбит/с";
                        SpeedProgress.Value = pct;
                    });
                    await Task.Delay(150, ct);
                }
            }, ct);

            byte[] payload = new byte[1024 * 1024];
            var upTasks = Enumerable.Range(0, 4).Select(async _ =>
            {
                while (upSw.Elapsed < upDuration && !ct.IsCancellationRequested)
                {
                    using var content = new ByteArrayContent(payload);
                    using var resp = await _http.PostAsync(upUrl, content, ct);
                    if ((int)resp.StatusCode == 429 || (int)resp.StatusCode == 403)
                    {
                        Interlocked.Increment(ref rateLimited);
                        await Task.Delay(400, ct);
                        continue;
                    }
                    resp.EnsureSuccessStatusCode();
                    Interlocked.Add(ref totalUp, payload.Length);
                }
            });

            await Task.WhenAll(upTasks);
            upSw.Stop();
            try { await upUiTimer; } catch { }

            double finalUp = (totalUp * 8.0) / (Math.Max(0.2, upSw.Elapsed.TotalSeconds) * 1_000_000.0);
            TxtUpload.Text = totalUp > 0 ? $"{finalUp:F1} Мбит/с" : "лимит 429";
            SpeedProgress.Value = 100;

            if (totalUp == 0 && rateLimited > 0)
            {
                TxtSpeedPhase.Text = "Upload заблокирован лимитом сервера (429)";
                AppendLog($"[SPEED] Ping={TxtSpeedPing.Text}, Down={finalDown:F1} Мбит/с, Up=429 (смени URL Upload в настройках)");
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
