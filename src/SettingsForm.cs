using System.Drawing;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DshLauncher;

/// <summary>
/// 独立设置窗口：窗口仅承载 WebView2，全部 Launcher 设置 UI 由 HTML/CSS/JavaScript 渲染，
/// 不嵌入或覆盖 dsh 的 Web UI。
/// </summary>
public sealed class SettingsForm : Form
{
    private readonly AppSettings _settings;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private SettingsDraft? _draft;
    private bool _closing;
    private ThemeHelper.Palette _palette = ThemeHelper.CurrentPagePalette;

    public SettingsForm(AppSettings settings)
    {
        _settings = settings;
        Text = "DshLauncher 设置";
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = true;
        LauncherIconTheme.Attach(this);

        var cursor = Cursor.Position;
        var dpi = UiScale.GetDpiForPoint(cursor);
        var area = Screen.FromPoint(cursor).WorkingArea;
        ApplyWindowBounds(dpi, area, resizeToDefault: true);

        // WebView2 displays this color before its first document paints. Keep it aligned with dsh's dark surface.
        BackColor = _palette.WindowBack;
        _web.BackColor = BackColor;
        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);
        DpiChanged += (_, e) => ApplyWindowBounds(e.DeviceDpiNew, Screen.FromHandle(Handle).WorkingArea, resizeToDefault: false);
        FormClosing += (_, _) => _closing = true;
        FormClosed += (_, _) => ThemeHelper.PagePaletteChanged -= OnPagePaletteChanged;
        Shown += async (_, _) => { CenterInWorkArea(); await InitializeAsync(); };
    }

    private void ApplyWindowBounds(int dpi, Rectangle area, bool resizeToDefault)
    {
        var minW = Math.Min(UiScale.Px(720, dpi), Math.Max(480, area.Width - UiScale.Px(32, dpi)));
        var minH = Math.Min(UiScale.Px(500, dpi), Math.Max(380, area.Height - UiScale.Px(32, dpi)));
        var maxW = Math.Max(minW, area.Width - UiScale.Px(32, dpi));
        var maxH = Math.Max(minH, area.Height - UiScale.Px(32, dpi));
        MinimumSize = new Size(minW, minH);
        MaximumSize = new Size(maxW, maxH);
        if (resizeToDefault)
        {
            Width = Math.Clamp(UiScale.Px(960, dpi), minW, maxW);
            Height = Math.Clamp(UiScale.Px(680, dpi), minH, maxH);
        }
    }

    private void CenterInWorkArea()
    {
        var area = Owner is { IsDisposed: false, Visible: true }
            ? Screen.FromHandle(Owner.Handle).WorkingArea
            : Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ThemeHelper.PagePaletteChanged += OnPagePaletteChanged;
        ApplyWindowPalette(_palette);
    }

    private async Task InitializeAsync()
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DshLauncher", "WebView2", "settings");
            var environment = await CoreWebView2Environment.CreateAsync(null, directory);
            if (_closing || IsDisposed) return;
            await _web.EnsureCoreWebView2Async(environment);
            if (_closing || IsDisposed) return;
            var core = _web.CoreWebView2 ?? throw new InvalidOperationException("WebView2 初始化失败");
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.WebMessageReceived += (_, message) => HandleWebMessage(message.TryGetWebMessageAsString());
            core.NavigationCompleted += (_, _) => ApplyWebPalette();
            core.NavigateToString(BuildDocument());
        }
        catch (Exception ex)
        {
            if (_closing || IsDisposed) return;
            MessageBox.Show(this, "无法显示设置窗口：" + ex.Message, "初始化失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        ThemeHelper.PagePaletteChanged -= OnPagePaletteChanged;
        base.OnHandleDestroyed(e);
    }

    private void OnPagePaletteChanged(ThemeHelper.Palette palette)
    {
        _palette = palette;
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(() => ApplyWindowPalette(palette));
        else ApplyWindowPalette(palette);
    }

    private void ApplyWindowPalette(ThemeHelper.Palette palette)
    {
        _palette = palette;
        BackColor = palette.WindowBack;
        _web.BackColor = palette.WindowBack;
        _web.DefaultBackgroundColor = palette.WindowBack;
        if (IsHandleCreated)
        {
            ThemeHelper.ApplyWindowTheme(Handle, palette.WindowBack.GetBrightness() < 0.55f);
            ThemeHelper.ApplyTitleBarPalette(Handle, palette);
        }
        WebThemeBridge.Apply(_web, _palette);
    }

    private void ApplyWebPalette() => WebThemeBridge.Apply(_web, _palette);

    /// <summary>由 MainForm 在 DialogResult.OK 后调用，保持既有的保存和应用顺序。</summary>
    public void Apply()
    {
        if (_draft == null) return;
        var oldManagerUrl = _settings.Manager.ServerUrl;
        _settings.Shortcuts = _draft.Shortcuts;
        _settings.AttachPort = _draft.AttachPort;
        _settings.WorkingDirectory = string.IsNullOrWhiteSpace(_draft.WorkingDirectory) ? null : _draft.WorkingDirectory.Trim();
        _settings.CloseExits = _draft.CloseExits;
        _settings.AutoStart = _draft.AutoStart;
        _settings.OpenLinksInWebView = _draft.OpenLinksInWebView;
        _settings.HandleAgentQuestions = _draft.HandleAgentQuestions;
        _settings.InterceptNativeFilePicker = _draft.InterceptNativeFilePicker;
        _settings.StartupMode = AppSettings.NormalizeStartupMode(_draft.StartupMode);
        _settings.DefaultConnection = _draft.DefaultConnection;
        _settings.Manager.Enabled = _draft.Manager.Enabled;
        _settings.Manager.ServerUrl = _draft.Manager.ServerUrl?.Trim() ?? "";
        _settings.Manager.AgentName = _draft.Manager.AgentName?.Trim() ?? "";
        _settings.Manager.PairingCode = _draft.Manager.PairingCode?.Trim() ?? "";
        if (!string.Equals(oldManagerUrl, _settings.Manager.ServerUrl, StringComparison.OrdinalIgnoreCase))
        {
            _settings.Manager.AgentId = "";
            _settings.Manager.AgentToken = "";
        }
        _settings.Save();
        _settings.ApplyAutoStart();
    }

    private void HandleWebMessage(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (!string.Equals(TextOf(root, "type"), "settings", StringComparison.Ordinal)) return;
            var action = TextOf(root, "action");
            var payload = root.TryGetProperty("payload", out var value) ? value : default;
            switch (action)
            {
                case "cancel":
                    Close();
                    break;
                case "save":
                    SaveDraft(payload);
                    break;
                case "browse-directory":
                    BrowseDirectory();
                    break;
                case "browse-key":
                    BrowseKey();
                    break;
                case "ssh-save":
                    SaveSsh(payload);
                    break;
                case "ssh-delete":
                    DeleteSsh(payload);
                    break;
                case "ssh-test":
                    _ = TestSshAsync(payload);
                    break;
                case "ssh-generate-key":
                    GenerateSshKey(payload);
                    break;
                case "ssh-copy-public-key":
                    CopySshPublicKey(payload);
                    break;
            }
        }
        catch (Exception ex)
        {
            Notify("error", ex.Message);
        }
    }

    private void SaveDraft(JsonElement payload)
    {
        var draft = JsonSerializer.Deserialize<SettingsDraft>(payload.GetRawText(), JsonOptions);
        if (draft == null) { Notify("error", "设置内容无效。"); return; }
        if (draft.AttachPort < 0 || draft.AttachPort > 65535) { Notify("error", "attach 端口必须在 0 到 65535 之间。"); return; }
        draft.Shortcuts ??= new();
        if (!LauncherShortcuts.Validate(draft.Shortcuts, out var shortcutError)) { Notify("error", shortcutError); return; }
        _draft = draft;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void BrowseDirectory()
    {
        using var dialog = new FolderBrowserDialog { Description = "选择宿主进程的工作目录" };
        if (dialog.ShowDialog(this) == DialogResult.OK) Execute("window.__settingsSetWorkingDirectory(" + JsonSerializer.Serialize(dialog.SelectedPath) + ");");
    }

    private void BrowseKey()
    {
        using var dialog = new OpenFileDialog { Title = "选择 SSH 私钥", Filter = "私钥文件 (*.pem;*.key;*)|*.pem;*.key;*|所有文件 (*.*)|*.*" };
        if (dialog.ShowDialog(this) == DialogResult.OK) Execute("window.__settingsSetSshKey(" + JsonSerializer.Serialize(dialog.FileName) + ");");
    }

    private void SaveSsh(JsonElement payload)
    {
        var item = JsonSerializer.Deserialize<SshEditPayload>(payload.GetRawText(), JsonOptions);
        if (item?.Config == null || string.IsNullOrWhiteSpace(item.Config.Host) || string.IsNullOrWhiteSpace(item.Config.User))
        {
            Notify("error", "SSH 主机和用户名不能为空。");
            return;
        }
        var config = new SshConnectionConfig
        {
            Name = string.IsNullOrWhiteSpace(item.Config.Name) ? $"{item.Config.User.Trim()}@{item.Config.Host.Trim()}" : item.Config.Name.Trim(),
            Host = item.Config.Host.Trim(),
            User = item.Config.User.Trim(),
            Port = item.Config.Port > 0 ? item.Config.Port : 22,
            LocalPort = Math.Max(0, item.Config.LocalPort),
            RemotePort = Math.Max(0, item.Config.RemotePort),
            KeyPath = item.Config.KeyPath?.Trim() ?? "",
            Password = item.Config.AuthMethod == "password" ? item.Config.Password : null,
            AuthMethod = item.Config.AuthMethod == "password" ? "password" : "key",
            RemoteNode = item.Config.RemoteNode?.Trim() ?? "",
            RemoteDshBin = item.Config.RemoteDshBin?.Trim() ?? "",
            StopRemoteOnClose = item.Config.StopRemoteOnClose,
            AutoConnect = item.Config.AutoConnect,
        };
        if (item.Index >= 0 && item.Index < _settings.SshConnections.Count) _settings.SshConnections[item.Index] = config;
        else _settings.SshConnections.Add(config);
        _settings.Save(); // SSH 管理保持既有的立即持久化语义。
        RefreshSsh(config.Name, item.Index >= 0 ? "已更新 SSH 连接。" : "已添加 SSH 连接。");
    }

    private void DeleteSsh(JsonElement payload)
    {
        var index = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("index", out var item) && item.TryGetInt32(out var value) ? value : -1;
        if (index < 0 || index >= _settings.SshConnections.Count) return;
        _settings.SshConnections.RemoveAt(index);
        _settings.Save();
        RefreshSsh(null, "已删除 SSH 连接。");
    }

    private void GenerateSshKey(JsonElement payload)
    {
        var requestedPath = TextOf(payload, "path");
        var overwrite = payload.TryGetProperty("overwrite", out var overwriteValue) && overwriteValue.ValueKind is JsonValueKind.True;
        var keyPath = string.IsNullOrWhiteSpace(requestedPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_ed25519")
            : requestedPath.Trim();
        if (File.Exists(keyPath) && !overwrite)
        {
            Notify("confirm-key-overwrite", keyPath);
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
            var start = new System.Diagnostics.ProcessStartInfo("ssh-keygen") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-t"); start.ArgumentList.Add("ed25519"); start.ArgumentList.Add("-f"); start.ArgumentList.Add(keyPath); start.ArgumentList.Add("-N"); start.ArgumentList.Add(""); start.ArgumentList.Add("-q");
            using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("无法启动 ssh-keygen");
            process.WaitForExit(30000);
            if (process.ExitCode != 0 || !File.Exists(keyPath)) throw new InvalidOperationException("密钥生成失败，请检查 ssh-keygen 是否可用。");
            Execute("window.__settingsSetSshKey(" + JsonSerializer.Serialize(keyPath) + ");");
            Notify("info", "密钥已生成；请将同名 .pub 文件添加到服务器的 authorized_keys。");
        }
        catch (Exception ex) { Notify("error", ex.Message); }
    }

    private void CopySshPublicKey(JsonElement payload)
    {
        var keyPath = TextOf(payload, "path")?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(keyPath)) { Notify("error", "请先填写或生成私钥路径。"); return; }
        var publicPath = keyPath.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ? keyPath : keyPath + ".pub";
        try
        {
            if (!File.Exists(publicPath)) throw new FileNotFoundException("未找到公钥文件，请先生成密钥。", publicPath);
            Clipboard.SetText(File.ReadAllText(publicPath).Trim());
            Notify("info", "公钥已复制到剪贴板。");
        }
        catch (Exception ex) { Notify("error", ex.Message); }
    }

    private async Task TestSshAsync(JsonElement payload)
    {
        var config = JsonSerializer.Deserialize<SshConnectionConfig>(payload.GetRawText(), JsonOptions);
        if (config == null || string.IsNullOrWhiteSpace(config.Host) || string.IsNullOrWhiteSpace(config.User))
        {
            Notify("error", "请先填写 SSH 主机和用户名。");
            return;
        }
        try
        {
            var result = await new SshConnection(config).TestConnectionAsync();
            Execute("window.__settingsSshTestResult(" + JsonSerializer.Serialize(result) + ");");
        }
        catch (Exception ex)
        {
            Execute("window.__settingsSshTestResult(" + JsonSerializer.Serialize("测试失败：" + ex.Message) + ");");
        }
    }

    private void RefreshSsh(string? selectedName, string notice)
    {
        var payload = JsonSerializer.Serialize(new { connections = _settings.SshConnections, selectedName, notice }, JsonOptions);
        Execute("window.__settingsRefreshSsh(" + JsonSerializer.Serialize(payload) + ");");
    }

    private void Notify(string kind, string text) => Execute("window.__settingsNotice(" + JsonSerializer.Serialize(kind) + "," + JsonSerializer.Serialize(text) + ");");
    private void Execute(string script) { if (_web.CoreWebView2 != null) _ = _web.CoreWebView2.ExecuteScriptAsync(script); }
    private static string? TextOf(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private string BuildDocument()
    {
        var data = new
        {
            shortcuts = LauncherShortcuts.Actions.Select(a => new { a.Id, a.Label, current = LauncherShortcuts.Get(_settings.Shortcuts, a.Id), defaultValue = a.Default }),
            attachPort = _settings.AttachPort,
            workingDirectory = _settings.WorkingDirectory ?? "",
            closeExits = _settings.CloseExits,
            autoStart = _settings.AutoStart,
            openLinksInWebView = _settings.OpenLinksInWebView,
            handleAgentQuestions = _settings.HandleAgentQuestions,
            interceptNativeFilePicker = _settings.InterceptNativeFilePicker,
            startupMode = _settings.StartupMode,
            defaultConnection = _settings.DefaultConnection ?? "",
            dshHome = Environment.GetEnvironmentVariable("DSH_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh"),
            manager = new { _settings.Manager.Enabled, _settings.Manager.ServerUrl, _settings.Manager.AgentName, _settings.Manager.PairingCode, status = string.IsNullOrWhiteSpace(_settings.Manager.AgentId) ? "尚未配对" : "已配对：" + _settings.Manager.AgentId },
            connections = _settings.SshConnections,
            sshHosts = SshConfigParser.ParseHosts(),
            version = VersionHelper.Current,
        };
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, JsonOptions)));
        return Html.Replace("__PAYLOAD__", encoded, StringComparison.Ordinal);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
    private sealed class SettingsDraft
    {
        public Dictionary<string, string> Shortcuts { get; set; } = new();
        public int AttachPort { get; set; }
        public string? WorkingDirectory { get; set; }
        public bool CloseExits { get; set; }
        public bool AutoStart { get; set; }
        public bool OpenLinksInWebView { get; set; }
        public bool HandleAgentQuestions { get; set; }
        public bool InterceptNativeFilePicker { get; set; }
        public string StartupMode { get; set; } = AppSettings.StartupModeLocal;
        public string? DefaultConnection { get; set; }
        public ManagerDraft Manager { get; set; } = new();
    }
    private sealed class ManagerDraft { public bool Enabled { get; set; } public string? ServerUrl { get; set; } public string? AgentName { get; set; } public string? PairingCode { get; set; } }
    private sealed class SshEditPayload { public int Index { get; set; } = -1; public SshConnectionConfig? Config { get; set; } }

    private const string Html = """
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><style>
:root{
  color-scheme:dark;
  --bg:#16181d;--bg-glow:rgba(96,205,255,.11);--surface:#1f2229;--surface-2:#282c35;--surface-hover:#323744;
  --text:#f3f4f6;--text-muted:#9ca3af;--border:rgba(255,255,255,.10);--border-strong:rgba(255,255,255,.18);
  --inner-highlight:rgba(255,255,255,.045);--shadow-card:0 8px 24px rgba(0,0,0,.22);
  --accent:#60cdff;--accent-text:#062033;--accent-soft:rgba(96,205,255,.15);
  --danger:#f87171;--danger-soft:rgba(248,113,113,.14);
  --success:#4ade80;--success-soft:rgba(74,222,128,.14);
}
*{box-sizing:border-box}
html,body{margin:0;height:100%;background:var(--bg);color:var(--text);font:13.5px/1.45 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;font-variant-numeric:tabular-nums}
.app{min-height:100vh;display:grid;grid-template-columns:208px minmax(0,1fr)}
aside{position:sticky;top:0;height:100vh;padding:18px 12px;background:var(--surface);border-right:1px solid var(--border);display:flex;flex-direction:column;gap:16px}
.brand-row{display:flex;align-items:center;gap:9px;padding:4px 8px}
.brand-mark{width:28px;height:28px;border-radius:8px;display:grid;place-items:center;background:var(--accent-soft);color:var(--accent);border:1px solid color-mix(in srgb,var(--accent) 26%,transparent)}
.brand{color:var(--text);font-size:12.5px;font-weight:700;letter-spacing:.04em}
.nav{display:flex;flex-direction:column;gap:3px}
.nav a{position:relative;display:flex;align-items:center;gap:9px;padding:8px 11px;border-radius:8px;color:var(--text-muted);text-decoration:none;font-size:13px;font-weight:500;transition:all .14s}
.nav a:hover{background:var(--surface-hover);color:var(--text)}
.nav a.active{background:var(--accent-soft);color:var(--accent);font-weight:600}
.nav a.active:before{content:"";position:absolute;left:0;top:7px;bottom:7px;width:3px;border-radius:99px;background:var(--accent)}
main{min-width:0;display:flex;flex-direction:column;background-image:radial-gradient(ellipse at 50% -10%,var(--bg-glow),transparent 58%)}
.header{padding:20px 28px 16px;border-bottom:1px solid var(--border);backdrop-filter:blur(10px)}
h1{font-size:20px;font-weight:650;letter-spacing:-.015em;line-height:1.25;margin:0 0 4px}
.subtitle{margin:0;color:var(--text-muted);font-size:12.5px}
.content{max-width:820px;padding:18px 28px 86px;display:flex;flex-direction:column;gap:14px}
.card{scroll-margin-top:16px;padding:16px 18px;border:1px solid var(--border);border-radius:12px;background:var(--surface);box-shadow:inset 0 1px 0 var(--inner-highlight),var(--shadow-card)}
.card h2{margin:0 0 3px;font-size:15px;font-weight:650;letter-spacing:-.01em}
.card>p{margin:0 0 12px;color:var(--text-muted);font-size:12.5px}
.row{display:grid;grid-template-columns:168px minmax(0,1fr);gap:14px;padding:12px 0;border-top:1px solid var(--border);align-items:start}
.row:first-of-type{border-top:0;padding-top:4px}
.row:last-of-type{padding-bottom:2px}
.label{padding-top:6px;font-weight:600;font-size:13px}
.hint{margin:5px 0 0;color:var(--text-muted);font-size:12px}
.inline{display:flex;flex-wrap:wrap;gap:8px;align-items:center}
.inline input{flex:1;min-width:140px}
.stack{display:flex;flex-direction:column;gap:8px}
input,select{width:100%;height:33px;padding:0 10px;border:1px solid var(--border-strong);border-radius:8px;background:var(--bg);color:var(--text);font:inherit;outline:none;transition:border-color .14s,box-shadow .14s}
input:focus,select:focus{border-color:var(--accent);box-shadow:0 0 0 3px var(--accent-soft)}
input[type=radio]{width:15px;height:15px;flex:0 0 15px;margin:0;accent-color:var(--accent)}
code{font-family:"Cascadia Code","Consolas",monospace;font-size:12px;padding:2px 7px;border-radius:6px;background:var(--bg);border:1px solid var(--border)}
.switch-line{display:flex;align-items:center;justify-content:space-between;gap:14px;min-height:30px;cursor:pointer;font-size:13px}
.switch{position:relative;width:36px;height:20px;flex:0 0 36px;display:inline-block}
.switch input{opacity:0;width:0;height:0;position:absolute}
.slider{position:absolute;inset:0;border-radius:999px;background:var(--surface-2);border:1px solid var(--border-strong);transition:all .16s}
.slider:before{content:"";position:absolute;width:14px;height:14px;left:2px;top:2px;border-radius:50%;background:var(--text-muted);transition:all .16s}
.switch input:checked + .slider{background:var(--accent);border-color:var(--accent)}
.switch input:checked + .slider:before{transform:translateX(16px);background:var(--accent-text)}
.radio-card{display:flex;gap:10px;align-items:center;padding:9px 12px;border-radius:9px;border:1px solid var(--border);background:var(--bg);cursor:pointer;font-size:13px;transition:all .14s}
.radio-card:hover{border-color:var(--border-strong)}
.shortcut-box{max-width:210px;font-family:"Cascadia Code","Consolas",monospace;font-size:12.5px;text-align:center;letter-spacing:.02em}
.button{display:inline-flex;align-items:center;justify-content:center;gap:6px;border:1px solid var(--border-strong);border-radius:8px;background:var(--surface-2);color:var(--text);height:33px;padding:0 12px;font:inherit;font-size:13px;font-weight:500;cursor:pointer;white-space:nowrap;transition:all .14s}
.button:hover{border-color:var(--accent);background:var(--surface-hover)}
.button.primary{background:var(--accent);border-color:var(--accent);color:var(--accent-text);font-weight:650}
.button.primary:hover{filter:brightness(1.07)}
.button.danger{color:var(--danger)}
.button.danger:hover{border-color:var(--danger);background:var(--danger-soft)}
.badge{display:inline-flex;align-items:center;gap:6px;height:22px;padding:0 10px;border-radius:999px;font-size:11.5px;font-weight:600;background:var(--surface-2);color:var(--text-muted)}
.badge.success{background:var(--success-soft);color:var(--success)}
.dot{width:6px;height:6px;border-radius:50%;background:currentColor}
.ssh-list{display:flex;flex-direction:column;gap:8px}
.ssh-item{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:11px 13px;border:1px solid var(--border);border-radius:10px;background:var(--bg)}
.ssh-name{font-weight:650;font-size:13.5px}
.ssh-meta{color:var(--text-muted);font-size:12px;margin-top:2px;font-family:"Cascadia Code","Consolas",monospace}
.footer{position:fixed;z-index:2;right:0;bottom:0;left:208px;display:flex;justify-content:flex-end;gap:8px;padding:12px 28px;background:color-mix(in srgb,var(--bg) 88%,transparent);border-top:1px solid var(--border);backdrop-filter:blur(12px)}
.notice{position:fixed;right:20px;bottom:68px;z-index:20;max-width:380px;padding:9px 13px;border:1px solid var(--border-strong);border-radius:9px;background:var(--surface-2);color:var(--text);font-size:12.5px;box-shadow:0 12px 32px rgba(0,0,0,.38)}
.notice.error{border-color:var(--danger);color:var(--danger)}
.modal{position:fixed;z-index:10;inset:0;display:grid;place-items:center;padding:16px;background:rgba(0,0,0,.60);backdrop-filter:blur(4px)}
.modal[hidden]{display:none}
.dialog{width:min(640px,100%);max-height:calc(100vh - 32px);overflow:auto;padding:18px 20px;border:1px solid var(--border-strong);border-radius:14px;background:var(--surface);box-shadow:inset 0 1px 0 var(--inner-highlight),0 24px 70px rgba(0,0,0,.55)}
.dialog h2{margin:0 0 14px;font-size:16px;font-weight:650}
.dialog-grid{display:grid;grid-template-columns:1fr 1fr;gap:10px 12px}
.field{display:flex;flex-direction:column;gap:5px;font-size:12px;color:var(--text-muted);font-weight:500}
.field.full{grid-column:1/-1}
.dialog-actions{display:flex;justify-content:flex-end;gap:8px;margin-top:16px}
::-webkit-scrollbar{width:8px;height:8px}
::-webkit-scrollbar-track{background:transparent}
::-webkit-scrollbar-thumb{background:var(--surface-hover);border-radius:999px}
@media(max-width:680px){.app{display:block}aside{display:none}.header,.content{padding-left:16px;padding-right:16px}.footer{left:0;padding:10px 16px}.row{grid-template-columns:1fr}.label{padding-top:0}.dialog-grid{grid-template-columns:1fr}}
</style></head><body><div class="app"><aside><div class="brand-row"><div class="brand-mark"><svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M12 2 3 7v10l9 5 9-5V7l-9-5Z"/><path d="m3 7 9 5 9-5"/></svg></div><div class="brand">DSHLAUNCHER</div></div><nav class="nav" id="nav"><a href="#general" class="active">常规</a><a href="#experience">启动与交互</a><a href="#shortcuts">快捷键</a><a href="#ssh">SSH 连接</a><a href="#manager">dsh-manager</a><a href="#about">关于</a></nav></aside><main><header class="header"><h1>设置</h1><p class="subtitle">全局设置在点击保存后生效；SSH 连接增删改会立即持久化。</p></header><div class="content" id="content"></div></main></div><footer class="footer"><button class="button" id="cancel">取消</button><button class="button primary" id="save">保存更改</button></footer><div id="notice" class="notice" hidden></div><div id="sshModal" class="modal" hidden><form class="dialog" id="sshForm"><h2 id="sshTitle">新增 SSH 连接</h2><input id="sshIndex" type="hidden" value="-1"><div class="dialog-grid"><label class="field full">导入系统 SSH 配置<div class="inline"><select id="sshImport"></select><button class="button" type="button" id="sshImportApply">导入</button></div></label><label class="field full">名称<input id="sshName" placeholder="留空将使用 user@host"></label><label class="field">主机<input id="sshHost" required></label><label class="field">端口<input id="sshPort" type="number" min="1" value="22"></label><label class="field">用户名<input id="sshUser" required></label><label class="field">认证方式<select id="sshAuth"><option value="key">密钥认证</option><option value="password">密码认证</option></select></label><label class="field full" id="sshKeyField">私钥路径<div class="inline"><input id="sshKey"><button class="button" type="button" id="browseKey">浏览…</button><button class="button" type="button" id="sshGenerateKey">生成密钥</button><button class="button" type="button" id="sshCopyPublicKey">复制公钥</button></div></label><label class="field full" id="sshPwdField" hidden>密码<input id="sshPassword" type="password"></label><label class="field">本地转发端口<input id="sshLocalPort" type="number" min="0" value="0"></label><label class="field">远端 dsh 端口<input id="sshRemotePort" type="number" min="0" value="0"></label><label class="field">远端 Node 路径<input id="sshRemoteNode" placeholder="留空自动探测"></label><label class="field">远端 dsh 路径<input id="sshRemoteDshBin" placeholder="留空自动探测"></label><div class="field full"><label class="switch-line"><span>关闭 Launcher 时停止本连接启动的远端 dsh</span><span class="switch"><input id="sshStop" type="checkbox" checked><span class="slider"></span></span></label></div><div class="field full"><label class="switch-line"><span>启动 Launcher 时自动连接</span><span class="switch"><input id="sshAuto" type="checkbox" checked><span class="slider"></span></span></label></div></div><p class="hint" id="sshTestResult"></p><div class="dialog-actions"><button class="button" type="button" id="sshTest">测试连接</button><button class="button" type="button" id="sshClose">取消</button><button class="button primary" type="submit">保存 SSH 连接</button></div></form></div><script>
const raw=atob('__PAYLOAD__'),data=JSON.parse(new TextDecoder().decode(Uint8Array.from(raw,c=>c.charCodeAt(0)))),content=document.querySelector('#content'),$=s=>document.querySelector(s),send=(action,payload={})=>chrome.webview.postMessage(JSON.stringify({type:'settings',action,payload}));let connections=data.connections||[],noticeTimer;
const esc=v=>String(v??'').replace(/[&<>'"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;',"'":'&#39;','"':'&quot;'}[c]));
const ver=v=>{v=String(v??'').trim();return v?(/^v/i.test(v)?v:'v'+v):'';};
const sw=(id,v,text)=>'<label class="switch-line"><span>'+text+'</span><span class="switch"><input id="'+id+'" type="checkbox" '+(v?'checked':'')+'><span class="slider"></span></span></label>';
const input=(id,v,type='text')=>'<input id="'+id+'" type="'+type+'" value="'+esc(v)+'">';
function page(){let m=data.manager||{};content.innerHTML='<section class="card" id="general"><h2>常规</h2><p>本机 dsh 的启动与工作区行为。</p><div class="row"><div class="label">attach 端口</div><div>'+input('port',data.attachPort,'number')+'<p class="hint">0 = 仅 spawn 模式，不探测已有实例。</p></div></div><div class="row"><div class="label">工作目录</div><div class="inline">'+input('wd',data.workingDirectory)+'<button class="button" id="browseDir">浏览…</button></div></div><div class="row"><div class="label">链接打开方式</div><div>'+sw('links',data.openLinksInWebView,'在 Launcher 内的新窗口中打开外部链接')+'<p class="hint">关闭时使用系统默认浏览器打开。</p></div></div><div class="row"><div class="label">文件选择器</div><div>'+sw('picker',data.interceptNativeFilePicker,'使用 Launcher 文件选择器拦截 dsh 原生选择器')+'<p class="hint">支持本地 Windows 与 SSH Linux 路径；关闭后由 dsh 使用原生选择器。</p></div></div></section><section class="card" id="experience"><h2>启动与交互</h2><p>控制启动目标、关闭行为、开机自启与 Agent 浮窗。</p><div class="row"><div class="label">启动目标</div><div><select id="startupTarget"></select><p class="hint">若本机未安装 dsh，建议选择远程连接或连接选择器。</p></div></div><div class="row"><div class="label">关闭行为</div><div class="stack"><label class="radio-card"><input type="radio" name="close" value="tray" '+(!data.closeExits?'checked':'')+'><span>隐藏到托盘，dsh 服务保持运行（推荐）</span></label><label class="radio-card"><input type="radio" name="close" value="exit" '+(data.closeExits?'checked':'')+'><span>停止服务并退出</span></label></div></div><div class="row"><div class="label">开机自启</div><div>'+sw('auto',data.autoStart,'登录 Windows 时自动启动 DshLauncher')+'</div></div><div class="row"><div class="label">Agent 交互浮窗</div><div>'+sw('agentQuestions',data.handleAgentQuestions,'同时显示 Launcher 的提问与权限确认浮窗')+'<p class="hint">dsh 原生 Web UI 始终可用；关闭后仅隐藏 Launcher 浮窗与系统通知。</p></div></div></section><section class="card" id="shortcuts"><h2>快捷键</h2><p>仅在 Launcher 窗口聚焦时生效。点击输入框并按组合键；禁用后可通过菜单操作。</p>'+data.shortcuts.map(a=>'<div class="row"><div class="label">'+esc(a.label)+'</div><div class="inline"><input readonly class="shortcut-box" aria-label="'+esc(a.label)+'快捷键" data-shortcut="'+esc(a.id)+'" value="'+esc(a.current)+'" placeholder="已禁用"><button type="button" class="button" data-disable="'+esc(a.id)+'">禁用</button></div></div>').join('')+'<div style="padding-top:10px"><button type="button" class="button" id="resetShortcuts">恢复默认快捷键</button></div></section><section class="card" id="ssh"><h2>SSH 远程连接</h2><p>管理服务器连接；新增、编辑和删除会立即保存。</p><div class="row"><div class="label">DSH_HOME</div><div><code>'+esc(data.dshHome)+'</code></div></div><div class="row"><div class="label">已配置连接</div><div class="stack"><div class="ssh-list" id="sshList"></div><div><button class="button primary" id="sshAdd">+ 新增 SSH 连接</button></div></div></div></section><section class="card" id="manager"><h2>dsh-manager</h2><p>将本 Launcher 接入团队中央管理节点。</p><div class="row"><div class="label">接入状态</div><div><span class="badge '+(m.enabled?'success':'')+'"><span class="dot"></span>'+esc(m.status||'未启用')+'</span></div></div><div class="row"><div class="label">启用接入</div><div>'+sw('managerEnabled',m.enabled,'启用 dsh-manager 节点接入')+'</div></div><div class="row"><div class="label">服务地址</div><div>'+input('managerUrl',m.serverUrl)+'<p class="hint">如 http://192.168.1.100:18090</p></div></div><div class="row"><div class="label">Agent 名称</div><div>'+input('managerName',m.agentName)+'<p class="hint">留空自动使用当前计算机名。</p></div></div><div class="row"><div class="label">配对码</div><div>'+input('managerPairing',m.pairingCode)+'<p class="hint">配对成功后自动清空，后续由 Token 维持鉴权。</p></div></div></section><section class="card" id="about"><h2>关于</h2><p>DshLauncher 版本与运行时信息。</p><div class="row"><div class="label">版本</div><div><code>'+esc(ver(data.version||'0.6.0'))+'</code></div></div><div class="row"><div class="label">WebView2 运行库</div><div><code>Evergreen</code></div></div></section>';renderSsh();renderStartupTargets();bind();}
function renderStartupTargets(){let s=$('#startupTarget');if(!s)return;let mode=data.startupMode||'local',defConn=data.defaultConnection||'';let cur=(mode==='ssh'&&defConn)?('ssh:'+defConn):mode;let opts=[{v:'local',t:'本地 DSH（默认）'},{v:'picker',t:'连接选择器（启动时弹出选择列表）'},{v:'tray',t:'仅驻留系统托盘（不自动开窗）'}];(connections||[]).forEach(c=>{let n=c.name||(c.user+'@'+c.host);opts.push({v:'ssh:'+(c.name||''),t:'SSH 远程: '+n});});s.innerHTML=opts.map(o=>'<option value="'+esc(o.v)+'" '+(o.v===cur?'selected':'')+'>'+esc(o.t)+'</option>').join('');}
function renderSsh(){let list=$('#sshList');list.innerHTML=connections.length?connections.map((c,i)=>'<article class="ssh-item"><div><div class="ssh-name">'+esc(c.name||c.user+'@'+c.host)+'</div><div class="ssh-meta">'+esc(c.user)+'@'+esc(c.host)+':'+esc(c.port)+' · '+(c.authMethod==='password'?'密码认证':'密钥认证')+'</div></div><div class="inline"><button class="button" data-edit="'+i+'">编辑</button><button class="button" data-test="'+i+'">测试</button><button class="button danger" data-delete="'+i+'">删除</button></div></article>').join(''):'<p class="hint">尚未配置 SSH 连接。</p>';}
function bindShortcuts(){document.querySelectorAll('[data-shortcut]').forEach(el=>{el.addEventListener('keydown',e=>{if(e.key==='Tab'&&!e.ctrlKey&&!e.altKey&&!e.metaKey)return;e.preventDefault();e.stopPropagation();let code=e.code||'',key=/^Key[A-Z]$/.test(code)?code.slice(3):/^Digit[0-9]$/.test(code)?code.slice(5):/^F([1-9]|1[0-2])$/.test(code)?code:'';if(!key||!(e.ctrlKey||e.shiftKey||e.altKey)||e.metaKey||e.getModifierState('AltGraph'))return;el.value=[e.ctrlKey?'Ctrl':'',e.shiftKey?'Shift':'',e.altKey?'Alt':'',key].filter(Boolean).join('+')})});document.querySelectorAll('[data-disable]').forEach(b=>b.onclick=()=>{document.querySelector('[data-shortcut="'+b.dataset.disable+'"]').value=''});$('#resetShortcuts').onclick=()=>data.shortcuts.forEach(a=>document.querySelector('[data-shortcut="'+a.id+'"]').value=a.defaultValue)}
function syncSshAuthFields(){let isPwd=$('#sshAuth').value==='password';$('#sshKeyField').hidden=isPwd;$('#sshPwdField').hidden=!isPwd;}
function bind(){bindShortcuts();$('#nav').onclick=e=>{let a=e.target.closest('a');if(!a)return;document.querySelectorAll('#nav a').forEach(x=>x.classList.toggle('active',x===a));};$('#cancel').onclick=()=>send('cancel');$('#save').onclick=save;$('#browseDir').onclick=()=>send('browse-directory');$('#sshAdd').onclick=()=>openSsh(-1);$('#sshClose').onclick=closeSsh;$('#sshAuth').onchange=syncSshAuthFields;$('#browseKey').onclick=()=>send('browse-key');$('#sshGenerateKey').onclick=()=>send('ssh-generate-key',{path:$('#sshKey').value});$('#sshCopyPublicKey').onclick=()=>send('ssh-copy-public-key',{path:$('#sshKey').value});$('#sshImportApply').onclick=importSshHost;$('#sshTest').onclick=()=>send('ssh-test',sshConfig());$('#sshForm').onsubmit=e=>{e.preventDefault();send('ssh-save',{index:+$('#sshIndex').value,config:sshConfig()})};content.onclick=e=>{let b=e.target.closest('[data-edit],[data-delete],[data-test]');if(!b)return;let i=+(b.dataset.edit??b.dataset.delete??b.dataset.test);if(b.dataset.edit!==undefined)openSsh(i);else if(b.dataset.delete!==undefined){if(confirm('删除 SSH 连接“'+(connections[i].name||connections[i].host)+'”？'))send('ssh-delete',{index:i})}else send('ssh-test',connections[i])};document.addEventListener('keydown',e=>{if(e.key==='Escape'){if(!$('#sshModal').hidden)closeSsh();else send('cancel');}});}
function save(){let tVal=($('#startupTarget')||{}).value||'local',mode='local',defConn='';if(tVal==='picker')mode='picker';else if(tVal==='tray')mode='tray';else if(tVal.startsWith('ssh:')){mode='ssh';defConn=tVal.substring(4);}let shortcuts=Object.fromEntries([...document.querySelectorAll('[data-shortcut]')].map(x=>[x.dataset.shortcut,x.value]));let draft={shortcuts,attachPort:+$('#port').value||0,workingDirectory:$('#wd').value,closeExits:document.querySelector('input[name=close]:checked').value==='exit',autoStart:$('#auto').checked,openLinksInWebView:$('#links').checked,handleAgentQuestions:$('#agentQuestions').checked,interceptNativeFilePicker:$('#picker').checked,startupMode:mode,defaultConnection:defConn,manager:{enabled:$('#managerEnabled').checked,serverUrl:$('#managerUrl').value,agentName:$('#managerName').value,pairingCode:$('#managerPairing').value}};send('save',draft)}
function importSshHost(){let host=(data.sshHosts||[])[+$('#sshImport').value];if(!host)return;$('#sshHost').value=host.hostName||host.alias||'';$('#sshUser').value=host.user||$('#sshUser').value;$('#sshPort').value=host.port||22;$('#sshKey').value=host.identityFile||$('#sshKey').value;if(!$('#sshName').value)$('#sshName').value=host.alias||'';$('#sshAuth').value='key';syncSshAuthFields();}function openSsh(i){let c=i>=0?connections[i]:{port:22,authMethod:'key',localPort:0,remotePort:0,stopRemoteOnClose:true,autoConnect:true};$('#sshIndex').value=i;$('#sshImport').innerHTML='<option value="">选择系统 SSH 配置…</option>'+(data.sshHosts||[]).map((h,n)=>'<option value="'+n+'">'+esc(h.alias||h.hostName||'SSH')+(h.hostName?' ('+esc(h.hostName)+')':'')+'</option>').join('');$('#sshTitle').textContent=i>=0?'编辑 SSH 连接':'新增 SSH 连接';$('#sshName').value=c.name||'';$('#sshHost').value=c.host||'';$('#sshPort').value=c.port??22;$('#sshUser').value=c.user||'';$('#sshAuth').value=c.authMethod||'key';$('#sshKey').value=c.keyPath||'';$('#sshPassword').value=c.password||'';$('#sshLocalPort').value=c.localPort??0;$('#sshRemotePort').value=c.remotePort??0;$('#sshRemoteNode').value=c.remoteNode||'';$('#sshRemoteDshBin').value=c.remoteDshBin||'';$('#sshStop').checked=c.stopRemoteOnClose!==false;$('#sshAuto').checked=c.autoConnect!==false;$('#sshTestResult').textContent='';syncSshAuthFields();$('#sshModal').hidden=false}function closeSsh(){$('#sshModal').hidden=true}function sshConfig(){return{name:$('#sshName').value,host:$('#sshHost').value,port:+$('#sshPort').value||22,user:$('#sshUser').value,authMethod:$('#sshAuth').value,keyPath:$('#sshKey').value,password:$('#sshPassword').value,localPort:+$('#sshLocalPort').value||0,remotePort:+$('#sshRemotePort').value||0,remoteNode:$('#sshRemoteNode').value,remoteDshBin:$('#sshRemoteDshBin').value,stopRemoteOnClose:$('#sshStop').checked,autoConnect:$('#sshAuto').checked}}
window.__settingsSetWorkingDirectory=v=>$('#wd').value=v;window.__settingsSetSshKey=v=>$('#sshKey').value=v;window.__settingsSshTestResult=v=>$('#sshTestResult').textContent=v;window.__settingsRefreshSsh=raw=>{let x=JSON.parse(raw);connections=x.connections||[];renderSsh();renderStartupTargets();if(x.selectedName!==undefined)closeSsh();notice('info',x.notice||'')};function notice(kind,text){if(kind==='confirm-key-overwrite'){if(confirm('密钥已存在：'+text+'\n是否覆盖？'))send('ssh-generate-key',{path:text,overwrite:true});return}let n=$('#notice');n.textContent=text;n.className='notice '+kind;n.hidden=!text;clearTimeout(noticeTimer);noticeTimer=setTimeout(()=>n.hidden=true,4200)}window.__settingsNotice=notice;page();
</script></body></html>
""";
}
