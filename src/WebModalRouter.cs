using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;

namespace DshLauncher;

internal static class WebModalRouter
{
    public static void Open(WebView2 web, AppSettings s, string page)
    {
        var data = new
        {
            page,
            version = VersionHelper.Current,
            attachPort = s.AttachPort,
            workingDirectory = s.WorkingDirectory,
            manager = new { s.Manager.Enabled, s.Manager.ServerUrl, s.Manager.AgentName, s.Manager.PairingCode },
            closeExits = s.CloseExits,
            autoStart = s.AutoStart,
            openLinksInWebView = s.OpenLinksInWebView,
            handleAgentQuestions = s.HandleAgentQuestions,
            ssh = s.SshConnections.Select(x => new { x.Name, x.Host, x.Port, x.User, x.AuthMethod, x.KeyPath, x.LocalPort, x.RemotePort, x.AutoConnect }),
            history = "",
            plugins = Array.Empty<object>(),
        };
        Open(web, page, data);
    }

    public static void Open(WebView2 web, string page, object? data = null)
    {
        var cwv = web.CoreWebView2;
        if (cwv == null)
        {
            Diag.Log($"WebModalRouter.Open skipped page={page}: CoreWebView2 is null");
            return;
        }
        var json = JsonSerializer.Serialize(data ?? new { page }, JsonOptions);
        var payload = JsonSerializer.Serialize(json);
        var script = "(function(){try{if(!window.__dshModal){" + Script + "}window.__dshModal(" + payload + ");}catch(e){document.body.setAttribute('data-dsh-modal-error',String(e));throw e;}})();";
        _ = cwv.ExecuteScriptAsync(script);
    }

    public static Task Install(WebView2 web)
    {
        return web.CoreWebView2 != null
            ? web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(Script)
            : Task.CompletedTask;
    }

    public static bool TryHandle(string raw, Action<string, JsonElement> action)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (!string.Equals(Prop(root, "type").GetString(), "modal", StringComparison.OrdinalIgnoreCase)) return false;
            action(Prop(root, "action").GetString() ?? "", root.TryGetProperty("payload", out var payload) ? payload : default);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static JsonElement Prop(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object) return default;
        foreach (var property in value.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return default;
    }

