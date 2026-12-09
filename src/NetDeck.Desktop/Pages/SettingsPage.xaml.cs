using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetDeck.Application;
using NetDeck.Capture;
using NetDeck.Desktop.Services;
using NetDeck.Domain;

namespace NetDeck.Desktop.Pages;

public partial class SettingsPage : UserControl
{
    /// <summary>加载设置到控件期间置位，避免控件事件反向触发保存。</summary>
    private bool _loading = true;

    public SettingsPage()
    {
        InitializeComponent();
        FillChoices();
        LoadFromSettings();
        SyncThemeChoice();
        ThemeService.Changed += (_, _) => Dispatcher.BeginInvoke(SyncThemeChoice);
        _loading = false;

        Loaded += async (_, _) =>
        {
            var services = AppServices.Instance;
            ElevatedText.Text = NetworkInterfaceHelper.IsElevated()
                ? "当前以管理员身份运行，可直接抓包。"
                : "当前以标准用户身份运行。开始抓包时将请求管理员权限；若拒绝，则无法抓包，其他检测不受影响。";
            StorageText.Text =
                $"数据库：{services.DatabasePath}（{(services.PersistenceReady ? "可用" : "不可用")}）\n" +
                $"证据文件夹：{services.EvidenceRoot}（抓包文件，位于报告输出位置下）\n" +
                "设置、端口包、输入历史和诊断记录均保存在上述 SQLite 数据库中。" +
                (Directory.Exists(services.LegacyEvidenceRoot)
                    ? $"\n早期版本的报告与证据：{services.LegacyEvidenceRoot}"
                    : "");
            RefreshReportLocation();
            AboutVersionText.Text = $"v{NetDeckInfo.Version}";
            AboutPrivilegeText.Text = NetworkInterfaceHelper.IsElevated() ? "已使用管理员权限" : "标准用户权限";
            DeveloperRun.Text = NetDeckInfo.Developer;
            DeveloperLink.NavigateUri = new Uri(NetDeckInfo.DeveloperUrl);
            RepositoryRun.Text = NetDeckInfo.RepositoryUrl;
            RepositoryLink.NavigateUri = new Uri(NetDeckInfo.RepositoryUrl);
            LicenseText.Text = NetDeckInfo.License;
            AboutText.Text =
                $"数据库：{services.DatabasePath}\n" +
                $"报告位置：{ReportActions.ResolveLocation(create: false).Root}\n" +
                $"证据文件夹：{services.EvidenceRoot}\n" +
                $"数据库状态：{(services.PersistenceReady ? "正常" : $"不可用（{services.PersistenceError}）。设置和端口包仅在本次运行期间有效")}";
            await DetectPktmonAsync().ConfigureAwait(true);
            await DetectTsharkAsync().ConfigureAwait(true);
        };
    }

