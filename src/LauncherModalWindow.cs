using System.Drawing;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DshLauncher;

/// <summary>独立弹窗宿主窗口（基于 WebView2，无注入脚本冲突，按目标显示器 DPI 精确缩放）。</summary>
internal sealed class LauncherModalWindow : Form
{
    private readonly AppSettings _settings;
    private readonly Action<string>? _openExternalUrl;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private bool _ready;
    private bool _closing;
    private bool _hasShownOnce;
    private string _page = "about";
    private object? _data;
    private ThemeHelper.Palette _palette = ThemeHelper.CurrentPagePalette;

    public event Action<string>? BrowserMessage;

    public LauncherModalWindow(AppSettings settings, Action<string>? openExternalUrl = null)
    {
        _settings = settings;
        _openExternalUrl = openExternalUrl;
        Text = "DshLauncher";
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        LauncherIconTheme.Attach(this);
        BackColor = _palette.WindowBack;
        _web.BackColor = BackColor;
        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);
        ApplyPageSize("about", center: false);
        DpiChanged += (_, _) => ApplyPageSize(_page, center: false);
        FormClosing += (_, _) => _closing = true;
        FormClosed += (_, _) => ThemeHelper.PagePaletteChanged -= OnPagePaletteChanged;
        Shown += async (_, _) =>
        {
            if (!_hasShownOnce)
            {
                _hasShownOnce = true;
                CenterInWorkArea();
            }
            await InitializeAsync();
        };
    }

    public string CurrentPage => _page;

    public void Open(string page, object? data = null, string? customTitle = null)
    {
        var pageChanged = !string.Equals(_page, page, StringComparison.OrdinalIgnoreCase);
        _page = page;
        _data = data;
        Text = !string.IsNullOrWhiteSpace(customTitle)
            ? customTitle
            : page switch
            {
                "logs" => "DshLauncher 运行日志",
                "plugins" => "DshLauncher 插件管理",
                "ssh" or "ssh-edit" => "DshLauncher SSH 连接",
                "manager" => "DshLauncher dsh-manager",
                "about" => "DshLauncher 关于",
                _ => "DshLauncher"
            };
        if (pageChanged || !Visible) ApplyPageSize(page, center: !Visible);
        if (_ready) Render();
    }

    public void AppendLogLine(string sourceId, string line)
    {
        if (!_ready || _closing || _web.CoreWebView2 == null || _page != "logs") return;
        var script = $"if(window.__dshModalAppendLog)window.__dshModalAppendLog({JsonSerializer.Serialize(sourceId)},{JsonSerializer.Serialize(line)});";
        _ = _web.CoreWebView2.ExecuteScriptAsync(script);
    }

    public void AppendPluginOutput(string line)
    {
        if (!_ready || _closing || _web.CoreWebView2 == null || _page != "plugins") return;
        var script = $"if(window.__dshModalAppendPluginOutput)window.__dshModalAppendPluginOutput({JsonSerializer.Serialize(line)});";
        _ = _web.CoreWebView2.ExecuteScriptAsync(script);
    }

    public void SetSshKeyPath(string path)
    {
        if (!_ready || _closing || _web.CoreWebView2 == null) return;
        _ = _web.CoreWebView2.ExecuteScriptAsync($"if(window.__dshModalSetSshKey)window.__dshModalSetSshKey({JsonSerializer.Serialize(path)});");
    }

    public void SetSshTestResult(string text, bool ok)
    {
        if (!_ready || _closing || _web.CoreWebView2 == null) return;
        _ = _web.CoreWebView2.ExecuteScriptAsync($"if(window.__dshModalSetSshTestResult)window.__dshModalSetSshTestResult({JsonSerializer.Serialize(text)},{(ok ? "true" : "false")});");
    }

    public void Notify(string kind, string text)
    {
        if (!_ready || _closing || _web.CoreWebView2 == null) return;
        _ = _web.CoreWebView2.ExecuteScriptAsync($"if(window.__dshModalNotice)window.__dshModalNotice({JsonSerializer.Serialize(kind)},{JsonSerializer.Serialize(text)});");
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ThemeHelper.PagePaletteChanged += OnPagePaletteChanged;
        ApplyWindowPalette(_palette);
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

    private void ApplyPageSize(string page, bool center)
    {
        var anchor = IsHandleCreated ? Location : Cursor.Position;
        var dpi = IsHandleCreated ? UiScale.GetDpi(this) : UiScale.GetDpiForPoint(anchor);
        var area = IsHandleCreated
            ? Screen.FromHandle(Handle).WorkingArea
            : Screen.FromPoint(anchor).WorkingArea;

        var minW = Math.Min(UiScale.Px(480, dpi), Math.Max(340, area.Width - UiScale.Px(32, dpi)));
        var minH = Math.Min(UiScale.Px(380, dpi), Math.Max(280, area.Height - UiScale.Px(32, dpi)));
        var maxW = Math.Max(minW, area.Width - UiScale.Px(32, dpi));
        var maxH = Math.Max(minH, area.Height - UiScale.Px(32, dpi));
        MinimumSize = new Size(minW, minH);
        MaximumSize = new Size(maxW, maxH);

        var (logicalW, logicalH) = page switch
        {
            "about" => (520, 470),
            "logs" => (860, 600),
            "plugins" => (760, 580),
            "manager" => (780, 600),
            "ssh" => (680, 520),
            "ssh-edit" => (640, 620),
            _ => (720, 540),
        };

        Size = new Size(
            Math.Clamp(UiScale.Px(logicalW, dpi), minW, maxW),
            Math.Clamp(UiScale.Px(logicalH, dpi), minH, maxH));
        if (center) CenterInWorkArea();
    }

    private void CenterInWorkArea()
    {
        var area = Owner is { IsDisposed: false, Visible: true }
            ? Screen.FromHandle(Owner.Handle).WorkingArea
            : Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(
            area.Left + Math.Max(0, (area.Width - Width) / 2),
            area.Top + Math.Max(0, (area.Height - Height) / 2));
    }

    private async Task InitializeAsync()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DshLauncher", "WebView2", "launcher-modal");
            var environment = await CoreWebView2Environment.CreateAsync(null, path);
            if (_closing || IsDisposed) return;
            await _web.EnsureCoreWebView2Async(environment);
            if (_closing || IsDisposed) return;
            var core = _web.CoreWebView2!;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.WebMessageReceived += (_, e) => HandleWebMessage(e.TryGetWebMessageAsString());
            core.NavigationStarting += (_, e) =>
            {
                if (e.Uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    e.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                    _openExternalUrl?.Invoke(e.Uri);
                }
            };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                _openExternalUrl?.Invoke(e.Uri);
            };
            await WebModalRouter.Install(_web);
            core.NavigationCompleted += (_, _) => { _ready = true; Render(); ApplyWebPalette(); };
            core.NavigateToString(Document);
        }
        catch (Exception ex)
        {
            if (!_closing && !IsDisposed) MessageBox.Show(this, "无法打开窗口：" + ex.Message, "初始化失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void HandleWebMessage(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var type) && type.GetString() == "modal" &&
                root.TryGetProperty("action", out var act))
            {
                var action = act.GetString();
                if (action == "window.close")
                {
                    Close();
                    return;
                }
                if (action == "openUrl" && root.TryGetProperty("payload", out var payload) &&
                    payload.TryGetProperty("url", out var urlEl) && urlEl.GetString() is { Length: > 0 } url)
                {
                    _openExternalUrl?.Invoke(url);
                    return;
                }
            }
        }
        catch { }
        BrowserMessage?.Invoke(raw);
    }

    private void Render()
    {
        if (_web.CoreWebView2 == null || _closing) return;
        if (_data == null) WebModalRouter.Open(_web, _settings, _page);
        else WebModalRouter.Open(_web, _page, _data);
        ApplyWebPalette();
    }

    private const string Document = """
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><style>
:root{color-scheme:dark;--bg:#1c1d21;--text:#f3f4f6}
html,body{margin:0;width:100%;height:100%;background:var(--bg);color:var(--text)}
</style></head><body><div id="app"></div></body></html>
""";
}
