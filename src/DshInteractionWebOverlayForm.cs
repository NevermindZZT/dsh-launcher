using System.Drawing;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;

namespace DshLauncher;

/// <summary>Standalone always-on-top WebView2 window for an Agent interaction.</summary>
internal sealed class DshInteractionWebOverlayForm : Form
{
    private readonly DshPendingInteraction _interaction;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private bool _settled;
    private bool _submitting;
    private ThemeHelper.Palette _palette = ThemeHelper.CurrentPagePalette;

    public event Func<DshInteractionDecision, Task>? DecisionSelected;

    public DshInteractionWebOverlayForm(DshPendingInteraction interaction)
    {
        _interaction = interaction;
        Text = interaction.Kind == DshInteractionKind.Approval
            ? $"需要确认 · {interaction.SourceName}"
            : $"Agent 正在等待回答 · {interaction.SourceName}";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        LauncherIconTheme.Attach(this);
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;

        var cursor = Cursor.Position;
        var dpi = UiScale.GetDpiForPoint(cursor);
        var workingArea = Screen.FromPoint(cursor).WorkingArea;
        ApplyWindowBounds(dpi, workingArea);
        PositionAtBottomRight(dpi);

        BackColor = _palette.WindowBack;
        ForeColor = _palette.Text;
        _web.DefaultBackgroundColor = _palette.WindowBack;
        Controls.Add(_web);

        DpiChanged += (_, e) =>
        {
            ApplyWindowBounds(e.DeviceDpiNew, Screen.FromHandle(Handle).WorkingArea);
            PositionAtBottomRight(e.DeviceDpiNew);
        };
        Load += (_, _) => PositionAtBottomRight(UiScale.GetDpi(this));
        Shown += async (_, _) => await InitializeAsync();
        FormClosed += (_, _) => ThemeHelper.PagePaletteChanged -= OnPagePaletteChanged;
        FormClosing += (_, e) =>
        {
            if (_settled) return;
            e.Cancel = true;
            if (!_submitting) BeginSubmit(interaction.Kind == DshInteractionKind.Approval ? DshInteractionDecision.CancelApproval() : DshInteractionDecision.CancelQuestion());
        };
    }

    private void ApplyWindowBounds(int dpi, Rectangle workingArea)
    {
        var minW = UiScale.Px(400, dpi);
        var minH = UiScale.Px(180, dpi);
        var maxW = Math.Max(minW, Math.Min(UiScale.Px(680, dpi), workingArea.Width - UiScale.Px(32, dpi)));
        var maxH = Math.Max(minH + 40, workingArea.Height - UiScale.Px(32, dpi));
        MinimumSize = new Size(minW, minH);
        MaximumSize = new Size(maxW, maxH);

        var targetW = UiScale.Px(_interaction.Kind == DshInteractionKind.Approval ? 460 : 560, dpi);
        var targetH = _interaction.Kind == DshInteractionKind.Approval
            ? UiScale.Px(220, dpi)
            : UiScale.Px(EstimateQuestionHeight(_interaction), dpi);
        Width = Math.Clamp(targetW, minW, maxW);
        Height = Math.Clamp(targetH, minH, maxH);
    }

    public bool Matches(DshPendingInteraction interaction) =>
        string.Equals(_interaction.SourceKey, interaction.SourceKey, StringComparison.Ordinal) &&
        string.Equals(_interaction.EventId, interaction.EventId, StringComparison.Ordinal);

    public void DismissCancelled()
    {
        if (_settled) return;
        _settled = true;
        Close();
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
        _web.DefaultBackgroundColor = palette.WindowBack;
        if (IsHandleCreated)
        {
            ThemeHelper.ApplyWindowTheme(Handle, palette.WindowBack.GetBrightness() < 0.55f);
            ThemeHelper.ApplyTitleBarPalette(Handle, palette);
        }
        WebThemeBridge.Apply(_web, _palette);
    }

    private void ApplyWebPalette() => WebThemeBridge.Apply(_web, _palette);

