using System.Drawing;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DshLauncher;

/// <summary>独立现代化 WebView2 弹窗：用于输入 DSH startup token，按内容高度与显示器 DPI 自动适配，不遮挡按钮。</summary>
internal sealed class DshStartupTokenDialog : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private ThemeHelper.Palette _palette = ThemeHelper.CurrentPagePalette;
    private bool _closing;

    public string? Token { get; private set; }

    public DshStartupTokenDialog()
    {
        Text = DshStartupAuthMessages.TokenPromptTitle;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        LauncherIconTheme.Attach(this);

        var cursor = Cursor.Position;
        var dpi = UiScale.GetDpiForPoint(cursor);
        var area = Screen.FromPoint(cursor).WorkingArea;
        ApplyWindowBounds(dpi, area, resetHeight: true);

        BackColor = _palette.WindowBack;
        ForeColor = _palette.Text;
        _web.BackColor = BackColor;
        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);

        DpiChanged += (_, e) => ApplyWindowBounds(e.DeviceDpiNew, Screen.FromHandle(Handle).WorkingArea, resetHeight: false);
        Load += (_, _) => CenterOverOwnerOrScreen();
        Shown += async (_, _) =>
        {
            CenterOverOwnerOrScreen();
            await InitializeAsync();
        };
        FormClosing += (_, _) => _closing = true;
        FormClosed += (_, _) => ThemeHelper.PagePaletteChanged -= OnPagePaletteChanged;
    }

    private void ApplyWindowBounds(int dpi, Rectangle area, bool resetHeight)
    {
        var minW = Math.Min(UiScale.Px(460, dpi), Math.Max(340, area.Width - UiScale.Px(32, dpi)));
        var minH = Math.Min(UiScale.Px(260, dpi), Math.Max(220, area.Height - UiScale.Px(32, dpi)));
        var maxW = Math.Max(minW, Math.Min(UiScale.Px(560, dpi), area.Width - UiScale.Px(32, dpi)));
        var maxH = Math.Max(minH + 40, area.Height - UiScale.Px(32, dpi));
        MinimumSize = new Size(minW, minH);
        MaximumSize = new Size(maxW, maxH);
        Width = Math.Clamp(UiScale.Px(500, dpi), minW, maxW);
        if (resetHeight)
            Height = Math.Clamp(UiScale.Px(340, dpi), minH, maxH);
    }

    private void CenterOverOwnerOrScreen()
    {
        var area = Owner is { IsDisposed: false, Visible: true }
            ? Screen.FromHandle(Owner.Handle).WorkingArea
            : Screen.FromPoint(Cursor.Position).WorkingArea;
        if (Owner is { IsDisposed: false, Visible: true } owner && owner.WindowState != FormWindowState.Minimized)
        {
            var x = owner.Left + (owner.Width - Width) / 2;
            var y = owner.Top + (owner.Height - Height) / 2;
            Location = new Point(
                Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - Width)),
                Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - Height)));
            return;
        }
        Location = new Point(
            area.Left + Math.Max(0, (area.Width - Width) / 2),
            area.Top + Math.Max(0, (area.Height - Height) / 2));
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
        ForeColor = palette.Text;
        _web.BackColor = palette.WindowBack;
        _web.DefaultBackgroundColor = palette.WindowBack;
        if (IsHandleCreated)
        {
            ThemeHelper.ApplyWindowTheme(Handle, palette.WindowBack.GetBrightness() < 0.55f);
            ThemeHelper.ApplyTitleBarPalette(Handle, palette);
        }
        WebThemeBridge.Apply(_web, _palette);
    }

    private async Task InitializeAsync()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DshLauncher", "WebView2", "token-dialog");
            var env = await CoreWebView2Environment.CreateAsync(null, dir);
            if (_closing || IsDisposed) return;
            await _web.EnsureCoreWebView2Async(env);
            if (_closing || IsDisposed) return;
            var core = _web.CoreWebView2 ?? throw new InvalidOperationException("WebView2 初始化失败");
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.WebMessageReceived += (_, e) => HandleWebMessage(e.TryGetWebMessageAsString());
            core.NavigationCompleted += (_, _) => WebThemeBridge.Apply(_web, _palette);
            core.NavigateToString(BuildDocument());
        }
        catch (Exception ex)
        {
            if (!_closing && !IsDisposed)
            {
                MessageBox.Show(this, ex.Message, DshStartupAuthMessages.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                DialogResult = DialogResult.Cancel;
                Close();
            }
        }
    }

    private void HandleWebMessage(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "token-size")
            {
                if (root.TryGetProperty("height", out var h) && h.TryGetInt32(out var cssHeight))
                    ApplyContentSize(cssHeight);
                return;
            }
            if (type != "token") return;
            var action = root.TryGetProperty("action", out var a) ? a.GetString() : null;
            if (action == "cancel")
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            if (action == "paste")
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        var text = Clipboard.GetText();
                        _ = _web.CoreWebView2?.ExecuteScriptAsync($"window.__setTokenValue && window.__setTokenValue({JsonSerializer.Serialize(text)});");
                    }
                }
                catch { }
                return;
            }
            if (action == "submit")
            {
                var input = root.TryGetProperty("value", out var v) ? v.GetString() : null;
                if (!DshStartupUrl.TryExtractToken(input, out var token))
                {
                    _ = _web.CoreWebView2?.ExecuteScriptAsync($"window.__setTokenError && window.__setTokenError({JsonSerializer.Serialize(DshStartupAuthMessages.TokenInputInvalid)});");
                    return;
                }
                Token = token;
                DialogResult = DialogResult.OK;
                Close();
            }
        }
        catch { }
    }

    private void ApplyContentSize(int cssHeight)
    {
        if (cssHeight <= 0 || IsDisposed || _closing) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => ApplyContentSize(cssHeight));
            return;
        }
        var dpi = UiScale.GetDpi(this);
        var scaledHeight = UiScale.Px(cssHeight, dpi);
        var chromeHeight = Math.Max(0, Height - ClientSize.Height);
        var minClientH = Math.Max(UiScale.Px(200, dpi), MinimumSize.Height - chromeHeight);
        var maxClientH = Math.Max(minClientH, MaximumSize.Height - chromeHeight);
        var targetClientH = Math.Clamp(scaledHeight, minClientH, maxClientH);
        if (Math.Abs(ClientSize.Height - targetClientH) < 2) return;
        ClientSize = new Size(ClientSize.Width, targetClientH);
        CenterOverOwnerOrScreen();
    }

    private static string BuildDocument()
    {
        var data = new
        {
            title = DshStartupAuthMessages.TokenPromptTitle,
            intro = DshStartupAuthMessages.TokenPromptIntro,
            label = DshStartupAuthMessages.TokenInputLabel,
            hint = DshStartupAuthMessages.TokenInputHint,
            continueText = DshStartupAuthMessages.ContinueButton,
            cancelText = DshStartupAuthMessages.CancelButton,
        };
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })));
        return Html.Replace("__PAYLOAD__", encoded, StringComparison.Ordinal);
    }

    private const string Html = """
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><style>
:root{
  color-scheme:dark;
  --bg:#16181d;--bg-glow:rgba(96,205,255,.11);--surface:#1f2229;--surface-2:#282c35;--surface-hover:#323744;
  --text:#f3f4f6;--text-muted:#9ca3af;--border:rgba(255,255,255,.10);--border-strong:rgba(255,255,255,.18);
  --inner-highlight:rgba(255,255,255,.045);--shadow-card:0 8px 24px rgba(0,0,0,.22);
  --accent:#60cdff;--accent-text:#062033;--accent-soft:rgba(96,205,255,.15);
  --danger:#f87171;--danger-soft:rgba(248,113,113,.14);
}
*{box-sizing:border-box}
html,body{margin:0;padding:0;background:var(--bg);background-image:radial-gradient(ellipse at 50% -20%,var(--bg-glow),transparent 65%);color:var(--text);font:13.5px/1.5 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;overflow:hidden}
.shell{padding:18px 20px 18px;display:flex;flex-direction:column;gap:14px}
.hero{display:flex;align-items:flex-start;gap:12px}
.icon-badge{width:36px;height:36px;flex:0 0 36px;border-radius:10px;display:grid;place-items:center;background:var(--accent-soft);color:var(--accent);border:1px solid color-mix(in srgb,var(--accent) 28%,transparent)}
.hero-copy{min-width:0;display:flex;flex-direction:column;gap:4px}
.hero-title{font-size:15px;font-weight:650;letter-spacing:-.01em}
.intro{font-size:12.5px;color:var(--text-muted);line-height:1.5}
.card{padding:14px;border-radius:12px;background:var(--surface);border:1px solid var(--border);box-shadow:inset 0 1px 0 var(--inner-highlight),var(--shadow-card);display:flex;flex-direction:column;gap:8px}
.field-label{font-size:12px;font-weight:600;color:var(--text-muted)}
.input-wrap{display:flex;align-items:center;gap:6px;padding:3px 4px 3px 10px;border:1px solid var(--border-strong);border-radius:9px;background:var(--bg);transition:border-color .15s,box-shadow .15s}
.input-wrap:focus-within{border-color:var(--accent);box-shadow:0 0 0 3px var(--accent-soft)}
.input-wrap input{flex:1;min-width:0;height:30px;border:0;background:transparent;color:var(--text);font:13px "Cascadia Code","Consolas",monospace;outline:none}
.input-wrap input::placeholder{font-family:"Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;color:var(--text-muted);opacity:.75}
.icon-btn{display:inline-flex;align-items:center;justify-content:center;gap:4px;height:28px;padding:0 9px;border:1px solid transparent;border-radius:6px;background:var(--surface-2);color:var(--text-muted);font:inherit;font-size:12px;cursor:pointer;transition:all .12s}
.icon-btn:hover{background:var(--surface-hover);color:var(--text)}
.error{font-size:12px;color:var(--danger);padding:8px 10px;border-radius:8px;background:var(--danger-soft);border:1px solid color-mix(in srgb,var(--danger) 35%,transparent)}
.error[hidden]{display:none}
.actions{display:flex;justify-content:flex-end;gap:8px;padding-top:2px}
.btn{height:34px;padding:0 16px;border:1px solid var(--border-strong);border-radius:8px;background:var(--surface-2);color:var(--text);font:inherit;font-size:13px;font-weight:500;cursor:pointer;transition:all .14s}
.btn:hover{background:var(--surface-hover);border-color:var(--accent)}
.btn.primary{background:var(--accent);border-color:var(--accent);color:var(--accent-text);font-weight:650}
.btn.primary:hover{filter:brightness(1.07)}
</style></head><body><main class="shell" id="app"></main><script>
const raw=atob('__PAYLOAD__'),d=JSON.parse(new TextDecoder().decode(Uint8Array.from(raw,c=>c.charCodeAt(0)))),shell=document.querySelector('#app');
const esc=v=>String(v??'').replace(/[&<>'"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;',"'":'&#39;','"':'&quot;'}[c]));
const send=p=>chrome.webview.postMessage(JSON.stringify(p));
const keySvg='<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="7.5" cy="15.5" r="5.5"/><path d="m21 2-9.6 9.6"/><path d="m15.5 7.5 3 3L22 7l-3-3"/></svg>';
const eyeSvg='<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7-10-7-10-7Z"/><circle cx="12" cy="12" r="3"/></svg>';
const eyeOffSvg='<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M9.88 9.88a3 3 0 1 0 4.24 4.24"/><path d="M10.73 5.08A10.43 10.43 0 0 1 12 5c6.4 0 10 7 10 7a13.16 13.16 0 0 1-1.67 2.68"/><path d="M6.61 6.61A13.53 13.53 0 0 0 2 12s3.6 7 10 7a9.74 9.74 0 0 0 5.39-1.61"/><line x1="2" y1="2" x2="22" y2="22"/></svg>';
const zh=(navigator.language||'').toLowerCase().indexOf('zh')===0;
shell.innerHTML=
  '<div class="hero"><div class="icon-badge">'+keySvg+'</div><div class="hero-copy"><div class="hero-title">'+esc(d.title)+'</div><div class="intro">'+esc(d.intro)+'</div></div></div>'+
  '<div class="card"><label class="field-label" for="tok">'+esc(d.label)+'</label>'+
    '<div class="input-wrap"><input id="tok" type="password" placeholder="'+esc(d.hint)+'" autofocus><button type="button" class="icon-btn" id="toggle" title="'+(zh?'显示/隐藏':'Show/Hide')+'">'+eyeSvg+'</button><button type="button" class="icon-btn" id="paste">'+(zh?'粘贴':'Paste')+'</button></div>'+
  '</div>'+
  '<div class="error" id="err" hidden></div>'+
  '<div class="actions"><button type="button" class="btn" id="cancel">'+esc(d.cancelText)+'</button><button type="button" class="btn primary" id="ok">'+esc(d.continueText)+'</button></div>';

const tok=document.getElementById('tok'),err=document.getElementById('err'),toggle=document.getElementById('toggle');
const reportSize=()=>send({type:'token-size',height:Math.ceil(shell.getBoundingClientRect().height)});
new ResizeObserver(reportSize).observe(shell);
window.__setTokenValue=v=>{tok.value=v||'';err.hidden=true;tok.focus();reportSize();};
window.__setTokenError=msg=>{err.textContent=msg||'';err.hidden=!msg;tok.focus();reportSize();};
toggle.onclick=()=>{const hidden=tok.type==='password';tok.type=hidden?'text':'password';toggle.innerHTML=hidden?eyeOffSvg:eyeSvg;};
document.getElementById('paste').onclick=()=>send({type:'token',action:'paste'});
document.getElementById('cancel').onclick=()=>send({type:'token',action:'cancel'});
document.getElementById('ok').onclick=()=>send({type:'token',action:'submit',value:tok.value});
tok.onkeydown=e=>{if(e.key==='Enter'){e.preventDefault();send({type:'token',action:'submit',value:tok.value});}};
document.addEventListener('keydown',e=>{if(e.key==='Escape')send({type:'token',action:'cancel'});});
setTimeout(()=>{tok.focus();reportSize();},0);setTimeout(reportSize,80);
</script></body></html>
""";
}