    /// <summary>手动检查更新：只读请求 GitHub 最新正式版，失败时给出可执行的提示。</summary>
    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        UpdateLinkBlock.Visibility = Visibility.Collapsed;
        UpdateActionPanel.Visibility = Visibility.Collapsed;
        UpdateStatusText.Text = "正在检查…";
        try
        {
            var result = await UpdateChecker.CheckAsync(NetDeckInfo.Version);
            if (result.IsNewer)
            {
                _latestUpdate = result;
                UpdateLink.NavigateUri = new Uri(result.ReleaseUrl);
                UpdateLinkBlock.Visibility = Visibility.Visible;
                if (result.Asset is not null && UpdateInstaller.CanSelfUpdate)
                {
                    UpdateStatusText.Text = $"发现新版本 v{result.LatestVersion}。";
                    UpdateActionPanel.Visibility = Visibility.Visible;
                    DownloadUpdateButton.Visibility = Visibility.Visible;
                    RestartUpdateButton.Visibility = Visibility.Collapsed;
                }
                else
                {
                    UpdateStatusText.Text = $"发现新版本 v{result.LatestVersion}。当前无法自动更新，请从发布页手动下载。";
                }
            }
            else
            {
                UpdateStatusText.Text = "当前已是最新版本。";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = UpdateChecker.DescribeFailure(ex);
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private UpdateCheckResult? _latestUpdate;
    private CancellationTokenSource? _downloadCts;

    /// <summary>下载并校验新版本，登记后在程序退出时完成更新。</summary>
    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_latestUpdate?.Asset is not { } asset) return;
        _downloadCts = new CancellationTokenSource();
        DownloadUpdateButton.Visibility = Visibility.Collapsed;
        CancelDownloadButton.Visibility = Visibility.Visible;
        CheckUpdateButton.IsEnabled = false;
        UpdateProgress.Value = 0;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateStatusText.Text = "正在下载…";
        var progress = new Progress<double>(p =>
        {
            UpdateProgress.Value = p;
            UpdateStatusText.Text = $"正在下载… {p:0}%";
        });
        try
        {
            var package = await UpdateDownloader.DownloadAsync(asset, progress, _downloadCts.Token);
            UpdateInstaller.Apply(package);
            UpdateStatusText.Text = "新版本已下载并通过校验。将在程序退出时完成更新，也可立即重启。";
            RestartUpdateButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText.Text = "已取消下载。";
            DownloadUpdateButton.Visibility = Visibility.Visible;
        }
        catch (UpdateVerificationException ex)
        {
            UpdateStatusText.Text = ex.Message + "可重试，或从发布页手动下载。";
            DownloadUpdateButton.Visibility = Visibility.Visible;
        }
        catch (TimeoutException)
        {
            UpdateStatusText.Text = "无法下载更新：连接长时间没有数据。请检查网络后重试。";
            DownloadUpdateButton.Visibility = Visibility.Visible;
        }
        catch (UnauthorizedAccessException)
        {
            UpdateStatusText.Text = "无法更新：程序所在文件夹没有写入权限。请从发布页手动下载。";
        }
        catch (IOException)
        {
            UpdateStatusText.Text = "无法保存更新包。请检查临时文件夹的磁盘空间与权限后重试。";
            DownloadUpdateButton.Visibility = Visibility.Visible;
        }
        catch (Exception)
        {
            UpdateStatusText.Text = "无法下载更新。请确认本机可以访问 github.com 后重试，或从发布页手动下载。";
            DownloadUpdateButton.Visibility = Visibility.Visible;
        }
        finally
        {
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            UpdateProgress.Visibility = Visibility.Collapsed;
            CheckUpdateButton.IsEnabled = true;
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    private void CancelDownload_Click(object sender, RoutedEventArgs e) => _downloadCts?.Cancel();

    private void RestartUpdate_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "将关闭 NetDeck 并启动新版本。正在进行的测试、抓包和监测会被中断。是否继续？",
            "NetDeck", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        UpdateInstaller.RequestRestart();
        if (System.Windows.Application.Current.MainWindow is MainWindow window)
        {
            window.RequestExit();
            // 关闭被拦下时窗口仍在：撤销待重启，更新包保留，下次退出时照常落地
            if (window.IsLoaded) UpdateInstaller.CancelRestart();
        }
        else
        {
            System.Windows.Application.Current.Shutdown();
        }
    }

    private void Link_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception)
        {
            MessageBox.Show("无法打开链接，请检查系统默认浏览器设置。", "NetDeck",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static void Fill(ComboBox combo, params string[] values)
    {
        foreach (var v in values) combo.Items.Add(v);
    }

    private void FillChoices()
    {
        Fill(DefaultTimeoutInput, "1", "2", "3", "5", "10", "30");
        Fill(DefaultConcurrencyInput, "1", "2", "4", "8", "16", "32");
        Fill(CaptureDurationInput, "10", "30", "60", "120", "300", "600", "1800", "3600");
        Fill(CaptureSnapInput, "0", "64", "128", "256", "512", "1514");
        Fill(RetentionInput, "7", "14", "30", "60", "90", "180", "365");
        Fill(AiTimeoutInput, "30", "60", "120", "180", "300");
        Fill(MonitorConsecutiveInput, "2", "3", "5", "8", "10");
        Fill(MonitorFactorInput, "1.5", "2", "3");
        Fill(MonitorDeltaInput, "10", "20", "50", "100");
    }

    private void LoadFromSettings()
    {
        var s = AppServices.Instance.Settings.Current;
        DefaultTimeoutInput.Text = s.DefaultTimeoutSeconds.ToString("0.###");
        DefaultConcurrencyInput.Text = s.BatchConcurrency.ToString();
        CaptureModeInput.SelectedIndex = s.CaptureMode == "live" ? 1 : 0;
        CaptureDurationInput.Text = s.CaptureDurationSeconds.ToString();
        CaptureSnapInput.Text = s.CaptureSnapBytes.ToString();
        RetentionInput.Text = s.RetentionDays.ToString();
        AutoSaveToggle.IsChecked = s.AutoExportReports;
        TrayToggle.IsChecked = s.KeepMonitoringInTray;
        AutoUpdateToggle.IsChecked = s.AutoCheckUpdates;
        DensityComfortable.IsChecked = s.Density != DensityService.Compact;
        DensityCompact.IsChecked = s.Density == DensityService.Compact;
        SelectMonitorRules(s.Monitor);

        AiEnabledToggle.IsChecked = s.Ai.Enabled;
        AiBaseUrlInput.Text = s.Ai.BaseUrl;
        AiModelInput.Text = s.Ai.Model;
        AiTimeoutInput.Text = s.Ai.TimeoutSeconds.ToString();
        AiEffortInput.SelectedIndex = EffortIndex(s.Ai.ReasoningEffort);
        AiConfirmToggle.IsChecked = s.Ai.ConfirmBeforeSend;
        AiMaskToggle.IsChecked = s.Ai.MaskAddresses;
        RefreshKeyStatus();
    }

    private void SelectMonitorRules(MonitorRules rules)
    {
        Select(MonitorConsecutiveInput, rules.ConsecutiveFailures.ToString());
        Select(MonitorFactorInput, rules.LatencyFactor.ToString("0.#"));
        Select(MonitorDeltaInput, rules.MinLatencyDeltaMs.ToString());
        MonitorRulesText.Text = "当前规则：" + rules.Description;
    }

    private static void Select(ComboBox combo, string value)
    {
        foreach (var item in combo.Items)
        {
            if (item is string text && text == value)
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private static int MonitorValue(ComboBox combo, int fallback) =>
        combo.SelectedItem is string text && int.TryParse(text, out var value) ? value : fallback;

    private static double MonitorFactor(ComboBox combo, double fallback) =>
        combo.SelectedItem is string text && double.TryParse(text, out var value) ? value : fallback;

    /// <summary>任一设置控件变化 → 读取全部控件值 → 校验修正后持久化。</summary>
    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;

        static bool Int(string text, out int value) => int.TryParse(text.Trim(), out value);
        var store = AppServices.Instance.Settings;
        var current = store.Current;

        _ = store.UpdateAsync(s => s with
        {
            DefaultTimeoutSeconds = double.TryParse(DefaultTimeoutInput.Text, out var t) ? t : s.DefaultTimeoutSeconds,
            BatchConcurrency = Int(DefaultConcurrencyInput.Text, out var c) ? c : s.BatchConcurrency,
            CaptureMode = CaptureModeInput.SelectedIndex == 1 ? "live" : "record",
            CaptureDurationSeconds = Int(CaptureDurationInput.Text, out var d) ? d : s.CaptureDurationSeconds,
            CaptureSnapBytes = Int(CaptureSnapInput.Text, out var sn) ? sn : s.CaptureSnapBytes,
            RetentionDays = Int(RetentionInput.Text, out var r) ? r : s.RetentionDays,
            AutoExportReports = AutoSaveToggle.IsChecked == true,
            KeepMonitoringInTray = TrayToggle.IsChecked == true,
            AutoCheckUpdates = AutoUpdateToggle.IsChecked == true,
            Density = DensityCompact.IsChecked == true ? DensityService.Compact : DensityService.Comfortable,
            Monitor = new MonitorRules
            {
                ConsecutiveFailures = MonitorValue(MonitorConsecutiveInput, s.Monitor.ConsecutiveFailures),
                LatencyFactor = MonitorFactor(MonitorFactorInput, s.Monitor.LatencyFactor),
                MinLatencyDeltaMs = MonitorValue(MonitorDeltaInput, s.Monitor.MinLatencyDeltaMs),
                BaselineWindow = s.Monitor.BaselineWindow,
                MinBaselineSamples = s.Monitor.MinBaselineSamples,
            },
            Ai = s.Ai with
            {
                Enabled = AiEnabledToggle.IsChecked == true,
                BaseUrl = string.IsNullOrWhiteSpace(AiBaseUrlInput.Text) ? s.Ai.BaseUrl : AiBaseUrlInput.Text.Trim(),
                Model = string.IsNullOrWhiteSpace(AiModelInput.Text) ? s.Ai.Model : AiModelInput.Text.Trim(),
                TimeoutSeconds = Int(AiTimeoutInput.Text, out var at) ? at : s.Ai.TimeoutSeconds,
                ReasoningEffort = EffortValue(AiEffortInput.SelectedIndex),
                ConfirmBeforeSend = AiConfirmToggle.IsChecked == true,
                MaskAddresses = AiMaskToggle.IsChecked == true,
            },
        });

        // 越界值被修正后回显（如并发 999 → 32），让界面与实际生效值一致
        var applied = store.Current;
        if (applied != current)
        {
            _loading = true;
            try
            {
                RefreshNumbers(applied);
                SelectMonitorRules(applied.Monitor);
            }
            finally { _loading = false; }
        }
        else MonitorRulesText.Text = "当前规则：" + applied.Monitor.Description;
    }

    private static int EffortIndex(string effort) => effort switch
    {
        "low" => 0,
        "high" => 1,
        "max" => 2,
        _ => 3,
    };

    private static string EffortValue(int index) => index switch
    {
        1 => "high",
        2 => "max",
        3 => "",
        _ => "low",
    };

    private void RefreshNumbers(AppSettings s)
    {
        DefaultTimeoutInput.Text = s.DefaultTimeoutSeconds.ToString("0.###");
        DefaultConcurrencyInput.Text = s.BatchConcurrency.ToString();
        CaptureDurationInput.Text = s.CaptureDurationSeconds.ToString();
        CaptureSnapInput.Text = s.CaptureSnapBytes.ToString();
        RetentionInput.Text = s.RetentionDays.ToString();
        AiTimeoutInput.Text = s.Ai.TimeoutSeconds.ToString();
    }

    // ---- 常规 ----

    private void ResetSource_Click(object sender, RoutedEventArgs e) => SourceSelection.RequestReset();

    private void Density_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        var density = (sender as RadioButton)?.Tag as string == DensityService.Compact
            ? DensityService.Compact
            : DensityService.Comfortable;
        _ = AppServices.Instance.Settings.UpdateAsync(s => s with { Density = density });
        DensityService.Apply(density);
    }

    // ---- 抓包引擎 ----

    private async Task DetectPktmonAsync()
    {
        PktmonText.Text = "正在检测…";
        var cap = await PktmonCaptureController.DetectCapabilityAsync(CancellationToken.None)
            .ConfigureAwait(true);
        var version = cap.Version is null ? "" : cap.Version.StartsWith('（') ? cap.Version : $"（{cap.Version}）";
        PktmonText.Text = cap.Available
            ? $"已检测到 Windows Pktmon{version}。"
            : $"无法使用 Pktmon：{cap.Error}。可在抓包页选择“netsh trace”引擎（如 Windows Server 2016），仍可进行网络测试和导入分析。";
    }

    private async Task DetectTsharkAsync()
    {
        TsharkText.Text = "正在检测 TShark…";
        var cap = await TsharkAdapter.DetectAsync(CancellationToken.None).ConfigureAwait(true);
        TsharkText.Text = cap.Available
            ? $"TShark {cap.Version}（{cap.Path}）。用于深入解析 PCAPNG 文件，非默认抓包引擎。"
            : (cap.Error ?? "未检测到 TShark（可选组件）") is var msg && msg.EndsWith('。') ? msg : $"{msg}。";
    }

    private async void Detect_Click(object sender, RoutedEventArgs e) =>
        await DetectPktmonAsync().ConfigureAwait(true);

    private async void DetectTshark_Click(object sender, RoutedEventArgs e) =>
        await DetectTsharkAsync().ConfigureAwait(true);

    // ---- 数据与隐私 ----

    /// <summary>显示当前生效的报告位置：程序所在文件夹或自定义文件夹，报告按日期归入其子目录。</summary>
    private void RefreshReportLocation()
    {
        var location = ReportActions.ResolveLocation(create: false);
        var custom = AppServices.Instance.Settings.Current.ReportOutputDirectory.Trim().Length > 0;

        _loading = true;
        try
        {
            (custom ? ReportModeCustom : ReportModeAppDir).IsChecked = true;
        }
        finally { _loading = false; }

        ChangeReportDirButton.IsEnabled = custom;
        ReportPathText.Text = $"位置根：{location.BaseRoot}（{(location.IsCustom ? "自定义文件夹" : "程序所在文件夹")}）\n" +
            $"今日报告目录：{location.Root}";
        ReportPathNotice.Text = location.Notice ?? "";
    }

    /// <summary>位置模式切换：回到程序所在文件夹时清除自定义路径；选择自定义时立即打开文件夹选择。</summary>
    private async void ReportMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        if (ReportModeAppDir.IsChecked == true)
        {
            await AppServices.Instance.Settings.UpdateAsync(s => s with { ReportOutputDirectory = "" })
                .ConfigureAwait(true);
            RefreshReportLocation();
        }
        else if (ReportModeCustom.IsChecked == true && AppServices.Instance.Settings.Current.ReportOutputDirectory.Trim().Length == 0)
        {
            ChooseReportFolder();
        }
    }

    private async void ChooseReportFolder()
    {
        var current = AppServices.Instance.Settings.Current.ReportOutputDirectory.Trim();
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择报告输出位置",
            InitialDirectory = current.Length > 0 && Directory.Exists(current)
                ? current
                : ReportActions.ResolveLocation(create: false).BaseRoot,
        };
        if (dialog.ShowDialog() != true)
        {
            // 取消选择时停在原来的模式，不留下“自定义”但无路径的状态
            RefreshReportLocation();
            return;
        }

        var chosen = dialog.FolderName;
        if (!ReportLocation.TryPrepare(chosen))
        {
            ReportPathNotice.Text = $"无法写入“{chosen}”，请选择其他文件夹。";
            RefreshReportLocation();
            return;
        }
        await AppServices.Instance.Settings.UpdateAsync(s => s with { ReportOutputDirectory = chosen })
            .ConfigureAwait(true);
        RefreshReportLocation();
    }

