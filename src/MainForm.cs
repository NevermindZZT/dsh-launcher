using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DshLauncher;

/// <summary>
/// 主窗口：标准 Windows 原生标题栏，WebView2 负责 dsh 内容。
/// 标题栏主题跟随 dsh 页面主题；命令入口通过标题栏右键菜单提供，不额外占用 WebView 高度。
/// 全部控制入口在托盘菜单与可配置的窗口快捷键。
/// 关闭窗口默认隐藏到托盘（宿主保持运行）；托盘「退出」才停止服务。
/// </summary>
public sealed class MainForm : Form
{
    private readonly ShellWebView _web = new();
    private readonly NotifyIcon _tray;
    private readonly WindowsNotificationService _notifications;
    private readonly AppSettings _settings = AppSettings.Load();
    // 连接抽象：本地（HostSupervisor）或 SSH 远端（SshConnection），构造时按设置创建
    private readonly ConnectionManager _connections = new();
    private readonly ManagerAgent _managerAgent;
    private readonly ManagerFrontendClient _managerFrontend;
    private readonly DshInteractionCoordinator _interactions = new();
    private readonly BrowserDshInteractionReplyTracker _browserInteractionReplies = new();
    private readonly List<TrayMenuEntry> _trayMenuEntries = new();
    private ThemedTrayMenuWindow? _trayMenuWindow;
    private DshInteractionWebOverlayForm? _interactionOverlay;
    private ManagerInteractionEventClient? _managerInteractions;
    private IDshConnection _current = null!;

    private readonly List<ConnectionWindow> _remoteWindows = new();
    private readonly List<ManagerConnectionWindow> _managerWindows = new();
    private int _managerRequestId;
    // 登录请求是单飞操作；WebView 中的双击或重复事件不得创建多次登录/弹窗刷新。
    private int _managerLoginInProgress;
    private readonly List<LinkWindow> _linkWindows = new();
    private SettingsForm? _settingsWindow;
    private LauncherModalWindow? _launcherModal;
    private Form? _modalOwner;
    private IDshConnection? _modalAboutConnection;
    private IDshConnection? _modalPluginConnection;
    private string _currentLogSourceId = "local";
    private int _logRequestId;
    private readonly HashSet<IDshConnection> _logSubscribed = new();
    private NativeCaptionChrome? _captionChrome;
    private const string ShowEventName = "Local\\DshLauncher_ShowWindow";
    private EventWaitHandle? _showEvent;
    private Thread? _showWatcher;
    private string? _pendingUpdate;
    private int _aboutRequestId;
    private bool _quitting;
    private bool _loadingHiddenGuard;
    private bool _startupAuthNoticeShown;
    private readonly LauncherStartupOptions _options;
    private readonly LauncherApplicationContext? _appContext;
    private bool _localStarted;

    /// <summary>当前是否为 SSH 远程连接。</summary>
    /// <summary>当前活动连接（多连接下指向 Tab 当前项，现有代码继续用 _host 引用）。</summary>
    private IDshConnection _host => _current;

    private bool IsRemote => _current.IsRemote;

    // 启动加载覆盖层（dsh 启动/导航期间显示提示与动画）
    private readonly Panel _loadingOverlay = new() { Dock = DockStyle.Fill, BackColor = Color.FromArgb(18, 20, 24), Visible = true };
    private readonly LoadingSpinner _spinner = new();
    private readonly Label _loadingText = new()
    {
        AutoSize = false,
        TextAlign = ContentAlignment.MiddleCenter,
        Font = UiScale.CreateUiFont(10.5f),
        ForeColor = Color.FromArgb(0x9E, 0x9E, 0x9E),
    };

    public MainForm() : this(new LauncherStartupOptions(), null)
    {
    }

    public MainForm(LauncherStartupOptions options, LauncherApplicationContext? appContext)
    {
        _options = options;
        _appContext = appContext;
        Diag.Log("MainForm ctor start");
        _connections.BuildFrom(_settings);
        _managerFrontend = new ManagerFrontendClient(_settings);
        _managerAgent = new ManagerAgent(_settings, _connections, line =>
        {
            Diag.Log(line);
            _host.AppendLog(line);
        });
        _interactions.InteractionReady += interaction => SafeUi(() => ShowInteractionOverlay(interaction));
        _interactions.InteractionCancelled += interaction => SafeUi(() =>
        {
            if (_interactionOverlay is { IsDisposed: false } overlay && overlay.Matches(interaction))
            {
                _interactionOverlay = null;
                overlay.DismissCancelled();
            }
        });
        _interactions.RefreshConnections(_connections.Connections);
        SyncLogSubscriptions();
        _current = _connections.Local;
        Diag.Log($"connections: {_connections.Connections.Count} ({string.Join(", ", _connections.Connections.Select(c => c.DisplayName))})");
        Text = "DeepSeek Harness";
        FormBorderStyle = FormBorderStyle.Sizable;
        ControlBox = true;
        MinimizeBox = true;
        MaximizeBox = true;
        ResizeEnd += (_, _) => SaveWindowStateFor(this, ConnectionManager.IdOf(_current));
        // 在窗口句柄/主题初始化前就设置深色背景，避免冷启动首帧出现白条
        var initialPalette = ThemeHelper.GetPalette(true);
        BackColor = initialPalette.WindowBack;
        ForeColor = initialPalette.Text;
        _web.DefaultBackgroundColor = initialPalette.WindowBack;
        // 默认大小按屏幕工作区自适应（约 92%），不再固定偏小
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1600, 1000);
        var initDpi = UiScale.GetDpiForPoint(new Point(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2));
        _spinner.Size = UiScale.Size(44, 44, initDpi);
        var minW = Math.Min(wa.Width - UiScale.Px(32, initDpi), UiScale.Px(900, initDpi));
        var minH = Math.Min(wa.Height - UiScale.Px(32, initDpi), UiScale.Px(620, initDpi));
        MinimumSize = new Size(Math.Max(640, minW), Math.Max(480, minH));
        Width = Math.Clamp((int)(wa.Width * 0.90), MinimumSize.Width, wa.Width);
        Height = Math.Clamp((int)(wa.Height * 0.90), MinimumSize.Height, wa.Height);
        StartPosition = FormStartPosition.CenterScreen;
        RestoreWindowStateFor(this, ConnectionManager.IdOf(_current));
        Icon = LoadAppIcon();
        KeyPreview = true;

        var targetMode = _options.ModeOverride ?? _settings.StartupMode ?? AppSettings.StartupModeLocal;
        if (targetMode != AppSettings.StartupModeLocal)
        {
            ShowInTaskbar = false;
            WindowState = FormWindowState.Minimized;
            Opacity = 0;
        }

        // WebView2 独占窗口内容（无工具栏/状态栏）
        _web.Dock = DockStyle.Fill;
        Controls.Add(_web);

        // 启动加载覆盖层（覆盖在 WebView2 之上，启动/导航期间显示）
        _loadingOverlay.Controls.Add(_spinner);
        _loadingOverlay.Controls.Add(_loadingText);
        _loadingOverlay.Resize += (_, _) =>
        {
            var cx = _loadingOverlay.ClientSize.Width / 2;
            var cy = _loadingOverlay.ClientSize.Height / 2;
            _spinner.Location = new Point(cx - _spinner.Width / 2, cy - 70);
            _loadingText.Location = new Point(0, cy + 8);
            _loadingText.Width = _loadingOverlay.ClientSize.Width;
            _loadingText.Height = 36;
        };
        Controls.Add(_loadingOverlay);
        CreateHandle();
        _captionChrome = NativeCaptionChrome.Attach(this, Icon);
        _captionChrome.AddButton("设置", () => ShowSettingsForm(this));
        _captionChrome.AddButton("Manager", () => _ = ShowManagerAsync(owner: this));
        _captionChrome.AddMenuButton("工具",
            new CaptionMenuItem("日志", () => ShowLogForm(_connections.Local, this)),
            new CaptionMenuItem("插件管理", () => ShowPluginsForm(_connections.Local, this)),
            new CaptionMenuItem("SSH Remote", () => ShowConnectionPicker(this)),
            new CaptionMenuItem("重启 dsh", () => _ = RestartHostAsync()));
        _captionChrome.AddButton("关于", () => _ = ShowAboutAsync(connection: _connections.Local, owner: this));

