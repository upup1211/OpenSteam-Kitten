using OpenSteamKitten.Services;
using OpenSteamKitten.Utils;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Application = System.Windows.Application;
using MessageBox = OpenSteamKitten.YutuMessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using Color = System.Windows.Media.Color;

namespace OpenSteamKitten
{
    public partial class MainWindow : Window
    {
        private readonly SteamPathService _steamPathService;
        private readonly InstallService _installService;
        private readonly LuaFileService _luaFileService;
        private readonly WebLuaImportService _webLuaImportService;
        private readonly ProcessService _processService;
        private readonly UpdateService _updateService;
        private readonly CleanupService _cleanupService;
        private readonly SteamManifestFetchService _manifestFetchService;
        private readonly CancellationTokenSource _updateCts = new CancellationTokenSource();
        private readonly SemaphoreSlim _manifestFetchGate = new(1, 1);
        private CancellationTokenSource? _manifestFetchCts;
        private CancellationTokenSource? _autoManifestCts;
        private bool _manifestFetchRunning;
        private bool _kernelRepairPromptShown;
        private DateTimeOffset _lastAutoManifestCheckUtc = DateTimeOffset.MinValue;
        // ManifestDeX is the normal online path. Archive downloads remain a
        // manual fallback and must not poll R2/GitHub in the background.
        private const bool ArchiveManifestBackgroundFetchEnabled = false;
        private const int AutoManifestCooldownSeconds = 30;
        private const string SettingsKeyPath = @"Software\YutuSteamTools";
        private const string AutoManifestEnabledValueName = "AutoManifestEnabled";
        private SimpleTrayIcon? _trayIcon;
        private SteamLaunchService? _steamWatch;
        private GameVisibilityService? _gameVisibility;
        private bool _steamWatchMode;
        private bool _autoHiddenForGame;

        public MainWindow()
        {
            InitializeComponent();

            // 初始化服务
            _steamPathService = new SteamPathService();
            _installService = new InstallService(_steamPathService);
            _luaFileService = new LuaFileService(_steamPathService);
            _webLuaImportService = new WebLuaImportService(_luaFileService);
            _processService = new ProcessService(_steamPathService);
            _updateService = new UpdateService(_installService);
            _cleanupService = new CleanupService(_steamPathService);
            _manifestFetchService = new SteamManifestFetchService(_steamPathService);
            _luaFileService.LuaFileAdded += LuaFileService_LuaFileAdded;

            // 初始化托盘图标
            _trayIcon = new SimpleTrayIcon(
                "玉兔 SteamTools - 双击打开 Steam",
                () => _processService.StartSteam(),
                () => Application.Current.Shutdown()
            );
            // 托盘菜单：随 Steam 启动（与浮窗菜单共用注册表为同一真相源）
            _trayIcon.AddCheckableItem(
                "随 Steam 启动",
                getCurrent: () => SteamLaunchService.IsEnabled(),
                onToggle: enabled => { if (enabled) SteamLaunchService.Enable(); else SteamLaunchService.Disable(); }
            );
            // 托盘菜单：前台进程加载 Steam Overlay 时隐藏悬浮窗
            _trayIcon.AddCheckableItem(
                "Steam 游戏时隐藏悬浮窗",
                getCurrent: () => GameVisibilityService.IsEnabled(),
                onToggle: ToggleHideInGame
            );
            // 托盘菜单：显示/隐藏悬浮窗（动态文案，置顶以便隐藏后快速恢复）
            _trayIcon.AddDynamicItem(
                getText: () => IsVisible ? "隐藏悬浮窗" : "显示悬浮窗",
                onClick: ToggleFloatingWindow
            );
            _trayIcon.AddDynamicItem(
                getText: () => "新手引导",
                onClick: () => Dispatcher.Invoke(() => ShowNewUserGuide(isFirstRun: false))
            );
            _trayIcon.AddDynamicItem(
                getText: () => "关闭 Steam",
                onClick: async () => await CloseSteamWithConfirmAsync()
            );
        }

        public void HandleProtocolArgs(string[]? args)
        {
            _ = HandleProtocolArgsAsync(args ?? Array.Empty<string>());
        }