    private void ChangeReportDir_Click(object sender, RoutedEventArgs e) => ChooseReportFolder();

    private void OpenReportDir_Click(object sender, RoutedEventArgs e)
    {
        var error = ReportActions.OpenFolder(ReportActions.ResolveLocation().Root);
        if (error is not null) ReportPathNotice.Text = error;
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.GetDirectoryName(AppServices.Instance.DatabasePath)!,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            PurgeStatus.Text = $"无法打开数据文件夹：{ex.Message}";
        }
    }

    private async void Purge_Click(object sender, RoutedEventArgs e)
    {
        var services = AppServices.Instance;
        var days = services.Settings.Current.RetentionDays;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days);

        var confirm = MessageBox.Show(
            $"将删除 {days} 天前（{cutoff.LocalDateTime:yyyy-MM-dd} 之前）的诊断记录，以及报告输出位置中对应的报告文件夹和抓包证据。\n" +
            "此操作无法撤销，是否继续？",
            "NetDeck 清理确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;

        try
        {
            var runs = 0;
            if (services.PersistenceReady && services.Repository is { } repo)
                runs = await repo.PurgeOlderThanAsync(cutoff).ConfigureAwait(true);

            // 清理位置根下所有日期的报告目录（不是只看今天）
            var reportRoot = ReportActions.ResolveLocation(create: false).BaseRoot;
            var evidenceRoots = new[] { services.EvidenceRoot, services.LegacyEvidenceRoot }.Distinct().ToList();
            var (reports, evidence) = await Task.Run(() =>
                (RetentionCleaner.PurgeReports(reportRoot, cutoff.UtcDateTime),
                 evidenceRoots.Sum(root => RetentionCleaner.PurgeEvidence(root, cutoff.UtcDateTime))))
                .ConfigureAwait(true);

            PurgeStatus.Text = $"已清理 {runs} 条诊断记录、{reports} 个报告文件夹和 {evidence} 个证据文件夹。";
        }
        catch (Exception ex)
        {
            AppLog.Error("留存清理失败", ex);
            PurgeStatus.Text = $"无法清理：{ex.Message}";
        }
    }

    /// <summary>按勾选范围清空数据；先列出将清除的内容并二次确认。</summary>
    private async void ClearData_Click(object sender, RoutedEventArgs e)
    {
        var scope = new ClearScope(
            ClearHistoryToggle.IsChecked == true, ClearFilesToggle.IsChecked == true,
            ClearRecentToggle.IsChecked == true, ClearPacksToggle.IsChecked == true,
            ClearListsToggle.IsChecked == true, ClearSettingsToggle.IsChecked == true);
        if (scope.IsEmpty)
        {
            ClearDataStatus.Text = "请先选择要清除的内容。";
            return;
        }

        var items = new List<string>();
        if (scope.History) items.Add($"诊断历史记录（{await DataActions.CountHistoryAsync().ConfigureAwait(true)} 条）");
        if (scope.Files) items.Add("报告与抓包证据文件");
        if (scope.RecentInputs) items.Add("输入历史");
        if (scope.CustomPortPacks) items.Add("自定义端口包");
        if (scope.CustomTargetLists) items.Add("目标清单");
        if (scope.Settings) items.Add("应用设置与 AI 密钥（恢复为默认值）");

        var confirm = MessageBox.Show(
            "将清除以下数据，此操作无法撤销：\n\n" + string.Join("\n", items.Select(i => "· " + i)) + "\n\n是否继续？",
            "NetDeck 清空数据确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (confirm != MessageBoxResult.OK) return;

        ClearDataButton.IsEnabled = false;
        try
        {
            var outcome = await DataActions.ClearAsync(scope).ConfigureAwait(true);
            ClearDataStatus.Text = outcome.Message;

            if (scope.Settings)
            {
                // 设置已恢复默认：让本页控件、报告位置和密钥状态与之同步
                _loading = true;
                try { LoadFromSettings(); }
                finally { _loading = false; }
                ApiKeyBox.Clear();
                RefreshReportLocation();
            }
        }
        finally
        {
            ClearDataButton.IsEnabled = true;
        }
    }

    private void ClearRecent_Click(object sender, RoutedEventArgs e)
    {
        UiState.ClearRecent();
        ClearRecentStatus.Text = "已清除输入历史。";
    }

    // ---- AI ----

    private void RefreshKeyStatus()
    {
        var store = AppServices.Instance.Settings;
        ApiKeyStatus.Text = store.HasApiKey
            ? store.TryGetApiKey() is null
                ? "无法解密已保存的密钥（可能由其他 Windows 账户或计算机保存），请重新输入。"
                : $"已保存密钥：{store.MaskedApiKey()}"
            : "尚未保存 API Key。";
    }

    private async void SaveKey_Click(object sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Password.Trim();
        if (key.Length < 8)
        {
            ApiKeyStatus.Text = "API Key 长度不足，请检查后重新输入。";
            return;
        }
        await AppServices.Instance.Settings.SetApiKeyAsync(key).ConfigureAwait(true);
        ApiKeyBox.Clear();
        RefreshKeyStatus();
        AiTestResult.Text = "";
    }

    private async void ClearKey_Click(object sender, RoutedEventArgs e)
    {
        await AppServices.Instance.Settings.SetApiKeyAsync(null).ConfigureAwait(true);
        ApiKeyBox.Clear();
        RefreshKeyStatus();
    }

    /// <summary>读取官方模型列表填入下拉；成功后若当前模型不在列表中给出提示。</summary>
    private async void ListModels_Click(object sender, RoutedEventArgs e)
    {
        AiTestResult.Foreground = (System.Windows.Media.Brush)FindResource("PrimaryBrush");
        AiTestResult.Text = "正在获取模型列表…";
        var (models, error) = await AppServices.Instance.Ai.ListModelsAsync().ConfigureAwait(true);
        if (error is not null)
        {
            AiTestResult.Foreground = (System.Windows.Media.Brush)FindResource("StatusFail");
            AiTestResult.Text = error;
            return;
        }

        var current = AiModelInput.Text;
        _loading = true;
        try
        {
            AiModelInput.Items.Clear();
            foreach (var m in models) AiModelInput.Items.Add(m);
            AiModelInput.Text = current;
        }
        finally
        {
            _loading = false;
        }
        AiTestResult.Text = models.Contains(current)
            ? $"可用模型：{string.Join("、", models)}"
            : $"可用模型：{string.Join("、", models)}。当前模型“{current}”不在列表中，请重新选择。";
    }

    private async void TestAi_Click(object sender, RoutedEventArgs e)
    {
        AiTestResult.Foreground = (System.Windows.Media.Brush)FindResource("PrimaryBrush");
        AiTestResult.Text = "正在测试…";
        try
        {
            var result = await AppServices.Instance.Ai.TestConnectionAsync().ConfigureAwait(true);
            if (result.Success)
            {
                AiTestResult.Text = $"连接成功，模型：{AppServices.Instance.Settings.Current.Ai.Model}。";
            }
            else
            {
                AiTestResult.Foreground = (System.Windows.Media.Brush)FindResource("StatusFail");
                AiTestResult.Text = result.Error ?? "连接失败";
            }
        }
        catch (Exception ex)
        {
            AiTestResult.Foreground = (System.Windows.Media.Brush)FindResource("StatusFail");
            AiTestResult.Text = $"无法测试：{ex.Message}";
        }
    }

    // ---- 外观 ----

    private bool _syncingTheme;

    private void SyncThemeChoice()
    {
        _syncingTheme = true;
        var pref = ThemeService.Preference;
        ThemeLight.IsChecked = pref == ThemePreference.Light;
        ThemeDark.IsChecked = pref == ThemePreference.Dark;
        ThemeSystem.IsChecked = pref == ThemePreference.System;
        _syncingTheme = false;
    }

    private void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingTheme || _loading) return;
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<ThemePreference>(tag, out var pref))
            ThemeService.Set(pref);
    }
}