    private void ApplyContentSize(int contentHeightCss)
    {
        if (contentHeightCss <= 0 || IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => ApplyContentSize(contentHeightCss));
            return;
        }
        var dpi = UiScale.GetDpi(this);
        var scaledHeight = UiScale.Px(contentHeightCss, dpi);
        var chromeHeight = Math.Max(0, Height - ClientSize.Height);
        var minClientHeight = Math.Max(UiScale.Px(140, dpi), MinimumSize.Height - chromeHeight);
        var maxClientHeight = Math.Max(minClientHeight, MaximumSize.Height - chromeHeight);
        var targetClientHeight = Math.Clamp(scaledHeight, minClientHeight, maxClientHeight);
        if (Math.Abs(ClientSize.Height - targetClientHeight) < 2) return;
        ClientSize = new Size(ClientSize.Width, targetClientHeight);
        PositionAtBottomRight(dpi);
    }

    private static int EstimateQuestionHeight(DshPendingInteraction interaction)
    {
        var questionsHeight = interaction.Questions.Sum(question =>
            76 + Math.Max(1, question.Options.Count) * 52 + (string.IsNullOrWhiteSpace(question.Detail) ? 0 : 22));
        return Math.Max(360, 160 + questionsHeight);
    }

    private void PositionAtBottomRight(int dpi)
    {
        var margin = UiScale.Px(16, dpi);
        var area = IsHandleCreated
            ? Screen.FromHandle(Handle).WorkingArea
            : Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(
            Math.Max(area.Left + margin, area.Right - Width - margin),
            Math.Max(area.Top + margin, area.Bottom - Height - margin));
    }

    private async Task InitializeAsync()
    {
        try
        {
            await _web.EnsureCoreWebView2Async();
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
            MessageBox.Show(this, "无法显示 Agent 问题窗口：" + ex.Message, "初始化失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void HandleWebMessage(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (TextOf(root, "type") == "interaction-size")
            {
                if (root.TryGetProperty("height", out var height) && height.TryGetInt32(out var contentHeight))
                    ApplyContentSize(contentHeight);
                return;
            }
            if (TextOf(root, "type") != "interaction") return;
            var action = TextOf(root, "action");
            if (action == "cancel") BeginSubmit(_interaction.Kind == DshInteractionKind.Approval ? DshInteractionDecision.CancelApproval() : DshInteractionDecision.CancelQuestion());
            else if (action == "allow") BeginSubmit(DshInteractionDecision.AllowOnce());
            else if (action == "reject") BeginSubmit(DshInteractionDecision.Reject());
            else if (action == "submit" && root.TryGetProperty("answers", out var answers)) SubmitAnswers(answers);
        }
        catch { }
    }

    private void SubmitAnswers(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) return;
        var answers = new List<DshQuestionAnswer>();
        foreach (var answer in value.EnumerateArray())
        {
            var id = TextOf(answer, "id");
            if (string.IsNullOrWhiteSpace(id)) return;
            var selected = answer.TryGetProperty("selected", out var options) && options.ValueKind == JsonValueKind.Array
                ? options.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
                : Array.Empty<string>();
            var custom = TextOf(answer, "custom");
            if (selected.Length == 0 && string.IsNullOrWhiteSpace(custom))
            {
                SetError("请为每个问题选择选项或填写回答。");
                return;
            }
            answers.Add(new DshQuestionAnswer(id, selected, string.IsNullOrWhiteSpace(custom) ? null : custom));
        }
        if (answers.Count != _interaction.Questions.Count) { SetError("回答数量与问题不一致。"); return; }
        BeginSubmit(DshInteractionDecision.Answer(answers));
    }

    private async void BeginSubmit(DshInteractionDecision decision)
    {
        if (_settled || _submitting) return;
        _submitting = true;
        SetBusy(true);
        try
        {
            var handlers = DecisionSelected;
            if (handlers != null)
                foreach (var handler in handlers.GetInvocationList())
                    await ((Func<DshInteractionDecision, Task>)handler)(decision);
            _settled = true;
            Close();
        }
        catch (Exception ex)
        {
            _submitting = false;
            SetBusy(false);
            SetError("提交失败：" + ex.Message);
        }
    }

    private void SetBusy(bool busy) => Execute($"window.__dshInteractionSetBusy && window.__dshInteractionSetBusy({(busy ? "true" : "false")});");
    private void SetError(string text) => Execute("window.__dshInteractionSetError && window.__dshInteractionSetError(" + JsonSerializer.Serialize(text) + ");");
    private void Execute(string script) { if (_web.CoreWebView2 != null) _ = _web.CoreWebView2.ExecuteScriptAsync(script); }

    private string BuildDocument()
    {
        var data = new { kind = _interaction.Kind.ToString(), source = _interaction.SourceName, agentId = _interaction.AgentId, toolName = _interaction.ToolName, reason = _interaction.Reason, questions = _interaction.Questions };
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })));
        return Html.Replace("__PAYLOAD__", encoded, StringComparison.Ordinal);
    }

    private static string? TextOf(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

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
.shell{padding:16px 18px 15px;max-height:100vh;overflow:auto;display:flex;flex-direction:column;gap:12px}
.head{display:flex;align-items:center;justify-content:space-between;gap:10px}
.head-left{display:flex;align-items:center;gap:9px}
.icon-badge{width:28px;height:28px;border-radius:8px;display:grid;place-items:center;background:var(--accent-soft);color:var(--accent);border:1px solid color-mix(in srgb,var(--accent) 26%,transparent)}
.badge{display:inline-flex;align-items:center;gap:6px;padding:3px 10px;border-radius:999px;font-size:11.5px;font-weight:600;background:var(--accent-soft);color:var(--accent)}
.source{font-size:12px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.panel{padding:13px 15px;border:1px solid var(--border);border-radius:12px;background:var(--surface);box-shadow:inset 0 1px 0 var(--inner-highlight),var(--shadow-card)}
.tool-name{font-size:14.5px;font-weight:650;margin:0 0 4px}
.detail{font-size:12.5px;color:var(--text-muted);white-space:pre-wrap;word-break:break-word}
.question{display:flex;flex-direction:column;gap:7px;padding:13px 14px;border:1px solid var(--border);border-radius:12px;background:var(--surface);box-shadow:inset 0 1px 0 var(--inner-highlight),var(--shadow-card)}
.q-header{font-size:11px;font-weight:650;color:var(--accent);text-transform:uppercase;letter-spacing:.05em}
.q-prompt{font-size:14px;font-weight:650;line-height:1.4}
.choices{display:flex;flex-direction:column;gap:5px;margin-top:3px}
.choice{display:flex;gap:10px;align-items:flex-start;width:100%;border:1px solid var(--border);border-radius:9px;padding:8px 10px;background:var(--bg);color:var(--text);text-align:left;cursor:pointer;font:inherit;transition:all .13s}
.choice:hover{background:var(--surface-hover);border-color:var(--border-strong)}
.choice.sel{border-color:var(--accent);background:var(--accent-soft)}
.mark{width:16px;height:16px;flex:0 0 16px;margin-top:2px;border:2px solid var(--text-muted);border-radius:50%;transition:all .12s}
.multi .mark{border-radius:5px}
.sel .mark{border-color:var(--accent);background:var(--accent);box-shadow:inset 0 0 0 3px var(--surface)}
.label{font-weight:600;font-size:13px}
.desc{font-size:12px;color:var(--text-muted);margin-top:2px}
textarea{width:100%;min-height:58px;resize:vertical;margin-top:4px;padding:8px 10px;border:1px solid var(--border-strong);border-radius:9px;outline:none;background:var(--bg);color:var(--text);font:inherit;transition:border-color .14s,box-shadow .14s}
textarea:focus{border-color:var(--accent);box-shadow:0 0 0 3px var(--accent-soft)}
.error{font-size:12px;color:var(--danger);padding:8px 10px;border-radius:8px;background:var(--danger-soft);border:1px solid color-mix(in srgb,var(--danger) 35%,transparent)}
.error:empty{display:none}
.actions{display:flex;justify-content:flex-end;gap:8px;padding-top:2px}
.action{height:33px;padding:0 15px;border:1px solid var(--border-strong);border-radius:8px;background:var(--surface-2);color:var(--text);cursor:pointer;font:inherit;font-weight:500;transition:all .14s}
.action:hover{background:var(--surface-hover);border-color:var(--accent)}
.action.danger{color:var(--danger)}
.action.danger:hover{border-color:var(--danger);background:var(--danger-soft)}
.action.primary{border-color:var(--accent);background:var(--accent);color:var(--accent-text);font-weight:650}
.action.primary:hover{filter:brightness(1.07)}
.action:disabled{opacity:.55;cursor:wait}
::-webkit-scrollbar{width:8px;height:8px}
::-webkit-scrollbar-track{background:transparent}
::-webkit-scrollbar-thumb{background:var(--surface-hover);border-radius:999px}
</style></head><body><main class="shell" id="app"></main><script>
const raw=atob('__PAYLOAD__'),bytes=Uint8Array.from(raw,c=>c.charCodeAt(0)),data=JSON.parse(new TextDecoder().decode(bytes)),shell=document.querySelector('.shell'),app=document.querySelector('#app');
let busy=false,sizeTimer=0;
const reportSize=()=>{clearTimeout(sizeTimer);sizeTimer=setTimeout(()=>{const height=Math.ceil(Math.max(shell.scrollHeight,app.scrollHeight,document.documentElement.scrollHeight));chrome.webview.postMessage(JSON.stringify({type:'interaction-size',height}))},0)};
new ResizeObserver(reportSize).observe(app);new ResizeObserver(reportSize).observe(shell);window.addEventListener('resize',reportSize);
const esc=v=>String(v??'').replace(/[&<>'"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;',"'":'&#39;','"':'&quot;'}[c]));
const send=v=>chrome.webview.postMessage(JSON.stringify(v));
function setBusy(v){busy=v;app.querySelectorAll('button').forEach(x=>x.disabled=v)}
window.__dshInteractionSetBusy=setBusy;
window.__dshInteractionSetError=v=>{const el=app.querySelector('.error');if(el)el.textContent=v||''};
const shieldSvg='<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10Z"/></svg>';
const askSvg='<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><path d="M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z"/></svg>';
const isApproval=data.kind==='Approval';
const head='<div class="head"><div class="head-left"><div class="icon-badge">'+(isApproval?shieldSvg:askSvg)+'</div><span class="badge">'+(isApproval?'操作确认':'等待回答')+'</span></div><span class="source">'+esc(data.source||'')+'</span></div>';
if(isApproval){
  app.innerHTML=head+'<div class="panel"><div class="tool-name">工具：'+esc(data.toolName||'未命名工具')+'</div>'+(data.reason?'<div class="detail">'+esc(data.reason)+'</div>':'')+'</div><div class="error"></div><div class="actions"><button class="action" data-a="cancel">取消</button><button class="action danger" data-a="reject">拒绝</button><button class="action primary" data-a="allow">允许一次</button></div>';
}else{
  let html=head;
  (data.questions||[]).forEach((q,qi)=>{
    html+='<section class="question">'+(q.header?'<div class="q-header">'+esc(q.header)+'</div>':'')+'<div class="q-prompt">'+esc(q.question)+'</div>'+(q.detail?'<div class="detail">'+esc(q.detail)+'</div>':'')+'<div class="choices">';
    (q.options||[]).forEach(o=>{html+='<button type="button" class="choice '+(q.multiSelect?'multi':'')+'" data-q="'+qi+'" data-o="'+esc(o.label)+'"><span class="mark"></span><span><div class="label">'+esc(o.label)+'</div>'+(o.description?'<div class="desc">'+esc(o.description)+'</div>':'')+'</span></button>';});
    html+='</div><textarea data-c="'+qi+'" placeholder="可选：填写自定义回答"></textarea></section>';
  });
  app.innerHTML=html+'<div class="error"></div><div class="actions"><button class="action" data-a="cancel">取消</button><button class="action primary" data-a="submit">提交回答</button></div>';
  let selected=(data.questions||[]).map(()=>[]);
  app.addEventListener('click',e=>{
    let b=e.target.closest('.choice');
    if(b){
      let qi=+b.dataset.q,q=data.questions[qi],label=b.dataset.o;
      if(q.multiSelect){selected[qi]=selected[qi].includes(label)?selected[qi].filter(x=>x!==label):selected[qi].concat(label);b.classList.toggle('sel',selected[qi].includes(label))}
      else{selected[qi]=[label];app.querySelectorAll('.choice[data-q="'+qi+'"]').forEach(x=>x.classList.toggle('sel',x===b));app.querySelector('[data-c="'+qi+'"]').value=''}
      reportSize();return;
    }
    let a=e.target.closest('[data-a]')?.dataset.a;
    if(!a||busy)return;
    if(a==='cancel'){setBusy(true);send({type:'interaction',action:'cancel'});return}
    if(a==='submit'){
      let answers=[],missing=false;
      data.questions.forEach((q,qi)=>{let custom=app.querySelector('[data-c="'+qi+'"]').value.trim(),sel=custom&&!q.multiSelect?[]:selected[qi];if(!custom&&!sel.length)missing=true;let answer={id:q.id,selected:sel};if(custom)answer.custom=custom;answers.push(answer)});
      if(missing){window.__dshInteractionSetError('请为每个问题选择选项或填写回答。');reportSize();return}
      setBusy(true);send({type:'interaction',action:'submit',answers});
    }
  });
}
if(isApproval){
  app.addEventListener('click',e=>{let a=e.target.closest('[data-a]')?.dataset.a;if(!a||busy)return;if(a==='cancel'||a==='allow'||a==='reject'){setBusy(true);send({type:'interaction',action:a})}});
}
setTimeout(reportSize,0);setTimeout(reportSize,80);setTimeout(reportSize,250);
</script></body></html>
""";
}