        private async Task HandleProtocolArgsAsync(string[] args)
        {
            string? uriArg = args.FirstOrDefault(arg =>
                Uri.TryCreate(arg, UriKind.Absolute, out var candidate) &&
                ProtocolService.IsSupportedScheme(candidate.Scheme));

            if (string.IsNullOrWhiteSpace(uriArg))
            {
                if (args.Contains("--activate", StringComparer.OrdinalIgnoreCase))
                    ShowFloatingWindow();
                return;
            }

            if (!Uri.TryCreate(uriArg, UriKind.Absolute, out var uri) ||
                !ProtocolService.IsSupportedScheme(uri.Scheme))
            {
                ShowFloatingWindow();
                return;
            }

            string action = NormalizeProtocolAction(uri);
            switch (action)
            {
                case "show":
                case "open":
                    ShowFloatingWindow();
                    break;

                case "check-update":
                case "update":
                    ShowFloatingWindow();
                    await SilentUpdateCheckAsync(isManual: true);
                    break;

                case "open-lua-folder":
                case "lua":
                    ShowFloatingWindow();
                    _processService.OpenLuaDirectory();
                    break;

                case "open-steam":
                case "steam":
                    ShowFloatingWindow();
                    _processService.StartSteam();
                    break;

                case "import":
                case "import-lua":
                case "download-lua":
                    ShowFloatingWindow();
                    await HandleImportLuaProtocolAsync(uri);
                    break;

                default:
                    ShowFloatingWindow();
                    break;
            }
        }

        private static string NormalizeProtocolAction(Uri uri)
        {
            string host = uri.Host.Trim('/');
            string path = uri.AbsolutePath.Trim('/');
            string action = string.Join("/", new[] { host, path }.Where(part => !string.IsNullOrWhiteSpace(part)));
            return string.IsNullOrWhiteSpace(action) ? "show" : action.ToLowerInvariant();
        }

        private async Task HandleImportLuaProtocolAsync(Uri uri)
        {
            var query = ParseProtocolQuery(uri.Query);
            query.TryGetValue("url", out string? urlText);
            query.TryGetValue("appid", out string? appid);
            query.TryGetValue("name", out string? name);

            if (string.IsNullOrWhiteSpace(urlText) || !Uri.TryCreate(urlText, UriKind.Absolute, out var downloadUri))
            {
                YutuDialogWindow.ShowMessage(this,
                    "导入失败",
                    "导入链接无效，请回到 WEsteam 页面重新点击「导入玉兔」。",
                    "知道了",
                    YutuDialogKind.Warning);
                return;
            }

            string displayName = !string.IsNullOrWhiteSpace(name)
                ? name.Trim()
                : (!string.IsNullOrWhiteSpace(appid) ? "AppID " + appid.Trim() : "该游戏");

            System.Windows.Media.Brush originalFill = BackgroundEllipse.Fill;
            BackgroundEllipse.Fill = new SolidColorBrush(Color.FromRgb(0x0B, 0x2D, 0x22));
            try
            {
                await _webLuaImportService.ImportFromOfficialUrlAsync(downloadUri, appid, name);
                var restart = YutuDialogWindow.ShowConfirm(this,
                    "导入成功",
                    $"「{displayName}」Lua 清单已导入。\n\n一般无需重启 Steam；若游戏库暂未刷新，再重启 Steam 即可。\n\n要现在重启 Steam 吗？",
                    "重启 Steam",
                    "稍后重启",
                    YutuDialogKind.Success);

                if (restart)
                    await RestartSteamWithLatestKernelAsync();
            }
            catch (Exception ex)
            {
                YutuDialogWindow.ShowMessage(this,
                    "导入失败",
                    $"导入失败：{ex.Message}\n\n请回到 WEsteam 页面重新点击导入，或改用手动下载后拖入玉兔。",
                    "知道了",
                    YutuDialogKind.Error);
            }
            finally
            {
                BackgroundEllipse.Fill = originalFill;
            }
        }

        private static Dictionary<string, string> ParseProtocolQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string raw = (query ?? string.Empty).TrimStart('?');
            if (string.IsNullOrWhiteSpace(raw))
                return result;

            string[] parts = raw.Split('&', StringSplitOptions.RemoveEmptyEntries);
            int urlPartIndex = Array.FindIndex(parts, part =>
            {
                string key = GetQueryKey(part);
                return key.Equals("url", StringComparison.OrdinalIgnoreCase);
            });

            for (int i = 0; i < parts.Length; i++)
            {
                if (i == urlPartIndex)
                    continue;
                AddQueryPart(result, parts[i], plusAsSpace: true);
            }

            if (urlPartIndex >= 0)
            {
                string urlAndTail = string.Join("&", parts.Skip(urlPartIndex));
                string[] pair = urlAndTail.Split('=', 2);
                if (pair.Length > 1)
                    result["url"] = DecodeQueryValue(pair[1], plusAsSpace: false);
            }

            return result;
        }

        private static void AddQueryPart(Dictionary<string, string> result, string part, bool plusAsSpace)
        {
            string[] pair = part.Split('=', 2);
            string key = DecodeQueryValue(pair[0], plusAsSpace: true).Trim();
            if (string.IsNullOrWhiteSpace(key))
                return;

            string value = pair.Length > 1
                ? DecodeQueryValue(pair[1], plusAsSpace)
                : string.Empty;
            result[key] = value;
        }

        private static string GetQueryKey(string part)
        {
            string[] pair = part.Split('=', 2);
            return DecodeQueryValue(pair[0], plusAsSpace: true).Trim();
        }