        // 托盘：全部控制入口
        _tray = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "DeepSeek Harness",
            Visible = true, // 常驻托盘：启动即显示，关闭主窗口只是隐藏
        };
        ThemeHelper.PagePaletteChanged += OnPagePaletteChanged;
        _notifications = new WindowsNotificationService(_tray);
        BuildTrayMenuEntries();
        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right) ShowTrayMenu();
        };
        _tray.DoubleClick += (_, _) => ActivateTopmostWindow();

        // 本地连接事件（SSH 连接由各自的 ConnectionWindow 订阅处理）
        var local = _connections.Local;
        local.StateChanged += s => SafeUi(() =>
        {
            UpdateTrayStatus(s);
            if (s == HostState.Starting) ShowLoading("正在启动 dsh 服务…");
            else if (s == HostState.Running) ShowLoading("正在加载界面…");
        });
        local.Ready += url => SafeUi(() =>
        {
            Diag.Log("local ready: " + DshStartupUrl.Redact(url));
            _ = NavigateAsync(url);
        });
        local.UnexpectedExit += diag => SafeUi(() =>
        {
            if (!_quitting && Visible)
            {
                MessageBox.Show(this, diag + "\n\n可用托盘菜单「重启宿主」或使用重启快捷键重新启动。", "dsh 异常退出",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        });

        // 单实例协作：监听"显示主窗口"事件（第二实例启动时触发，激活本窗口）
        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _showWatcher = new Thread(() =>
            {
                while (!_quitting)
                {
                    try { _showEvent.WaitOne(); }
                    catch { break; }
                    if (!_quitting) ActivateTopmostWindow();
                }
            })
            { IsBackground = true };
            _showWatcher.Start();
        }
        catch
        {
            // 事件创建失败（权限等）不阻塞启动
        }

        BeginInvoke(new Action(async () => await InitializeStartupAsync()));

        FormClosed += (_, _) =>
        {
            ThemeHelper.PagePaletteChanged -= OnPagePaletteChanged;
            _trayMenuWindow?.Close();
            _trayMenuWindow = null;
            _notifications.Dispose();
            try { _managerInteractions?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            _managerFrontend.Dispose();
            try { _interactions.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            if (_host is IDisposable d) { try { d.Dispose(); } catch { } }
            try { _showEvent?.Dispose(); } catch { }
        };
        Diag.Log("MainForm ctor done");
    }

    // ── 主题适配 ──
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTheme();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        base.OnHandleDestroyed(e);
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General) SafeUi(ApplyTheme);
    }

    private void OnPagePaletteChanged(ThemeHelper.Palette palette)
    {
        if (IsDisposed) return;
        try
        {
            if (IsHandleCreated && InvokeRequired)
            {
                BeginInvoke(() => OnPagePaletteChanged(palette));
                return;
            }
            LauncherIconTheme.Apply(_tray, palette);
        }
        catch
        {
            // Theme updates can race with application shutdown.
        }
    }

    private void ApplyTheme()
    {
        // 在 dsh 页面主题尚未上报前保持深色回退；页面主题上报后不覆盖它。
        // 加载层配色跟随主题
        var p = ThemeHelper.GetPalette(true);
        _captionChrome?.ApplySystemFallbackPalette();
        _loadingOverlay.BackColor = p.WindowBack;
        _loadingText.ForeColor = p.MutedText;
        _spinner.SetAccent(p.Accent);
    }

    /// <summary>显示 SSH 连接窗口（已打开则激活，否则新建并连接）。</summary>
    private void ShowOrOpenRemoteWindow(IDshConnection conn)
    {
        var win = _remoteWindows.FirstOrDefault(w => ReferenceEquals(w.Connection, conn));
        if (win != null && !win.IsDisposed)
        {
            win.Show();
            win.WindowState = FormWindowState.Normal;
            win.Activate();
            return;
        }
        win = new ConnectionWindow(conn, this);
        _remoteWindows.Add(win);
        win.FormClosed += (_, _) =>
        {
            _remoteWindows.Remove(win);
            OnChildWindowClosed();
        };
        win.Show();
        win.Activate();
    }

    /// <summary>默认 Ctrl+Shift+7：弹出连接选择器，列出可连接的服务器，选择后连接/打开窗口。</summary>
    public void ShowConnectionPicker() => ShowConnectionPicker(null);

    public void ShowConnectionPicker(Form? owner)
    {
        // 打开前同步最新连接配置（设置中添加的服务器立即生效）。
        // 即使当前没有 SSH 连接也必须打开空列表弹窗，否则用户无法进入「新增 SSH」。
        _connections.SyncFrom(_settings);
        _interactions.RefreshConnections(_connections.Connections);
        SyncLogSubscriptions();
        ShowMainModal("ssh", SshModalPayload(), owner);
    }

    internal object SshModalPayload()
    {
        var live = _connections.Connections.OfType<SshConnection>().ToList();
        return new
        {
            page = "ssh",
            ssh = _settings.SshConnections.Select(cfg =>
            {
                var conn = live.FirstOrDefault(x => string.Equals(x.Config.Name, cfg.Name, StringComparison.Ordinal));
                var state = conn?.State switch
                {
                    HostState.Running => "running",
                    HostState.Starting => "starting",
                    HostState.Failed => "failed",
                    _ => "stopped",
                };
                return new
                {
                    cfg.Name,
                    cfg.Host,
                    cfg.Port,
                    cfg.User,
                    cfg.AuthMethod,
                    cfg.KeyPath,
                    cfg.LocalPort,
                    cfg.RemotePort,
                    cfg.AutoConnect,
                    state,
                };
            }).ToList(),
            defaultConnection = _settings.DefaultConnection ?? "",
            startupMode = _settings.StartupMode ?? AppSettings.StartupModeLocal
        };
    }

    internal void SetDefaultSshConnection(string name)
    {
        _settings.StartupMode = AppSettings.StartupModeSsh;
        _settings.DefaultConnection = name;
        _settings.Save();
    }

    internal void SetDefaultLocalConnection()
    {
        _settings.StartupMode = AppSettings.StartupModeLocal;
        _settings.DefaultConnection = "";
        _settings.Save();
    }

    /// <summary>连接本地（供选择器/托盘调用）。</summary>
    private async Task ConnectLocalAsync()
    {
        ShowLoading("正在启动本地 dsh…");
        try { await _current.StartAsync(); }
        catch (Exception ex) { HideLoading(); MessageBox.Show(this, GetHostFailureMessage(ex), "连接失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    /// <summary>显示启动加载层并设置提示文字。</summary>
    private void ShowLoading(string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => ShowLoading(text)); return; }
        Diag.Log("ShowLoading: " + text);
        _loadingText.Text = text;
        _loadingOverlay.Visible = true;
        _loadingOverlay.BringToFront();
        Diag.Log($"loading overlay visible={_loadingOverlay.Visible}, size={_loadingOverlay.Width}x{_loadingOverlay.Height}, spinner@{_spinner.Left},{_spinner.Top}");
    }

    /// <summary>隐藏启动加载层。</summary>
    private void HideLoading()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(HideLoading); return; }
        Diag.Log($"HideLoading: wasVisible={_loadingOverlay.Visible}");
        _loadingOverlay.Visible = false;
        // 保险：若 1.5s 后仍被重新显示（如导航竞态），再次隐藏（防止加载层残留导致白屏）
        if (!_loadingHiddenGuard)
        {
            _loadingHiddenGuard = true;
            var t = new System.Threading.Timer(_ =>
            {
                SafeUi(() =>
                {
                    _loadingHiddenGuard = false;
                    if (_loadingOverlay.Visible && !_quitting)
                    {
                        Diag.Log("HideLoading: overlay re-shown, force hide");
                        _loadingOverlay.Visible = false;
                    }
                });
            }, null, TimeSpan.FromMilliseconds(1500), System.Threading.Timeout.InfiniteTimeSpan);
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Diag.Log("MainForm OnShown");
        ThemeHelper.ApplyWindowTheme(Handle, true);
    }

    private void ActivateTopmostWindow()
    {
        SafeUi(() =>
        {
            var remote = _remoteWindows.LastOrDefault(w => w.Visible && !w.IsDisposed);
            if (remote != null)
            {
                remote.WindowState = FormWindowState.Normal;
                remote.Activate();
                return;
            }
            if (Visible && WindowState != FormWindowState.Minimized && ShowInTaskbar && Opacity > 0.01)
            {
                WindowState = FormWindowState.Normal;
                Activate();
                return;
            }
            ShowMainWindow();
        });
    }

    private void ShowMainWindowOnly()
    {
        ShowInTaskbar = true;
        Opacity = 1;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    public void ShowMainWindow()
    {
        SafeUi(async () =>
        {
            await EnsureStartLocalAsync();
        });
    }

    public async Task<bool> EnsureStartLocalAsync()
    {
        if (_localStarted && _connections.Local.State == HostState.Running)
        {
            ShowMainWindowOnly();
            return true;
        }

        if (!DshUpdater.IsInstalled())
        {
            var hasSsh = _settings.SshConnections.Count > 0;
            var msg = "未检测到本地 dsh（DeepSeek Harness）。\n\n" +
                      "启动器需要 dsh 提供本地服务。是否现在自动安装？\n" +
                      "（等价于执行：npm install -g @deepseek-ai/dsh）\n\n" +
                      (hasSsh
                          ? "• 点击【是】：自动安装本地 dsh\n• 点击【否】：切换至 SSH 远程连接\n• 点击【取消】：暂不启动本地服务"
                          : "• 点击【是】：自动安装本地 dsh\n• 点击【否】：打开连接配置以添加 SSH 远程连接\n• 点击【取消】：暂不启动本地服务");

            var res = MessageBox.Show(this, msg, "未检测到本地 dsh",
                MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);

            if (res == DialogResult.Yes)
            {
                await InstallDshAndContinueAsync();
                if (_quitting || !DshUpdater.IsInstalled()) return false;
            }
            else if (res == DialogResult.No)
            {
                ShowConnectionPicker();
                return false;
            }
            else
            {
                return false;
            }
        }

        ShowMainWindowOnly();
        ShowLoading("正在启动本地 DeepSeek Harness…");
        try
        {
            await EnsureWebView2Async();
            _current = _connections.Local;
            if (!_localStarted)
            {
                _localStarted = true;
                await _current.StartAsync();
                _ = CheckForUpdateAsync();
            }
            return true;
        }
        catch (Exception ex)
        {
            HideLoading();
            MessageBox.Show(this, GetHostFailureMessage(ex), "启动本地服务失败",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    private async Task InitializeStartupAsync()
    {
        Diag.Log("InitializeStartupAsync begin, runtime=" + (WebView2Runtime.InstalledVersion() ?? "null"));
        if (!WebView2Runtime.EnsureInstalled(this))
        {
            OnQuit();
            return;
        }

        _ = _managerAgent.StartAsync();

        var targetMode = _options.ModeOverride ?? _settings.StartupMode ?? AppSettings.StartupModeLocal;
        Diag.Log($"InitializeStartupAsync targetMode={targetMode}");

        switch (targetMode)
        {
            case AppSettings.StartupModeSsh:
                var targetName = _options.TargetConnectionName ?? _settings.DefaultConnection;
                var targetConn = _connections.Connections.OfType<SshConnection>().FirstOrDefault(c =>
                    string.Equals(c.Config.Name, targetName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c.DisplayName, targetName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c.Config.Host, targetName, StringComparison.OrdinalIgnoreCase));

                if (targetConn != null)
                {
                    ShowOrOpenRemoteWindow(targetConn);
                }
                else
                {
                    if (_settings.SshConnections.Count > 0)
                    {
                        ShowConnectionPicker();
                    }
                    else
                    {
                        await EnsureStartLocalAsync();
                    }
                }
                break;

            case AppSettings.StartupModePicker:
                ShowConnectionPicker();
                break;

            case AppSettings.StartupModeTray:
                foreach (var sc in _connections.Connections.OfType<SshConnection>())
                {
                    if (sc.Config.AutoConnect)
                    {
                        ShowOrOpenRemoteWindow(sc);
                    }
                }
                break;

            case AppSettings.StartupModeLocal:
            default:
                await EnsureStartLocalAsync();
                break;
        }
    }

    internal static async Task ClearLoopbackCookiesAsync(CoreWebView2 core)
    {
        try
        {
            foreach (var origin in new[] { "http://127.0.0.1/", "http://localhost/" })
            {
                var cookies = await core.CookieManager.GetCookiesAsync(origin);
                foreach (var cookie in cookies) core.CookieManager.DeleteCookie(cookie);
            }
        }
        catch (Exception ex)
        {
            Diag.Log("清理 dsh loopback cookies 失败: " + ex.Message);
        }
    }

    /// <summary>初始化 WebView2（独立 user data 目录、深色背景）并收紧导航/权限策略。</summary>
    private async Task EnsureWebView2Async()
    {
        if (_web.CoreWebView2 != null) return;
        Diag.Log("EnsureWebView2Async begin");
        var userData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DshLauncher", "webview2");
        // 仅访问 loopback dsh，默认禁用系统代理避免代理干扰本地连接
        var envOptions = new CoreWebView2EnvironmentOptions();
        if (Environment.GetEnvironmentVariable("DSHLAUNCHER_DISABLE_NO_PROXY") != "1")
        {
            envOptions.AdditionalBrowserArguments = "--no-proxy-server";
        }
        var env = await CoreWebView2Environment.CreateAsync(null, userData, envOptions);
        await _web.EnsureCoreWebView2Async(env);

        var cwv = _web.CoreWebView2 ?? throw new InvalidOperationException("WebView2 初始化失败");
        // Existing DSH hosts may rely on the browser-session cookie already stored
        // in this persistent WebView2 profile. Only clear loopback cookies when a
        // fresh process-local startup token is available for an exchange.
        cwv.Settings.AreDefaultContextMenusEnabled = true;
        cwv.Settings.AreDevToolsEnabled = false;
        cwv.Settings.IsStatusBarEnabled = false;
        // Do not install a catch-all WebResourceRequested filter here. WebView2
        // request interception can change how the dsh client-module combo scripts
        // are resolved, even when the handler only logs. Response tracing does not
        // intercept requests and is sufficient for diagnostics.
        cwv.WebResourceResponseReceived += (_, response) =>
        {
            try
            {
                if (!Uri.TryCreate(response.Request.Uri, UriKind.Absolute, out var uri)) return;
                var path = uri.AbsolutePath;
                if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/plugins/", StringComparison.OrdinalIgnoreCase))
                    Diag.Log($"[DSH WEB] <- {(int)response.Response.StatusCode} {response.Request.Method} {path}{(string.IsNullOrEmpty(uri.Query) ? "" : "?[redacted]")}");
            }
            catch { }
        };
        await cwv.AddScriptToExecuteOnDocumentCreatedAsync(WebShell.NativeChromeGuardScript);
        await cwv.AddScriptToExecuteOnDocumentCreatedAsync(WebShell.HostBridgeScript);
        await cwv.AddScriptToExecuteOnDocumentCreatedAsync(WebShell.NativeThemeScript);
        await cwv.AddScriptToExecuteOnDocumentCreatedAsync(WebShell.BrowserInteractionScript);
        await cwv.AddScriptToExecuteOnDocumentCreatedAsync(WebShell.BrowserInteractionConfigScript(_settings.HandleAgentQuestions));
        await cwv.AddScriptToExecuteOnDocumentCreatedAsync(WebShell.FilePickerInterceptorScript);
        await cwv.AddScriptToExecuteOnDocumentCreatedAsync(WebShell.FilePickerConfigScript(_settings.InterceptNativeFilePicker));
        // Launcher menus now use dedicated WebView2 windows; never inject modal UI into dsh.
        cwv.WebMessageReceived += (_, e) =>
        {
            var raw = e.TryGetWebMessageAsString();
            if (_captionChrome?.TryApplyThemeMessage(raw) == true) return;
            Diag.Log($"WebMessageReceived raw={raw}");
            if (_browserInteractionReplies.TryComplete(raw)) return;
            if (HandleBrowserInteraction(_connections.Local, raw, ReplyMainBrowserInteractionAsync)) return;
            if (TryHandleLocalPicker(raw)) return;
            if (BrowserNotificationBridge.TryParse(raw, out var notice))
            {
                _notifications.Show(notice.Title, notice.Body, ShowMainWindow, notice.RequireInteraction);
                return;
            }

            WebShellBridge.TryHandleWindowCommand(this, raw, action =>
            {
                switch (action)
                {
                    case "settings": ShowSettingsForm(this); break;
                    case "logs": ShowLogForm(_connections.Local, this); break;
                    case "plugins": ShowPluginsForm(_connections.Local, this); break;
                    case "ssh": ShowConnectionPicker(this); break;
                    case "manager": _ = ShowManagerAsync(owner: this); break;
                    case "restart": _ = RestartHostAsync(); break;
                    case "about": _ = ShowAboutAsync(connection: _connections.Local, owner: this); break;
                }
            });
        };
        // 深色背景防加载白闪（与 dsh 深色 UI 一致）
        _web.DefaultBackgroundColor = Color.FromArgb(18, 20, 24);
        cwv.NavigationStarting += OnNavigationStarting;
        cwv.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            OpenExternalLink(e.Uri);
        };
        WebView2PermissionPolicy.Attach(cwv);
        // WebView2 焦点下的快捷键拦截：Chromium 会优先消费 Ctrl+Shift 组合键，
        // 通过内部 CoreWebView2Controller 的 AcceleratorKeyPressed 事件接管（WinForms 控件未公开该属性，反射获取）
        try
        {
            var controllerField = typeof(WebView2).GetField("_coreWebView2Controller",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var controller = controllerField?.GetValue(_web) as CoreWebView2Controller;
            if (controller != null) controller.AcceleratorKeyPressed += OnAcceleratorKeyPressed;
        }
        catch
        {
            // 反射失败不影响其它功能
        }
        // 窗口标题跟随网页 document.title（dsh 会按会话动态设置，如 "DeepSeek Harness - 评估方案"）
        cwv.DocumentTitleChanged += (_, _) =>
        {
            var title = cwv.DocumentTitle;
            if (string.IsNullOrWhiteSpace(title)) return;
            SafeUi(() =>
            {
                var displayTitle = WebShellBridge.FormatSessionTitle(title);
                if (Text != displayTitle) Text = displayTitle;
            });
        };
        cwv.NavigationCompleted += (_, e) =>
        {
            var msg = $"页面加载: 成功={e.IsSuccess} HTTP={e.HttpStatusCode} 错误={e.WebErrorStatus}";
            Diag.Log(msg);
            _host.AppendLog(msg);
            if (e.HttpStatusCode == 401)
            {
                _navFailures = 0;
                ShowStartupAuthNotice();
                return;
            }
            if (e.IsSuccess)
            {
                _navFailures = 0;
                _startupAuthNoticeShown = false;
                SafeUi(HideLoading);
            }
        };
        // 导航失败自动重试（连接类错误，指数退避；用户/守卫取消的导航不重试）
        cwv.NavigationCompleted += OnNavigationFailedRetry;
        Diag.Log("EnsureWebView2Async done");
    }

    private async Task NavigateAsync(string url)
    {
        if (_quitting || _web.CoreWebView2 == null) return;
        var target = new Uri(url);
        var core = _web.CoreWebView2;
        if (DshStartupUrl.HasToken(url))
            await ClearLoopbackCookiesAsync(core);
        if (_quitting || IsDisposed || _web.CoreWebView2 != core) return;

        _host.AppendLog("导航到: " + DshStartupUrl.Redact(url));
        var sameOrigin = _web.Source != null
            && string.Equals(_web.Source.GetLeftPart(UriPartial.Authority),
                target.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
        if (sameOrigin && string.IsNullOrEmpty(target.Query))
            _web.Reload();
        else
            _web.Source = target;
    }

    private void ShowStartupAuthNotice()
    {
        if (_startupAuthNoticeShown || _quitting) return;
        _startupAuthNoticeShown = true;
        Action show = () =>
        {
            HideLoading();
            if (_quitting || IsDisposed) return;
            using var dialog = new DshStartupTokenDialog();
            var result = dialog.ShowDialog(this);
            var token = dialog.Token;
            if (result != DialogResult.OK || string.IsNullOrWhiteSpace(token))
            {
                _startupAuthNoticeShown = false;
                return;
            }

            var baseUrl = _host.CurrentUrl;
            if (string.IsNullOrWhiteSpace(baseUrl))
                baseUrl = _web.Source?.GetLeftPart(UriPartial.Path);
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                _startupAuthNoticeShown = false;
                MessageBox.Show(this, DshStartupAuthMessages.TokenRetryFailed, DshStartupAuthMessages.Title,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            try
            {
                var authenticatedUrl = DshStartupUrl.WithToken(baseUrl, token);
                _host.SetStartupUrl(authenticatedUrl);
                _startupAuthNoticeShown = false;
                ShowLoading(DshStartupAuthMessages.TokenRetryLoading);
                _ = NavigateAsync(authenticatedUrl);
            }
            catch (Exception ex)
            {
                _startupAuthNoticeShown = false;
                Diag.Log("Unable to compose user-supplied DSH startup URL: " + ex.GetType().Name);
                MessageBox.Show(this, DshStartupAuthMessages.TokenRetryFailed, DshStartupAuthMessages.Title,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        if (IsHandleCreated) BeginInvoke(show);
        else SafeUi(show);
    }

    /// <summary>拦截 dsh 外部链接：按设置打开独立 WebView2 或系统浏览器。</summary>
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var u)) return;
        var loopback = (u.Host == "127.0.0.1" || u.Host == "localhost") && u.Scheme == "http";
        if (loopback) return;
        e.Cancel = true;
        OpenExternalLink(e.Uri);
    }

    internal void OpenExternalLink(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var target)) return;
        SafeUi(() =>
        {
            if (_settings.OpenLinksInWebView && (target.Scheme is "http" or "https"))
            {
                var window = new LinkWindow(this, target);
                _linkWindows.Add(window);
                window.FormClosed += (_, _) => _linkWindows.Remove(window);
                window.Show();
                return;
            }
            try { Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true }); } catch { }
        });
    }

    private int _navFailures;
    private const int MaxNavRetries = 5;

    /// <summary>导航失败自动重试：连接类错误指数退避重载；守卫/用户取消（OperationCanceled）不重试。</summary>
    private async void OnNavigationFailedRetry(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess)
        {
            _navFailures = 0;
            return;
        }
        if (e.HttpStatusCode == 401 || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled || _quitting) return;
        _navFailures++;
        if (_navFailures > MaxNavRetries)
        {
            Diag.Log("navigation failed after max retries, prompting");
            SafeUi(HideLoading);
            if (!_quitting)
            {
                _tray.ShowBalloonTip(6000, "DeepSeek Harness",
                    "dsh 页面加载失败（服务可能未就绪）。可右键托盘「重启宿主」或使用重启快捷键重试。",
                    ToolTipIcon.Warning);
            }
            return;
        }
        var delayMs = Math.Min(1000 * _navFailures, 8000);
        Diag.Log($"navigation failed ({e.WebErrorStatus}), retry {_navFailures} in {delayMs}ms");
        await Task.Delay(delayMs);
        if (_quitting || _web.CoreWebView2 == null || IsDisposed) return;
        try { _web.Reload(); } catch { }
    }

    private async Task RestartHostAsync()
    {
        ShowLoading("正在重启宿主…");
        try
        {
            await _host.RestartAsync();
            // 导航统一由连接 Ready 事件处理，避免重启后的双导航
        }
        catch (Exception ex)
        {
            HideLoading();
            MessageBox.Show(this, GetHostFailureMessage(ex), "重启失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// 保存和恢复窗口尺寸。
    /// </summary>
    internal void SetWorkAreaMaximizedBounds(Rectangle bounds) => MaximizedBounds = bounds;

    internal void RestoreWindowStateFor(Form form, string instanceKey)
    {
        if (!_settings.WindowStates.TryGetValue(instanceKey, out var saved) || saved.Width <= 0 || saved.Height <= 0) return;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        var minWidth = Math.Max(640, form.MinimumSize.Width);
        var minHeight = Math.Max(480, form.MinimumSize.Height);
        var width = Math.Clamp(saved.Width, minWidth, Math.Max(minWidth, area.Width - 32));
        var height = Math.Clamp(saved.Height, minHeight, Math.Max(minHeight, area.Height - 32));
        form.StartPosition = FormStartPosition.Manual;
        form.Size = new Size(width, height);
        form.Location = new Point(area.Left + Math.Max(0, (area.Width - width) / 2), area.Top + Math.Max(0, (area.Height - height) / 2));
        if (saved.Maximized)
        {
            if (form is MainForm main) main.SetWorkAreaMaximizedBounds(area);
            else if (form is ConnectionWindow remote) remote.SetWorkAreaMaximizedBounds(area);
            else if (form is ManagerConnectionWindow manager) manager.SetWorkAreaMaximizedBounds(area);
            form.WindowState = FormWindowState.Maximized;
        }
    }

    internal void SaveWindowStateFor(Form form, string instanceKey)
    {
        if (form.IsDisposed || form.WindowState == FormWindowState.Minimized && form.RestoreBounds.Width <= 0) return;
        var bounds = form.WindowState == FormWindowState.Normal ? form.Bounds : form.RestoreBounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        _settings.WindowStates[instanceKey] = new WindowStateSettings
        {
            Width = bounds.Width,
            Height = bounds.Height,
            Maximized = form.WindowState == FormWindowState.Maximized,
        };
        _settings.Save();
    }

    protected override void WndProc(ref Message m)
    {
        if (BrowserMouseNavigationGuard.TryHandle(m.Msg, m.WParam, m.LParam, out var browserResult))
        {
            m.Result = browserResult;
            return;
        }
        if (_captionChrome?.TryHandleWindowMessage(ref m) == true) return;
        base.WndProc(ref m);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (HandleShortcut(keyData)) return true;
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>统一快捷键处理（ProcessCmdKey 与 WebView2 AcceleratorKeyPressed 共用）。</summary>
    private bool HandleShortcut(Keys keyData)
    {
        if (ShortcutMatches("restart", keyData)) { _ = RestartHostAsync(); return true; }
        if (ShortcutMatches("logs", keyData)) { ShowLogForm(_connections.Local, this); return true; }
        if (ShortcutMatches("plugins", keyData)) { ShowPluginsForm(_connections.Local, this); return true; }
        if (ShortcutMatches("settings", keyData)) { ShowSettingsForm(this); return true; }
        if (ShortcutMatches("manager", keyData)) { _ = ShowManagerAsync(owner: this); return true; }
        if (ShortcutMatches("quit", keyData)) { OnQuit(); return true; }
        if (ShortcutMatches("connections", keyData)) { ShowConnectionPicker(this); return true; }
        return false;
    }

    internal bool ShortcutMatches(string id, Keys keyData) => LauncherShortcuts.Matches(_settings.Shortcuts, id, (int)keyData);

    /// <summary>WebView2 焦点下的窗口快捷键。</summary>
    private void OnAcceleratorKeyPressed(object? sender, CoreWebView2AcceleratorKeyPressedEventArgs e)
    {
        if (BrowserMouseNavigationGuard.IsBrowserNavigationKey((int)e.VirtualKey))
        {
            e.Handled = true;
            return;
        }
        if (e.KeyEventKind is not (CoreWebView2KeyEventKind.KeyDown or CoreWebView2KeyEventKind.SystemKeyDown)) return;
        var key = (Keys)e.VirtualKey;
        if ((GetKeyState(0x11) & 0x8000) != 0) key |= Keys.Control;
        if ((GetKeyState(0x10) & 0x8000) != 0) key |= Keys.Shift;
        if ((GetKeyState(0x12) & 0x8000) != 0) key |= Keys.Alt;
        if (HandleShortcut(key)) e.Handled = true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    private sealed record LogSourceDescriptor(string Id, string Label, string Kind, string LogFile, IDshConnection? Connection);

    private void SyncLogSubscriptions()
    {
        foreach (var conn in _connections.Connections)
        {
            if (!_logSubscribed.Add(conn)) continue;
            var captured = conn;
            captured.LogLine += line => OnConnectionLogLine(captured, line);
        }
    }

    private void OnConnectionLogLine(IDshConnection conn, string line)
    {
        if (_quitting || IsDisposed) return;
        var sourceId = LogSourceIdOf(conn);
        SafeUi(() => _launcherModal?.AppendLogLine(sourceId, line));
    }

    internal void NotifyManagerLogLine(string targetKey, string line)
    {
        if (_quitting || IsDisposed) return;
        var sourceId = "manager:" + targetKey;
        SafeUi(() => _launcherModal?.AppendLogLine(sourceId, line));
    }

    private static string LogSourceIdOf(IDshConnection conn) =>
        conn is SshConnection sc ? "ssh:" + sc.Config.Name : "local";

    private IReadOnlyList<LogSourceDescriptor> GetLogSources()
    {
        var list = new List<LogSourceDescriptor>
        {
            new("local", "本地 DSH", "local", _connections.Local.LogFile, _connections.Local)
        };
        foreach (var sc in _connections.Connections.OfType<SshConnection>())
        {
            list.Add(new LogSourceDescriptor("ssh:" + sc.Config.Name, "SSH · " + sc.DisplayName, "ssh", sc.LogFile, sc));
        }
        foreach (var mw in _managerWindows.Where(w => !w.IsDisposed))
        {
            list.Add(new LogSourceDescriptor("manager:" + mw.TargetKey, "Manager · " + mw.DisplayName, "manager", mw.LogFile, null));
        }
        return list;
    }

    private string ResolveActiveLogSourceId()
    {
        if (Form.ActiveForm is ConnectionWindow cw && !cw.IsDisposed)
            return LogSourceIdOf(cw.Connection);
        if (Form.ActiveForm is ManagerConnectionWindow mw && !mw.IsDisposed)
            return "manager:" + mw.TargetKey;
        if (Form.ActiveForm == this && Visible && ShowInTaskbar && Opacity > 0.01)
            return "local";
        var visibleRemote = _remoteWindows.LastOrDefault(w => w.Visible && !w.IsDisposed);
        if (visibleRemote != null && !(Visible && ShowInTaskbar && Opacity > 0.01))
            return LogSourceIdOf(visibleRemote.Connection);
        return "local";
    }

    private static string ReadFileTextSafe(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : string.Empty; }
        catch { return string.Empty; }
    }

    private object BuildLogsPayload(LogSourceDescriptor source, string mode, string history)
    {
        var all = GetLogSources();
        return new
        {
            page = "logs",
            sourceId = source.Id,
            sourceLabel = source.Label,
            sourceKind = source.Kind,
            logFile = mode == "remote" ? "~/.dsh-launcher/dsh-web.log" : source.LogFile,
            logMode = mode,
            sources = all.Select(x => new { id = x.Id, label = x.Label, kind = x.Kind }).ToList(),
            history,
        };
    }

    /// <summary>打开（或聚焦）宿主日志窗口，并默认关联到触发窗口对应的连接。</summary>
    private void ShowLogForm(IDshConnection? connection = null, Form? owner = null, string? sourceIdOverride = null)
    {
        var sources = GetLogSources();
        var targetId = !string.IsNullOrWhiteSpace(sourceIdOverride)
            ? sourceIdOverride
            : connection != null
                ? LogSourceIdOf(connection)
                : ResolveActiveLogSourceId();
        var source = sources.FirstOrDefault(x => string.Equals(x.Id, targetId, StringComparison.OrdinalIgnoreCase)) ?? sources[0];
        _currentLogSourceId = source.Id;
        ShowMainModal("logs", BuildLogsPayload(source, "local", ReadFileTextSafe(source.LogFile)), owner, $"DshLauncher 运行日志 · {source.Label}");
    }

    private async Task SwitchOrRefreshLogsAsync(string? requestedSourceId, string? mode)
    {
        var reqId = Interlocked.Increment(ref _logRequestId);
        var sources = GetLogSources();
        var targetId = string.IsNullOrWhiteSpace(requestedSourceId) ? _currentLogSourceId : requestedSourceId;
        var source = sources.FirstOrDefault(x => string.Equals(x.Id, targetId, StringComparison.OrdinalIgnoreCase)) ?? sources[0];
        _currentLogSourceId = source.Id;
        var normalizedMode = string.Equals(mode, "remote", StringComparison.OrdinalIgnoreCase) && source.Connection is SshConnection
            ? "remote"
            : "local";

        if (normalizedMode == "remote" && source.Connection is SshConnection ssh)
        {
            ShowMainModal("logs", BuildLogsPayload(source, "remote", "正在通过 SSH 读取远端 ~/.dsh-launcher/dsh-web.log …"), _modalOwner, $"DshLauncher 运行日志 · {source.Label}");
            string remoteText;
            try { remoteText = await ssh.ReadRemoteDshLogTailAsync(400); }
            catch (Exception ex) { remoteText = "[读取远端日志失败] " + ex.Message; }
            if (reqId != Volatile.Read(ref _logRequestId) || IsDisposed || _quitting) return;
            ShowMainModal("logs", BuildLogsPayload(source, "remote", remoteText), _modalOwner, $"DshLauncher 运行日志 · {source.Label}");
            return;
        }

        ShowMainModal("logs", BuildLogsPayload(source, "local", ReadFileTextSafe(source.LogFile)), _modalOwner, $"DshLauncher 运行日志 · {source.Label}");
    }

    /// <summary>打开（或聚焦）插件管理窗口。</summary>
    private void ShowPluginsForm(IDshConnection? connection = null, Form? owner = null, string? notice = null, string? error = null)
    {
        var target = connection ?? _modalPluginConnection ?? _connections.Local;
        _modalPluginConnection = target;
        var isRemote = target.IsRemote;
        var label = isRemote ? $"SSH · {target.DisplayName}" : "本地 DSH";
        ShowMainModal("plugins", new
        {
            page = "plugins",
            sourceId = LogSourceIdOf(target),
            sourceLabel = label,
            isRemote,
            canManagePlugins = !isRemote,
            plugins = isRemote ? Array.Empty<object>() : ListLocalPlugins(),
            notice,
            error,
        }, owner, $"DshLauncher 插件管理 · {label}");
    }

    /// <summary>打开关于窗口；检查按钮会并行检查 DshLauncher 与目标连接的 dsh。</summary>
    private async Task ShowAboutAsync(bool checkUpdates = false, IDshConnection? connection = null, Form? owner = null)
    {
        var target = connection ?? _modalAboutConnection ?? _connections.Local;
        _modalAboutConnection = target;
        var sourceLabel = target.IsRemote ? $"SSH · {target.DisplayName}" : "本地 DSH";
        var requestId = Interlocked.Increment(ref _aboutRequestId);
        ShowMainModal("about", BuildAboutData(sourceLabel, "loading", null, null, null, checkUpdates, true), owner, $"DshLauncher 关于 · {sourceLabel}");

        string? dshVersion = null;
        LauncherUpdater.UpdateCheckResult? launcherUpdate = null;
        DshUpdater.UpdateCheckResult? dshUpdate = null;
        if (checkUpdates)
        {
            var launcherTask = LauncherUpdater.CheckForUpdateAsync();
            Task<DshUpdater.UpdateCheckResult> dshTask;
            if (target.IsRemote)
            {
                dshTask = Task.Run(async () =>
                {
                    var installed = await target.GetInstalledVersionAsync();
                    var latest = await DshUpdater.GetLatestVersionAsync();
                    return DshUpdater.CreateCheckResult(installed, latest);
                });
            }
            else
            {
                dshTask = DshUpdater.CheckForUpdateAsync();
            }
            try { launcherUpdate = await launcherTask; }
            catch (Exception ex) { Diag.Log("检查 DshLauncher 更新失败: " + ex.Message); }
            try { dshUpdate = await dshTask; }
            catch (Exception ex) { Diag.Log("检查 dsh 更新失败: " + ex.Message); }
            dshVersion = dshUpdate?.InstalledVersion;
        }
        else
        {
            try
            {
                dshVersion = await Task.Run(() => target.GetInstalledVersionAsync());
            }
            catch (Exception ex)
            {
                Diag.Log("读取 dsh 版本失败: " + ex.Message);
            }
        }

        if (IsDisposed || _quitting || requestId != Volatile.Read(ref _aboutRequestId)) return;
        ShowMainModal("about", BuildAboutData(sourceLabel, dshVersion == null ? "missing" : "ready", dshVersion, launcherUpdate, dshUpdate, false, true), owner, $"DshLauncher 关于 · {sourceLabel}");
    }

    internal static object BuildAboutData(
        string sourceLabel,
        string dshVersionState,
        string? dshVersion,
        LauncherUpdater.UpdateCheckResult? launcherUpdate,
        DshUpdater.UpdateCheckResult? dshUpdate,
        bool checking,
        bool canUpdateDsh)
    {
        var launcherState = checking
            ? "checking"
            : launcherUpdate == null
                ? "idle"
                : launcherUpdate.Error != null
                    ? "error"
                    : launcherUpdate.IsUpdateAvailable ? "available" : "upToDate";
        var dshState = checking
            ? "checking"
            : dshUpdate == null
                ? "idle"
                : dshUpdate.Error != null
                    ? "error"
                    : dshUpdate.IsUpdateAvailable ? "available" : "upToDate";

        var launcherMessage = launcherUpdate?.Error;
        if (launcherMessage == null && launcherUpdate?.IsUpdateAvailable == true)
            launcherMessage = $"发现新版本 {launcherUpdate.LatestVersion}";
        if (launcherMessage == null && launcherUpdate != null)
            launcherMessage = launcherUpdate.LatestVersion == null
                ? "无法获取最新版本"
                : $"当前已是最新版本（{launcherUpdate.LatestVersion}）";

        var dshMessage = dshUpdate?.Error;
        if (dshMessage == null && dshUpdate?.IsUpdateAvailable == true)
            dshMessage = $"发现新版本 {dshUpdate.LatestVersion}（当前 {dshUpdate.InstalledVersion}）";
        if (dshMessage == null && dshUpdate != null)
            dshMessage = dshUpdate.LatestVersion == null
                ? "无法获取最新版本"
                : $"当前已是最新版本（{dshUpdate.LatestVersion}）";

        return new
        {
            page = "about",
            sourceLabel,
            version = VersionHelper.Current,
            projectUrl = LauncherUpdater.ProjectUrl,
            dshVersion,
            dshVersionState,
            launcherUpdateState = launcherState,
            launcherLatestVersion = launcherUpdate?.LatestVersion,
            launcherReleaseUrl = launcherUpdate?.ReleaseUrl,
            launcherDownloadUrl = launcherUpdate?.DownloadUrl,
            launcherReleaseName = launcherUpdate?.ReleaseName,
            launcherUpdateMessage = launcherMessage,
            dshUpdateState = dshState,
            dshLatestVersion = dshUpdate?.LatestVersion,
            dshUpdateMessage = dshMessage,
            canUpdateDsh,
        };
    }


    private void ExportPlugins()
    {
        using var dialog = new SaveFileDialog
        {
            Title = "导出插件列表",
            Filter = "DshLauncher 插件列表 (*.json)|*.json|JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            DefaultExt = "json",
            AddExtension = true,
            FileName = $"dsh-plugins-{DateTime.Now:yyyyMMdd-HHmmss}.json",
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var manager = new PluginManager();
            var count = manager.ListPlugins().Count;
            manager.ExportToFile(dialog.FileName);
            MessageBox.Show(this, $"已导出 {count} 个插件的信息（包含实际安装版本）。", "导出完成",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "导出插件列表失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task ImportPluginsAsync()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "导入插件列表",
            Filter = "DshLauncher 插件列表 (*.json)|*.json|JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        PluginManager.PluginListDocument document;
        try
        {
            document = PluginManager.ReadFromFile(dialog.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "导入插件列表失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        var items = PluginManager.GetImportItems(document);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "文件中没有可安装的插件（内置模板会自动跳过）。", "导入插件列表",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var preview = string.Join(Environment.NewLine, items.Take(12).Select(x =>
            "• " + x.InstallSpecifier));
        if (items.Count > 12) preview += Environment.NewLine + $"…以及另外 {items.Count - 12} 个插件";
        var confirm = MessageBox.Show(this,
            $"将按导出文件中的版本安装 {items.Count} 个插件：\n\n{preview}\n\n是否继续？",
            "确认导入插件列表", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;

        ShowLogForm(_connections.Local, this);
        _host.AppendLog($">>> 导入插件列表: {dialog.FileName}");
        _host.AppendLog($"待安装插件: {items.Count} 个（按导出版本优先）");
        var succeeded = 0;
        var failed = new List<string>();
        foreach (var item in items)
        {
            var spec = item.InstallSpecifier;
            if (string.IsNullOrWhiteSpace(spec)) continue;
            _host.AppendLog($">>> dsh plugin --profile web add {spec}");
            try
            {
                var code = await _host.RunPluginAsync(new[] { "add", spec }, line => _host.AppendLog(line));
                if (code == 0)
                {
                    succeeded++;
                    _host.AppendLog($"插件 {item.Package} ✓");
                }
                else
                {
                    failed.Add($"{item.Package}（exit {code}）");
                    _host.AppendLog($"插件 {item.Package} 失败（exit {code}）");
                }
            }
            catch (Exception ex)
            {
                failed.Add($"{item.Package}（{ex.Message}）");
                _host.AppendLog($"插件 {item.Package} 异常: {ex.Message}");
            }
        }

        var restartFailed = false;
        if (succeeded > 0)
        {
            ShowLoading("正在重启 dsh 使插件生效…");
            try
            {
                await _host.RestartAsync();
            }
            catch (Exception ex)
            {
                restartFailed = true;
                HideLoading();
                _host.AppendLog("重启 dsh 失败: " + ex.Message);
            }
        }
        ShowPluginsForm(_connections.Local, this);

        var summary = $"导入完成：成功 {succeeded} 个，失败 {failed.Count} 个。";
        if (restartFailed) summary += "\n\ndsh 重启失败，请查看日志。";
        if (failed.Count > 0)
            summary += "\n\n失败项：\n" + string.Join("\n", failed.Take(12));
        MessageBox.Show(this, summary, "导入插件列表", MessageBoxButtons.OK,
            failed.Count == 0 && !restartFailed ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    internal void ShowSystemNotification(string title, string body, Action activate, bool requireInteraction = false) =>
        SafeUi(() => _notifications.Show(title, body, activate, requireInteraction));

    internal IReadOnlyList<SshConnectionConfig> SshConnectionSnapshot() => _settings.SshConnections.ToList();

    internal SshConnectionConfig? FindSshConnection(string name) =>
        _settings.SshConnections.FirstOrDefault(x => x.Name == name);

    internal void SaveSshConnection(SshConnectionConfig config, string? originalName = null)
    {
        config.Name = string.IsNullOrWhiteSpace(config.Name)
            ? $"{config.User.Trim()}@{config.Host.Trim()}"
            : config.Name.Trim();
        config.Host = config.Host.Trim();
        config.User = config.User.Trim();
        config.Port = config.Port > 0 ? config.Port : 22;
        config.LocalPort = Math.Max(0, config.LocalPort);
        config.RemotePort = Math.Max(0, config.RemotePort);
        config.AuthMethod = string.Equals(config.AuthMethod, "password", StringComparison.OrdinalIgnoreCase) ? "password" : "key";
        config.KeyPath = config.KeyPath?.Trim() ?? "";
        config.Password = config.AuthMethod == "password" ? config.Password : null;
        config.RemoteNode = config.RemoteNode?.Trim() ?? "";
        config.RemoteDshBin = config.RemoteDshBin?.Trim() ?? "";

        var matchName = !string.IsNullOrWhiteSpace(originalName) ? originalName : config.Name;
        var oldIndex = _settings.SshConnections.FindIndex(x => string.Equals(x.Name, matchName, StringComparison.Ordinal));
        if (oldIndex >= 0)
        {
            _settings.SshConnections[oldIndex] = config;
        }
        else
        {
            var dupIndex = _settings.SshConnections.FindIndex(x => string.Equals(x.Name, config.Name, StringComparison.Ordinal));
            if (dupIndex >= 0) _settings.SshConnections[dupIndex] = config;
            else _settings.SshConnections.Add(config);
        }

        if (!string.IsNullOrWhiteSpace(originalName) &&
            string.Equals(_settings.StartupMode, AppSettings.StartupModeSsh, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_settings.DefaultConnection, originalName, StringComparison.Ordinal))
        {
            _settings.DefaultConnection = config.Name;
        }

        _settings.Save();
        _connections.SyncFrom(_settings);
        _interactions.RefreshConnections(_connections.Connections);
        SyncLogSubscriptions();
    }

    internal void DeleteSshConnection(string name)
    {
        _settings.SshConnections.RemoveAll(x => string.Equals(x.Name, name, StringComparison.Ordinal));
        if (string.Equals(_settings.StartupMode, AppSettings.StartupModeSsh, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_settings.DefaultConnection, name, StringComparison.Ordinal))
        {
            _settings.StartupMode = AppSettings.StartupModeLocal;
            _settings.DefaultConnection = "";
        }
        _settings.Save();
        _connections.SyncFrom(_settings);
        _interactions.RefreshConnections(_connections.Connections);
        SyncLogSubscriptions();
    }

    internal void OpenSshConnection(string name)
    {
        var connection = _connections.Connections.OfType<SshConnection>().FirstOrDefault(x => x.Config.Name == name);
        if (connection != null) ShowOrOpenRemoteWindow(connection);
    }

    private object ListLocalPlugins() => new PluginManager().ListPlugins();

    private async Task ShowManagerAsync(string? notice = null, string? error = null, Form? owner = null)
    {
        var modalOwner = owner ?? _modalOwner;
        var requestId = Interlocked.Increment(ref _managerRequestId);
        var initial = new ManagerDashboardSnapshot
        {
            ServerUrl = _managerFrontend.CurrentServerUrl,
            Authenticated = false,
            Username = _settings.ManagerFrontend.Username,
            Notice = notice ?? (string.IsNullOrWhiteSpace(error) ? "正在连接 manager…" : null),
            Error = error,
        };
        ShowMainModal("manager", BuildManagerModalData(initial), modalOwner);

        ManagerDashboardSnapshot snapshot;
        try
        {
            snapshot = await _managerFrontend.LoadDashboardAsync();
        }
        catch (Exception ex)
        {
            snapshot = new ManagerDashboardSnapshot
            {
                ServerUrl = _managerFrontend.CurrentServerUrl,
                Authenticated = false,
                Username = _settings.ManagerFrontend.Username,
                Error = ex.Message,
            };
        }

        if (notice != null || error != null)
            snapshot = new ManagerDashboardSnapshot
            {
                ServerUrl = snapshot.ServerUrl,
                Authenticated = snapshot.Authenticated,
                Username = snapshot.Username,
                ManagerVersion = snapshot.ManagerVersion,
                Agents = snapshot.Agents,
                Instances = snapshot.Instances,
                Diagnostics = snapshot.Diagnostics,
                Error = error ?? snapshot.Error,
                Notice = notice,
            };
        if (snapshot.Authenticated) EnsureManagerInteractionStream();
        if (requestId == Volatile.Read(ref _managerRequestId) && !_quitting && !IsDisposed)
            ShowMainModal("manager", BuildManagerModalData(snapshot), modalOwner);
    }

    private object BuildManagerModalData(ManagerDashboardSnapshot snapshot)
    {
        return new
        {
            page = "manager",
            manager = new
            {
                serverUrl = snapshot.ServerUrl,
                authenticated = snapshot.Authenticated,
                username = snapshot.Username,
                managerVersion = snapshot.ManagerVersion,
                agents = snapshot.Agents,
                instances = snapshot.Instances,
                diagnostics = snapshot.Diagnostics,
                error = snapshot.Error,
                notice = snapshot.Notice,
            },
        };
    }

    private async Task LoginManagerAsync(JsonElement payload)
    {
        // Browser click events can be delivered more than once before the modal re-renders.
        // Keep exactly one request active so a failed login cannot reopen the panel repeatedly.
        if (Interlocked.Exchange(ref _managerLoginInProgress, 1) != 0) return;

        var serverUrl = GetPayloadString(payload, "serverUrl");
        var username = GetPayloadString(payload, "username");
        var password = GetPayloadString(payload, "password");
        Interlocked.Increment(ref _managerRequestId); // discard an older dashboard load while signing in
        try
        {
            await _managerFrontend.LoginAsync(serverUrl, username, password);
            EnsureManagerInteractionStream();
            await ShowManagerAsync(notice: "manager 登录成功");
        }
        catch (Exception ex)
        {
            // Do not call ShowManagerAsync here: it first opens a loading modal and makes
            // another auth request, which made one failed login look like repeated popups.
            ShowManagerLoginError(serverUrl, username, ex.Message);
        }
        finally
        {
            Volatile.Write(ref _managerLoginInProgress, 0);
        }
    }

    private void ShowManagerLoginError(string serverUrl, string username, string error)
    {
        var snapshot = new ManagerDashboardSnapshot
        {
            ServerUrl = string.IsNullOrWhiteSpace(_managerFrontend.CurrentServerUrl) ? serverUrl : _managerFrontend.CurrentServerUrl,
            Authenticated = false,
            Username = username,
            Error = error,
        };
        ShowMainModal("manager", BuildManagerModalData(snapshot));
    }

    private void EnsureManagerInteractionStream()
    {
        if (_managerInteractions != null) return;
        var client = _managerFrontend.CreateInteractionEventClient(_interactions.PublishExternal, _interactions.CancelExternal);
        if (client == null) return;
        _managerInteractions = client;
        client.Start();
    }

    private async Task LogoutManagerAsync()
    {
        try
        {
            if (_managerInteractions != null) { await _managerInteractions.DisposeAsync(); _managerInteractions = null; }
            await _managerFrontend.LogoutAsync();
            await ShowManagerAsync(notice: "已退出 manager");
        }
        catch (Exception ex)
        {
            await ShowManagerAsync(error: ex.Message);
        }
    }

    private async Task RunManagerCommandAsync(JsonElement payload)
    {
        var agentId = GetPayloadString(payload, "agentId");
        var instanceId = GetPayloadString(payload, "instanceId");
        var action = GetPayloadString(payload, "action");
        try
        {
            var result = await _managerFrontend.SendCommandAsync(agentId, instanceId, action);
            await Task.Delay(250);
            await ShowManagerAsync(notice: $"已提交 {action} 命令" + (string.IsNullOrWhiteSpace(result.RequestId) ? "" : $"（{result.RequestId}）"));
        }
        catch (Exception ex)
        {
            await ShowManagerAsync(error: ex.Message);
        }
    }

    private async Task OpenManagerInstanceAsync(JsonElement payload)
    {
        var agentId = GetPayloadString(payload, "agentId");
        var instanceId = GetPayloadString(payload, "instanceId");
        try
        {
            var result = await _managerFrontend.OpenInstanceAsync(agentId, instanceId);
            if (string.IsNullOrWhiteSpace(result.AbsoluteUrl)) throw new InvalidOperationException("manager 未返回可用的 dsh 地址。");
            var target = new Uri(result.AbsoluteUrl, UriKind.Absolute);
            var existing = _managerWindows.FirstOrDefault(x => string.Equals(x.TargetKey, target.AbsoluteUri, StringComparison.OrdinalIgnoreCase));
            if (existing != null && !existing.IsDisposed)
            {
                existing.Show();
                existing.Activate();
                return;
            }
            var window = new ManagerConnectionWindow(this, target, $"{agentId}/{instanceId}", _managerFrontend.GetBrowserCookies());
            _managerWindows.Add(window);
            window.FormClosed += (_, _) =>
            {
                _managerWindows.Remove(window);
                OnChildWindowClosed();
            };
            window.Show();
        }
        catch (Exception ex)
        {
            await ShowManagerAsync(error: ex.Message);
        }
    }

    internal Task ShowManagerFromChildAsync(Form? owner = null) => ShowManagerAsync(owner: owner);

    /// <summary>供 SSH/manager 子窗口打开唯一的本机 Launcher 设置页。</summary>
    internal void ShowSettingsFromChild(Form? owner = null) => ShowSettingsForm(owner);

    internal void ShowAboutFromChild(IDshConnection? connection = null, Form? owner = null) =>
        _ = ShowAboutAsync(connection: connection ?? _connections.Local, owner: owner);

    internal void ShowLogsFromChild(IDshConnection? connection = null, Form? owner = null, string? sourceIdOverride = null) =>
        ShowLogForm(connection, owner, sourceIdOverride);

    internal void ShowPluginsFromChild(IDshConnection? connection = null, Form? owner = null) =>
        ShowPluginsForm(connection ?? _connections.Local, owner);

    private static string GetPayloadString(JsonElement payload, string name)
    {
        return payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static bool IsUsableOwner(Form? owner) =>
        owner is { IsDisposed: false, Visible: true, ShowInTaskbar: true } &&
        owner.WindowState != FormWindowState.Minimized &&
        owner.Opacity > 0.01;

    /// <summary>显示独立的 Launcher WebView2 弹窗，关联触发窗口并保证隐藏主窗体不作为 Owner。</summary>
    private void ShowMainModal(string page, object? data = null, Form? owner = null, string? customTitle = null)
    {
        SafeUi(() =>
        {
            if (IsDisposed || Disposing) return;
            if (owner != null) _modalOwner = owner;
            var effectiveOwner = IsUsableOwner(_modalOwner) ? _modalOwner : (IsUsableOwner(this) ? this : null);

            if (_launcherModal is not { IsDisposed: false })
            {
                _launcherModal = new LauncherModalWindow(_settings, OpenExternalLink);
                _launcherModal.BrowserMessage += HandleStandaloneModalMessage;
                _launcherModal.FormClosed += (_, _) =>
                {
                    _launcherModal = null;
                    _modalOwner = null;
                    OnChildWindowClosed();
                };
                _launcherModal.Open(page, data, customTitle);
                if (effectiveOwner != null) _launcherModal.Show(effectiveOwner);
                else _launcherModal.Show();
            }
            else
            {
                _launcherModal.Open(page, data, customTitle);
                if (!_launcherModal.Visible)
                {
                    if (effectiveOwner != null) _launcherModal.Show(effectiveOwner);
                    else _launcherModal.Show();
                }
            }
            _launcherModal.Activate();
        });
    }

    private void HandleStandaloneModalMessage(string raw)
    {
        WebModalRouter.TryHandle(raw, (action, payload) =>
        {
            switch (action)
            {
                case "logs.select":
                case "logs.refresh":
                    _ = SwitchOrRefreshLogsAsync(GetPayloadString(payload, "sourceId"), GetPayloadString(payload, "mode"));
                    break;
                case "logs.clear":
                {
                    var sourceId = GetPayloadString(payload, "sourceId");
                    var sources = GetLogSources();
                    var source = sources.FirstOrDefault(x => string.Equals(x.Id, sourceId, StringComparison.OrdinalIgnoreCase)) ?? sources[0];
                    try { if (!string.IsNullOrWhiteSpace(source.LogFile)) File.WriteAllText(source.LogFile, string.Empty); } catch { }
                    _ = SwitchOrRefreshLogsAsync(source.Id, "local");
                    break;
                }
                case "logs.openDir":
                {
                    var sourceId = GetPayloadString(payload, "sourceId");
                    var sources = GetLogSources();
                    var source = sources.FirstOrDefault(x => string.Equals(x.Id, sourceId, StringComparison.OrdinalIgnoreCase)) ?? sources[0];
                    OpenLogDirectory(source.LogFile);
                    break;
                }
                case "plugins.open":
                case "plugins.list":
                {
                    var target = ResolvePluginTarget(GetPayloadString(payload, "sourceId"));
                    if (target.IsRemote) _ = RunPluginFromModalAsync(target, new[] { "list", "--depth", "0" }, refreshList: false);
                    else ShowPluginsForm(target, _modalOwner);
                    break;
                }
                case "plugins.export":
                    ExportPlugins();
                    break;
                case "plugins.import":
                    _ = ImportPluginsAsync();
                    break;
                case "plugins.install":
                {
                    var target = ResolvePluginTarget(GetPayloadString(payload, "sourceId"));
                    var pkg = GetPayloadString(payload, "package").Trim();
                    if (!string.IsNullOrWhiteSpace(pkg)) _ = RunPluginFromModalAsync(target, new[] { "add", pkg }, refreshList: true);
                    break;
                }
                case "plugins.remove":
                {
                    var target = ResolvePluginTarget(GetPayloadString(payload, "sourceId"));
                    var pkg = GetPayloadString(payload, "package").Trim();
                    if (!string.IsNullOrWhiteSpace(pkg)) _ = RunPluginFromModalAsync(target, new[] { "remove", pkg }, refreshList: true);
                    break;
                }
                case "plugins.update":
                {
                    var target = ResolvePluginTarget(GetPayloadString(payload, "sourceId"));
                    var pkg = GetPayloadString(payload, "package").Trim();
                    _ = RunPluginFromModalAsync(target, string.IsNullOrWhiteSpace(pkg) ? new[] { "update" } : new[] { "update", pkg }, refreshList: true);
                    break;
                }
                case "launcher.checkUpdate":
                    _ = ShowAboutAsync(checkUpdates: true, connection: _modalAboutConnection, owner: _modalOwner);
                    break;
                case "dsh.update":
                    _ = UpdateDshAsync(_modalAboutConnection);
                    break;
                case "manager.login":
                    _ = LoginManagerAsync(payload);
                    break;
                case "manager.refresh":
                    _ = ShowManagerAsync(owner: _modalOwner);
                    break;
                case "manager.logout":
                    _ = LogoutManagerAsync();
                    break;
                case "manager.command":
                    _ = RunManagerCommandAsync(payload);
                    break;
                case "manager.open":
                    _ = OpenManagerInstanceAsync(payload);
                    break;
                case "ssh.list":
                    ShowMainModal("ssh", SshModalPayload(), _modalOwner);
                    break;
                case "ssh.form":
                {
                    var mode = GetPayloadString(payload, "mode");
                    var name = GetPayloadString(payload, "name");
                    var existing = string.Equals(mode, "edit", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(name)
                        ? FindSshConnection(name)
                        : null;
                    var isEdit = existing != null;
                    ShowMainModal("ssh-edit", new
                    {
                        page = "ssh-edit",
                        mode = isEdit ? "edit" : "add",
                        originalName = isEdit ? existing!.Name : "",
                        config = existing ?? new SshConnectionConfig(),
                        sshHosts = SshConfigParser.ParseHosts(),
                    }, _modalOwner);
                    break;
                }
                case "ssh.browseKey":
                    BrowseSshKeyForModal();
                    break;
                case "ssh.generateKey":
                    GenerateSshKeyForModal(payload);
                    break;
                case "ssh.copyPublicKey":
                    CopySshPublicKeyForModal(payload);
                    break;
                case "ssh.test":
                    _ = TestSshForModalAsync(payload);
                    break;
                case "ssh.connect":
                {
                    var name = GetPayloadString(payload, "name");
                    if (!string.IsNullOrWhiteSpace(name)) OpenSshConnection(name);
                    break;
                }
                case "ssh.delete":
                {
                    var name = GetPayloadString(payload, "name");
                    if (!string.IsNullOrWhiteSpace(name)) DeleteSshConnection(name);
                    ShowMainModal("ssh", SshModalPayload(), _modalOwner);
                    break;
                }
                case "ssh.setDefault":
                {
                    var name = GetPayloadString(payload, "name");
                    if (!string.IsNullOrWhiteSpace(name)) SetDefaultSshConnection(name);
                    ShowMainModal("ssh", SshModalPayload(), _modalOwner);
                    break;
                }
                case "ssh.setDefaultLocal":
                    SetDefaultLocalConnection();
                    ShowMainModal("ssh", SshModalPayload(), _modalOwner);
                    break;
                case "ssh.save":
                {
                    var config = JsonSerializer.Deserialize<SshConnectionConfig>(payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    var original = GetPayloadString(payload, "originalName");
                    if (config == null || string.IsNullOrWhiteSpace(config.Host) || string.IsNullOrWhiteSpace(config.User))
                    {
                        _launcherModal?.Notify("error", "请填写主机地址和用户名。");
                        return;
                    }
                    SaveSshConnection(config, string.IsNullOrWhiteSpace(original) ? null : original);
                    ShowMainModal("ssh", SshModalPayload(), _modalOwner);
                    break;
                }
            }
        });
    }

    private IDshConnection ResolvePluginTarget(string? sourceId)
    {
        if (!string.IsNullOrWhiteSpace(sourceId))
        {
            var match = GetLogSources().FirstOrDefault(x => string.Equals(x.Id, sourceId, StringComparison.OrdinalIgnoreCase))?.Connection;
            if (match != null) return match;
        }
        return _modalPluginConnection ?? _connections.Local;
    }

    private async Task RunPluginFromModalAsync(IDshConnection target, string[] args, bool refreshList)
    {
        var cmdLine = ">>> dsh plugin --profile web " + string.Join(" ", args);
        target.AppendLog(cmdLine);
        _launcherModal?.AppendPluginOutput(cmdLine);
        try
        {
            var code = await target.RunPluginAsync(args, line =>
            {
                target.AppendLog(line);
                SafeUi(() => _launcherModal?.AppendPluginOutput(line));
            });
            var statusLine = code == 0 ? "命令执行完成 (exit 0)" : $"命令执行失败 (exit {code})";
            SafeUi(() =>
            {
                _launcherModal?.AppendPluginOutput(statusLine);
                if (refreshList && _launcherModal is { IsDisposed: false, Visible: true, CurrentPage: "plugins" })
                {
                    ShowPluginsForm(target, _modalOwner,
                        notice: code == 0 ? "插件操作完成（重启 dsh 后生效）。" : null,
                        error: code == 0 ? null : $"插件命令失败（exit {code}），详见上方输出。");
                }
            });
        }
        catch (Exception ex)
        {
            target.AppendLog("[err] " + ex.Message);
            SafeUi(() => _launcherModal?.AppendPluginOutput("[err] " + ex.Message));
        }
    }

    private void OpenLogDirectory(string logFile)
    {
        try
        {
            var dir = Path.GetDirectoryName(logFile);
            if (string.IsNullOrWhiteSpace(dir)) dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DshLauncher", "logs");
            Directory.CreateDirectory(dir);
            if (!string.IsNullOrWhiteSpace(logFile) && File.Exists(logFile))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{logFile}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _launcherModal?.Notify("error", "打开日志目录失败：" + ex.Message);
        }
    }

    private void BrowseSshKeyForModal()
    {
        using var dialog = new OpenFileDialog { Title = "选择 SSH 私钥", Filter = "私钥文件 (*.pem;*.key;*)|*.pem;*.key;*|所有文件 (*.*)|*.*" };
        var owner = _launcherModal is { IsDisposed: false, Visible: true } ? (IWin32Window)_launcherModal : this;
        if (dialog.ShowDialog(owner) == DialogResult.OK)
            _launcherModal?.SetSshKeyPath(dialog.FileName);
    }

    private void GenerateSshKeyForModal(JsonElement payload)
    {
        var requestedPath = GetPayloadString(payload, "path");
        var overwrite = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("overwrite", out var ov) && ov.ValueKind == JsonValueKind.True;
        var keyPath = string.IsNullOrWhiteSpace(requestedPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_ed25519")
            : requestedPath.Trim();
        if (File.Exists(keyPath) && !overwrite)
        {
            _launcherModal?.Notify("confirm-key-overwrite", keyPath);
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
            var start = new ProcessStartInfo("ssh-keygen") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-t"); start.ArgumentList.Add("ed25519");
            start.ArgumentList.Add("-f"); start.ArgumentList.Add(keyPath);
            start.ArgumentList.Add("-N"); start.ArgumentList.Add("");
            start.ArgumentList.Add("-q");
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 ssh-keygen");
            process.WaitForExit(30000);
            if (process.ExitCode != 0 || !File.Exists(keyPath))
                throw new InvalidOperationException("密钥生成失败，请检查 ssh-keygen 是否可用。");
            _launcherModal?.SetSshKeyPath(keyPath);
            _launcherModal?.Notify("info", "密钥已生成；请将同名 .pub 文件添加到服务器的 authorized_keys。");
        }
        catch (Exception ex)
        {
            _launcherModal?.Notify("error", ex.Message);
        }
    }

    private void CopySshPublicKeyForModal(JsonElement payload)
    {
        var keyPath = GetPayloadString(payload, "path").Trim();
        if (string.IsNullOrWhiteSpace(keyPath)) { _launcherModal?.Notify("error", "请先填写或生成私钥路径。"); return; }
        var publicPath = keyPath.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ? keyPath : keyPath + ".pub";
        try
        {
            if (!File.Exists(publicPath)) throw new FileNotFoundException("未找到公钥文件，请先生成密钥。", publicPath);
            Clipboard.SetText(File.ReadAllText(publicPath).Trim());
            _launcherModal?.Notify("info", "公钥已复制到剪贴板。");
        }
        catch (Exception ex)
        {
            _launcherModal?.Notify("error", ex.Message);
        }
    }

    private async Task TestSshForModalAsync(JsonElement payload)
    {
        try
        {
            var config = JsonSerializer.Deserialize<SshConnectionConfig>(payload.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (config == null || string.IsNullOrWhiteSpace(config.Host) || string.IsNullOrWhiteSpace(config.User))
            {
                _launcherModal?.SetSshTestResult("请先填写 SSH 主机地址和用户名。", ok: false);
                return;
            }
            var result = await new SshConnection(config).TestConnectionAsync() ?? "测试完成";
            var ok = !result.StartsWith("连接失败", StringComparison.Ordinal);
            SafeUi(() => _launcherModal?.SetSshTestResult(result, ok));
        }
        catch (Exception ex)
        {
            SafeUi(() => _launcherModal?.SetSshTestResult("测试失败：" + ex.Message, ok: false));
        }
    }

    /// <summary>打开设置窗口；保存后把设置应用到宿主。</summary>
    private void ShowSettingsForm() => ShowSettingsForm(null);

    private void ShowSettingsForm(Form? owner)
    {
        if (_settingsWindow is { IsDisposed: false })
        {
            _settingsWindow.Show();
            _settingsWindow.Activate();
            return;
        }

        // Avoid a nested native modal loop from a WebView2 message callback: it can abort
        // initialization of the independent settings WebView. Settings is modeless by design.
        var window = new SettingsForm(_settings);
        _settingsWindow = window;
        window.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_settingsWindow, window)) _settingsWindow = null;
            OnChildWindowClosed();
            if (window.DialogResult != DialogResult.OK) return;
            window.Apply();
            ApplyAgentQuestionHandling();
            _connections.SyncFrom(_settings);
            _interactions.RefreshConnections(_connections.Connections);
            SyncLogSubscriptions();
            _ = _managerAgent.RestartAsync();
            if (_host is HostSupervisor hs)
            {
                hs.AttachPort = _settings.AttachPort;
                hs.WorkingDirectory = _settings.WorkingDirectory
                    ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
        };
        var effectiveOwner = IsUsableOwner(owner) ? owner : (IsUsableOwner(this) ? this : null);
        if (effectiveOwner != null) window.Show(effectiveOwner);
        else window.Show();
        window.Activate();
    }

    private bool TryHandleLocalPicker(string raw)
    {
        string? requestId = null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "launcher-picker") return false;
            requestId = root.TryGetProperty("requestId", out var id) ? id.GetString() : null;
            if (string.IsNullOrWhiteSpace(requestId)) return true;
            if (!_settings.InterceptNativeFilePicker)
            {
                ResolvePickerResult(requestId, null);
                return true;
            }

            var initial = _settings.WorkingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!Directory.Exists(initial)) initial = "";
            var picker = new WorkspacePickerWindow("DshLauncher 选择本地文件夹", initial, false, path =>
                string.IsNullOrWhiteSpace(path)
                    ? DriveInfo.GetDrives().Where(drive => drive.IsReady).Select(drive => new WorkspacePickerWindow.Entry(drive.RootDirectory.FullName, true)).ToList()
                    : Directory.Exists(path)
                        ? Directory.EnumerateDirectories(path).Select(x => new WorkspacePickerWindow.Entry(x, true)).OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToList()
                        : new List<WorkspacePickerWindow.Entry>());
            var settled = false;
            picker.PathConfirmed += path =>
            {
                if (settled) return;
                settled = true;
                ResolvePickerResult(requestId, path);
            };
            picker.FormClosed += (_, _) =>
            {
                if (!settled) ResolvePickerResult(requestId, null);
            };
            picker.Show(this);
            return true;
        }
        catch
        {
            if (!string.IsNullOrWhiteSpace(requestId)) ResolvePickerResult(requestId, null);
            return true;
        }
    }

    private void ResolvePickerResult(string requestId, string? path)
    {
        if (_web.CoreWebView2 == null) return;
        var script = "if(typeof window.__dshLauncherResolvePicker==='function')window.__dshLauncherResolvePicker(" +
            JsonSerializer.Serialize(requestId) + "," + JsonSerializer.Serialize(path) + ");";
        _ = _web.CoreWebView2.ExecuteScriptAsync(script);
    }

    /// <summary>引导安装 dsh（npm install -g @deepseek-ai/dsh@latest），输出实时进日志窗口。</summary>
    private async Task InstallDshAndContinueAsync()
    {
        _host.AppendLog(">>> npm install -g @deepseek-ai/dsh@latest");
        try
        {
            var code = await _host.UpdateDshAsync(line => _host.AppendLog(line));
            if (code == 0)
            {
                _host.AppendLog("dsh 安装成功");
            }
            else
            {
                _host.AppendLog($"dsh 安装失败（exit {code}）");
                MessageBox.Show(this, "dsh 安装失败，请手动执行：npm install -g @deepseek-ai/dsh",
                    "安装失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                OnQuit();
            }
        }
        catch (Exception ex)
        {
            _host.AppendLog("[err] " + ex.Message);
            MessageBox.Show(this, ex.Message, "安装失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            OnQuit();
        }
    }

    /// <summary>启动后延迟检查 dsh 更新；有新版本时托盘气泡提示。</summary>
    private async Task CheckForUpdateAsync()
    {
        try
        {
            await Task.Delay(6000);
            var check = await DshUpdater.CheckForUpdateAsync();
            if (check.IsUpdateAvailable)
            {
                _pendingUpdate = check.LatestVersion;
                Diag.Log($"dsh update available: {check.InstalledVersion} -> {check.LatestVersion}");
                _tray.ShowBalloonTip(6000, "DeepSeek Harness",
                    $"dsh 有新版本 {check.LatestVersion}（当前 {check.InstalledVersion}）。右键托盘菜单「更新 dsh」即可升级。",
                    ToolTipIcon.Info);
            }
            else if (check.Error != null)
            {
                Diag.Log("dsh update check failed: " + check.Error);
            }
        }
        catch (Exception ex)
        {
            Diag.Log("dsh update check exception: " + ex.Message);
        }
    }

    /// <summary>检查并更新 dsh（npm install -g @deepseek-ai/dsh@latest），完成后重启宿主。</summary>
    private async Task UpdateDshAsync(IDshConnection? connection = null)
    {
        var target = connection ?? _host;
        DshUpdater.UpdateCheckResult check;
        try
        {
            if (target.IsRemote)
            {
                var installed = await Task.Run(() => target.GetInstalledVersionAsync());
                var latest = await DshUpdater.GetLatestVersionAsync();
                check = DshUpdater.CreateCheckResult(installed, latest);
            }
            else
            {
                check = await DshUpdater.CheckForUpdateAsync();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "dsh 更新检查失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        if (check.Error != null)
        {
            MessageBox.Show(this, check.Error, "dsh 更新检查失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (!check.IsUpdateAvailable)
        {
            MessageBox.Show(this, $"dsh 已是最新版本（{check.InstalledVersion}）",
                "dsh 更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var res = MessageBox.Show(this,
            $"当前 dsh {check.InstalledVersion}，最新 {check.LatestVersion}。是否现在更新？",
            "dsh 更新", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (res != DialogResult.Yes) return;

        ShowLogForm(target, _modalOwner);
        target.AppendLog(">>> npm install -g @deepseek-ai/dsh@latest");
        try
        {
            var code = await target.UpdateDshAsync(line => target.AppendLog(line));
            if (code == 0)
            {
                target.AppendLog("dsh 更新成功，正在重启宿主…");
                if (!target.IsRemote) _pendingUpdate = null;
                MessageBox.Show(this, "dsh 更新成功，正在重启宿主…", "更新完成",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                await target.RestartAsync();
            }
            else
            {
                target.AppendLog($"更新失败（exit {code}）");
                MessageBox.Show(this, "更新失败，详见日志窗口。可手动执行：npm install -g @deepseek-ai/dsh@latest",
                    "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        catch (Exception ex)
        {
            target.AppendLog("[err] " + ex.Message);
            MessageBox.Show(this, ex.Message, "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }


    /// <summary>共享应用图标（供 ConnectionWindow 使用）。</summary>
    public static Icon LoadAppIconShared() => LoadAppIcon();

    /// <summary>从嵌入资源加载应用图标。</summary>
    private static Icon LoadAppIcon() => LauncherIconTheme.LoadCurrent();

    internal bool HandleBrowserInteraction(IDshConnection connection, string raw, Func<string, string, DshInteractionDecision, Task> reply)
    {
        if (!BrowserDshInteractionBridge.TryParse(raw, out var browser)) return false;
        var sourceKey = ConnectionManager.IdOf(connection);
        if (browser.Type == "cancel") { _interactions.CancelExternal(sourceKey, browser.EventId); return true; }
        if (browser.Kind == null) return true;
        // The browser bridge only observes the native dsh event stream. Never suppress dsh's own UI; when enabled, the Launcher overlay is an additional answer surface for both questions and approvals.
        if (!_settings.HandleAgentQuestions) return true;
        var interaction = new DshPendingInteraction(sourceKey, connection.DisplayName, browser.EventId, browser.ClientId, browser.AgentId, browser.Kind.Value, browser.ToolName, browser.Reason, browser.Questions, new BrowserDshInteractionResponder(reply));
        _interactions.PublishExternal(interaction);
        return true;
    }

    internal bool HandleAgentQuestions => _settings.HandleAgentQuestions;
    internal bool InterceptNativeFilePicker => _settings.InterceptNativeFilePicker;

    private void ApplyAgentQuestionHandling()
    {
        var script = WebShell.BrowserInteractionConfigScript(_settings.HandleAgentQuestions);
        if (_web.CoreWebView2 != null) { _ = _web.CoreWebView2.ExecuteScriptAsync(script); _ = _web.CoreWebView2.ExecuteScriptAsync(WebShell.FilePickerConfigScript(_settings.InterceptNativeFilePicker)); }
        foreach (var window in _remoteWindows.Where(window => !window.IsDisposed)) { window.ApplyAgentQuestionHandling(_settings.HandleAgentQuestions); window.ApplyFilePickerInterception(_settings.InterceptNativeFilePicker); }
        // Turning the optional surface off must not answer the dsh event. The native Web UI remains open and will emit the normal cancel frame after the user resolves it.
        if (!_settings.HandleAgentQuestions && _interactionOverlay is { IsDisposed: false } overlay)
        {
            _interactionOverlay = null;
            overlay.DismissCancelled();
        }
    }

    private async Task ReplyMainBrowserInteractionAsync(string eventId, string clientId, DshInteractionDecision decision)
    {
        var web = _web.CoreWebView2 ?? throw new InvalidOperationException("dsh WebView 不可用");
        var pending = _browserInteractionReplies.Begin();
        try
        {
            var outcome = DshInteractionOutcome.Build(decision);
            var call = $"if(!window.__dshLauncherResolveRemoteEvent)throw new Error('dsh 交互桥接未就绪');window.__dshLauncherResolveRemoteEvent({JsonSerializer.Serialize(eventId)},{JsonSerializer.Serialize(clientId)},{JsonSerializer.Serialize(outcome)},{JsonSerializer.Serialize(pending.RequestId)});";
            await web.ExecuteScriptAsync(call);
            await pending.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally { _browserInteractionReplies.Cancel(pending.RequestId); }
    }

    private void ShowInteractionOverlay(DshPendingInteraction interaction)
    {
        if (_quitting || !_settings.HandleAgentQuestions) return;
        if (_interactionOverlay is { IsDisposed: false }) return;

        var overlay = new DshInteractionWebOverlayForm(interaction);
        _interactionOverlay = overlay;
        overlay.DecisionSelected += decision => SubmitInteractionDecisionAsync(interaction, decision);
        overlay.FormClosed += (_, _) =>
        {
            if (ReferenceEquals(_interactionOverlay, overlay)) _interactionOverlay = null;
            overlay.Dispose();
        };
        overlay.Show();
        overlay.BringToFront();
        _notifications.Show(
            interaction.Kind == DshInteractionKind.Approval ? "需要确认 Agent 操作" : "Agent 正在等待回答",
            interaction.Kind == DshInteractionKind.Approval
                ? $"{interaction.SourceName}：{interaction.ToolName ?? "未命名工具"}"
                : $"{interaction.SourceName}：{interaction.Questions.Count} 个问题待回答",
            () => SafeUi(() => { if (!overlay.IsDisposed) { overlay.Show(); overlay.BringToFront(); } }),
            requireInteraction: true);
    }

    private async Task SubmitInteractionDecisionAsync(DshPendingInteraction interaction, DshInteractionDecision decision)
    {
        try { await _interactions.SubmitAsync(interaction, decision); }
        catch (Exception ex)
        {
            SafeUi(() => _notifications.Show("未能提交 Agent 回答", ex.Message, ShowPendingInteraction, requireInteraction: true));
            throw;
        }
    }

    private void ShowPendingInteraction()
    {
        if (_interactionOverlay is { IsDisposed: false } overlay)
        {
            overlay.Show();
            overlay.BringToFront();
            return;
        }
        if (_interactions.PendingCount > 0)
            _notifications.Show("Agent 请求排队中", $"还有 {_interactions.PendingCount} 个请求等待显示。", null, requireInteraction: true);
    }

    /// <summary>更新托盘 ToolTip 反映宿主状态。</summary>
    private void UpdateTrayStatus(HostState s)
    {
        var tip = s switch
        {
            HostState.Running => "DeepSeek Harness · " + (IsRemote ? "远端已连接" : _host is HostSupervisor { IsAttached: true } ? "已连接外部实例" : "运行中"),
            HostState.Starting => "DeepSeek Harness · 启动中…",
            HostState.Failed => "DeepSeek Harness · 异常",
            _ => "DeepSeek Harness",
        };
        if (tip.Length > 63) tip = tip[..63];
        _tray.Text = tip;
    }

    /// <summary>
    /// 关闭窗口：默认隐藏到托盘（宿主保持运行）；设置 CloseExits 时停止宿主并退出。
    /// 托盘「退出」始终真正停止。
    /// </summary>
    public bool HasVisibleWindows()
    {
        if (Visible && WindowState != FormWindowState.Minimized && ShowInTaskbar && Opacity > 0.01) return true;
        return HasVisibleWindowsExceptMain();
    }

    public bool HasVisibleWindowsExceptMain()
    {
        if (_remoteWindows.Any(w => w.Visible && !w.IsDisposed)) return true;
        if (_managerWindows.Any(w => w.Visible && !w.IsDisposed)) return true;
        if (_settingsWindow is { Visible: true, IsDisposed: false }) return true;
        if (_launcherModal is { Visible: true, IsDisposed: false }) return true;
        return false;
    }

    internal void OnChildWindowClosed()
    {
        if (_quitting) return;
        if (_settings.CloseExits && !HasVisibleWindows())
        {
            OnQuit();
        }
    }

    /// <summary>
    /// 关闭窗口：默认隐藏到托盘（宿主保持运行）；设置 CloseExits 时停止宿主并退出。
    /// 托盘「退出」始终真正停止。
    /// </summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (!_quitting) SaveWindowStateFor(this, ConnectionManager.IdOf(_current));
        if (_quitting)
        {
            // The second close pass is raised by OnQuit after asynchronous cleanup.
            e.Cancel = false;
            return;
        }
        if (!_settings.CloseExits)
        {
            e.Cancel = true;
            Hide();
            // 最小化到托盘保持静默，不发送系统通知。
            return;
        }

        // CloseExits is true
        if (HasVisibleWindowsExceptMain())
        {
            e.Cancel = true;
            Hide();
            return;
        }

        e.Cancel = true;
        if (IsHandleCreated) BeginInvoke(new Action(OnQuit));
        else _ = OnQuitAsync();
    }

    private string TrayLabel(string label, string id)
    {
        var shortcut = LauncherShortcuts.Get(_settings.Shortcuts, id);
        return shortcut.Length == 0 ? label : $"{label}  ({shortcut})";
    }

    private void BuildTrayMenuEntries()
    {
        _trayMenuEntries.Clear();
        _trayMenuEntries.Add(new TrayMenuEntry("本地 DSH", ShowMainWindow));
        _trayMenuEntries.Add(new TrayMenuEntry(TrayLabel("选择连接…", "connections"), ShowConnectionPicker));
        _trayMenuEntries.Add(new TrayMenuEntry(string.Empty, separator: true));

        var sshList = _connections.Connections.OfType<SshConnection>().ToList();
        if (sshList.Count > 0)
        {
            foreach (var sc in sshList)
            {
                var conn = sc;
                var isDefault = _settings.StartupMode == AppSettings.StartupModeSsh &&
                                string.Equals(_settings.DefaultConnection, conn.Config.Name, StringComparison.OrdinalIgnoreCase);
                var label = "SSH: " + conn.DisplayName + (isDefault ? " [默认]" : "");
                _trayMenuEntries.Add(new TrayMenuEntry(label, () => ShowOrOpenRemoteWindow(conn)));
            }
            _trayMenuEntries.Add(new TrayMenuEntry(string.Empty, separator: true));
        }

        _trayMenuEntries.Add(new TrayMenuEntry(TrayLabel("重启宿主", "restart"), () => _ = RestartHostAsync()));
        _trayMenuEntries.Add(new TrayMenuEntry(string.Empty, separator: true));
        _trayMenuEntries.Add(new TrayMenuEntry(TrayLabel("日志", "logs"), () => ShowLogForm(null, null, ResolveActiveLogSourceId())));
        _trayMenuEntries.Add(new TrayMenuEntry(TrayLabel("插件管理", "plugins"), () => ShowPluginsForm(_connections.Local, null)));
        _trayMenuEntries.Add(new TrayMenuEntry(TrayLabel("设置", "settings"), () => ShowSettingsForm(null)));
        _trayMenuEntries.Add(new TrayMenuEntry(TrayLabel("dsh-manager", "manager"), () => _ = ShowManagerAsync(owner: null)));
        _trayMenuEntries.Add(new TrayMenuEntry(string.Empty, separator: true));
        _trayMenuEntries.Add(new TrayMenuEntry("更新 dsh…", () => _ = UpdateDshAsync()));
        _trayMenuEntries.Add(new TrayMenuEntry(string.Empty, separator: true));
        _trayMenuEntries.Add(new TrayMenuEntry(TrayLabel("退出", "quit"), OnQuit));
    }

    private void ShowTrayMenu()
    {
        if (_quitting || IsDisposed) return;
        SafeUi(() =>
        {
            if (_trayMenuWindow is { IsDisposed: false })
            {
                _trayMenuWindow.Close();
                _trayMenuWindow = null;
                return;
            }
            BuildTrayMenuEntries();
            var menu = new ThemedTrayMenuWindow(_trayMenuEntries, ThemeHelper.CurrentPagePalette);
            _trayMenuWindow = menu;
            menu.FormClosed += (_, _) =>
            {
                if (ReferenceEquals(_trayMenuWindow, menu)) _trayMenuWindow = null;
            };
            menu.ShowAt(Cursor.Position);
        });
    }

    private async void OnQuit() => await OnQuitAsync();

    private async Task OnQuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        _trayMenuWindow?.Close();
        _trayMenuWindow = null;
        _tray.Visible = false;
        foreach (var c in _connections.Connections) { try { await c.StopAsync(); } catch { } }
        try { await _managerAgent.DisposeAsync(); } catch { }
        try { await _interactions.DisposeAsync(); } catch { }
        _appContext?.RequestExit();
        Application.Exit();
    }

    private string GetHostFailureMessage(Exception ex) => FormatConnectionFailure(_host, ex);

    internal static string FormatConnectionFailure(IDshConnection connection, Exception ex)
    {
        var detail = (connection as HostSupervisor)?.LastFailureDetails;
        var message = string.IsNullOrWhiteSpace(detail) ? ex.Message : detail;
        if (string.IsNullOrWhiteSpace(detail))
        {
            var tail = ReadLogTail(connection.LogFile, 80);
            if (!string.IsNullOrWhiteSpace(tail)) message += "\n\n最近启动日志：\n" + tail;
        }
        if (!message.Contains(connection.LogFile, StringComparison.OrdinalIgnoreCase))
            message += "\n\n完整日志：" + connection.LogFile;
        return message;
    }

    private static string ReadLogTail(string path, int maxLines)
    {
        try
        {
            if (!File.Exists(path)) return "";
            var lines = File.ReadAllLines(path);
            return string.Join(Environment.NewLine, lines.TakeLast(maxLines));
        }
        catch { return ""; }
    }

    private void SafeUi(Action action)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(action);
        else action();
    }
}