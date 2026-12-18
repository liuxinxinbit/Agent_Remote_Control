using System.Text;
using AgentAdapters.Models;
using Arc.Protocol;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PcClient.Core.Models;
using PcClient.Core.Networking;
using PcClient.Core.Runtime;

namespace PcClient.Desktop;

public partial class MainWindow : Window
{
    private static readonly IBrush BadgeGreen = new SolidColorBrush(Color.Parse("#2E2EA043"));
    private static readonly IBrush BadgeAmber = new SolidColorBrush(Color.Parse("#33CC8800"));
    private static readonly IBrush BadgeRed = new SolidColorBrush(Color.Parse("#33CC3333"));
    private static readonly IBrush BadgeNeutral = new SolidColorBrush(Color.Parse("#22888888"));
    private static readonly IBrush BadgeBlue = new SolidColorBrush(Color.Parse("#264488CC"));

    private readonly PcClientRuntime _runtime;
    private readonly DesktopLaunchOptions _launchOptions;
    private readonly Action? _requestExplicitExit;
    private readonly DispatcherTimer _clockTimer;

    private PcRuntimeSnapshot _latestSnapshot;
    private PcRuntimeSnapshot? _pendingSnapshot;
    private int _renderQueued;
    private List<AuthorizedWorkspace> _displayedWorkspaces = [];
    private List<ManagedSessionRecord> _displayedSessions = [];
    private string[] _conversationRows = [];
    private bool _renderingConversationList;
    private string? _openedConversation;
    private string? _olderConversationCursor;
    private CancellationTokenSource? _conversationLoad;
    private List<CommandLedgerEntry> _displayedPendingCommands = [];
    private bool _suppressPauseToggleEvent;
    private bool _isAdvancedView;
    private bool _forceShowPairingInputs;
    private bool _authorizingQuickWorkspace;
    private bool _renderingFullDeviceAccess;
    private bool _syncNowRunning;

    public MainWindow()
        : this(new PcClientRuntime(), new DesktopLaunchOptions(null, DisableBackgroundLoop: true))
    {
    }

    public MainWindow(PcClientRuntime runtime, DesktopLaunchOptions launchOptions, Action? requestExplicitExit = null)
    {
        InitializeComponent();

        _runtime = runtime;
        _launchOptions = launchOptions;
        _requestExplicitExit = requestExplicitExit;
        _latestSnapshot = _runtime.GetSnapshot();

        SeedEditableFields(_latestSnapshot);
        RenderSnapshot(_latestSnapshot);

        _runtime.StateChanged += OnRuntimeStateChanged;
        Closing += OnWindowClosing;

        _clockTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _clockTimer.Tick += (_, _) => UpdateSyncTimeDisplay(_latestSnapshot);
        _clockTimer.Start();

        Closed += (_, _) =>
        {
            _conversationLoad?.Cancel();
            _clockTimer.Stop();
            _runtime.StateChanged -= OnRuntimeStateChanged;
        };

        if (_launchOptions.DisableBackgroundLoop)
        {
            SetFeedback("已通过 --no-background 启动：后台轮询已关闭（可在「高级」中手动开启）。");
        }
        else
        {
            SetFeedback("启动完成，正在自动识别本地 Codex 与 Antigravity...");
        }
    }

    private void SeedEditableFields(PcRuntimeSnapshot snap)
    {
        ServerUrlTextBox.Text = snap.ServerBaseUrl ?? ServerApiClient.DefaultServerUrl;
        DisplayNameTextBox.Text = snap.DisplayName;
        CodexExeTextBox.Text = snap.CodexExecutablePath;
        AgyExeTextBox.Text = snap.AntigravityExecutablePath;
        PollIntervalTextBox.Text = snap.PollIntervalSeconds.ToString();
    }

