using System.Drawing;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DshLauncher;

/// <summary>独立工作区目录选择器：支持 Windows 本地路径与 SSH Linux 远端路径。</summary>
internal sealed class WorkspacePickerWindow : Form
{
    internal sealed record Entry(string Path, bool IsDirectory);
    private readonly Func<string, List<Entry>> _list;
    private readonly bool _isPosix;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private string _current;
    private bool _closing;
    private ThemeHelper.Palette _palette = ThemeHelper.CurrentPagePalette;
    public event Action<string>? PathConfirmed;

    public WorkspacePickerWindow(string title, string initialPath, bool isPosix, Func<string, List<Entry>> list)
    {
        Text = title;
        _current = initialPath;
        _isPosix = isPosix;
        _list = list;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;

        var cursor = Cursor.Position;
        var dpi = UiScale.GetDpiForPoint(cursor);
        var area = Screen.FromPoint(cursor).WorkingArea;
        ApplyWindowBounds(dpi, area, resizeToDefault: true);
        Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + Math.Max(0, (area.Height - Height) / 2));

        LauncherIconTheme.Attach(this);
        BackColor = _palette.WindowBack;
        _web.BackColor = BackColor;
        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);

        DpiChanged += (_, e) => ApplyWindowBounds(e.DeviceDpiNew, Screen.FromHandle(Handle).WorkingArea, resizeToDefault: false);
        FormClosing += (_, _) => _closing = true;
        FormClosed += (_, _) => ThemeHelper.PagePaletteChanged -= OnPagePaletteChanged;
        Shown += async (_, _) => await InitializeAsync();
    }

    private void ApplyWindowBounds(int dpi, Rectangle area, bool resizeToDefault)
    {
        var minW = Math.Min(UiScale.Px(520, dpi), Math.Max(360, area.Width - UiScale.Px(32, dpi)));
        var minH = Math.Min(UiScale.Px(400, dpi), Math.Max(300, area.Height - UiScale.Px(32, dpi)));
        var maxW = Math.Max(minW, area.Width - UiScale.Px(32, dpi));
        var maxH = Math.Max(minH, area.Height - UiScale.Px(32, dpi));
        MinimumSize = new Size(minW, minH);
        MaximumSize = new Size(maxW, maxH);
        if (resizeToDefault)
            Size = new Size(Math.Clamp(UiScale.Px(720, dpi), minW, maxW), Math.Clamp(UiScale.Px(520, dpi), minH, maxH));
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

    private async Task InitializeAsync()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DshLauncher", "WebView2", "workspace-picker");
            var environment = await CoreWebView2Environment.CreateAsync(null, path);
            if (_closing) return;
            await _web.EnsureCoreWebView2Async(environment);
            var core = _web.CoreWebView2!;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.WebMessageReceived += (_, e) => HandleMessage(e.TryGetWebMessageAsString());
            core.NavigationCompleted += (_, _) => ApplyWebPalette();
            await RenderAsync();
        }
        catch (Exception ex) { if (!_closing) MessageBox.Show(this, ex.Message, "文件选择器初始化失败", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private void HandleMessage(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var action = root.GetProperty("action").GetString();
            var path = root.TryGetProperty("path", out var value) ? value.GetString() ?? _current : _current;
            if (action == "navigate") { _current = Normalize(path); _ = RenderAsync(); }
            else if (action == "up") { _current = ParentPath(_current); _ = RenderAsync(); }
            else if (action == "confirm") { PathConfirmed?.Invoke(Normalize(path)); Close(); }
            else if (action == "cancel") { Close(); }
        }
        catch { }
    }

    private async Task RenderAsync()
    {
        if (_web.CoreWebView2 == null || _closing) return;
        var requestedPath = _current;
        List<Entry> entries;
        try { entries = await Task.Run(() => _list(requestedPath)); }
        catch (Exception ex) { entries = new(); Diag.Log("picker list: " + ex.Message); }
        if (_web.CoreWebView2 == null || _closing || !string.Equals(requestedPath, _current, StringComparison.Ordinal)) return;
        var data = new { current = requestedPath, entries, isPosix = _isPosix };
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })));
        _web.CoreWebView2.NavigateToString(Html.Replace("__PAYLOAD__", payload, StringComparison.Ordinal));
    }

    private string Normalize(string value) => string.IsNullOrWhiteSpace(value) && !_isPosix ? "" : (string.IsNullOrWhiteSpace(value) ? _current : value.Trim());
    private string ParentPath(string path)
    {
        if (_isPosix) { var p = path.TrimEnd('/'); var i = p.LastIndexOf('/'); return i <= 0 ? "/" : p[..i]; }
        if (string.IsNullOrWhiteSpace(path)) return "";
        var root = Path.GetPathRoot(path);
        return string.Equals(root, path, StringComparison.OrdinalIgnoreCase) ? "" : Directory.GetParent(path)?.FullName ?? "";
    }

    private const string Html = """
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><style>
:root{
  color-scheme:dark;
  --bg:#16181d;--bg-glow:rgba(96,205,255,.11);--surface:#1f2229;--surface-2:#282c35;--surface-hover:#323744;
  --text:#f3f4f6;--text-muted:#9ca3af;--border:rgba(255,255,255,.10);--border-strong:rgba(255,255,255,.18);
  --inner-highlight:rgba(255,255,255,.045);--shadow-card:0 8px 24px rgba(0,0,0,.22);
  --accent:#60cdff;--accent-text:#062033;--accent-soft:rgba(96,205,255,.15);
}
*{box-sizing:border-box}
html,body{margin:0;height:100%;background:var(--bg);background-image:radial-gradient(ellipse at 50% -15%,var(--bg-glow),transparent 62%);color:var(--text);font:13.5px/1.45 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif}
.app{height:100vh;display:grid;grid-template-rows:auto auto 1fr auto;gap:12px;padding:16px 20px}
.head{display:flex;align-items:center;justify-content:space-between;gap:12px}
.head-left{display:flex;align-items:center;gap:10px}
.icon-badge{width:32px;height:32px;border-radius:9px;display:grid;place-items:center;background:var(--accent-soft);color:var(--accent);border:1px solid color-mix(in srgb,var(--accent) 26%,transparent)}
.head h1{margin:0;font-size:16px;font-weight:650;letter-spacing:-.01em}
.pill{padding:3px 10px;border-radius:999px;font-size:11.5px;font-weight:600;background:var(--accent-soft);color:var(--accent)}
.path{display:flex;gap:8px;align-items:center}
.path input{flex:1;min-width:0}
.list{overflow:auto;border:1px solid var(--border);border-radius:12px;background:var(--surface);box-shadow:inset 0 1px 0 var(--inner-highlight),var(--shadow-card);padding:6px;display:flex;flex-direction:column;gap:2px}
.entry{width:100%;display:flex;gap:10px;align-items:center;padding:8px 11px;border:0;border-radius:8px;background:transparent;color:var(--text);text-align:left;font:inherit;cursor:pointer;transition:background .12s,color .12s}
.entry:hover{background:var(--accent-soft);color:var(--accent)}
.entry svg{flex:0 0 16px;opacity:.9}
.entry .name{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.entry .chev{opacity:0;transition:opacity .12s}
.entry:hover .chev{opacity:.85}
.empty{padding:36px 12px;text-align:center;color:var(--text-muted);font-size:13px}
input,button{height:34px;border:1px solid var(--border-strong);border-radius:8px;background:var(--surface-2);color:var(--text);padding:0 12px;font:inherit;transition:all .13s}
input{background:var(--surface);font-family:"Cascadia Code","Consolas",monospace;font-size:12.5px}
input:focus{outline:none;border-color:var(--accent);box-shadow:0 0 0 3px var(--accent-soft)}
button{cursor:pointer;font-weight:500;white-space:nowrap}
button:hover{background:var(--surface-hover);border-color:var(--accent)}
button.primary{background:var(--accent);border-color:var(--accent);color:var(--accent-text);font-weight:650}
button.primary:hover{filter:brightness(1.07)}
.bar{display:flex;justify-content:flex-end;gap:8px}
::-webkit-scrollbar{width:8px;height:8px}
::-webkit-scrollbar-track{background:transparent}
::-webkit-scrollbar-thumb{background:var(--surface-hover);border-radius:999px}
</style></head><body><main class="app" id="app"></main><script>
const d=JSON.parse(new TextDecoder().decode(Uint8Array.from(atob('__PAYLOAD__'),c=>c.charCodeAt(0)))),q=s=>document.querySelector(s),send=(action,path)=>chrome.webview.postMessage(JSON.stringify({action,path})),esc=v=>String(v??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
const folderSvg='<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M4 20h16a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9l-2-2H4a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2Z"/></svg>';
const chevSvg='<svg class="chev" width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><path d="m9 18 6-6-6-6"/></svg>';
const dirs=(d.entries||[]).filter(x=>x.isDirectory);
q('#app').innerHTML='<div class="head"><div class="head-left"><div class="icon-badge">'+folderSvg+'</div><h1>选择文件夹</h1></div><span class="pill">'+(d.isPosix?'Linux / SSH 路径':'Windows 本地路径')+'</span></div><div class="path"><button id="up">上级</button><input id="path" value="'+esc(d.current)+'" placeholder="输入路径…"><button id="go">转到</button></div><div class="list">'+(dirs.length?dirs.map(x=>'<button class="entry" data-p="'+esc(x.path)+'">'+folderSvg+'<span class="name">'+esc(x.path)+'</span>'+chevSvg+'</button>').join(''):'<div class="empty">此目录中没有可显示的文件夹</div>')+'</div><div class="bar"><button id="cancel">取消</button><button class="primary" id="confirm">选择此文件夹</button></div>';
q('#up').onclick=()=>send('up');q('#go').onclick=()=>send('navigate',q('#path').value);q('#path').onkeydown=e=>{if(e.key==='Enter')send('navigate',q('#path').value)};q('.list').onclick=e=>{let b=e.target.closest('[data-p]');if(b)send('navigate',b.dataset.p)};q('#confirm').onclick=()=>send('confirm',q('#path').value);q('#cancel').onclick=()=>send('cancel');
document.addEventListener('keydown',e=>{if(e.key==='Escape')send('cancel')});
</script></body></html>
""";
}
