using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using OpenSteamKitten.Services;
using Application = System.Windows.Application;
using MessageBox = OpenSteamKitten.YutuMessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace OpenSteamKitten
{
    public partial class App : Application
    {
        private static Mutex? _mutex;
        private const string MutexName = "YutuSteamTools_SingleInstance";
        private const string PipeName = "YutuSteamTools_SingleInstancePipe";
        private MainWindow? _mainWindow;
        private CancellationTokenSource? _ipcCts;
        private Task? _ipcTask;

        // Windows API 用于激活已存在的窗口
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern IntPtr FindWindow(string? lpClassName, string lpWindowName);

        private const int SW_RESTORE = 9;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // 尝试创建 Mutex
            _mutex = new Mutex(true, MutexName, out bool createdNew);

            if (!createdNew)
            {
                // 已有实例在运行，尝试激活现有窗口
                string[] args = e.Args != null && e.Args.Length > 0 ? e.Args : new[] { "--activate" };
                if (!SendArgsToExistingInstance(args))
                    ActivateExistingWindow();
                Shutdown();
                return;
            }

            // 保持 Mutex 直到应用退出
            GC.KeepAlive(_mutex);

            ProtocolService.EnsureRegistered();

            // 校验上次更新是否成功（壳更新重启后）
            bool applyUpdatedCoreToSteam = VerifyPendingUpdate();

            // 手动创建主窗口（App.xaml 已移除 StartupUri，按启动模式决定是否显示）
            bool steamWatch = e.Args != null &&
                e.Args.Contains("--steamwatch", StringComparer.OrdinalIgnoreCase);

            _mainWindow = new MainWindow();
            StartIpcServer();
            if (steamWatch)
            {
                // 开机自启（--steamwatch）：静默监听，不显示窗口，等 Steam 出现再弹出
                _mainWindow.StartSteamWatch(silent: true);
            }
            else
            {
                _mainWindow.Show();
                // 正常启动：若用户已开启「随 Steam 启动」，也监听（配合隐藏后随 Steam 弹出）
                if (SteamLaunchService.IsEnabled())
                {
                    _mainWindow.StartSteamWatch();
                }
            }

            _mainWindow.HandleProtocolArgs(e.Args ?? Array.Empty<string>());

            if (applyUpdatedCoreToSteam)
            {
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    if (_mainWindow != null)
                        await _mainWindow.ApplyUpdatedCoreToSteamAsync();
                }));
            }
        }

        // Local IPC server for forwarding protocol activation to the existing instance.
        private void StartIpcServer()
        {
            _ipcCts = new CancellationTokenSource();
            var token = _ipcCts.Token;

            _ipcTask = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        using var pipe = new NamedPipeServerStream(
                            PipeName,
                            PipeDirection.In,
                            1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous);

                        await pipe.WaitForConnectionAsync(token);
                        using var reader = new StreamReader(pipe, Encoding.UTF8);
                        string payload = await reader.ReadToEndAsync();
                        var args = JsonSerializer.Deserialize<string[]>(payload) ?? Array.Empty<string>();

                        Current.Dispatcher.Invoke(() => _mainWindow?.HandleProtocolArgs(args));
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                    }
                }
            }, token);
        }

        private static bool SendArgsToExistingInstance(string[] args)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                pipe.Connect(900);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                writer.Write(JsonSerializer.Serialize(args));
                return true;
            }
            catch
            {
                return false;
            }
        }

        // 重启后校验 pending marker：成功则静默删除，失败则提示手动下载
        private bool VerifyPendingUpdate()
        {
            try
            {
                var svc = new UpdateService();
                var marker = svc.ReadPendingMarker();
                if (marker == null) return false;

                var (targetShell, targetCore, kind, manifestJson, logPath) = marker.Value;
                string currentShell = svc.GetCurrentVersion();
                string currentCore = svc.GetCoreVersion();

                // 当前版本已达目标 → 成功；否则视为未完成
                bool includesShell = UpdateService.KindIncludesShell(kind);
                bool includesCore = UpdateService.KindIncludesCore(kind);
                if (!includesShell && !includesCore)
                {
                    includesShell = true;
                    includesCore = true;
                }

                bool shellOk = !includesShell || string.IsNullOrEmpty(targetShell) || !svc.IsNewerVersion(currentShell, targetShell);
                bool coreOk = !includesCore || string.IsNullOrEmpty(targetCore) || !svc.IsNewerVersion(currentCore, targetCore);
                bool filesOk = svc.LocalFilesMatchManifest(manifestJson, kind);

                svc.DeletePendingMarker(); // 无论成败都清掉，避免重复提示

                if (!(shellOk && coreOk && filesOk))
                {
                    string logHint = !string.IsNullOrWhiteSpace(logPath) && File.Exists(logPath)
                        ? $"\n\n更新日志：\n{logPath}"
                        : "";
                    MessageBox.Show(
                        "上次更新未完成，可能是替换文件失败。\n\n" +
                        "请手动前往下载最新版本：\n" +
                        "https://www.weyydsgame.com/yutu-steamtools/" +
                        logHint,
                        "更新未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return false;
                }

                return includesCore;
            }
            catch { }
            return false;
        }

        private void ActivateExistingWindow()
        {
            // 尝试找到已存在的窗口并激活
            IntPtr hWnd = FindWindow(null, "玉兔 SteamTools");
            if (hWnd != IntPtr.Zero)
            {
                ShowWindow(hWnd, SW_RESTORE);
                SetForegroundWindow(hWnd);
            }
            else
            {
                MessageBox.Show("玉兔 SteamTools 已在后台运行（随 Steam 启动模式）。\n请右键右下角托盘的玉兔图标，选择「显示悬浮窗」。",
                    "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _ipcCts?.Cancel();
            try { _ipcTask?.Wait(500); } catch { }
            _ipcCts?.Dispose();
            _mutex?.ReleaseMutex();
            _mutex?.Dispose();
            base.OnExit(e);
        }
    }
}