    private void OnRuntimeStateChanged(PcRuntimeSnapshot snapshot)
    {
        Interlocked.Exchange(ref _pendingSnapshot, snapshot);
        if (Interlocked.Exchange(ref _renderQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _renderQueued, 0);
            if (Interlocked.Exchange(ref _pendingSnapshot, null) is { } latest) RenderSnapshot(latest);
        });
    }

    private void RenderSnapshot(PcRuntimeSnapshot snap)
    {
        _latestSnapshot = snap;

        // Top minimalist header
        HeaderTitleText.Text = snap.DisplayName;
        ToolTip.SetTip(HeaderTitleText, snap.DisplayName);
        ShortIdText.Text = $"ID: {snap.ShortDeviceId}";
        ConnectionStateText.Text = FormatConnectionState(snap.ConnectionState);
        ConnectionBadge.Background = GetConnectionBadgeBrush(snap.ConnectionState);
        ConnectionMessageText.Text = snap.ConnectionMessage;

        BackgroundModeFooterText.Text = snap.BackgroundLoopRunning ? "后台同步: 运行中" : "后台同步: 待机";
        ToggleBackgroundButton.Content = snap.BackgroundLoopRunning ? "停止后台同步" : "启动后台同步";

        _suppressPauseToggleEvent = true;
        PauseRemoteCommandsCheckBox.IsChecked = snap.RemoteCommandsPaused;
        _suppressPauseToggleEvent = false;

        UpdateSyncTimeDisplay(snap);

        // Pairing card state
        bool showPairingInputs = !snap.IsPaired || _forceShowPairingInputs;
        QuickOverviewCard.IsVisible = snap.IsPaired;
        QuickSyncButton.IsEnabled = snap.IsPaired && !_syncNowRunning;
        SyncNowButton.IsEnabled = snap.IsPaired && !_syncNowRunning;
        OverviewConversationCountText.Text = snap.VisibleConversations.Count.ToString();
        OverviewRunningCountText.Text = snap.VisibleConversations.Count(s => s.Status == SessionStatuses.Running).ToString();
        int authorized = snap.Workspaces.Count(w => w.AllowRemoteControl);
        OverviewAccessText.Text = snap.FullDeviceAccess ? "整机授权" : authorized > 0 ? $"{authorized} 个工作区" : "待授权";
        PairingAddressGrid.IsVisible = showPairingInputs;
        PairingInputPanel.IsVisible = showPairingInputs;
        ToggleRepairButton.IsVisible = snap.IsPaired;
        ToggleRepairButton.Content = _forceShowPairingInputs ? "收起配对" : "重新配对";
        PairedStatusSummaryText.IsVisible = snap.IsPaired && !showPairingInputs;

        if (snap.IsPaired)
        {
            string pairedTime = snap.PairedAtUtc.HasValue
                ? snap.PairedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "已配对";
            PairedStatusSummaryText.Text = $"已配对（{pairedTime}），凭据已本地安全保存，启动后自动同步。";
        }

        // Sync tool executable fields if auto-discovery adopted a discovered path while user isn't editing them
        if (!CodexExeTextBox.IsFocused && !string.IsNullOrWhiteSpace(snap.CodexExecutablePath))
        {
            CodexExeTextBox.Text = snap.CodexExecutablePath;
        }
        if (!AgyExeTextBox.IsFocused && !string.IsNullOrWhiteSpace(snap.AntigravityExecutablePath))
        {
            AgyExeTextBox.Text = snap.AntigravityExecutablePath;
        }
        if (!SpeechCliTextBox.IsFocused && !string.IsNullOrWhiteSpace(snap.SpeechCliCommand))
        {
            SpeechCliTextBox.Text = snap.SpeechCliCommand;
        }

        // Tool recognition cards
        RenderToolDiscovery(snap.ToolDiscovery, snap.Workspaces);

        // Pending confirmation banner (minimalist + advanced)
        int previousPending = PendingCommandsListBox.SelectedIndex;
        string? selectedCommand = previousPending >= 0 && previousPending < _displayedPendingCommands.Count
            ? _displayedPendingCommands[previousPending].CommandId
            : null;
        _displayedPendingCommands = snap.PendingConfirmationCommands.ToList();
        bool hasPending = _displayedPendingCommands.Count > 0;
        SimplePendingAlertBorder.IsVisible = hasPending;
        if (hasPending)
        {
            SimplePendingAlertText.Text = $"重启后检测到 {_displayedPendingCommands.Count} 条结果不明确的指令（已暂停自动重发，请手动确认）。";
        }

        PendingConfirmationBorder.IsVisible = hasPending;
        PendingCommandsListBox.ItemsSource = _displayedPendingCommands
            .Select(c => $"[{c.CommandId}] session={c.SessionId} | {c.UpdatedAtUtc.ToLocalTime():HH:mm:ss} | {c.ResultMessage}")
            .ToList();
        if (hasPending)
        {
            int selected = _displayedPendingCommands.FindIndex(c => c.CommandId == selectedCommand);
            PendingCommandsListBox.SelectedIndex = Math.Max(0, selected);
        }

        // Advanced: Identity & config
        FullDeviceIdText.Text = snap.DeviceId.ToString("D");
        CredentialModeText.Text = snap.CredentialStorageMode;
        StateDirText.Text = snap.StateDirectory;

        // Advanced: Workspaces list
        _renderingFullDeviceAccess = true;
        FullDeviceAccessCheckBox.IsChecked = snap.FullDeviceAccess;
        _renderingFullDeviceAccess = false;
        IReadOnlyList<string> desktopPaths = _runtime.GetDetectedCodexWorkspacePaths();
        RenderQuickWorkspaceAuthorization(desktopPaths);
        if (DetectedCodexWorkspacesCombo.ItemsSource is not IEnumerable<string> previousPaths ||
            !previousPaths.SequenceEqual(desktopPaths))
        {
            DetectedCodexWorkspacesCombo.ItemsSource = desktopPaths;
        }
        DetectedCodexWorkspacesCombo.IsVisible = desktopPaths.Count > 0;
        string? selectedWsId = GetSelectedWorkspace()?.WorkspaceId;
        _displayedWorkspaces = snap.Workspaces.ToList();
        WorkspacesListBox.ItemsSource = _displayedWorkspaces
            .Select(w =>
            {
                string kindTag = w.IsAutoManagedDefault ? "默认隔离" : "自定义";
                string controlTag = w.AllowRemoteControl ? "允许控制" : "只读";
                return $"[{w.WorkspaceId}] ({kindTag}) {w.DisplayName} | 工具={w.Provider} | {controlTag} | {w.AbsolutePath}";
            })
            .ToList();
        if (selectedWsId is not null)
        {
            int idx = _displayedWorkspaces.FindIndex(w => string.Equals(w.WorkspaceId, selectedWsId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                WorkspacesListBox.SelectedIndex = idx;
            }
        }

        RefreshConversationList();

        // Advanced: Recent commands ledger
        RecentCommandsListBox.ItemsSource = snap.RecentCommands
            .Select(c => $"[{c.UpdatedAtUtc.ToLocalTime():HH:mm:ss}] {c.CommandId} | {c.Action ?? "-"} | {c.State} | {c.ResultStatus ?? "-"} | {c.ResultMessage ?? ""}")
            .ToList();

        // Advanced: Logs
        LogsListBox.ItemsSource = snap.RecentLogs
            .Select(l => $"[{l.TimestampUtc.ToLocalTime():HH:mm:ss}] [{l.Level}] [{l.Category}] {l.Message}")
            .ToList();
    }

    private void RenderToolDiscovery(ToolDiscoverySnapshot discovery, IReadOnlyList<AuthorizedWorkspace> workspaces)
    {
        RediscoverToolsButton.IsEnabled = !discovery.IsDiscovering;
        RediscoverToolsButton.Content = discovery.IsDiscovering ? "识别中..." : "重新识别";

        RenderSingleToolCard(
            discovery.Codex,
            CodexDesktopBadgeText,
            CodexCliBadgeText,
            CodexStatusBadge,
            CodexStatusText,
            CodexSummaryText,
            CodexHintText);

        RenderSingleToolCard(
            discovery.Antigravity,
            AgyDesktopBadgeText,
            AgyCliBadgeText,
            AgyStatusBadge,
            AgyStatusText,
            AgySummaryText,
            AgyHintText);

        if (workspaces.Count == 0)
        {
            WorkspaceSummaryText.Text = discovery.IsDiscovering
                ? "工作区: 正在识别本地工具..."
                : "工作区: 暂无可用托管工作区（识别到可接入工具后将自动创建隔离目录，或在「高级」中自定义）。";
        }
        else
        {
            int defaultCount = workspaces.Count(w => w.IsAutoManagedDefault);
            int customCount = workspaces.Count - defaultCount;
            WorkspaceSummaryText.Text = customCount > 0
                ? $"工作区: 已授权 {workspaces.Count} 个目录（其中自定义 {customCount} 个，保留本地配置）。"
                : $"工作区: 已自动准备 {defaultCount} 个隔离默认工作区（按工具独立 ID）。";
        }

        ProbeOutputText.Text = FormatDetailedDiscoveryReport(discovery);
    }

    private static void RenderSingleToolCard(
        ToolDetectionResult tool,
        TextBlock desktopBadge,
        TextBlock cliBadge,
        Border statusBadge,
        TextBlock statusText,
        TextBlock summaryText,
        TextBlock hintText)
    {
        desktopBadge.Text = tool.DesktopBadgeText;
        cliBadge.Text = tool.CliBadgeText;
        statusText.Text = tool.StatusLabel;
        statusBadge.Background = GetToolStatusBadgeBrush(tool.Status);
        summaryText.Text = tool.Summary;

        if (!string.IsNullOrWhiteSpace(tool.RemediationHint))
        {
            hintText.Text = $"建议: {tool.RemediationHint}";
            hintText.IsVisible = true;
        }
        else
        {
            hintText.Text = string.Empty;
            hintText.IsVisible = false;
        }
    }

    private void UpdateSyncTimeDisplay(PcRuntimeSnapshot snap)
    {
        if (snap.LastSuccessfulSyncUtc is null)
        {
            LastSyncTimeText.Text = "最后同步: 从未";
            return;
        }

        DateTimeOffset local = snap.LastSuccessfulSyncUtc.Value.ToLocalTime();
        TimeSpan age = DateTimeOffset.UtcNow - snap.LastSuccessfulSyncUtc.Value;
        string ageText = age.TotalSeconds < 5
            ? "刚刚"
            : age.TotalSeconds < 60
                ? $"{(int)age.TotalSeconds}秒前"
                : $"{(int)age.TotalMinutes}分钟前";

        LastSyncTimeText.Text = $"最后同步: {local:HH:mm:ss} ({ageText})";
    }

    private void OnToggleAdvancedClick(object? sender, RoutedEventArgs e)
    {
        if (!_isAdvancedView)
        {
            ShowAdvancedTab(0);
            return;
        }

        _isAdvancedView = false;
        SimpleViewScroll.IsVisible = true;
        AdvancedTabs.IsVisible = false;
        ToggleAdvancedButton.Content = "高级";
    }

    private void OnOpenPendingCommandsClick(object? sender, RoutedEventArgs e) => ShowAdvancedTab(2);

    private void ShowAdvancedTab(int selectedIndex)
    {
        _isAdvancedView = true;
        SimpleViewScroll.IsVisible = false;
        AdvancedTabs.IsVisible = true;
        ToggleAdvancedButton.Content = "返回概览";
        AdvancedTabs.SelectedIndex = selectedIndex;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F || e.KeyModifiers != KeyModifiers.Control) return;

        OpenConversationSearch();
        e.Handled = true;
    }

    private void OnToggleRepairClick(object? sender, RoutedEventArgs e)
    {
        _forceShowPairingInputs = !_forceShowPairingInputs;
        RenderSnapshot(_latestSnapshot);
    }

    private async void OnCopyDeviceIdClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            TopLevel? topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.Clipboard is not null)
            {
                await topLevel.Clipboard.SetTextAsync(_runtime.DeviceId.ToString("D"));
                SetFeedback($"已复制 PC ID（短码 {_runtime.ShortDeviceId}）: {_runtime.DeviceId:D}");
            }
        }
        catch (Exception ex)
        {
            SetFeedback($"复制失败: {ex.Message}");
        }
    }

    private void OnPauseRemoteCommandsChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressPauseToggleEvent)
        {
            return;
        }

        bool paused = PauseRemoteCommandsCheckBox.IsChecked == true;
        _runtime.SetRemoteCommandsPaused(paused);
        SetFeedback(paused ? "已暂停远程指令执行。" : "已恢复远程指令执行。");
    }

    private async void OnRediscoverToolsClick(object? sender, RoutedEventArgs e)
    {
        RediscoverToolsButton.IsEnabled = false;
        SetFeedback("正在重新识别本地 Codex 与 Antigravity...");
        try
        {
            ToolDiscoverySnapshot result = await _runtime.DiscoverToolsAsync(createDefaultWorkspacesIfEmpty: true);
            SetFeedback(result.Summary);
        }
        catch (Exception ex)
        {
            SetFeedback($"自动识别失败: {ex.Message}");
        }
        finally
        {
            RediscoverToolsButton.IsEnabled = true;
        }
    }

    private async void OnToggleBackgroundClick(object? sender, RoutedEventArgs e)
    {
        ToggleBackgroundButton.IsEnabled = false;
        try
        {
            if (_runtime.IsBackgroundLoopRunning)
            {
                await _runtime.StopBackgroundLoopAsync();
                SetFeedback("后台同步轮询已停止。");
            }
            else
            {
                _runtime.StartBackgroundLoop();
                SetFeedback("后台同步轮询已启动。");
            }
        }
        catch (Exception ex)
        {
            SetFeedback($"切换后台同步失败: {ex.Message}");
        }
        finally
        {
            ToggleBackgroundButton.IsEnabled = true;
        }
    }

    private async void OnSyncNowClick(object? sender, RoutedEventArgs e)
    {
        if (_syncNowRunning) return;
        _syncNowRunning = true;
        SyncNowButton.IsEnabled = false;
        QuickSyncButton.IsEnabled = false;
        try
        {
            SetFeedback("正在同步对话和电脑状态…");
            bool synced = await _runtime.RefreshSnapshotNowAsync();
            SetFeedback(synced ? "已同步，可在手机查看。" : "同步未完成。请查看上方连接状态。");
        }
        catch (Exception ex)
        {
            SetFeedback($"同步失败: {ex.Message}");
        }
        finally
        {
            _syncNowRunning = false;
            SyncNowButton.IsEnabled = _latestSnapshot.IsPaired;
            QuickSyncButton.IsEnabled = _latestSnapshot.IsPaired;
        }
    }

    private async void OnCheckHealthClick(object? sender, RoutedEventArgs e)
    {
        string url = ServerUrlTextBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            SetFeedback("请输入 Server 地址。");
            return;
        }

        CheckHealthButton.IsEnabled = false;
        try
        {
            bool ok = await _runtime.CheckServerHealthAsync(url);
            SetFeedback(ok ? $"Server 健康检查通过: {url}/healthz" : "Server 返回非健康状态。");
        }
        catch (Exception ex)
        {
            SetFeedback($"健康检查失败: {ex.Message}");
        }
        finally
        {
            CheckHealthButton.IsEnabled = true;
        }
    }

    private async void OnPairClick(object? sender, RoutedEventArgs e)
    {
        string url = ServerUrlTextBox.Text?.Trim() ?? string.Empty;
        string invite = InviteCodeTextBox.Text?.Trim() ?? string.Empty;
        string displayName = DisplayNameTextBox.Text?.Trim() ?? string.Empty;

        PairButton.IsEnabled = false;
        try
        {
            SetFeedback("正在与 Server 配对...");
            PairingResult result = await _runtime.PairAsync(url, invite, displayName);
            if (result.Succeeded)
            {
                InviteCodeTextBox.Text = string.Empty;
                _forceShowPairingInputs = false;
                SetFeedback($"配对成功！PC 短码={_runtime.ShortDeviceId}，已自动启动后台同步。");
                if (!_launchOptions.DisableBackgroundLoop && !_runtime.IsBackgroundLoopRunning)
                {
                    _runtime.StartBackgroundLoop();
                }
                RenderSnapshot(_runtime.GetSnapshot());
            }
            else
            {
                SetFeedback($"配对失败: {result.Message}");
            }
        }
        finally
        {
            PairButton.IsEnabled = true;
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_launchOptions.DisableBackgroundLoop ||
            e.CloseReason != WindowCloseReason.WindowClosing)
        {
            return;
        }

        e.Cancel = true;

        if (OperatingSystem.IsWindows())
        {
            Hide();
            SetFeedback("窗口已隐藏到系统托盘，后台同步保持运行。");
        }
        else
        {
            WindowState = WindowState.Minimized;
            SetFeedback("窗口已最小化到任务栏，后台同步保持运行（可在「高级」中点击「退出程序」完全退出）。");
        }
    }

    private void OnQuitApplicationClick(object? sender, RoutedEventArgs e)
    {
        if (_requestExplicitExit is not null)
        {
            _requestExplicitExit();
            return;
        }

        Close();
    }

    private void OnUnpairClick(object? sender, RoutedEventArgs e)
    {
        _forceShowPairingInputs = false;
        _runtime.UnpairLocal();
        SetFeedback("已清除本地配对凭据（设备 ID 保留不变）。");
    }

    private async void OnSaveToolConfigClick(object? sender, RoutedEventArgs e)
    {
        SaveToolConfigButton.IsEnabled = false;
        try
        {
            int? pollSec = int.TryParse(PollIntervalTextBox.Text?.Trim(), out int parsed) ? parsed : null;
            _runtime.UpdateToolSettings(
                CodexExeTextBox.Text,
                AgyExeTextBox.Text,
                pollSec,
                DisplayNameTextBox.Text,
                SpeechCliTextBox.Text);
            SetFeedback("配置已保存，正在按新配置重新识别...");
            ToolDiscoverySnapshot discovery = await _runtime.DiscoverToolsAsync(createDefaultWorkspacesIfEmpty: true);
            SetFeedback(discovery.Summary);
        }
        catch (Exception ex)
        {
            SetFeedback($"保存或识别失败: {ex.Message}");
        }
        finally
        {
            SaveToolConfigButton.IsEnabled = true;
        }
    }

    private async void OnBrowseWorkspaceClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            TopLevel? topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.StorageProvider is null)
            {
                SetFeedback("当前平台不支持系统目录选择器，请手动输入绝对路径。");
                return;
            }

            IReadOnlyList<IStorageFolder> folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = "选择授权工作区目录",
                    AllowMultiple = false
                });

            IStorageFolder? picked = folders.FirstOrDefault();
            string? localPath = picked?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath))
            {
                WorkspacePathTextBox.Text = localPath;
                if (string.IsNullOrWhiteSpace(WorkspaceNameTextBox.Text))
                {
                    WorkspaceNameTextBox.Text = Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                }
            }
        }
        catch (Exception ex)
        {
            SetFeedback($"选择目录失败: {ex.Message}");
        }
    }

    private void RenderQuickWorkspaceAuthorization(IReadOnlyList<string> desktopPaths)
    {
        string[] projects = desktopPaths.Where(_runtime.IsQuickWorkspaceCandidate).ToArray();
        if (QuickWorkspaceCombo.ItemsSource is not IEnumerable<string> previous || !previous.SequenceEqual(projects))
        {
            string? selected = QuickWorkspaceCombo.SelectedItem as string;
            QuickWorkspaceCombo.ItemsSource = projects;
            QuickWorkspaceCombo.SelectedItem = projects.Contains(selected) ? selected : projects.FirstOrDefault();
        }

        RenderQuickWorkspaceAction();
    }

    private void OnQuickWorkspaceSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_latestSnapshot is not null)
        {
            RenderQuickWorkspaceAction();
        }
    }

    private void RenderQuickWorkspaceAction()
    {
        QuickWorkspaceSelectors.IsVisible = !_latestSnapshot.FullDeviceAccess;
        if (_latestSnapshot.FullDeviceAccess)
        {
            QuickWorkspaceStatusText.Text = "已自动授权本机可续发的会话。远程任务可使用当前电脑账号的文件权限。";
            return;
        }

        string? project = QuickWorkspaceCombo.SelectedItem as string;
        bool authorized = project is not null && PcClientRuntime.IsCodexWorkspaceAuthorized(_latestSnapshot.Workspaces, project);
        ToolTip.SetTip(QuickWorkspaceCombo, project);
        QuickWorkspaceCombo.IsEnabled = !_authorizingQuickWorkspace && project is not null;
        QuickAuthorizeWorkspaceButton.IsEnabled = !_authorizingQuickWorkspace && project is not null && !authorized;
        QuickAuthorizeWorkspaceButton.Content = _authorizingQuickWorkspace ? "正在同步…" : authorized ? "已授权" : "一键授权";
        QuickWorkspaceStatusText.Text = (project, authorized, _latestSnapshot.IsPaired) switch
        {
            (_, true, _) => "所选项目已在本机授权，可在高级设置中撤销。",
            (null, _, true) => "打开项目中的 Codex 会话，目录会自动出现。",
            (null, _, false) => "配对后会自动识别本机最近使用的 Codex 项目。",
            _ => "手机可在所选目录中发送指令，并继续使用该目录的 Codex 会话。"
        };
    }

    private async void OnFullDeviceAccessChanged(object? sender, RoutedEventArgs e)
    {
        if (_renderingFullDeviceAccess || _runtime is null)
        {
            return;
        }

        bool enabled = FullDeviceAccessCheckBox.IsChecked == true;
        FullDeviceAccessCheckBox.IsEnabled = false;
        try
        {
            bool synced = await _runtime.SetFullDeviceAccessAsync(enabled);
            string change = enabled ? "已开启整机授权" : "已恢复按工作区授权";
            SetFeedback(synced ? $"{change}，可在手机刷新电脑详情。" : $"{change}，将在后台同步到手机。");
        }
        catch (Exception ex)
        {
            SetFeedback($"更新授权失败。{ex.Message}");
        }
        finally
        {
            RenderSnapshot(_runtime.GetSnapshot());
            FullDeviceAccessCheckBox.IsEnabled = true;
        }
    }

    private async void OnQuickAuthorizeWorkspaceClick(object? sender, RoutedEventArgs e)
    {
        if (_authorizingQuickWorkspace || QuickWorkspaceCombo.SelectedItem is not string project)
        {
            return;
        }

        _authorizingQuickWorkspace = true;
        RenderQuickWorkspaceAction();
        try
        {
            bool synchronized = await _runtime.AuthorizeDetectedCodexWorkspaceAsync(project);
            SetFeedback(synchronized
                ? "所选项目已授权，手机端可刷新电脑详情。"
                : "所选项目已在本机授权，后台同步时会更新到手机端。");
        }
        catch (Exception ex)
        {
            SetFeedback($"工作区授权失败。{ex.Message}");
        }
        finally
        {
            _authorizingQuickWorkspace = false;
            RenderSnapshot(_runtime.GetSnapshot());
        }
    }

    private void OnDetectedCodexWorkspaceSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (DetectedCodexWorkspacesCombo.SelectedItem is string directory)
        {
            WorkspacePathTextBox.Text = directory;
            WorkspaceProviderCombo.SelectedIndex = 0;
        }
    }

    private void OnAddWorkspaceClick(object? sender, RoutedEventArgs e)
    {
        string path = WorkspacePathTextBox.Text?.Trim() ?? string.Empty;
        string name = WorkspaceNameTextBox.Text?.Trim() ?? string.Empty;
        string provider = WorkspaceProviderCombo.SelectedIndex == 1 ? ProviderNames.Antigravity : ProviderNames.Codex;
        bool allowControl = WorkspaceAllowControlCheckBox.IsChecked == true;

        try
        {
            AuthorizedWorkspace added = _runtime.AddWorkspace(path, name, provider, allowControl);
            WorkspacePathTextBox.Text = string.Empty;
            WorkspaceNameTextBox.Text = string.Empty;
            SetFeedback($"已添加工作区 '{added.DisplayName}' ({added.WorkspaceId}, {added.Provider})。");
        }
        catch (Exception ex)
        {
            SetFeedback($"添加工作区失败: {ex.Message}");
        }
    }

    private void OnToggleWorkspaceControlClick(object? sender, RoutedEventArgs e)
    {
        AuthorizedWorkspace? selected = GetSelectedWorkspace();
        if (selected is null)
        {
            SetFeedback("请先选择一个工作区。");
            return;
        }

        _runtime.SetWorkspaceRemoteControl(selected.WorkspaceId, !selected.AllowRemoteControl);
        SetFeedback($"工作区 '{selected.DisplayName}' 远程控制已更新为 {(!selected.AllowRemoteControl ? "允许" : "只读")}。");
    }

    private void OnRemoveWorkspaceClick(object? sender, RoutedEventArgs e)
    {
        AuthorizedWorkspace? selected = GetSelectedWorkspace();
        if (selected is null)
        {
            SetFeedback("请先选择一个工作区。");
            return;
        }

        _runtime.RemoveWorkspace(selected.WorkspaceId);
        SetFeedback($"已移除工作区 '{selected.DisplayName}'。");
    }

    private void OnSessionSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_renderingConversationList) UpdateSelectedConversation();
    }

    private void OnOpenConversationsClick(object? sender, RoutedEventArgs e) => OpenConversationSearch();

    private void OpenConversationSearch()
    {
        ShowAdvancedTab(2);
        ConversationSearchBox.Focus();
    }

    private void OnConversationSearchChanged(object? sender, RoutedEventArgs e)
    {
        if (_latestSnapshot is not null) RefreshConversationList();
    }

    private void RefreshConversationList()
    {
        string? selected = GetSelectedSession()?.SessionId;
        string query = ConversationSearchBox.Text?.Trim() ?? "";
        string? provider = ConversationProviderFilter.SelectedIndex switch
        {
            1 => ProviderNames.Codex,
            2 => ProviderNames.Antigravity,
            _ => null
        };
        List<ManagedSessionRecord> sessions = _latestSnapshot.VisibleConversations.Where(s =>
            (provider is null || s.Provider == provider) &&
            (s.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             s.Provider.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
        ConversationMatchCountText.Text = sessions.Count == 0 ? "没有符合条件的对话" : $"{sessions.Count} 条对话";
        string[] rows = sessions.Select(s =>
            $"{(string.IsNullOrWhiteSpace(s.Title) ? "未命名对话" : s.Title)}\n{ProviderName(s.Provider)} · {SessionStatus(s.Status)}").ToArray();
        bool changed = !_conversationRows.SequenceEqual(rows) ||
            !_displayedSessions.Select(s => s.SessionId).SequenceEqual(sessions.Select(s => s.SessionId));
        _displayedSessions = sessions;
        if (changed)
        {
            _conversationRows = rows;
            _renderingConversationList = true;
            SessionsListBox.ItemsSource = rows;
            SessionsListBox.SelectedIndex = sessions.FindIndex(s => s.SessionId == selected);
            _renderingConversationList = false;
        }
        UpdateSelectedConversation();
    }

    private void UpdateSelectedConversation()
    {
        ManagedSessionRecord? session = GetSelectedSession();
        ConversationTitleText.Text = session is null ? "选择一条对话" :
            string.IsNullOrWhiteSpace(session.Title) ? "未命名对话" : session.Title;
        ConversationMetaText.Text = session is null ? "" :
            $"{ProviderName(session.Provider)}  ·  {SessionStatus(session.Status)}  ·  {session.UpdatedAtUtc.ToLocalTime():MM-dd HH:mm}";
        InterruptSessionButton.IsEnabled = session?.Status == SessionStatuses.Running;
        if (_openedConversation == session?.SessionId) return;

        _openedConversation = session?.SessionId;
        _conversationLoad?.Cancel();
        ConversationMessagesPanel.Children.Clear();
        _olderConversationCursor = null;
        OlderHistoryButton.IsEnabled = false;
        LatestHistoryButton.IsEnabled = session is not null;
        if (session is null)
        {
            SessionDetailText.Text = "从左侧打开一条对话。";
            return;
        }
        _ = LoadConversationAsync(null);
    }

    private async void OnLatestHistoryClick(object? sender, RoutedEventArgs e) => await LoadConversationAsync(null);

    private async void OnOlderHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (_olderConversationCursor is { } cursor) await LoadConversationAsync(cursor);
    }

    private async Task LoadConversationAsync(string? cursor)
    {
        if (GetSelectedSession() is not { } session) return;
        _conversationLoad?.Cancel();
        using var load = new CancellationTokenSource();
        _conversationLoad = load;
        LatestHistoryButton.IsEnabled = false;
        OlderHistoryButton.IsEnabled = false;
        SessionDetailText.Text = "正在读取对话记录…";
        try
        {
            ConversationPage page = await _runtime.ReadLocalConversationAsync(session.SessionId, cursor, load.Token);
            if (load.IsCancellationRequested) return;
            ConversationMessagesPanel.Children.Clear();
            _olderConversationCursor = page.NextCursor;
            SessionDetailText.Text = page.Status != "ready" ? "暂时无法读取历史，可稍后刷新。" :
                page.Messages.Count == 0 ? "这一页没有可显示的消息。" : null;

            if (page.Status != "ready" && !string.IsNullOrWhiteSpace(session.LastText))
                AddConversationMessage(new("preview", "assistant", session.LastText));
            foreach (ConversationMessage message in page.Messages)
                AddConversationMessage(message);

            IReadOnlyList<string> files = _runtime.GetLocalConversationAttachments(session.SessionId, page);
            if (files.Count > 0)
            {
                var attachments = new WrapPanel();
                foreach (string file in files)
                {
                    var button = new Button { Content = Path.GetFileName(file), Margin = new Thickness(0, 0, 6, 5) };
                    button.Click += async (_, _) =>
                    {
                        if (!File.Exists(file) || !await Launcher.LaunchFileInfoAsync(new FileInfo(file)))
                            SetFeedback("无法打开此附件。");
                    };
                    attachments.Children.Add(button);
                }
                ConversationMessagesPanel.Children.Add(attachments);
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (_openedConversation != session.SessionId) return;
                if (cursor is null) ConversationScroll.ScrollToEnd();
                else ConversationScroll.ScrollToHome();
            }, DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!load.IsCancellationRequested) SessionDetailText.Text = $"读取历史失败（{ex.GetType().Name}）。";
        }
        finally
        {
            if (_conversationLoad == load)
            {
                _conversationLoad = null;
                LatestHistoryButton.IsEnabled = GetSelectedSession() is not null;
                OlderHistoryButton.IsEnabled = _olderConversationCursor is not null;
            }
        }
    }

    private void AddConversationMessage(ConversationMessage message)
    {
        bool isUser = message.Role == "user";
        var content = new StackPanel { Spacing = 5 };
        content.Children.Add(new TextBlock { Text = isUser ? "你" : "助手", FontWeight = FontWeight.SemiBold });
        content.Children.Add(new SelectableTextBlock { Text = message.Text, TextWrapping = TextWrapping.Wrap, LineHeight = 21 });
        ConversationMessagesPanel.Children.Add(new Border
        {
            Padding = new Thickness(12),
            Background = isUser ? BadgeBlue : BadgeNeutral,
            CornerRadius = new CornerRadius(8),
            Child = content
        });
    }

    private static string ProviderName(string provider) => provider == ProviderNames.Antigravity ? "Antigravity" : "Codex";

    private static string SessionStatus(string status) => status switch
    {
        SessionStatuses.Running => "运行中",
        SessionStatuses.Completed => "已完成",
        SessionStatuses.Failed => "执行失败",
        SessionStatuses.Waiting => "等待中",
        SessionStatuses.Idle => "空闲",
        _ => "状态待更新"
    };

    private async void OnInterruptSessionClick(object? sender, RoutedEventArgs e)
    {
        ManagedSessionRecord? session = GetSelectedSession();
        if (session is null)
        {
            SetFeedback("请先选择一个会话。");
            return;
        }

        try
        {
            bool sent = await _runtime.InterruptSessionAsync(session.SessionId);
            SetFeedback(sent ? $"已向会话 '{session.SessionId}' 发送中断信号。" : "该会话当前没有活跃的本地适配器进程。");
        }
        catch (Exception ex)
        {
            SetFeedback($"中断失败: {ex.Message}");
        }
    }

    private async void OnResolveCompletedClick(object? sender, RoutedEventArgs e) =>
        await ResolveSelectedPendingAsync(markCompleted: true);

    private async void OnResolveFailedClick(object? sender, RoutedEventArgs e) =>
        await ResolveSelectedPendingAsync(markCompleted: false);

    private async Task ResolveSelectedPendingAsync(bool markCompleted)
    {
        CommandLedgerEntry? cmd = GetSelectedPendingCommand();
        if (cmd is null)
        {
            SetFeedback("请先选择一条待确认指令。");
            return;
        }

        try
        {
            bool ok = await _runtime.ResolvePendingCommandAsync(cmd.CommandId, markCompleted);
            SetFeedback(ok
                ? $"已将待确认指令 '{cmd.CommandId}' 标记为 {(markCompleted ? "completed" : "failed")}。"
                : "未找到该待确认指令。");
        }
        catch (Exception ex)
        {
            SetFeedback($"确认指令状态失败: {ex.Message}");
        }
    }

    private async void OnProbeAdaptersClick(object? sender, RoutedEventArgs e)
    {
        ProbeAdaptersButton.IsEnabled = false;
        ProbeOutputText.Text = "正在重新执行本地 Codex 与 Antigravity 识别与协议探测...";
        try
        {
            ToolDiscoverySnapshot discovery = await _runtime.DiscoverToolsAsync(createDefaultWorkspacesIfEmpty: false);
            ProbeOutputText.Text = FormatDetailedDiscoveryReport(discovery);
            SetFeedback(discovery.Summary);
        }
        catch (Exception ex)
        {
            ProbeOutputText.Text = $"探测异常: {ex.Message}";
            SetFeedback($"探测失败: {ex.Message}");
        }
        finally
        {
            ProbeAdaptersButton.IsEnabled = true;
        }
    }

    private static string FormatDetailedDiscoveryReport(ToolDiscoverySnapshot discovery)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"探测时间: {discovery.ProbedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"探测目录: {discovery.ProbeWorkspacePath}");
        sb.AppendLine($"总结:     {discovery.Summary}");
        sb.AppendLine();

        foreach (ToolDetectionResult tool in discovery.AllTools)
        {
            sb.AppendLine($"=== {tool.DisplayName} ({tool.Provider}) ===");
            sb.AppendLine($"  综合状态: {tool.StatusLabel} ({tool.Status})");
            sb.AppendLine($"  原生桌面: {(tool.DesktopAppDetected ? $"已检测到 ({tool.DesktopAppSource}) -> {tool.DesktopAppPath}" : "未检测到")}");
            sb.AppendLine($"  CLI 状态: {tool.CliBadgeText}");
            if (!string.IsNullOrWhiteSpace(tool.CliExecutablePath))
            {
                sb.AppendLine($"  CLI 路径: {tool.CliExecutablePath} (来源: {tool.CliSource})");
            }
            if (tool.ProbedCliCandidates.Count > 0)
            {
                sb.AppendLine($"  探测候选: {string.Join(" ; ", tool.ProbedCliCandidates)}");
            }
            sb.AppendLine($"  说明:     {tool.Summary}");
            if (tool.ProtocolProbeResult?.Capabilities is { } caps)
            {
                sb.AppendLine($"  协议能力: protocol={caps.ProtocolVersion}, resume={caps.CanResumeSession}, interrupt={caps.CanInterruptTurn}");
            }
            if (!string.IsNullOrWhiteSpace(tool.RemediationHint))
            {
                sb.AppendLine($"  排障建议: {tool.RemediationHint}");
            }
            sb.AppendLine($"  原生会话: {tool.NativeSessionNote}");
            if (tool.ProtocolProbeResult?.Process.RecentStderrLines is { Count: > 0 } stderrLines)
            {
                sb.AppendLine($"  Stderr:   {string.Join(" | ", stderrLines.TakeLast(3))}");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string FormatConnectionState(PcConnectionState state) =>
        state switch
        {
            PcConnectionState.Unpaired => "未配对",
            PcConnectionState.Idle => "已停止",
            PcConnectionState.Connecting => "连接中",
            PcConnectionState.Connected => "已连接",
            PcConnectionState.Reconnecting => "离线重连中",
            PcConnectionState.Paused => "已暂停",
            PcConnectionState.Error => "认证异常",
            _ => state.ToString()
        };

    private static IBrush GetConnectionBadgeBrush(PcConnectionState state) =>
        state switch
        {
            PcConnectionState.Connected => BadgeGreen,
            PcConnectionState.Connecting => BadgeBlue,
            PcConnectionState.Reconnecting or PcConnectionState.Paused => BadgeAmber,
            PcConnectionState.Error => BadgeRed,
            _ => BadgeNeutral
        };

    private static IBrush GetToolStatusBadgeBrush(ToolIntegrationStatus status) =>
        status switch
        {
            ToolIntegrationStatus.Ready => BadgeGreen,
            ToolIntegrationStatus.DesktopOnlyCliNotReady or ToolIntegrationStatus.CliNotReady => BadgeAmber,
            ToolIntegrationStatus.Pending => BadgeBlue,
            _ => BadgeNeutral
        };

    private AuthorizedWorkspace? GetSelectedWorkspace()
    {
        int idx = WorkspacesListBox.SelectedIndex;
        return idx >= 0 && idx < _displayedWorkspaces.Count ? _displayedWorkspaces[idx] : null;
    }

    private ManagedSessionRecord? GetSelectedSession()
    {
        int idx = SessionsListBox.SelectedIndex;
        return idx >= 0 && idx < _displayedSessions.Count ? _displayedSessions[idx] : null;
    }

    private CommandLedgerEntry? GetSelectedPendingCommand()
    {
        int idx = PendingCommandsListBox.SelectedIndex;
        return idx >= 0 && idx < _displayedPendingCommands.Count ? _displayedPendingCommands[idx] : null;
    }

    private void SetFeedback(string message)
    {
        FeedbackText.Text = $"[{DateTime.Now:HH:mm:ss}] {message}";
    }
}