    private const string Script = """
(function(){
  if(window.__dshModal)return;
  var zh=(navigator.language||'').toLowerCase().indexOf('zh')===0;
  var t=function(c,e){return zh?c:e};
  var send=function(a,p){try{chrome.webview.postMessage(JSON.stringify({type:'modal',action:a,payload:p||{}}));}catch(_){}};
  var esc=function(x){return String(x??'').replace(/[&<>"']/g,function(c){return {'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c];});};
  var ver=function(v){v=String(v??'').trim();return v?(/^v/i.test(v)?v:'v'+v):'';};

  var ICONS={
    logs:'<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><polyline points="4 17 10 11 4 5"/><line x1="12" y1="19" x2="20" y2="19"/></svg>',
    ssh:'<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="3" width="20" height="7" rx="2"/><rect x="2" y="14" width="20" height="7" rx="2"/><line x1="6" y1="6.5" x2="6.01" y2="6.5"/><line x1="6" y1="17.5" x2="6.01" y2="17.5"/></svg>',
    'ssh-edit':'<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 20h9"/><path d="M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4Z"/></svg>',
    plugins:'<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2v4"/><path d="M8 2v4"/><path d="M16 2v4"/><rect x="4" y="6" width="16" height="10" rx="3"/><path d="M12 16v6"/></svg>',
    manager:'<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="5" r="3"/><circle cx="5" cy="19" r="3"/><circle cx="19" cy="19" r="3"/><path d="M12 8v4l-5 4"/><path d="M12 12l5 4"/></svg>',
    about:'<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><path d="M12 16v-4"/><path d="M12 8h.01"/></svg>',
    refresh:'<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 12a9 9 0 0 1 15-6.7L21 8"/><path d="M21 3v5h-5"/><path d="M21 12a9 9 0 0 1-15 6.7L3 16"/><path d="M3 21v-5h5"/></svg>',
    copy:'<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></svg>',
    folder:'<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4 20h16a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9l-2-2H4a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2Z"/></svg>',
    trash:'<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 6h18"/><path d="M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6"/><path d="M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2"/></svg>',
    plus:'<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"><path d="M12 5v14M5 12h14"/></svg>',
    key:'<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><circle cx="7.5" cy="15.5" r="5.5"/><path d="m21 2-9.6 9.6"/><path d="m15.5 7.5 3 3L22 7l-3-3"/></svg>',
    lock:'<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="11" width="18" height="11" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/></svg>',
    eye:'<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7-10-7-10-7Z"/><circle cx="12" cy="12" r="3"/></svg>',
    eyeOff:'<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M9.88 9.88a3 3 0 1 0 4.24 4.24"/><path d="M10.73 5.08A10.43 10.43 0 0 1 12 5c6.4 0 10 7 10 7a13.16 13.16 0 0 1-1.67 2.68"/><path d="M6.61 6.61A13.53 13.53 0 0 0 2 12s3.6 7 10 7a9.74 9.74 0 0 0 5.39-1.61"/><line x1="2" y1="2" x2="22" y2="22"/></svg>',
    search:'<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><circle cx="11" cy="11" r="8"/><path d="m21 21-4.3-4.3"/></svg>',
    brand:'<svg width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2 3 7v10l9 5 9-5V7l-9-5Z"/><path d="m3 7 9 5 9-5"/><path d="M12 12v10"/></svg>'
  };

  var state={page:'about',logAutoScroll:true,logFilter:'',logLines:[]};

  function classifyLogLine(line){
    var s=String(line||'');
    if(/(\[err\]|error|failed|exception|fatal|失败|异常)/i.test(s))return 'err';
    if(/(\[warn\]|warning|warn|警告|重试)/i.test(s))return 'warn';
    if(/^(>>>|\[launcher\])/i.test(s.replace(/^\[[^\]]+\]\s*/,''))||/(✓|成功|就绪|ready|connected|已连接)/i.test(s))return 'ok';
    return '';
  }

  function renderLogLines(container,lines,filter,autoScroll){
    if(!container)return;
    var q=(filter||'').trim().toLowerCase();
    var matched=q?lines.filter(function(l){return l.toLowerCase().indexOf(q)>=0;}):lines;
    var capped=matched.length>2000?matched.slice(matched.length-2000):matched;
    if(!capped.length){
      container.innerHTML='<div class="empty-inline">'+(q?t('没有匹配的日志行','No matching log lines'):t('暂无日志记录','No logs yet'))+'</div>';
    }else{
      var frag=document.createDocumentFragment();
      for(var i=0;i<capped.length;i++){
        var div=document.createElement('div');
        var cls=classifyLogLine(capped[i]);
        div.className='log-line'+(cls?' '+cls:'');
        div.textContent=capped[i];
        frag.appendChild(div);
      }
      container.innerHTML='';
      container.appendChild(frag);
    }
    var countEl=document.getElementById('log-count');
    if(countEl)countEl.textContent=q?(matched.length+' / '+lines.length+' '+t('行','lines')):(lines.length+' '+t('行','lines'));
    if(autoScroll)container.scrollTop=container.scrollHeight;
  }

  window.__dshModalAppendLog=function(sourceId,line){
    if(state.page!=='logs'||state.logSourceId!==sourceId||state.logMode==='remote')return;
    state.logLines.push(String(line??''));
    if(state.logLines.length>4000)state.logLines=state.logLines.slice(state.logLines.length-3500);
    var box=document.getElementById('log-view');
    if(!box)return;
    var q=(state.logFilter||'').trim().toLowerCase();
    var countEl=document.getElementById('log-count');
    if(!q||String(line).toLowerCase().indexOf(q)>=0){
      var empty=box.querySelector('.empty-inline');
      if(empty)empty.remove();
      var div=document.createElement('div');
      var cls=classifyLogLine(line);
      div.className='log-line'+(cls?' '+cls:'');
      div.textContent=String(line??'');
      box.appendChild(div);
      while(box.childElementCount>2000)box.removeChild(box.firstElementChild);
      if(state.logAutoScroll)box.scrollTop=box.scrollHeight;
    }
    if(countEl){
      var shown=q?box.childElementCount:state.logLines.length;
      countEl.textContent=q?(shown+' / '+state.logLines.length+' '+t('行','lines')):(state.logLines.length+' '+t('行','lines'));
    }
  };

  window.__dshModalSetSshKey=function(path){var el=document.getElementById('ssh-key');if(el)el.value=path||'';};
  window.__dshModalSetSshTestResult=function(text,ok){
    var el=document.getElementById('ssh-test-result');
    if(!el)return;
    el.textContent=text||'';
    el.className='alert '+(ok?'success':'error');
    el.hidden=!text;
  };
  window.__dshModalNotice=function(kind,text){
    if(kind==='confirm-key-overwrite'){
      if(confirm(t('密钥已存在：','Key already exists: ')+text+'\n'+t('是否覆盖？','Overwrite?'))){
        send('ssh.generateKey',{path:text,overwrite:true});
      }
      return;
    }
    var el=document.getElementById('modal-toast');
    if(!el)return;
    el.textContent=text||'';
    el.className='toast '+(kind==='error'?'error':'info');
    el.hidden=!text;
    clearTimeout(window.__dshModalToastTimer);
    if(text)window.__dshModalToastTimer=setTimeout(function(){el.hidden=true;},3600);
  };
  window.__dshModalAppendPluginOutput=function(line){
    var el=document.getElementById('plugin-output');
    if(!el)return;
    el.hidden=false;
    var pre=el.querySelector('pre');
    if(pre){pre.textContent+=(pre.textContent?'\n':'')+String(line??'');pre.scrollTop=pre.scrollHeight;}
  };

  var toggleSwitch=function(id,checked,label){
    return '<label class="switch-row"><span class="switch-label">'+label+'</span><span class="switch"><input id="'+id+'" type="checkbox" '+(checked?'checked':'')+'><span class="slider"></span></span></label>';
  };

  window.__dshModal=function(raw){
    var parsed=typeof raw==='string'?JSON.parse(raw):raw;
    if(typeof parsed==='string'){try{parsed=JSON.parse(parsed);}catch(_){}}
    var m=parsed||{};
    var page=String(m.page||'about').trim().toLowerCase();
    state.page=page;

    var titles={
      manager:t('dsh-manager 管理台','dsh-manager'),
      plugins:t('插件管理','Plugins'),
      logs:t('运行日志','Logs'),
      ssh:t('SSH 远程连接','SSH Connections'),
      'ssh-edit':(m.mode==='edit'?t('编辑 SSH 连接','Edit SSH Connection'):t('新增 SSH 连接','New SSH Connection')),
      about:t('关于 DshLauncher','About DshLauncher')
    };
    if(!titles[page])page='about';

    var headerSub='',headerRight='',body='';

    if(page==='logs'){
      var sources=m.sources||[];
      state.logSourceId=m.sourceId||'local';
      state.logMode=m.logMode||'local';
      var rawHistory=String(m.history||'');
      state.logLines=rawHistory?rawHistory.replace(/\r\n/g,'\n').split('\n'):[];
      if(state.logLines.length&&state.logLines[state.logLines.length-1]==='')state.logLines.pop();
      headerSub=(state.logMode!=='remote'?'<span class="live-tag"><span class="dot pulse success"></span>'+t('实时','Live')+'</span>':'<span class="pill accent">SSH</span>')+
        (m.logFile?'<span class="mono-path" title="'+esc(m.logFile)+'">'+esc(m.logFile)+'</span>':'');
      var sourceOptions=sources.map(function(s){
        return '<option value="'+esc(s.id)+'" '+(s.id===state.logSourceId?'selected':'')+'>'+esc(s.label)+'</option>';
      }).join('');
      headerRight='<div class="head-controls"><select id="log-source" class="select-sm" aria-label="'+t('日志来源','Log source')+'">'+sourceOptions+'</select>'+
        (m.sourceKind==='ssh'
          ?'<div class="seg"><button type="button" class="'+(state.logMode!=='remote'?'active':'')+'" data-log-mode="local">'+t('连接日志','Tunnel')+'</button><button type="button" class="'+(state.logMode==='remote'?'active':'')+'" data-log-mode="remote">'+t('远端 dsh','Remote dsh')+'</button></div>'
          :'')+
        '</div>';
      body='<div class="log-shell">'+
        '<div class="toolbar">'+
          '<div class="search-wrap">'+ICONS.search+'<input id="log-filter" value="'+esc(state.logFilter)+'" placeholder="'+t('搜索关键字…','Filter logs…')+'">'+(state.logFilter?'<button type="button" class="clear-x" id="log-filter-clear">×</button>':'')+'</div>'+
          '<span id="log-count" class="pill muted">0 '+t('行','lines')+'</span>'+
          '<label class="toggle-chip"><input type="checkbox" id="log-autoscroll" '+(state.logAutoScroll?'checked':'')+'><span>'+t('自动滚动','Auto-scroll')+'</span></label>'+
          '<button type="button" class="btn-icon" id="log-refresh" title="'+t('刷新','Refresh')+'">'+ICONS.refresh+'<span>'+t('刷新','Refresh')+'</span></button>'+
          '<button type="button" class="btn-icon" id="log-copy" title="'+t('复制','Copy')+'">'+ICONS.copy+'<span>'+t('复制','Copy')+'</span></button>'+
          '<button type="button" class="btn-icon" id="log-opendir" title="'+t('打开目录','Open folder')+'">'+ICONS.folder+'<span>'+t('目录','Folder')+'</span></button>'+
          (state.logMode!=='remote'?'<button type="button" class="btn-icon danger" id="log-clear" title="'+t('清空','Clear')+'">'+ICONS.trash+'<span>'+t('清空','Clear')+'</span></button>':'')+
        '</div>'+
        '<div id="log-view" class="log-view"></div>'+
      '</div>';
    }else if(page==='ssh'){
      var list=m.ssh||[];
      var isSshMode=m.startupMode==='ssh';
      headerSub=isSshMode
        ?'<span class="pill accent">'+t('默认启动','Default')+'</span> <span>SSH · '+esc(m.defaultConnection||'-')+'</span>'
        :'<span>'+t('默认启动：本地 DSH','Default startup: Local DSH')+'</span>';
      headerRight='<div class="head-controls">'+
        (isSshMode?'<button type="button" id="ssh-reset-default">'+t('恢复默认启动本地','Reset default to Local')+'</button>':'')+
        '<button type="button" class="primary" id="ssh-add">'+ICONS.plus+'<span>'+t('新增连接','Add SSH')+'</span></button>'+
      '</div>';
      if(!list.length){
        body='<div class="empty-state">'+
          '<div class="empty-emblem">'+ICONS.ssh+'</div>'+
          '<h3>'+t('尚未配置 SSH 远程连接','No SSH connections yet')+'</h3>'+
          '<p>'+t('添加远程 Linux / macOS 服务器，在本地窗口中无缝运行并管理远端 dsh 实例。','Add a remote Linux or macOS server to launch and manage dsh remotely.')+'</p>'+
          '<button type="button" class="primary" id="ssh-add-empty">'+ICONS.plus+'<span>'+t('新增 SSH 连接','Add SSH connection')+'</span></button>'+
        '</div>';
      }else{
        body='<div class="card-list">'+list.map(function(x){
          var n=x.name||x.Name||'';
          var host=(x.user||x.User||'')+'@'+(x.host||x.Host||'')+':'+(x.port||x.Port||22);
          var auth=(x.authMethod||x.AuthMethod)==='password'?t('密码认证','Password'):t('密钥认证','Private key');
          var auto=(x.autoConnect??x.AutoConnect)?t('自动连接','Auto-connect'):t('手动连接','Manual');
          var st=String(x.state||x.State||'stopped').toLowerCase();
          var stLabel=st==='running'?t('已连接','Connected'):(st==='starting'?t('连接中','Connecting'):t('未连接','Stopped'));
          var stClass=st==='running'?'success':(st==='starting'?'warning':'muted');
          var isDef=isSshMode&&m.defaultConnection===n;
          return '<article class="glass-card list-card">'+
            '<div class="list-card-main">'+
              '<div class="list-card-title">'+
                '<strong>'+esc(n)+'</strong>'+
                '<span class="pill '+stClass+'"><span class="dot '+stClass+(st==='starting'?' pulse':'')+'"></span>'+stLabel+'</span>'+
                (isDef?'<span class="pill accent">'+t('默认启动','Default')+'</span>':'')+
              '</div>'+
              '<div class="list-card-meta"><code class="chip-code">'+esc(host)+'</code><span>'+esc(auth)+'</span><span>·</span><span>'+esc(auto)+'</span></div>'+
            '</div>'+
            '<div class="list-card-actions">'+
              '<button type="button" data-edit="'+esc(n)+'">'+t('编辑','Edit')+'</button>'+
              (!isDef?'<button type="button" data-set-default="'+esc(n)+'">'+t('设为默认','Set default')+'</button>':'')+
              '<button type="button" class="danger" data-del="'+esc(n)+'">'+t('删除','Delete')+'</button>'+
              '<button type="button" class="primary" data-connect="'+esc(n)+'">'+(st==='running'?t('切换窗口','Focus'):t('连接','Connect'))+'</button>'+
            '</div>'+
          '</article>';
        }).join('')+'</div>';
      }
    }else if(page==='ssh-edit'){
      var c=m.config||{};
      var hosts=m.sshHosts||[];
      var authMethod=(c.authMethod||c.AuthMethod||'key')==='password'?'password':'key';
      var isEdit=m.mode==='edit';
      headerSub=isEdit?t('修改已保存的连接配置','Update saved SSH connection'):t('配置新的远程服务器连接','Configure a new remote SSH host');
      headerRight='<button type="button" id="ssh-back">← '+t('返回列表','Back')+'</button>';
      var importOpts='<option value="">'+t('从本机 ~/.ssh/config 选择主机…','Choose host from ~/.ssh/config…')+'</option>'+
        hosts.map(function(h,idx){return '<option value="'+idx+'">'+esc(h.alias||h.hostName||'SSH')+(h.hostName?' ('+esc(h.hostName)+')':'')+'</option>';}).join('');
      body='<form id="ssh-form" class="form-stack">'+
        (hosts.length?'<div class="glass-card section-card"><div class="section-head"><h3>'+t('从 SSH Config 导入','Import from ~/.ssh/config')+'</h3></div><div class="inline-row"><select id="ssh-import">'+importOpts+'</select><button type="button" id="ssh-import-apply">'+t('导入配置','Import')+'</button></div></div>':'')+
        '<div class="glass-card section-card"><div class="section-head"><h3>'+t('连接信息','Connection')+'</h3></div>'+
          '<div class="grid-2">'+
            '<label class="field span-2"><span>'+t('连接名称','Name')+'</span><input id="ssh-name" value="'+esc(c.name||c.Name||'')+'" placeholder="'+t('留空将使用 user@host','Defaults to user@host')+'"></label>'+
            '<label class="field"><span>'+t('主机地址 *','Host *')+'</span><input id="ssh-host" required value="'+esc(c.host||c.Host||'')+'" placeholder="192.168.1.10 / example.com"></label>'+
            '<label class="field"><span>'+t('SSH 端口','Port')+'</span><input id="ssh-port" type="number" min="1" max="65535" value="'+esc(c.port||c.Port||22)+'"></label>'+
            '<label class="field span-2"><span>'+t('用户名 *','Username *')+'</span><input id="ssh-user" required value="'+esc(c.user||c.User||'')+'" placeholder="root / ubuntu"></label>'+
          '</div>'+
        '</div>'+
        '<div class="glass-card section-card"><div class="section-head"><h3>'+t('身份验证','Authentication')+'</h3></div>'+
          '<input type="hidden" id="ssh-auth" value="'+authMethod+'">'+
          '<div class="auth-cards">'+
            '<button type="button" class="choice-card '+(authMethod==='key'?'active':'')+'" data-auth-pick="key">'+ICONS.key+'<span><b>'+t('私钥认证','Private Key')+'</b><small>'+t('使用本地 SSH 密钥文件','Authenticate via key file')+'</small></span></button>'+
            '<button type="button" class="choice-card '+(authMethod==='password'?'active':'')+'" data-auth-pick="password">'+ICONS.lock+'<span><b>'+t('密码认证','Password')+'</b><small>'+t('使用登录密码连接','Authenticate via password')+'</small></span></button>'+
          '</div>'+
          '<div id="ssh-key-section"'+(authMethod==='password'?' hidden':'')+'>'+
            '<label class="field"><span>'+t('私钥路径','Private key path')+'</span><div class="inline-row"><input id="ssh-key" value="'+esc(c.keyPath||c.KeyPath||'')+'" placeholder="~/.ssh/id_ed25519"><button type="button" id="ssh-browse-key">'+t('浏览…','Browse…')+'</button><button type="button" id="ssh-gen-key">'+t('生成密钥','Generate')+'</button><button type="button" id="ssh-copy-pub">'+t('复制公钥','Copy pubkey')+'</button></div></label>'+
          '</div>'+
          '<div id="ssh-pwd-section"'+(authMethod==='key'?' hidden':'')+'>'+
            '<label class="field"><span>'+t('SSH 密码','Password')+'</span><div class="input-eye"><input id="ssh-password" type="password" value="'+esc(c.password||c.Password||'')+'"><button type="button" class="eye-btn" id="ssh-pwd-toggle" title="'+t('显示/隐藏密码','Show/Hide')+'"><span class="eye-ic">'+ICONS.eye+'</span></button></div></label>'+
          '</div>'+
        '</div>'+
        '<div class="glass-card section-card"><div class="section-head"><h3>'+t('端口转发与远端路径','Ports & Remote Paths')+'</h3></div>'+
          '<div class="grid-2">'+
            '<label class="field"><span>'+t('本地转发端口 (0=自动)','Local port (0=auto)')+'</span><input id="ssh-local" type="number" min="0" value="'+esc(c.localPort??c.LocalPort??0)+'"></label>'+
            '<label class="field"><span>'+t('远端 dsh 端口 (0=自动)','Remote dsh port (0=auto)')+'</span><input id="ssh-remote" type="number" min="0" value="'+esc(c.remotePort??c.RemotePort??0)+'"></label>'+
            '<label class="field"><span>'+t('远端 Node 路径','Remote Node path')+'</span><input id="ssh-node" value="'+esc(c.remoteNode||c.RemoteNode||'')+'" placeholder="'+t('留空自动探测','Auto-detect if empty')+'"></label>'+
            '<label class="field"><span>'+t('远端 dsh 路径','Remote dsh path')+'</span><input id="ssh-dsh" value="'+esc(c.remoteDshBin||c.RemoteDshBin||'')+'" placeholder="'+t('留空自动探测','Auto-detect if empty')+'"></label>'+
          '</div>'+
        '</div>'+
        '<div class="glass-card section-card"><div class="section-head"><h3>'+t('连接行为','Behavior')+'</h3></div>'+
          toggleSwitch('ssh-stop',(c.stopRemoteOnClose??c.StopRemoteOnClose??true),t('关闭窗口时停止本连接启动的远端实例（复用实例保留）'))+
          toggleSwitch('ssh-auto',(c.autoConnect??c.AutoConnect??true),t('启动器启动时自动连接'))+
        '</div>'+
        '<div id="ssh-test-result" class="alert" hidden></div>'+
        '<div class="form-footer">'+
          '<button type="button" id="ssh-test">'+t('测试连接','Test connection')+'</button>'+
          '<div class="spacer"></div>'+
          '<button type="button" id="ssh-cancel">'+t('取消','Cancel')+'</button>'+
          '<button type="submit" class="primary" id="ssh-save">'+t('保存连接','Save')+'</button>'+
        '</div>'+
      '</form>';
    }else if(page==='plugins'){
      var canManage=m.canManagePlugins!==false;
      var plugins=m.plugins||[];
      headerSub='<span class="pill accent">'+esc(m.sourceLabel||t('本地 DSH','Local DSH'))+'</span>';
      headerRight='<div class="head-controls">'+
        (canManage?'<button type="button" id="plugins-import">'+t('导入列表','Import')+'</button><button type="button" id="plugins-export">'+t('导出列表','Export')+'</button>':'')+
        '<button type="button" class="btn-icon" id="plugins-refresh">'+ICONS.refresh+'<span>'+t('刷新','Refresh')+'</span></button>'+
      '</div>';
      body='<div class="plugins-shell">'+
        '<div class="toolbar">'+
          '<div class="search-wrap"><span class="cmd-prefix">dsh add</span><input id="pkg" placeholder="'+t('输入插件包名，如 dshmarket 或 @scope/pkg…','Package name, e.g. dshmarket…')+'"></div>'+
          '<button type="button" class="primary" id="plugin-install">'+ICONS.plus+'<span>'+t('安装','Install')+'</span></button>'+
          '<button type="button" id="plugin-update-all">'+t('全部更新','Update all')+'</button>'+
        '</div>'+
        (m.notice?'<div class="alert success">'+esc(m.notice)+'</div>':'')+
        (m.error?'<div class="alert error">'+esc(m.error)+'</div>':'')+
        (m.isRemote
          ?'<div class="info-banner">'+t('远端模式支持直接输入包名安装、更新、卸载；点击「刷新」可在输出区查看远端插件列表。','Remote mode runs plugin commands over SSH. Click Refresh to list installed remote plugins below.')+'</div>'
          :'')+
        '<div class="card-list" id="plist">'+(plugins.length?plugins.map(function(x){
          var p=x.package||x.Package||'',spec=x.spec||x.Spec||'',version=x.version||x.Version||'';
          var kind=(x.isBundle||x.IsBundle)?'bundle':((x.isTemplate||x.IsTemplate)?'template':'plugin');
          var shown=version||spec||t('未指定版本','unspecified');
          var declared=version&&spec&&version!==spec?(' · spec: '+spec):'';
          return '<article class="glass-card list-card plugin-item" data-pkg="'+esc(p)+'">'+
            '<div class="list-card-main">'+
              '<div class="list-card-title"><strong>'+esc(p)+'</strong><span class="pill accent">'+esc(kind)+'</span></div>'+
              '<div class="list-card-meta"><code class="chip-code">'+esc(shown)+'</code>'+(declared?'<span>'+esc(declared.slice(3))+'</span>':'')+'</div>'+
            '</div>'+
            '<div class="list-card-actions">'+
              '<button type="button" data-plugin-update="'+esc(p)+'">'+t('更新','Update')+'</button>'+
              '<button type="button" class="danger" data-plugin-remove="'+esc(p)+'">'+t('移除','Remove')+'</button>'+
            '</div>'+
          '</article>';
        }).join(''):(m.isRemote?'':'<div class="empty-state"><div class="empty-emblem">'+ICONS.plugins+'</div><h3>'+t('尚未安装插件','No plugins installed')+'</h3><p>'+t('在上方输入插件包名即可快速安装。','Enter a package name above to install a plugin.')+'</p></div>'))+'</div>'+
        '<div id="plugin-output" class="glass-card output-drawer"'+(m.output?'':' hidden')+'><h4>'+t('执行输出','Command output')+'</h4><pre>'+esc(m.output||'')+'</pre></div>'+
      '</div>';
    }else if(page==='manager'){
      var mm=m.manager||{},agents=mm.agents||[],instances=mm.instances||[],proxy=(mm.diagnostics&&mm.diagnostics.proxy)||{};
      var errHtml=mm.error?'<div class="alert error">'+esc(mm.error)+'</div>':'';
      var noteHtml=mm.notice?'<div class="alert success">'+esc(mm.notice)+'</div>':'';
      if(!mm.authenticated){
        headerSub=t('连接到团队中央管理节点','Connect to central dsh-manager');
        body='<div class="center-box"><div class="glass-card section-card login-card">'+
          '<div class="login-head"><div class="icon-badge lg">'+ICONS.manager+'</div><div><h3>'+t('登录 dsh-manager','Sign in to dsh-manager')+'</h3><p class="muted-text">'+t('管理分布式 Agent 与远程 dsh 实例','Manage distributed agents & remote instances')+'</p></div></div>'+
          errHtml+noteHtml+
          '<div class="form-stack">'+
            '<label class="field"><span>'+t('服务器地址','Server URL')+'</span><input id="manager-url" value="'+esc(mm.serverUrl||'')+'" placeholder="https://manager.example.com"></label>'+
            '<label class="field"><span>'+t('用户名','Username')+'</span><input id="manager-username" value="'+esc(mm.username||'')+'" autocomplete="username"></label>'+
            '<label class="field"><span>'+t('密码','Password')+'</span><div class="input-eye"><input id="manager-password" type="password" autocomplete="current-password"><button type="button" class="eye-btn" id="mgr-pwd-toggle" title="'+t('显示/隐藏密码','Show/Hide')+'"><span class="eye-ic">'+ICONS.eye+'</span></button></div></label>'+
            '<div class="form-footer"><div class="spacer"></div><button type="button" class="primary" id="manager-login">'+t('登录','Sign in')+'</button></div>'+
          '</div>'+
        '</div></div>';
      }else{
        var onlineCount=agents.filter(function(a){return a.online;}).length;
        var runCount=instances.filter(function(i){return String(i.state||'').toLowerCase()==='running';}).length;
        headerSub='<span class="pill success"><span class="dot success"></span>'+esc(mm.username||'')+'</span>'+(mm.managerVersion?'<span class="mono-path">'+esc(ver(mm.managerVersion))+'</span>':'');
        headerRight='<div class="head-controls"><button type="button" class="btn-icon" id="manager-refresh">'+ICONS.refresh+'<span>'+t('刷新','Refresh')+'</span></button><button type="button" id="manager-logout">'+t('退出登录','Sign out')+'</button></div>';
        body='<div class="form-stack">'+noteHtml+errHtml+
          '<div class="stats-grid">'+
            '<div class="glass-card stat-box"><span class="stat-val">'+onlineCount+' / '+agents.length+'</span><span class="stat-lbl">'+t('在线 Agents','Online Agents')+'</span></div>'+
            '<div class="glass-card stat-box"><span class="stat-val">'+runCount+' / '+instances.length+'</span><span class="stat-lbl">'+t('运行中实例','Running Instances')+'</span></div>'+
            '<div class="glass-card stat-box"><span class="stat-val">'+esc((proxy.wsOpenFailed||0)+(proxy.wsHeartbeatFailed||0)+(proxy.tunnelDropped||0))+'</span><span class="stat-lbl">'+t('代理异常计数','Proxy Anomalies')+'</span></div>'+
          '</div>'+
          '<section class="glass-card section-card"><div class="section-head"><h3>'+t('Agents','Agents')+' <span class="pill muted">'+agents.length+'</span></h3></div>'+
            '<div class="card-list">'+(agents.length?agents.map(function(x){
              return '<article class="list-card inner"><div class="list-card-main">'+
                '<div class="list-card-title"><strong>'+esc(x.name||x.agentId)+'</strong><span class="pill '+(x.online?'success':'error')+'"><span class="dot '+(x.online?'success':'error')+'"></span>'+(x.online?t('在线','Online'):t('离线','Offline'))+'</span></div>'+
                '<div class="list-card-meta"><span>'+esc(x.platform||'')+'</span><span>·</span><span>'+esc(x.agentVersion||x.launcherVersion||'')+'</span><span>·</span><code class="chip-code">'+esc(x.agentId)+'</code></div>'+
              '</div></article>';
            }).join(''):'<p class="muted-text">'+t('暂无在线 Agent','No agents')+'</p>')+'</div>'+
          '</section>'+
          '<section class="glass-card section-card"><div class="section-head"><h3>'+t('dsh 实例','dsh Instances')+' <span class="pill muted">'+instances.length+'</span></h3></div>'+
            '<div class="card-list">'+(instances.length?instances.map(function(x){
              var st=String(x.state||'unknown').toLowerCase();
              var ready=!!x.urlAvailable&&st==='running';
              var stCls=st==='running'?'success':(st==='failed'?'error':'muted');
              return '<article class="list-card inner column"><div class="list-card-row">'+
                '<div class="list-card-main">'+
                  '<div class="list-card-title"><strong>'+esc(x.displayName||x.instanceId)+'</strong><span class="pill '+stCls+'"><span class="dot '+stCls+'"></span>'+esc(x.state||'unknown')+'</span></div>'+
                  '<div class="list-card-meta"><span>'+esc(x.agentName||x.agentId)+'</span><span>·</span><code class="chip-code">'+esc(x.instanceId)+'</code>'+(x.version?'<span>·</span><span>'+esc(x.version)+'</span>':'')+'</div>'+
                  (x.error?'<div class="error-inline">'+esc(x.error)+'</div>':'')+
                '</div>'+
                (ready?'<button type="button" class="primary" data-manager-open="1" data-agent="'+esc(x.agentId)+'" data-instance="'+esc(x.instanceId)+'">'+t('打开 dsh','Open dsh')+'</button>':'')+
              '</div>'+
              '<div class="list-card-actions start">'+
                '<button type="button" data-manager-action="start" data-agent="'+esc(x.agentId)+'" data-instance="'+esc(x.instanceId)+'">'+t('启动','Start')+'</button>'+
                '<button type="button" data-manager-action="stop" data-agent="'+esc(x.agentId)+'" data-instance="'+esc(x.instanceId)+'">'+t('停止','Stop')+'</button>'+
                '<button type="button" data-manager-action="restart" data-agent="'+esc(x.agentId)+'" data-instance="'+esc(x.instanceId)+'">'+t('重启','Restart')+'</button>'+
                '<button type="button" data-manager-action="sync" data-agent="'+esc(x.agentId)+'" data-instance="'+esc(x.instanceId)+'">'+t('同步','Sync')+'</button>'+
                '<button type="button" data-manager-action="update" data-agent="'+esc(x.agentId)+'" data-instance="'+esc(x.instanceId)+'">'+t('更新','Update')+'</button>'+
              '</div></article>';
            }).join(''):'<p class="muted-text">'+t('暂无实例','No instances')+'</p>')+'</div>'+
          '</section>'+
        '</div>';
      }
    }else{
      var dshState=m.dshVersionState||(m.dshVersion?'ready':'missing');
      var dshText=dshState==='loading'?t('读取中…','Loading…'):(m.dshVersion||t('未检测到','Not detected'));
      var lState=m.launcherUpdateState||'idle';
      var dState=m.dshUpdateState||'idle';
      var checking=lState==='checking'||dState==='checking';
      var lText=m.launcherUpdateMessage||(lState==='checking'?t('检查中…','Checking…'):t('尚未检查','Not checked yet'));
      var dText=m.dshUpdateMessage||(dState==='checking'?t('检查中…','Checking…'):t('尚未检查','Not checked yet'));
      var lCls=lState==='error'?'error':(lState==='available'?'accent':(lState==='upToDate'?'success':'muted'));
      var dCls=dState==='error'?'error':(dState==='available'?'accent':(dState==='upToDate'?'success':'muted'));
      headerSub='<span class="pill accent">'+esc(m.sourceLabel||t('本地 DSH','Local DSH'))+'</span>';
      body='<div class="form-stack">'+
        '<div class="glass-card hero-card">'+
          '<div class="hero-left"><div class="brand-emblem">'+ICONS.brand+'</div><div><div class="hero-title">DshLauncher <span class="pill accent">'+esc(ver(m.version))+'</span></div><p class="muted-text">'+t('DeepSeek Harness 桌面启动器与多连接管理宿主','Desktop launcher & multi-connection host')+'</p></div></div>'+
          (m.projectUrl?'<a class="btn-link" href="'+esc(m.projectUrl)+'">GitHub ↗</a>':'')+
        '</div>'+
        '<div class="glass-card section-card">'+
          '<div class="kv-row"><span>'+t('启动器版本','Launcher version')+'</span><code class="chip-code">'+esc(ver(m.version))+'</code></div>'+
          '<div class="kv-row"><span>'+t('dsh 实例版本','dsh version')+' ('+esc(m.sourceLabel||t('本地','Local'))+')</span><code class="chip-code">'+esc(dshText)+'</code></div>'+
        '</div>'+
        '<div class="glass-card section-card">'+
          '<div class="section-head"><h3>'+t('版本更新','Updates')+'</h3><button type="button" class="primary" id="launcher-check-update"'+(checking?' disabled':'')+'>'+ICONS.refresh+'<span>'+(checking?t('检查中…','Checking…'):t('检查更新','Check for updates'))+'</span></button></div>'+
          '<div class="kv-row"><div><strong>DshLauncher</strong><div class="status-text '+lCls+'">'+esc(lText)+'</div></div><div class="inline-row">'+
            (lState==='available'&&m.launcherDownloadUrl?'<a class="btn-link primary" href="'+esc(m.launcherDownloadUrl)+'">'+t('下载','Download')+'</a>':'')+
            (lState==='available'&&m.launcherReleaseUrl?'<a class="btn-link" href="'+esc(m.launcherReleaseUrl)+'">'+t('发行说明','Release notes')+'</a>':'')+
          '</div></div>'+
          '<div class="kv-row"><div><strong>dsh</strong><div class="status-text '+dCls+'">'+esc(dText)+'</div></div><div class="inline-row">'+
            (m.canUpdateDsh!==false&&dState==='available'?'<button type="button" class="primary" id="dsh-update">'+t('更新 dsh','Update dsh')+'</button>':'')+
          '</div></div>'+
        '</div>'+
      '</div>';
    }

    var root=document.getElementById('app');
    if(!root){
      root=document.createElement('div');
      root.id='app';
      document.body.appendChild(root);
    }
    var st=document.getElementById('dsh-modal-style');
    if(!st){
      st=document.createElement('style');
      st.id='dsh-modal-style';
      document.head.appendChild(st);
    }
    st.textContent=CSS;

    root.className='modal-page page-'+page;
    root.innerHTML=
      '<header class="page-head">'+
        '<div class="page-head-left">'+
          '<div class="icon-badge">'+(ICONS[page]||ICONS.about)+'</div>'+
          '<div class="page-title-wrap"><h1>'+esc(titles[page])+'</h1>'+(headerSub?'<div class="page-sub">'+headerSub+'</div>':'')+'</div>'+
        '</div>'+
        (headerRight?'<div class="page-head-right">'+headerRight+'</div>':'')+
      '</header>'+
      '<main class="page-body">'+body+'</main>'+
      '<div id="modal-toast" class="toast" hidden></div>';

    if(page==='logs'){
      var logView=document.getElementById('log-view');
      renderLogLines(logView,state.logLines,state.logFilter,state.logAutoScroll);
      var filterInput=document.getElementById('log-filter');
      if(filterInput){
        filterInput.oninput=function(){state.logFilter=filterInput.value;renderLogLines(logView,state.logLines,state.logFilter,state.logAutoScroll);};
      }
      var autoChk=document.getElementById('log-autoscroll');
      if(autoChk){
        autoChk.onchange=function(){state.logAutoScroll=autoChk.checked;if(state.logAutoScroll&&logView)logView.scrollTop=logView.scrollHeight;};
      }
      var srcSel=document.getElementById('log-source');
      if(srcSel){
        srcSel.onchange=function(){send('logs.select',{sourceId:srcSel.value,mode:'local'});};
      }
    }else if(page==='ssh-edit'){
      var sshForm=document.getElementById('ssh-form');
      if(sshForm){
        sshForm.onsubmit=function(e){
          e.preventDefault();
          send('ssh.save',collectSshPayload());
        };
      }
    }

    function collectSshPayload(){
      var val=function(id){var el=document.getElementById(id);return el?el.value:'';};
      return {
        originalName:m.originalName||'',
        name:val('ssh-name'),
        host:val('ssh-host'),
        port:+(val('ssh-port')||22),
        user:val('ssh-user'),
        authMethod:val('ssh-auth')||'key',
        keyPath:val('ssh-key'),
        password:val('ssh-password'),
        localPort:+(val('ssh-local')||0),
        remotePort:+(val('ssh-remote')||0),
        remoteNode:val('ssh-node'),
        remoteDshBin:val('ssh-dsh'),
        stopRemoteOnClose:!!document.getElementById('ssh-stop')?.checked,
        autoConnect:!!document.getElementById('ssh-auto')?.checked
      };
    }

    function setAuthMode(mode){
      var auth=document.getElementById('ssh-auth');
      if(auth)auth.value=mode;
      root.querySelectorAll('[data-auth-pick]').forEach(function(b){b.classList.toggle('active',b.dataset.authPick===mode);});
      var k=document.getElementById('ssh-key-section'),p=document.getElementById('ssh-pwd-section');
      if(k)k.hidden=(mode==='password');
      if(p)p.hidden=(mode!=='password');
    }

    root.onclick=function(e){
      var el=e.target&&e.target.closest?e.target.closest('button,a,[data-log-mode],[data-auth-pick]'):null;
      if(!el)return;
      if(el.tagName==='A'&&el.href){
        e.preventDefault();
        send('openUrl',{url:el.href});
        return;
      }
      if(el.id==='log-filter-clear'){
        state.logFilter='';
        var fi=document.getElementById('log-filter');
        if(fi)fi.value='';
        renderLogLines(document.getElementById('log-view'),state.logLines,'',state.logAutoScroll);
      }
      else if(el.id==='log-refresh')send('logs.refresh',{sourceId:state.logSourceId,mode:state.logMode});
      else if(el.id==='log-opendir')send('logs.openDir',{sourceId:state.logSourceId});
      else if(el.id==='log-clear'){
        if(confirm(t('确定要清空当前日志吗？','Clear current log file?'))){
          send('logs.clear',{sourceId:state.logSourceId});
        }
      }
      else if(el.id==='log-copy'){
        var txt=state.logLines.join('\n');
        navigator.clipboard?.writeText(txt).then(function(){
          var sp=el.querySelector('span');
          if(sp){var old=sp.textContent;sp.textContent=t('已复制','Copied');setTimeout(function(){sp.textContent=old;},1400);}
        });
      }
      else if(el.dataset.logMode)send('logs.select',{sourceId:state.logSourceId,mode:el.dataset.logMode});
      else if(el.dataset.authPick)setAuthMode(el.dataset.authPick);
      else if(el.id==='ssh-pwd-toggle'||el.id==='mgr-pwd-toggle'){
        var inp=el.parentElement.querySelector('input');
        var ic=el.querySelector('.eye-ic');
        if(inp){var h=inp.type==='password';inp.type=h?'text':'password';if(ic)ic.innerHTML=h?ICONS.eyeOff:ICONS.eye;}
      }
      else if(el.id==='ssh-add'||el.id==='ssh-add-empty')send('ssh.form',{mode:'add'});
      else if(el.id==='ssh-reset-default')send('ssh.setDefaultLocal');
      else if(el.dataset.edit)send('ssh.form',{mode:'edit',name:el.dataset.edit});
      else if(el.dataset.del){
        if(confirm(t('确认删除 SSH 连接“','Delete SSH connection "')+el.dataset.del+t('”吗？','"?'))){
          send('ssh.delete',{name:el.dataset.del});
        }
      }
      else if(el.dataset.setDefault)send('ssh.setDefault',{name:el.dataset.setDefault});
      else if(el.dataset.connect)send('ssh.connect',{name:el.dataset.connect});
      else if(el.id==='ssh-back'||el.id==='ssh-cancel')send('ssh.list');
      else if(el.id==='ssh-browse-key')send('ssh.browseKey');
      else if(el.id==='ssh-gen-key')send('ssh.generateKey',{path:document.getElementById('ssh-key')?.value||''});
      else if(el.id==='ssh-copy-pub')send('ssh.copyPublicKey',{path:document.getElementById('ssh-key')?.value||''});
      else if(el.id==='ssh-test'){
        var rEl=document.getElementById('ssh-test-result');
        if(rEl){rEl.textContent=t('正在测试连接…','Testing connection…');rEl.className='alert';rEl.hidden=false;}
        send('ssh.test',collectSshPayload());
      }
      else if(el.id==='ssh-import-apply'){
        var idx=document.getElementById('ssh-import')?.value;
        var h=(m.sshHosts||[])[+idx];
        if(!h)return;
        document.getElementById('ssh-host').value=h.hostName||h.alias||'';
        if(h.user)document.getElementById('ssh-user').value=h.user;
        if(h.port)document.getElementById('ssh-port').value=h.port;
        if(h.identityFile)document.getElementById('ssh-key').value=h.identityFile;
        if(!document.getElementById('ssh-name').value)document.getElementById('ssh-name').value=h.alias||'';
        setAuthMode('key');
      }
      else if(el.id==='plugin-install'){
        var pkg=(document.getElementById('pkg')?.value||'').trim();
        if(pkg)send('plugins.install',{package:pkg,sourceId:m.sourceId||'local'});
      }
      else if(el.id==='plugin-update-all')send('plugins.update',{package:'',sourceId:m.sourceId||'local'});
      else if(el.dataset.pluginUpdate)send('plugins.update',{package:el.dataset.pluginUpdate,sourceId:m.sourceId||'local'});
      else if(el.dataset.pluginRemove)send('plugins.remove',{package:el.dataset.pluginRemove,sourceId:m.sourceId||'local'});
      else if(el.id==='plugins-refresh')send('plugins.list',{sourceId:m.sourceId||'local'});
      else if(el.id==='plugins-export')send('plugins.export');
      else if(el.id==='plugins-import')send('plugins.import');
      else if(el.id==='manager-login'){
        if(el.disabled)return;
        el.disabled=true;
        el.textContent=t('登录中…','Signing in…');
        send('manager.login',{
          serverUrl:document.getElementById('manager-url')?.value||'',
          username:document.getElementById('manager-username')?.value||'',
          password:document.getElementById('manager-password')?.value||''
        });
      }
      else if(el.id==='manager-refresh')send('manager.refresh');
      else if(el.id==='manager-logout')send('manager.logout');
      else if(el.dataset.managerAction)send('manager.command',{agentId:el.dataset.agent,instanceId:el.dataset.instance,action:el.dataset.managerAction});
      else if(el.dataset.managerOpen)send('manager.open',{agentId:el.dataset.agent,instanceId:el.dataset.instance});
      else if(el.id==='launcher-check-update')send('launcher.checkUpdate');
      else if(el.id==='dsh-update')send('dsh.update');
    };

    if(!window.__dshModalEscBound){
      window.__dshModalEscBound=true;
      document.addEventListener('keydown',function(e){if(e.key==='Escape')send('window.close');});
    }
  };

  var CSS=`
    :root{
      color-scheme:dark;
      --bg:#16181d;--bg-glow:rgba(96,205,255,.11);--surface:#1f2229;--surface-2:#282c35;--surface-hover:#323744;
      --text:#f3f4f6;--text-muted:#9ca3af;--border:rgba(255,255,255,.10);--border-strong:rgba(255,255,255,.18);
      --inner-highlight:rgba(255,255,255,.045);--shadow-card:0 8px 24px rgba(0,0,0,.22);
      --accent:#60cdff;--accent-text:#062033;--accent-soft:rgba(96,205,255,.15);
      --danger:#f87171;--danger-soft:rgba(248,113,113,.14);
      --success:#4ade80;--success-soft:rgba(74,222,128,.14);
      --warning:#fbbf24;--warning-soft:rgba(251,191,36,.14);
    }
    *{box-sizing:border-box}
    html,body{margin:0;height:100%;background:var(--bg);background-image:radial-gradient(ellipse at 50% -15%,var(--bg-glow),transparent 62%);color:var(--text);font:13.5px/1.45 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;font-variant-numeric:tabular-nums}
    .modal-page{height:100vh;display:flex;flex-direction:column;overflow:hidden}
    .page-head{display:flex;align-items:center;justify-content:space-between;gap:14px;padding:15px 20px 13px;border-bottom:1px solid var(--border);background:color-mix(in srgb,var(--bg) 82%,transparent);backdrop-filter:blur(12px);flex-shrink:0}
    .page-head-left{display:flex;align-items:center;gap:12px;min-width:0}
    .icon-badge{width:34px;height:34px;flex:0 0 34px;border-radius:9px;display:grid;place-items:center;background:var(--accent-soft);color:var(--accent);border:1px solid color-mix(in srgb,var(--accent) 26%,transparent)}
    .icon-badge.lg{width:40px;height:40px;flex:0 0 40px;border-radius:11px}
    .page-title-wrap{min-width:0;display:flex;flex-direction:column;gap:2px}
    .page-head h1{margin:0;font-size:16.5px;font-weight:650;letter-spacing:-.015em;line-height:1.25}
    .page-sub{display:flex;align-items:center;gap:8px;font-size:12px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
    .mono-path{font-family:"Cascadia Code","Consolas",monospace;font-size:11.5px;overflow:hidden;text-overflow:ellipsis}
    .page-head-right,.head-controls{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
    .page-body{flex:1;min-height:0;overflow:auto;padding:16px 20px 20px}
    .page-logs .page-body{display:flex;flex-direction:column;overflow:hidden;padding:14px 20px 16px}
    .log-shell{flex:1;min-height:0;display:flex;flex-direction:column;gap:10px}
    .toolbar{display:flex;align-items:center;gap:7px;flex-wrap:wrap;flex-shrink:0}
    .search-wrap{flex:1;min-width:190px;height:32px;display:flex;align-items:center;gap:7px;padding:0 10px;border:1px solid var(--border-strong);border-radius:8px;background:var(--surface);color:var(--text-muted);transition:border-color .14s,box-shadow .14s}
    .search-wrap:focus-within{border-color:var(--accent);box-shadow:0 0 0 3px var(--accent-soft);color:var(--text)}
    .search-wrap input{flex:1;min-width:0;height:100%;border:0;background:transparent;color:var(--text);padding:0;box-shadow:none!important}
    .clear-x{width:20px;height:20px;padding:0;border:0;border-radius:50%;background:var(--surface-2);color:var(--text-muted);font-size:14px}
    .cmd-prefix{font-family:"Cascadia Code","Consolas",monospace;font-size:11.5px;color:var(--accent);white-space:nowrap;opacity:.9}
    .log-view{flex:1;min-height:0;overflow:auto;padding:10px 12px;border:1px solid var(--border);border-radius:11px;background:var(--surface);box-shadow:inset 0 1px 0 var(--inner-highlight);font:12px/1.6 "Cascadia Code","Consolas",monospace;user-select:text}
    .log-line{white-space:pre-wrap;word-break:break-all;padding:1.5px 8px;border-left:2px solid transparent;border-radius:3px;color:var(--text)}
    .log-line:hover{background:var(--accent-soft)}
    .log-line.err{color:var(--danger);border-left-color:var(--danger);background:color-mix(in srgb,var(--danger) 5%,transparent)}
    .log-line.warn{color:var(--warning);border-left-color:var(--warning)}
    .log-line.ok{color:var(--success);border-left-color:var(--success)}
    .empty-inline{padding:38px 12px;text-align:center;color:var(--text-muted);font-family:"Segoe UI Variable Text","Segoe UI",system-ui,sans-serif}
    .seg{display:inline-flex;padding:2px;border:1px solid var(--border);border-radius:8px;background:var(--surface)}
    .seg button{height:26px;padding:0 10px;border:0;border-radius:6px;background:transparent;color:var(--text-muted);font-size:12px}
    .seg button.active{background:var(--surface-2);color:var(--text);font-weight:600;box-shadow:0 1px 3px rgba(0,0,0,.2)}
    .toggle-chip{display:inline-flex;align-items:center;gap:6px;height:32px;padding:0 10px;border:1px solid var(--border);border-radius:8px;background:var(--surface);font-size:12.5px;cursor:pointer;user-select:none}
    .toggle-chip input{width:14px;height:14px;margin:0;accent-color:var(--accent)}
    input,select{height:33px;padding:0 10px;border:1px solid var(--border-strong);border-radius:8px;background:var(--bg);color:var(--text);font:inherit;outline:none;transition:border-color .14s,box-shadow .14s}
    input:focus,select:focus{border-color:var(--accent);box-shadow:0 0 0 3px var(--accent-soft)}
    .select-sm{height:30px;padding:0 8px;font-size:12.5px;max-width:220px;background:var(--surface)}
    button,.btn-link{display:inline-flex;align-items:center;justify-content:center;gap:6px;height:32px;padding:0 12px;border:1px solid var(--border-strong);border-radius:8px;background:var(--surface-2);color:var(--text);font:inherit;font-size:13px;font-weight:500;cursor:pointer;text-decoration:none;white-space:nowrap;transition:all .14s cubic-bezier(.2,0,0,1)}
    button:hover,.btn-link:hover{background:var(--surface-hover);border-color:var(--accent)}
    button:disabled{opacity:.55;cursor:wait}
    button.primary,.btn-link.primary{background:var(--accent);border-color:var(--accent);color:var(--accent-text);font-weight:650}
    button.primary:hover,.btn-link.primary:hover{filter:brightness(1.07)}
    button.danger{color:var(--danger)}
    button.danger:hover{border-color:var(--danger);background:var(--danger-soft)}
    .btn-icon{padding:0 10px;font-size:12.5px}
    .pill{display:inline-flex;align-items:center;gap:5px;height:21px;padding:0 8px;border-radius:999px;font-size:11px;font-weight:600;background:var(--surface-2);color:var(--text-muted);white-space:nowrap}
    .pill.accent{background:var(--accent-soft);color:var(--accent)}
    .pill.success{background:var(--success-soft);color:var(--success)}
    .pill.warning{background:var(--warning-soft);color:var(--warning)}
    .pill.error{background:var(--danger-soft);color:var(--danger)}
    .live-tag{display:inline-flex;align-items:center;gap:5px;font-weight:600;color:var(--success)}
    .dot{width:6px;height:6px;border-radius:50%;background:currentColor;display:inline-block}
    .dot.pulse{box-shadow:0 0 0 3px color-mix(in srgb,currentColor 26%,transparent)}
    .glass-card{border:1px solid var(--border);border-radius:12px;background:var(--surface);box-shadow:inset 0 1px 0 var(--inner-highlight),var(--shadow-card)}
    .card-list{display:flex;flex-direction:column;gap:9px}
    .list-card{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:13px 15px;transition:border-color .14s,transform .14s}
    .list-card:hover{border-color:var(--border-strong)}
    .list-card.inner{background:var(--bg);box-shadow:none;border-radius:10px}
    .list-card.column{flex-direction:column;align-items:stretch;gap:10px}
    .list-card-row{display:flex;align-items:center;justify-content:space-between;gap:12px}
    .list-card-main{min-width:0;display:flex;flex-direction:column;gap:5px}
    .list-card-title{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
    .list-card-title strong{font-size:14px;font-weight:650}
    .list-card-meta{display:flex;align-items:center;gap:7px;flex-wrap:wrap;font-size:12px;color:var(--text-muted)}
    .chip-code{font-family:"Cascadia Code","Consolas",monospace;font-size:11.5px;padding:2px 7px;border-radius:6px;background:var(--bg);border:1px solid var(--border);color:var(--text)}
    .list-card-actions{display:flex;align-items:center;gap:6px;flex-wrap:wrap;justify-content:flex-end;flex-shrink:0}
    .list-card-actions.start{justify-content:flex-start}
    .form-stack{display:flex;flex-direction:column;gap:12px}
    .section-card{padding:15px 16px;display:flex;flex-direction:column;gap:11px}
    .section-head{display:flex;align-items:center;justify-content:space-between;gap:10px}
    .section-head h3{margin:0;font-size:13.5px;font-weight:650;display:flex;align-items:center;gap:8px}
    .grid-2{display:grid;grid-template-columns:1fr 1fr;gap:10px 12px}
    .field{display:flex;flex-direction:column;gap:5px}
    .field>span{font-size:12px;color:var(--text-muted);font-weight:500}
    .field.span-2{grid-column:1 / -1}
    .field input,.field select{width:100%}
    .inline-row{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
    .inline-row input,.inline-row select{flex:1;min-width:140px}
    .input-eye{display:flex;align-items:center;border:1px solid var(--border-strong);border-radius:8px;background:var(--bg);padding-right:4px}
    .input-eye:focus-within{border-color:var(--accent);box-shadow:0 0 0 3px var(--accent-soft)}
    .input-eye input{flex:1;border:0;background:transparent;box-shadow:none!important}
    .eye-btn{width:28px;height:26px;padding:0;border:0;border-radius:6px;background:transparent;color:var(--text-muted)}
    .eye-btn:hover{background:var(--surface-2);color:var(--text)}
    .auth-cards{display:grid;grid-template-columns:1fr 1fr;gap:8px}
    .choice-card{height:auto;padding:10px 12px;justify-content:flex-start;text-align:left;gap:10px;border-radius:10px;background:var(--bg);border:1px solid var(--border)}
    .choice-card span{display:flex;flex-direction:column;gap:1px}
    .choice-card b{font-size:13px;font-weight:600}
    .choice-card small{font-size:11.5px;color:var(--text-muted);font-weight:400}
    .choice-card.active{border-color:var(--accent);background:var(--accent-soft);color:var(--text)}
    .switch-row{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:3px 0;cursor:pointer}
    .switch-label{font-size:13px;color:var(--text)}
    .switch{position:relative;width:36px;height:20px;flex:0 0 36px;display:inline-block}
    .switch input{opacity:0;width:0;height:0;position:absolute}
    .slider{position:absolute;inset:0;border-radius:999px;background:var(--surface-2);border:1px solid var(--border-strong);transition:all .16s}
    .slider:before{content:"";position:absolute;width:14px;height:14px;left:2px;top:2px;border-radius:50%;background:var(--text-muted);transition:all .16s}
    .switch input:checked + .slider{background:var(--accent);border-color:var(--accent)}
    .switch input:checked + .slider:before{transform:translateX(16px);background:var(--accent-text)}
    .form-footer{display:flex;align-items:center;gap:8px;padding-top:4px}
    .spacer{flex:1}
    .alert{padding:10px 12px;border:1px solid var(--border);border-radius:9px;background:var(--surface);font-size:12.5px}
    .alert.error{border-color:color-mix(in srgb,var(--danger) 45%,transparent);background:var(--danger-soft);color:var(--danger)}
    .alert.success{border-color:color-mix(in srgb,var(--success) 45%,transparent);background:var(--success-soft);color:var(--success)}
    .info-banner{padding:10px 12px;border:1px solid color-mix(in srgb,var(--accent) 30%,transparent);border-radius:9px;background:var(--accent-soft);color:var(--text);font-size:12.5px}
    .empty-state{padding:44px 20px;border:1px dashed var(--border-strong);border-radius:14px;text-align:center;display:flex;flex-direction:column;align-items:center;gap:8px;color:var(--text-muted)}
    .empty-emblem{width:46px;height:46px;border-radius:12px;display:grid;place-items:center;background:var(--accent-soft);color:var(--accent);margin-bottom:4px}
    .empty-state h3{margin:0;color:var(--text);font-size:15px}
    .empty-state p{margin:0 0 10px;max-width:380px;font-size:12.5px}
    .plugins-shell{display:flex;flex-direction:column;gap:12px}
    .output-drawer{padding:12px 14px}
    .output-drawer h4{margin:0 0 6px;font-size:12px;color:var(--text-muted);font-weight:600}
    .output-drawer pre{margin:0;max-height:170px;overflow:auto;font:12px/1.45 "Cascadia Code","Consolas",monospace;white-space:pre-wrap;word-break:break-all}
    .center-box{display:grid;place-items:center;min-height:100%}
    .login-card{width:min(420px,100%);padding:20px}
    .login-head{display:flex;align-items:center;gap:12px;margin-bottom:6px}
    .login-head h3{margin:0;font-size:16px}
    .stats-grid{display:grid;grid-template-columns:repeat(3,1fr);gap:9px}
    .stat-box{padding:12px 14px;display:flex;flex-direction:column;gap:3px}
    .stat-val{font-size:19px;font-weight:700;letter-spacing:-.02em}
    .stat-lbl{font-size:11.5px;color:var(--text-muted)}
    .hero-card{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:16px 18px}
    .hero-left{display:flex;align-items:center;gap:14px}
    .brand-emblem{width:44px;height:44px;border-radius:12px;display:grid;place-items:center;background:var(--accent-soft);color:var(--accent);border:1px solid color-mix(in srgb,var(--accent) 30%,transparent)}
    .hero-title{display:flex;align-items:center;gap:8px;font-size:18px;font-weight:700;letter-spacing:-.015em}
    .muted-text{margin:3px 0 0;color:var(--text-muted);font-size:12.5px}
    .kv-row{display:flex;align-items:center;justify-content:space-between;gap:14px;padding:9px 0;border-top:1px solid var(--border)}
    .kv-row:first-of-type{border-top:0;padding-top:2px}
    .kv-row:last-of-type{padding-bottom:2px}
    .kv-row>span{color:var(--text-muted);font-size:13px}
    .status-text{font-size:12px;margin-top:2px}
    .status-text.accent{color:var(--accent);font-weight:600}
    .status-text.success{color:var(--success)}
    .status-text.error{color:var(--danger)}
    .status-text.muted{color:var(--text-muted)}
    .error-inline{font-size:12px;color:var(--danger);margin-top:2px}
    .toast{position:fixed;right:18px;bottom:16px;z-index:20;max-width:340px;padding:9px 13px;border-radius:9px;border:1px solid var(--border-strong);background:var(--surface-2);color:var(--text);font-size:12.5px;box-shadow:0 12px 32px rgba(0,0,0,.38)}
    .toast.error{border-color:var(--danger);color:var(--danger)}
    ::-webkit-scrollbar{width:8px;height:8px}
    ::-webkit-scrollbar-track{background:transparent}
    ::-webkit-scrollbar-thumb{background:var(--surface-hover);border-radius:999px}
    @media(max-width:560px){.grid-2,.auth-cards,.stats-grid{grid-template-columns:1fr}.list-card{flex-direction:column;align-items:stretch}}
  `;
})();
""";
}