        private static string DecodeQueryValue(string value, bool plusAsSpace)
        {
            string normalized = plusAsSpace ? value.Replace("+", " ") : value;
            return Uri.UnescapeDataString(normalized);
        }

        private void ShowFloatingWindow()
        {
            _autoHiddenForGame = false;
            Show();
            Activate();
            Topmost = true;
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            _updateCts.Cancel();
            _manifestFetchCts?.Cancel();
            _autoManifestCts?.Cancel();
            _luaFileService.LuaFileAdded -= LuaFileService_LuaFileAdded;
            _steamWatch?.Dispose();
            _gameVisibility?.Dispose();
            _trayIcon?.Dispose();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // 从 Alt+Tab 切换列表中隐藏：将窗口设为工具窗口
            HideFromAltTab();
            // 确保窗口在屏幕可见区域内
            EnsureWindowVisible();

            // 启动时静默检查更新（随 Steam 启动的静默模式不打扰；正常启动才检查）
            if (!_steamWatchMode)
            {
                if (OnboardingService.ShouldShowGuide())
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        ShowNewUserGuide(isFirstRun: true);
                        _ = RunStartupChecksAsync();
                    }));
                }
                else
                {
                    _ = RunStartupChecksAsync();
                }
            }

            if (GameVisibilityService.IsEnabled())
                StartGameVisibility();

            // 启动后后台检查一次，避免打开主界面时阻塞用户操作。
            if (ArchiveManifestBackgroundFetchEnabled && IsAutomaticManifestEnabled())
                ScheduleAutomaticManifestFetch(TimeSpan.FromSeconds(8), force: false);
        }

        private async Task RunStartupChecksAsync()
        {
            await SilentUpdateCheckAsync(isManual: false);

            if (Application.Current.Dispatcher.HasShutdownStarted ||
                Application.Current.Dispatcher.HasShutdownFinished)
                return;

            await PromptKernelRepairIfNeededAsync();
        }

        /// <summary>
        /// 启动后只提示一次内核状态。解压程序不会修改 Steam 目录，必须由用户确认后执行修复。
        /// </summary>
        private async Task PromptKernelRepairIfNeededAsync()
        {
            if (_kernelRepairPromptShown)
                return;

            _kernelRepairPromptShown = true;

            string status;
            try
            {
                status = await Task.Run(() => _installService.GetInstallStatus());
            }
            catch
            {
                return;
            }

            if (status.Equals("已安装", StringComparison.Ordinal))
                return;

            bool needsRepair = status.Equals("需修复", StringComparison.Ordinal);
            string title = needsRepair ? "内核 DLL 需要修复" : "内核 DLL 尚未安装";
            string message = needsRepair
                ? "检测到 Steam 目录中的内核 DLL 与玉兔当前版本不一致。\n\nSteam 如果显示“无互联网连接”或无法下载清单，通常就是内核没有正确应用。请完全退出 Steam 后点击“立即修复”，完成后重新启动 Steam。\n\n也可以点“稍后处理”，再右键玉兔悬浮窗手动点击“修复内核 DLL”。"
                : "还没有检测到玉兔内核 DLL 已应用到 Steam。\n\n请完全退出 Steam 后点击“立即修复”，完成后重新启动 Steam。解压安装包不会自动覆盖 Steam 文件。\n\n也可以点“稍后处理”，再右键玉兔悬浮窗手动点击“修复内核 DLL”。";

            bool repair = YutuDialogWindow.ShowConfirm(
                this,
                title,
                message,
                "立即修复",
                "稍后处理",
                YutuDialogKind.Warning);

            if (repair)
                await RepairKernelDllsAsync();
        }

        private void LuaFileService_LuaFileAdded(object? sender, EventArgs e)
        {
            if (!ArchiveManifestBackgroundFetchEnabled || !IsAutomaticManifestEnabled()) return;
            // 连续导入多个 Lua 时只在最后一次变更后执行一次检查。
            ScheduleAutomaticManifestFetch(TimeSpan.FromSeconds(2), force: true);
        }

        private static bool IsAutomaticManifestEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath);
                return Convert.ToInt32(key?.GetValue(AutoManifestEnabledValueName, 1)) != 0;
            }
            catch
            {
                return true;
            }
        }

        private static void SetAutomaticManifestEnabled(bool enabled)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(SettingsKeyPath, writable: true);
                key?.SetValue(AutoManifestEnabledValueName, enabled ? 1 : 0, RegistryValueKind.DWord);
            }
            catch { }
        }

        // 右键菜单：后台自动获取 Manifest（默认开启，可随时关闭）
        private void AutoManifest_Click(object sender, RoutedEventArgs e)
        {
            bool enabled = AutoManifestMenuItem.IsChecked;
            SetAutomaticManifestEnabled(enabled);
            if (enabled && ArchiveManifestBackgroundFetchEnabled)
                ScheduleAutomaticManifestFetch(TimeSpan.FromSeconds(2), force: true);
            else
                _autoManifestCts?.Cancel();
        }

        private void ScheduleAutomaticManifestFetch(TimeSpan delay, bool force)
        {
            _autoManifestCts?.Cancel();
            var cts = new CancellationTokenSource();
            _autoManifestCts = cts;
            _ = RunAutomaticManifestFetchAsync(delay, force, cts.Token);
        }

        private async Task RunAutomaticManifestFetchAsync(TimeSpan delay, bool force, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(delay, cancellationToken);
                if (!force && DateTimeOffset.UtcNow - _lastAutoManifestCheckUtc < TimeSpan.FromSeconds(AutoManifestCooldownSeconds))
                    return;
                await _manifestFetchGate.WaitAsync(cancellationToken);

                try
                {
                    _lastAutoManifestCheckUtc = DateTimeOffset.UtcNow;
                    var result = await _manifestFetchService.FetchAsync(null, cancellationToken, quickR2Only: true);
                    if (result.Downloaded > 0)
                    {
                        _ = Dispatcher.BeginInvoke(new Action(() => _trayIcon?.ShowNotification(
                            "Manifest 已自动更新",
                            $"已获取 {result.Downloaded} 个清单，Steam 可以直接继续下载。")));
                    }
                    else if (force && result.Errors.Count > 0)
                    {
                        _ = Dispatcher.BeginInvoke(new Action(() => _trayIcon?.ShowNotification(
                            "Manifest 自动获取失败",
                            "请打开“自动获取 Manifest”查看详细错误，或稍后重试。",
                            warning: true)));
                    }
                }
                finally
                {
                    _manifestFetchGate.Release();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch
            {
                // 后台检查不能影响主界面，详细信息由手动获取入口提供。
            }
            finally
            {
                // 保持后台轮询：R2 新上传清单后，玉兔无需重启或重新导入 Lua
                // 即可在下一轮检查中发现。新的事件触发会取消并重置这个计时器。
                if (!cancellationToken.IsCancellationRequested &&
                    ArchiveManifestBackgroundFetchEnabled && IsAutomaticManifestEnabled())
                    ScheduleAutomaticManifestFetch(TimeSpan.FromSeconds(AutoManifestCooldownSeconds), force: false);
            }
        }

        // Alt+Tab 相关的 Win32 扩展窗口样式
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_APPWINDOW = 0x00040000;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

        /// <summary>
        /// 把窗口标记为工具窗口，使其不出现在 Alt+Tab 切换列表中。
        /// </summary>
        private void HideFromAltTab()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            // 工具窗口不进 Alt+Tab；同时清掉 APPWINDOW 以免被强制显示
            exStyle = (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);
        }

        private void EnsureWindowVisible()
        {
            // 获取屏幕工作区
            var workArea = SystemParameters.WorkArea;

            // 默认位置：右下角
            double targetLeft = workArea.Right - Width - 20;
            double targetTop = workArea.Bottom - Height - 20;

            // 确保不超出屏幕边界
            if (targetLeft < 0) targetLeft = 20;
            if (targetTop < 0) targetTop = 20;
            if (targetLeft + Width > workArea.Right) targetLeft = workArea.Right - Width - 20;
            if (targetTop + Height > workArea.Bottom) targetTop = workArea.Bottom - Height - 20;

            // 设置窗口位置
            Left = targetLeft;
            Top = targetTop;

            // 激活窗口，确保可见
            Activate();
            Topmost = true;

            // 检查 Steam 路径
            var steamPath = _steamPathService.GetSteamPath();
            if (string.IsNullOrEmpty(steamPath))
            {
                MessageBox.Show(
                    "未检测到 Steam 安装路径！\n请确保 Steam 已正确安装。",
                    "警告",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        // 拖拽移动窗口
        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                try
                {
                    DragMove();
                }
                catch { }
            }
        }

        // 双击打开 Steam
        private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            _processService.StartSteam();
        }

        // 拖拽进入
        private void Window_DragEnter(object sender, System.Windows.DragEventArgs e)
        {
            if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            {
                e.Effects = System.Windows.DragDropEffects.Copy;
                // 视觉反馈：变色为浅灰
                BackgroundEllipse.Fill = new SolidColorBrush(Color.FromRgb(0x0B, 0x2D, 0x22));
            }
            else
            {
                e.Effects = System.Windows.DragDropEffects.None;
            }
        }

        private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
        {
            if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            {
                e.Effects = System.Windows.DragDropEffects.Copy;
            }
            else
            {
                e.Effects = System.Windows.DragDropEffects.None;
            }
            e.Handled = true;
        }

        // 拖拽释放
        private async void Window_Drop(object sender, System.Windows.DragEventArgs e)
        {
            // 恢复颜色
            BackgroundEllipse.Fill = new SolidColorBrush(Color.FromRgb(0x07, 0x11, 0x1E));

            if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
                return;

            string[] files = (string[])e.Data.GetData(System.Windows.DataFormats.FileDrop);
            bool isCtrlPressed = Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl);

            var supportedFiles = files.Where(f =>
                f.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase)).ToArray();

            if (supportedFiles.Length == 0)
            {
                MessageBox.Show(this, "请拖入 .lua 或 .manifest 文件！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (isCtrlPressed)
            {
                // Ctrl + 拖拽 = 删除
                int removedCount = 0;
                foreach (string file in supportedFiles)
                {
                    string fileName = Path.GetFileName(file);
                    if (_luaFileService.RemoveLuaFile(fileName))
                    {
                        removedCount++;
                    }
                }

                if (removedCount > 0)
                {
                    MessageBox.Show(
                        this,
                        $"已移除 {removedCount} 个文件！",
                        "删除成功",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
            else
            {
                // 普通拖拽 = 添加
                int addedCount = 0;
                int luaCount = 0;
                int manifestCount = 0;

                foreach (string file in supportedFiles)
                {
                    if (await _luaFileService.AddLuaFileAsync(file))
                    {
                        addedCount++;
                        if (file.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
                            luaCount++;
                        else if (file.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase))
                            manifestCount++;
                    }
                }

                if (addedCount > 0)
                {
                    string message = $"添加成功：\n";
                    if (luaCount > 0)
                        message += $"- {luaCount} 个 Lua 文件 → config/lua/\n";
                    if (manifestCount > 0)
                        message += $"- {manifestCount} 个 Manifest 文件 → depotcache/";

                    MessageBox.Show(
                        this,
                        message,
                        "添加成功",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
        }

        // 右键菜单：修复内核 DLL
        private async void InstallDlls_Click(object sender, RoutedEventArgs e)
        {
            await RepairKernelDllsAsync();
        }

        private async Task RepairKernelDllsAsync()
        {
            UpdateCheckResult? info = null;
            try
            {
                info = await _updateService.CheckForUpdatesAsync();
            }
            catch (Exception ex)
            {
                var fallback = MessageBox.Show(
                    $"无法检查官网内核版本：{ex.Message}\n\n是否使用本地内置内核 DLL 修复？",
                    "修复内核 DLL",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (fallback == MessageBoxResult.Yes)
                    await _installService.InstallDllsAsync(confirmOverwrite: false);
                return;
            }

            if (info.ErrorMessage != null)
            {
                var fallback = MessageBox.Show(
                    $"无法检查官网内核版本：{info.ErrorMessage}\n\n是否使用本地内置内核 DLL 修复？",
                    "修复内核 DLL",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (fallback == MessageBoxResult.Yes)
                    await _installService.InstallDllsAsync(confirmOverwrite: false);
                return;
            }

            if (info.CoreUpdateAvailable)
            {
                var choice = MessageBox.Show(
                    $"检测到官网有新版内核：{info.CurrentCore} → {info.LatestCore}\n\n建议下载并安装最新版，避免把本地旧 DLL 覆盖到 Steam。\n是否立即更新内核？",
                    "修复内核 DLL",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);
                if (choice == MessageBoxResult.Yes)
                    await ApplyUpdateWithProgressAsync(info, isManual: true);
                return;
            }

            await _installService.InstallDllsAsync(confirmOverwrite: false);
        }

        // 右键菜单：新手引导
        private void ShowGuide_Click(object sender, RoutedEventArgs e)
        {
            ShowNewUserGuide(isFirstRun: false);
        }

        private void ShowNewUserGuide(bool isFirstRun)
        {
            var guide = new GuideWindow(showRememberOption: isFirstRun)
            {
                Owner = this
            };

            guide.ShowDialog();

            if (isFirstRun && guide.DoNotShowAgain)
                OnboardingService.MarkGuideSeen();
        }

        // 右键菜单：一键清理全部
        private async void CleanAll_Click(object sender, RoutedEventArgs e)
            => await _cleanupService.CleanupAsync(CleanupScope.Dll | CleanupScope.Lua | CleanupScope.Manifest);

        // 右键菜单：分类清理（三类分别调用，各自走确认流程）
        private async void CleanDlls_Click(object sender, RoutedEventArgs e)
            => await _cleanupService.CleanupAsync(CleanupScope.Dll);

        private async void CleanLua_Click(object sender, RoutedEventArgs e)
            => await _cleanupService.CleanupAsync(CleanupScope.Lua);

        private async void CleanManifests_Click(object sender, RoutedEventArgs e)
            => await _cleanupService.CleanupAsync(CleanupScope.Manifest);

        // 右键菜单：清单管理
        private void ManageLuaEntries_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var window = new LuaEntryManagerWindow(_luaFileService, _processService)
                {
                    Owner = this
                };
                window.ShowDialog();
            }
            catch (Exception ex)
            {
                YutuDialogWindow.ShowMessage(this, "清单管理打开失败",
                    $"打开清单管理时发生错误：{ex.Message}\n\n玉兔主界面仍可继续使用，请重试或检查 Steam Lua 目录。",
                    "知道了", YutuDialogKind.Error);
            }
        }

        // 右键菜单：打开 Lua 目录
        private void OpenLuaFolder_Click(object sender, RoutedEventArgs e)
        {
            _processService.OpenLuaDirectory();
        }

        // 右键菜单：按 Lua 中的 depot 自动获取最新 Manifest
        private async void FetchManifests_Click(object sender, RoutedEventArgs e)
        {
            if (_manifestFetchRunning) return;
            if (!await _manifestFetchGate.WaitAsync(0))
            {
                MessageBox.Show(this, "后台正在检查 Manifest，请稍候再试。", "自动获取 Manifest",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _manifestFetchRunning = true;
            FetchManifestsMenuItem.IsEnabled = false;
            using var fetchCts = new CancellationTokenSource();
            _manifestFetchCts = fetchCts;
            ManifestFetchProgressWindow? progressWindow = null;
            try
            {
                progressWindow = new ManifestFetchProgressWindow { Owner = this };
                progressWindow.CancelRequested += (_, _) => fetchCts.Cancel();
                progressWindow.Show();
                var progress = new Progress<(int done, int total, string text)>(p => progressWindow.Report(p.done, p.total, p.text));
                var result = await _manifestFetchService.FetchAsync(progress, fetchCts.Token);

                string message;
                if (result.Success)
                {
                    message = $"已自动获取 {result.Downloaded} 个 Manifest 清单。";
                    if (result.Skipped > 0)
                        message += $"\n已是最新并跳过 {result.Skipped} 个。";
                    message += $"\n\n文件位置：{result.DepotCacheDirectory}";
                    if (result.MissingDepotIds.Count > 0)
                        message += $"\n\n未找到 {result.MissingDepotIds.Count} 个 depot，可能是仓库尚未收录或分支已更新。";
                    if (result.Warnings.Count > 0)
                        message += "\n\n提示：\n" + string.Join("\n", result.Warnings);
                }
                else
                {
                    message = result.Errors.FirstOrDefault() ?? "没有获取到 Manifest。";
                    message += "\n\n可能原因：Steam 数据接口、GitHub API/raw 被网络阻断或触发限流。请检查网络/VPN 或配置代理后重试，也可以将 .manifest 文件直接拖入玉兔悬浮窗。";
                }
                MessageBox.Show(this, message, "自动获取 Manifest", MessageBoxButton.OK,
                    result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (OperationCanceledException) when (fetchCts.IsCancellationRequested)
            {
                MessageBox.Show(this, "Manifest 获取已取消。", "自动获取 Manifest", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"自动获取失败：{ex.Message}\n\n也可以将 .manifest 文件直接拖入玉兔悬浮窗。",
                    "自动获取 Manifest", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                progressWindow?.Close();
                _manifestFetchCts = null;
                _manifestFetchRunning = false;
                FetchManifestsMenuItem.IsEnabled = true;
                _manifestFetchGate.Release();
            }
        }

        // 右键菜单：打开 Steam
        private void OpenSteam_Click(object sender, RoutedEventArgs e)
        {
            _processService.StartSteam();
        }

        // 右键菜单：关闭 Steam（不退出玉兔工具）
        private async void CloseSteam_Click(object sender, RoutedEventArgs e)
        {
            await CloseSteamWithConfirmAsync();
        }

        private async Task CloseSteamWithConfirmAsync()
        {
            var r = MessageBox.Show(this, "确认关闭 Steam？\n这将结束当前 Steam 相关进程，但不会退出玉兔工具。",
                "关闭 Steam", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;

            await _processService.CloseSteamAsync();
        }

        // 右键菜单：重启 Steam（关闭当前 Steam 并重新启动）
        private async void RestartSteam_Click(object sender, RoutedEventArgs e)
        {
            var r = MessageBox.Show(this, "确认重启 Steam？\n这将关闭当前 Steam 并重新启动。",
                "重启 Steam", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
            await _processService.RestartSteamAsync();
        }

        // 右键菜单：检查更新
        private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            await SilentUpdateCheckAsync(isManual: true);
        }

        // 启动静默检查 / 手动检查共用。isManual=true 时每个分支都弹 UI。
        private async Task SilentUpdateCheckAsync(bool isManual)
        {
            UpdateCheckResult info;
            try
            {
                info = await _updateService.CheckForUpdatesAsync();
            }
            catch (Exception ex)
            {
                if (isManual)
                    MessageBox.Show($"检查更新时出错：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // 检查本身失败（网络/解析）：静默路径不打扰
            if (info.ErrorMessage != null)
            {
                if (isManual)
                    MessageBox.Show($"检查更新失败：{info.ErrorMessage}", "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 已是最新：静默路径不打扰
            if (!info.AnyUpdateAvailable)
            {
                if (isManual)
                    MessageBox.Show($"已是最新版本\n\n玉兔 v{info.CurrentShell} / 内核 {info.CurrentCore}",
                        "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // 有更新：列出壳/内核各自 当前→最新
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("发现可用更新：\n");
            sb.AppendLine(info.ShellUpdateAvailable
                ? (info.ShellContentChanged
                    ? $"• 玉兔：v{info.CurrentShell}（同版本文件更新）"
                    : $"• 玉兔：v{info.CurrentShell} → v{info.LatestShell}")
                : $"• 玉兔：v{info.CurrentShell}（已是最新）");
            sb.AppendLine(info.CoreUpdateAvailable
                ? (info.CoreContentChanged
                    ? $"• 内核：{info.CurrentCore}（同版本文件更新）"
                    : $"• 内核：{info.CurrentCore} → {info.LatestCore}")
                : $"• 内核：{info.CurrentCore}（已是最新）");
            sb.AppendLine("\n是否立即更新？");

            var choice = MessageBox.Show(sb.ToString(), "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (choice != MessageBoxResult.Yes) return;

            await ApplyUpdateWithProgressAsync(info, isManual);
        }

        private async Task ApplyUpdateWithProgressAsync(UpdateCheckResult info, bool isManual)
        {
            UpdateProgressWindow? progressWindow = null;
            try
            {
                progressWindow = new UpdateProgressWindow
                {
                    Owner = this
                };
                progressWindow.Show();
                progressWindow.Activate();

                var progress = new Progress<double>(value => progressWindow.SetProgress(value));
                var apply = await _updateService.ApplyUpdateAsync(info, progress, _updateCts.Token);

                progressWindow.Close();
                progressWindow = null;
                await HandleApplyResultAsync(info, apply);
            }
            catch (Exception ex)
            {
                // 用户中途退出（取消）时不弹错误框
                if (isManual && !_updateCts.IsCancellationRequested)
                    MessageBox.Show($"更新失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                progressWindow?.Close();
            }
        }

        // 处理应用更新结果
        private async Task HandleApplyResultAsync(UpdateCheckResult info, UpdateApplyResult apply)
        {
            switch (apply.Outcome)
            {
                case UpdateApplyResult.OutcomeKind.SuccessRestartFree:
                    // 仅内核更新：已下载官网包并写入 Steam 根目录，同时刷新本地缓存
                    MessageBox.Show($"{apply.Message}", "更新成功", MessageBoxButton.OK, MessageBoxImage.Information);
                    break;

                case UpdateApplyResult.OutcomeKind.SuccessRestartNeeded:
                    // 壳更新会在退出后自解压覆盖。若同时含内核更新，重启后再把新 DLL 推到 Steam。
                    _trayIcon?.Dispose();
                    MessageBox.Show("更新已下载，程序即将重启以完成更新。", "重启更新",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = apply.Message, // update.bat 路径
                            WindowStyle = ProcessWindowStyle.Hidden,
                            CreateNoWindow = true,
                            UseShellExecute = false,
                            WorkingDirectory = Path.GetDirectoryName(apply.Message)
                        };
                        Process.Start(psi);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show($"无法启动更新脚本：{ex.Message}\n\n请手动前往下载：\n{info.ReleaseHtmlUrl}",
                            "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                        return;
                    }
                    Application.Current.Shutdown();
                    break;

                case UpdateApplyResult.OutcomeKind.FailedNeedsManual:
                    _updateService.DeletePendingMarker();
                    // 用户主动取消（退出）时不弹"更新失败"，避免打扰
                    if (!_updateCts.IsCancellationRequested)
                    {
                        MessageBox.Show($"更新失败：{apply.Message}\n\n请手动前往下载：\n{info.ReleaseHtmlUrl}",
                            "更新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                    break;
            }
        }

        public async Task ApplyUpdatedCoreToSteamAsync()
        {
            try { await _installService.InstallDllsAsync(confirmOverwrite: false); }
            catch (Exception ex)
            {
                MessageBox.Show($"内核已更新，但应用到 Steam 失败：{ex.Message}\n可稍后点击「修复内核 DLL」重试。",
                    "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async Task RestartSteamWithLatestKernelAsync()
        {
            SteamProcessHelper.TerminateSteamProcesses();
            await Task.Delay(1200);

            bool installed = await _installService.InstallDllsAsync(
                confirmOverwrite: false,
                showResult: false);
            if (!installed)
            {
                var retry = MessageBox.Show(this,
                    "Lua 已导入，但内核 DLL 没有成功应用到 Steam。\n\n如果直接启动 Steam，游戏仍可能显示「购买」。是否继续启动 Steam？",
                    "内核未应用",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (retry != MessageBoxResult.Yes)
                    return;
            }

            _processService.StartSteam();
        }

        // 右键菜单：关于
        private void About_Click(object sender, RoutedEventArgs e)
        {
            string steamPath = _steamPathService.GetSteamPath() ?? "未检测到";
            string installStatus = _installService.GetInstallStatus();
            string yutuVersion = _updateService.GetCurrentVersion();
            string coreVersion = _updateService.GetCoreVersion();

            MessageBox.Show(
                $"玉兔 SteamTools v{yutuVersion}\n\n" +
                $"一个玉兔主题的轻量级 Steam 工具助手。\n\n" +
                $"版本信息:\n" +
                $"• 玉兔版本: v{yutuVersion}\n" +
                $"• 内核版本: {coreVersion}\n\n" +
                $"Steam 路径: {steamPath}\n" +
                $"安装状态: {installStatus}\n\n" +
                $"使用说明:\n" +
                $"• 双击悬浮窗：启动 Steam\n" +
                $"• 拖入 .lua / .manifest 文件：添加到对应目录\n" +
                $"• Ctrl + 拖入：删除对应文件\n" +
                $"• 右键菜单：更多功能\n\n" +
                $"官方网站:\n" +
                $"https://www.weyydsgame.com",
                "关于玉兔 SteamTools",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        // 右键菜单：随 Steam 启动（勾选立即在当前实例开始监听，取消立即停止）
        private void SteamLaunch_Click(object sender, RoutedEventArgs e)
        {
            if (SteamLaunchMenuItem.IsChecked)
            {
                SteamLaunchService.Enable();
                StartSteamWatch();
            }
            else
            {
                SteamLaunchService.Disable();
                StopSteamWatch();
            }
        }

        // 右键菜单打开时：从注册表同步勾选状态（可能被托盘菜单或任务管理器改过）
        private void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            SteamLaunchMenuItem.IsChecked = SteamLaunchService.IsEnabled();
            HideInGameMenuItem.IsChecked = GameVisibilityService.IsEnabled();
        }

        // 右键菜单：前台进程加载 Steam Overlay 时隐藏悬浮窗
        private void HideInGame_Click(object sender, RoutedEventArgs e)
        {
            ToggleHideInGame(HideInGameMenuItem.IsChecked);
        }

        private void ToggleHideInGame(bool enabled)
        {
            GameVisibilityService.SetEnabled(enabled);
            if (enabled)
            {
                StartGameVisibility();
            }
            else
            {
                StopGameVisibility();
                RestoreIfAutoHiddenForGame();
            }
        }

        // 启动 Steam 监听（幂等：已在监听则跳过）。
        // silent=true 表示静默自启模式（不显示窗口、跳过启动更新检查）；false=正常显示后监听。
        public void StartSteamWatch(bool silent = false)
        {
            if (_steamWatch != null) return;
            _steamWatchMode = silent;
            _steamWatch = new SteamLaunchService(OnSteamStarted);
            _steamWatch.Start();
        }

        // 停止 Steam 监听
        private void StopSteamWatch()
        {
            _steamWatch?.Dispose();
            _steamWatch = null;
        }

        private void StartGameVisibility()
        {
            if (_gameVisibility != null) return;
            _gameVisibility = new GameVisibilityService(OnSteamOverlayStateChanged);
            _gameVisibility.Start();
        }

        private void StopGameVisibility()
        {
            _gameVisibility?.Dispose();
            _gameVisibility = null;
        }

        // 检测到 Steam 客户端启动 → 显示并激活浮窗
        private void OnSteamStarted()
        {
            if (!IsVisible)
            {
                Show();
                Activate();
                Topmost = true;
            }

            if (ArchiveManifestBackgroundFetchEnabled && IsAutomaticManifestEnabled())
                ScheduleAutomaticManifestFetch(TimeSpan.FromSeconds(3), force: false);
        }

        private void OnSteamOverlayStateChanged(bool isSteamOverlayActive)
        {
            if (isSteamOverlayActive)
            {
                if (IsVisible)
                {
                    _autoHiddenForGame = true;
                    Hide();
                }
                return;
            }

            RestoreIfAutoHiddenForGame();
        }

        private void RestoreIfAutoHiddenForGame()
        {
            if (!_autoHiddenForGame) return;

            _autoHiddenForGame = false;
            Show();
            Activate();
            Topmost = true;
        }

        // 右键菜单：隐藏悬浮窗（程序不退出，托盘常驻）
        private void HideFloatingWindow_Click(object sender, RoutedEventArgs e)
        {
            _autoHiddenForGame = false;
            Hide();
        }

        // 托盘菜单：切换悬浮窗显示/隐藏
        private void ToggleFloatingWindow()
        {
            if (IsVisible)
            {
                _autoHiddenForGame = false;
                Hide();
            }
            else
            {
                _autoHiddenForGame = false;
                Show();
                Activate();
                Topmost = true;
            }
        }

        // 右键菜单：退出
        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            _updateCts.Cancel();
            Application.Current.Shutdown();
        }
    }
}
