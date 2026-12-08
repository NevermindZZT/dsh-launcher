using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace DshLauncher;

/// <summary>
/// SSH 远程连接（基于系统 OpenSSH，不集成 SSH 协议库）：
/// 通过 ssh -N -L 建立端口转发（远端 dsh 127.0.0.1:3080 → 本地），
/// 用 ssh 命令执行远端 dsh 启动（systemd/nohup）、插件管理、更新、重启。
/// </summary>
public sealed class SshConnection : IDshConnection, IDisposable
{
    private readonly SshConnectionConfig _config;
    private readonly SshRunner _runner;
    private Process? _tunnel;
    private bool _ownsRemoteProcess;
    private bool _reusingExistingRemotePort;
    private string? _localUrl;
    private int _localPort;
    private int _remotePort;
    private bool _stopping;
    private bool _disposed;
    // 操作互斥锁：防止并发 Start/Restart（重复按键或重复触发导致多隧道/多启动）
    private readonly SemaphoreSlim _opLock = new(1, 1);

    public bool IsRemote => true;
    public SshConnectionConfig Config => _config;
    public string DisplayName => _config.DisplayName;
    public string? CurrentUrl => _localUrl;
    public HostState State { get; private set; }

    public void SetStartupUrl(string url)
    {
        if (!DshStartupUrl.HasToken(url)) throw new ArgumentException("A valid DSH startup token URL is required.", nameof(url));
        if (string.IsNullOrWhiteSpace(_localUrl)) throw new InvalidOperationException("The SSH DSH connection is not ready.");
        _localUrl = url;
    }
    public string LogFile { get; }

    public event Action<HostState>? StateChanged;
    public event Action<string>? LogLine;
    public event Action<string>? Ready;
    public event Action<string>? UnexpectedExit;

    public SshConnection(SshConnectionConfig config)
    {
        _config = config;
        _runner = new SshRunner(config);
        var logKey = SanitizeFilePart(string.IsNullOrWhiteSpace(config.Name)
            ? $"{config.User}@{config.Host}_{config.Port}"
            : config.Name);
        LogFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DshLauncher", "logs", $"ssh-{logKey}.log");
        try
        {
            if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 1_000_000)
                File.Move(LogFile, LogFile + ".1", overwrite: true);
        }
        catch { }
    }

    private static string SanitizeFilePart(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Trim().Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray();
        return chars.Length == 0 ? "default" : new string(chars);
    }

    /// <summary>本地端口是否空闲（可绑定）。</summary>
    private static bool IsPortFree(int port)
    {
        try
        {
            var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch { return false; }
    }

    /// <summary>找一个空闲的本地端口。</summary>
    private static int FindFreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }


    /// <summary>解析远端 dsh 端口：优先复用已有实例（同一用户不启动多个），其次配置指定，最后随机空闲。</summary>
    private int ResolveRemotePort()
    {
        // 已有 dsh 实例？（同一用户复用，避免多实例）
        var existing = FindExistingDshPort();
        _reusingExistingRemotePort = existing > 0;
        if (existing > 0) { Log($"检测到已有 dsh 实例 (端口 {existing})，直接复用"); return existing; }
        // 配置指定端口
        if (_config.RemotePort > 0) return _config.RemotePort;
        // 随机空闲端口（多用户服务器避免冲突）
        return FindRemoteFreePort();
    }

    /// <summary>探测远端是否已有 dsh 实例在运行（端口记录 / systemd service / 监听进程），返回其端口（0 = 无）。</summary>
    private int FindExistingDshPort()
    {
        var checkedPorts = new HashSet<int>();
        int CheckPort(int port)
        {
            if (port is <= 0 or >= 65536 || !checkedPorts.Add(port)) return 0;
            return RemoteDshManager.IsRemoteReady(_runner, port) ? port : 0;
        }

        try
        {
            var recorded = _runner.Exec("cat ~/.dsh-launcher/dsh.port 2>/dev/null || echo 0", 20).Trim();
            if (int.TryParse(recorded, out var recordedPort) && CheckPort(recordedPort) > 0) return recordedPort;

            if (_config.RemotePort > 0 && CheckPort(_config.RemotePort) > 0) return _config.RemotePort;
            if (CheckPort(HostSupervisor.DefaultPort) > 0) return HostSupervisor.DefaultPort;

            var active = _runner.Exec("systemctl --user is-active dsh-launcher.service 2>/dev/null || echo inactive", 20).Trim();
            if (active == "active")
            {
                var servicePort = _runner.Exec("grep -o -- '--port [0-9]*' ~/.config/systemd/user/dsh-launcher.service 2>/dev/null | grep -o '[0-9]*' | tail -1 || echo 0", 20).Trim();
                if (int.TryParse(servicePort, out var port) && CheckPort(port) > 0) return port;
            }

            // Map DSH processes to listening ports; ss lists PID/name, not the script arguments.
            var processes = _runner.Exec("ps -eo pid=,args= 2>/dev/null || ps -axo pid=,command 2>/dev/null", 20);
            var dshPids = new HashSet<int>();
            foreach (var line in processes.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var process = Regex.Match(line, @"^\s*(?<pid>\d+)\s+(?<args>.*)$");
                if (!process.Success || !int.TryParse(process.Groups["pid"].Value, out var pid)) continue;
                var args = process.Groups["args"].Value;
                var looksLikeDsh = (args.Contains("bin.js", StringComparison.OrdinalIgnoreCase)
                        || args.Contains("dsh web", StringComparison.OrdinalIgnoreCase))
                    && args.Contains(" web", StringComparison.OrdinalIgnoreCase);
                if (!looksLikeDsh) continue;
                dshPids.Add(pid);
                var portMatch = Regex.Match(args, @"(?:^|\s)--port(?:\s+|=)(?<port>\d+)", RegexOptions.IgnoreCase);
                if (portMatch.Success && int.TryParse(portMatch.Groups["port"].Value, out var processPort)
                    && CheckPort(processPort) > 0)
                    return processPort;
            }

            if (dshPids.Count > 0)
            {
                var sockets = _runner.Exec("ss -H -ltnp 2>/dev/null || ss -ltnp 2>/dev/null || true", 20);
                foreach (var line in sockets.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var pidMatch = Regex.Match(line, @"pid=(?<pid>\d+)");
                    if (!pidMatch.Success || !int.TryParse(pidMatch.Groups["pid"].Value, out var pid) || !dshPids.Contains(pid)) continue;
                    var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length < 4) continue;
                    var endpoint = fields[3];
                    var colon = endpoint.LastIndexOf(':');
                    if (colon < 0 || !int.TryParse(endpoint[(colon + 1)..].TrimEnd(']'), out var port)) continue;
                    if (CheckPort(port) > 0) return port;
                }

                // macOS has no ss; use lsof's PID + LISTEN endpoint as a fallback.
                var listeners = _runner.Exec("lsof -nP -iTCP -sTCP:LISTEN 2>/dev/null || true", 20);
                foreach (var line in listeners.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var pidMatch = Regex.Match(line, @"^\S+\s+(?<pid>\d+)\s+");
                    if (!pidMatch.Success || !int.TryParse(pidMatch.Groups["pid"].Value, out var pid) || !dshPids.Contains(pid)) continue;
                    var endpoint = Regex.Match(line, @":(?<port>\d+)\s+\(LISTEN\)");
                    if (endpoint.Success && int.TryParse(endpoint.Groups["port"].Value, out var port) && CheckPort(port) > 0)
                        return port;
                }
            }
        }
        catch { }
        return 0;
    }

    /// <summary>远端找一个空闲端口（优先使用已探测 node，回退 python3/python）。</summary>
    private int FindRemoteFreePort()
    {
        var node = RemoteDshManager.ResolveNode(_runner, _config);
        if (!string.IsNullOrWhiteSpace(node))
        {
            var r = RemoteDshManager.CleanProbeLine(_runner.Exec(
                $"{RemoteDshManager.ShellQuote(node)} -e \"const s=require('net').createServer();s.listen(0,()=>{{console.log(s.address().port);s.close()}})\" 2>/dev/null || true",
                20));
            if (int.TryParse(r, out var np) && np > 0) return np;
        }
        var py = RemoteDshManager.CleanProbeLine(_runner.Exec(
            "(command -v python3 || command -v python) 2>/dev/null | head -n 1",
            15));
        if (!string.IsNullOrWhiteSpace(py))
        {
            var r = RemoteDshManager.CleanProbeLine(_runner.Exec(
                $"{RemoteDshManager.ShellQuote(py)} -c \"import socket; s=socket.socket(); s.bind(('127.0.0.1',0)); print(s.getsockname()[1]); s.close()\" 2>/dev/null || true",
                20));
            if (int.TryParse(r, out var pp) && pp > 0) return pp;
        }
        return 3080;
    }
    private static async Task<int> ProbeLocalStatusAsync(int port, CancellationToken ct = default)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var resp = await client.GetAsync($"http://127.0.0.1:{port}/", ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return DshStartupUrl.IsDshResponse(resp.StatusCode, body) ? (int)resp.StatusCode : 0;
        }
        catch { return 0; }
    }

    private static async Task<int> WaitForLocalStatusAsync(int port, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        do
        {
            ct.ThrowIfCancellationRequested();
            var status = await ProbeLocalStatusAsync(port, ct);
            if (status != 0) return status;
            if (DateTime.UtcNow >= deadline) break;
            await Task.Delay(250, ct);
        } while (true);
        return 0;
    }

    private static async Task<bool> IsLocalReadyAsync(int port) => await ProbeLocalStatusAsync(port) == 200;
    private static async Task<bool> IsLocalReachableAsync(int port)
    {
        var status = await ProbeLocalStatusAsync(port);
        return status == 200 || status == 401;
    }

    public async Task<string> StartAsync(CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try { return await StartCoreAsync(ct); }
        finally { _opLock.Release(); }
    }

    private async Task<string> StartCoreAsync(CancellationToken ct = default)
    {
        if (State == HostState.Running && !string.IsNullOrWhiteSpace(_localUrl) && _tunnel != null)
        {
            try { if (!_tunnel.HasExited) return _localUrl; } catch { }
        }
        _stopping = false;
        _ownsRemoteProcess = false;
        SetState(HostState.Starting);
        Log($"正在连接 {DisplayName} …");

        string PublishUrl(string url, string reason)
        {
            _localUrl = url;
            SetState(HostState.Running);
            Log(reason + ": " + RedactUrl(url));
            Ready?.Invoke(url);
            return url;
        }

        void RememberRemotePort(int port)
        {
            try { _runner.Exec($"mkdir -p ~/.dsh-launcher && echo {port} > ~/.dsh-launcher/dsh.port", 20); }
            catch (Exception ex) { Log("保存远端 dsh 端口提示失败: " + ex.Message); }
        }

        // 1) 测试 SSH 连接
        if (!_runner.TestConnection(out var detail))
        {
            SetState(HostState.Failed);
            Log($"SSH 连接失败: {detail}");
            throw new InvalidOperationException($"SSH 连接失败: {detail}");
        }
        Log($"SSH 已连接 {_config.Host}:{_config.Port}");

        // 2) 远端端口解析：先检查现有 DSH，再使用配置端口或空闲端口。
        var remotePort = ResolveRemotePort();
        Log($"远端端口: {remotePort}{(_reusingExistingRemotePort ? "（复用已有实例）" : remotePort == _config.RemotePort && _config.RemotePort > 0 ? "（配置指定）" : "（自动分配）")}");

        // 3) 建立本地转发；等待隧道可达后再判断 DSH 状态，避免 SSH 握手竞态触发重复启动。
        var localPort = _config.LocalPort > 0 ? _config.LocalPort : FindFreePort();
        if (!IsPortFree(localPort)) localPort = FindFreePort();
        _localPort = localPort;
        _remotePort = remotePort;
        _tunnel = _runner.StartTunnel(localPort, remotePort);
        _tunnel.EnableRaisingEvents = true;
        _tunnel.Exited += (_, _) => _ = OnTunnelExitedAsync();
        Log($"隧道已建立: 127.0.0.1:{localPort} <- 远端 127.0.0.1:{remotePort} (pid {_tunnel.Id})");

        var localStatus = await WaitForLocalStatusAsync(localPort, TimeSpan.FromSeconds(12), ct);
        if (localStatus == 200)
        {
            _ownsRemoteProcess = false;
            RememberRemotePort(remotePort);
            return PublishUrl($"http://127.0.0.1:{localPort}", "远端已有 DSH 就绪，直接复用");
        }
        if (localStatus == 401)
        {
            _ownsRemoteProcess = false;
            RememberRemotePort(remotePort);
            Log("发现已运行且需要浏览器认证的远端 DSH；尝试读取 launcher 启动日志中的 token");
            var existingUrl = RemoteDshManager.TryReadStartupUrl(_runner, remotePort);
            if (DshStartupUrl.HasToken(existingUrl))
                return PublishUrl(RebaseStartupUrl(existingUrl!, localPort), "复用远端 DSH startup URL");

            return PublishUrl($"http://127.0.0.1:{localPort}", "未能恢复已有 DSH 的 startup token；尝试复用现有 WebView Cookie");
        }

        string? remoteStartupUrl = null;
        try
        {
            Log("隧道已建立但远端 DSH 未就绪，检查并启动实例…");
            var method = await Task.Run(() => RemoteDshManager.StartRemote(_runner, _config, remotePort, Log), ct);
            _ownsRemoteProcess = method != "ready";
            Log($"远端启动方式: {method}");
            RememberRemotePort(remotePort);

            remoteStartupUrl = RemoteDshManager.TryReadStartupUrl(_runner, remotePort);
            if (!DshStartupUrl.HasToken(remoteStartupUrl) && method != "ready")
            {
                remoteStartupUrl = await Task.Run(() => RemoteDshManager.WaitForStartupUrl(
                    _runner, remotePort, Log, TimeSpan.FromSeconds(60), ct, method), ct);
            }

            if (!DshStartupUrl.HasToken(remoteStartupUrl))
            {
                var remoteStatus = RemoteDshManager.ProbeRemoteStatus(_runner, remotePort);
                if (remoteStatus == 200 || remoteStatus == 401)
                {
                    var forwardedStatus = await WaitForLocalStatusAsync(localPort, TimeSpan.FromSeconds(12), ct);
                    if (forwardedStatus == 200 || forwardedStatus == 401)
                    {
                        Log("远端 DSH 已运行但未取得 startup token；保留实例并尝试复用当前 WebView Cookie");
                        return PublishUrl($"http://127.0.0.1:{localPort}", "连接到已有远端 DSH");
                    }
                }
                throw new TimeoutException("远端 DSH 已启动，但没有取得 startup token，且 SSH 转发未能确认可访问。请检查远端 DSH 日志；启动器不会再创建第二个实例。");
            }
        }
        catch (Exception ex)
        {
            Log("远端 dsh 启动或 startup token 获取失败: " + ex.Message);
            _tunnel?.Kill(entireProcessTree: true);
            _tunnel = null;
            SetState(HostState.Failed);
            throw;
        }

        var readyUrl = RebaseStartupUrl(remoteStartupUrl!, localPort);
        var readyStatus = await WaitForLocalStatusAsync(localPort, TimeSpan.FromSeconds(12), ct);
        if (readyStatus == 0)
        {
            _tunnel?.Kill(entireProcessTree: true);
            _tunnel = null;
            SetState(HostState.Failed);
            throw new TimeoutException("已取得远端 DSH startup URL，但 SSH 本地转发未就绪。");
        }
        return PublishUrl(readyUrl, "远端 DSH startup URL 已捕获");
    }

    private static string RebaseStartupUrl(string remoteUrl, int localPort)
    {
        var remote = new Uri(remoteUrl);
        var local = new UriBuilder(remote) { Host = "127.0.0.1", Port = localPort };
        return local.Uri.ToString();
    }

    private static string RedactUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return value;
        return uri.GetLeftPart(UriPartial.Path) + (string.IsNullOrEmpty(uri.Query) ? "" : "?[redacted]");
    }

    /// <summary>隧道进程意外退出时的自动重连（最多 3 次，每次间隔递增）。</summary>
    private async Task OnTunnelExitedAsync()
    {
        if (_stopping || _disposed || _tunnel != null) return;
        Log("SSH 隧道断开，尝试自动重连…");
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await Task.Delay(2000 * attempt);
            if (_stopping || _disposed) return;
            try
            {
                _tunnel = _runner.StartTunnel(_localPort, _remotePort);
                _tunnel.EnableRaisingEvents = true;
                _tunnel.Exited += (_, _) => _ = OnTunnelExitedAsync();
                if (await IsLocalReachableAsync(_localPort))
                {
                    Log("自动重连成功");
                    Ready?.Invoke(_localUrl ?? $"http://127.0.0.1:{_localPort}");
                    return;
                }
                Log($"重连第 {attempt} 次隧道已建但远端未就绪");
            }
            catch (Exception ex)
            {
                Log($"重连第 {attempt} 次失败: {ex.Message}");
            }
            try { _tunnel?.Kill(entireProcessTree: true); _tunnel?.Dispose(); } catch { }
            _tunnel = null;
        }
        Log("自动重连失败");
        if (!_stopping) UnexpectedExit?.Invoke("SSH 隧道断开且重连失败，请检查网络或服务器后手动重启");
    }

    public Task StopAsync()
    {
        _stopping = true;
        try
        {
            if (_config.StopRemoteOnClose && _ownsRemoteProcess)
            {
                Task.Run(() => RemoteDshManager.StopRemote(_runner, _config));
                Log("关闭 launcher 时停止本连接启动的远端 dsh");
            }
            else if (!_ownsRemoteProcess)
            {
                Log("本连接复用了已有远端 dsh；关闭 SSH 窗口时保留该实例运行");
            }
        }
        catch (Exception ex) { Log("停止远端 dsh 异常: " + ex.Message); }
        _ownsRemoteProcess = false;
        try { _tunnel?.Kill(entireProcessTree: true); } catch { }
        try { _tunnel?.Dispose(); } catch { }
        _tunnel = null;
        _localUrl = null;
        SetState(HostState.Stopped);
        Log("SSH 隧道已关闭");
        return Task.CompletedTask;
    }

    public async Task<string> RestartAsync(CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            SetState(HostState.Stopping);
            Log("正在重启远端 dsh…");
            try { RemoteDshManager.StopRemote(_runner, _config); } catch (Exception ex) { Log("停止异常: " + ex.Message); }
            await Task.Delay(1000, ct);
            return await StartCoreAsync(ct);
        }
        finally { _opLock.Release(); }
    }

    // ── 远端能力（系统 ssh 执行）──
    /// <summary>
    /// 把本地的 dsh 配置（profiles/web 下的配置文件）与已装插件同步到服务器：
    /// 配置 base64 写入远端对应路径；插件逐一到远端 dsh plugin add（不用手动逐个安装）。
    /// 完成后需要重启远端 dsh 使插件生效（调用方处理）。
    /// </summary>

    /// <summary>获取 SSH 用户主目录的绝对路径。</summary>
    public string GetRemoteHomeDirectory()
    {
        if (_tunnel == null) throw new InvalidOperationException("SSH 未连接");
        var home = _runner.Exec("printf '%s' \"$HOME\"", 30).Trim();
        return string.IsNullOrWhiteSpace(home) ? "~" : home;
    }

    /// <summary>列出远端目录项（文件夹和文件，用于远端目录浏览器）。</summary>
    public List<RemoteEntry> ListRemoteEntries(string path)
    {
        if (_tunnel == null) throw new InvalidOperationException("SSH 未连接");
        var expanded = string.IsNullOrWhiteSpace(path) ? "~" : path.Trim();
        // 使用 find 避免 SshRunner 的 bash -lc 外层解析提前展开循环变量 $x。
        var r = _runner.Exec($"find {expanded} -mindepth 1 -maxdepth 1 -printf '%y\\t%p\\n' 2>/dev/null || true", 30);
        var entries = new List<RemoteEntry>();
        foreach (var line in r.Split('\n'))
        {
            var separator = line.IndexOf('\t');
            if (separator <= 0) continue;
            var kind = line[..separator].Trim();
            var entryPath = line[(separator + 1)..].Trim();
            if (entryPath.Length == 0 || entryPath.Contains("[exit", StringComparison.OrdinalIgnoreCase)) continue;
            if (kind == "d") entries.Add(new RemoteEntry(entryPath, true));
            else if (kind == "f") entries.Add(new RemoteEntry(entryPath, false));
        }
        return entries
            .OrderByDescending(x => x.IsDirectory)
            .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>列出远端目录的子目录（兼容旧版原生目录浏览器）。</summary>
    public List<string> ListRemoteDirectory(string path)
        => ListRemoteEntries(path).Where(x => x.IsDirectory).Select(x => x.Path).ToList();

    public sealed record RemoteEntry(string Path, bool IsDirectory);

    /// <summary>把选中的远端路径写入 dsh 工作区存储（~/.dsh/storages/workspace.json），刷新页面即可见。</summary>

    /// <summary>
    /// 通过 dsh RPC（HTTP POST /api/workspace/create）在远端创建 dsh 工作区 —— 走后端正常流程，无需重启。
    /// 协议（读 dsh-client-connection 源码）：{ type: client-request, rpcId, method: workspace/create, payload: { args: { request: { path } } } }
    /// 响应 { type: server-response, rpcId, result: { ok, value: { workspace, created } } }；loopback 信任免认证。
    /// </summary>
    public async Task<(bool ok, string? error)> CreateWorkspaceRpcAsync(string path, Action<string>? onOutput = null, CancellationToken ct = default)
    {
        if (_localUrl == null) return (false, "SSH 未连接");
        try
        {
            var rpcId = Guid.NewGuid().ToString();
            var body = new System.Text.Json.Nodes.JsonObject
            {
                ["type"] = "client-request",
                ["rpcId"] = rpcId,
                ["method"] = "workspace/create",
                ["payload"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["args"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["request"] = new System.Text.Json.Nodes.JsonObject { ["path"] = path },
                    },
                },
            };
            onOutput?.Invoke($"RPC workspace/create → {path}");
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(_localUrl).GetLeftPart(UriPartial.Authority) + "/api/workspace/create"));
            req.Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return (false, $"HTTP {(int)resp.StatusCode}");
            var json = System.Text.Json.Nodes.JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            var respId = json?["rpcId"]?.GetValue<string>();
            if (respId != rpcId) return (false, $"rpcId 不匹配（{respId}）");
            var ok = json?["result"]?["ok"]?.GetValue<bool>() ?? false;
            if (!ok)
            {
                var err = json?["result"]?["error"];
                return (false, err?.ToJsonString() ?? "RPC 返回失败");
            }
            onOutput?.Invoke("工作区已通过 RPC 创建");
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
    public Task<string> AddRemoteWorkspaceAsync(string path, Action<string>? onOutput = null, CancellationToken ct = default)
    {
        if (_tunnel == null) throw new InvalidOperationException("SSH 未连接");
        var dshHome = _runner.Exec("echo ${DSH_HOME:-$HOME/.dsh}", 30).Trim();
        var wsFile = $"{dshHome}/storages/workspace.json";
        var raw = _runner.Exec($"cat {wsFile} 2>/dev/null || echo '{{}}'", 30);

        // 解析并追加工作区条目（对齐 dsh 格式：unit/global.workspaceIds/tables.workspaces）
        var root = (System.Text.Json.Nodes.JsonNode.Parse(raw) ?? new System.Text.Json.Nodes.JsonObject()).AsObject();
        var tables = root["tables"]?.AsObject() ?? new System.Text.Json.Nodes.JsonObject();
        var wsTable = tables["workspaces"]?.AsObject() ?? new System.Text.Json.Nodes.JsonObject();
        var global = root["global"]?.AsObject() ?? new System.Text.Json.Nodes.JsonObject();
        var ids = global["workspaceIds"]?.AsArray() ?? new System.Text.Json.Nodes.JsonArray();

        // 路径已存在则复用（不重复添加）
        foreach (var kv in wsTable)
        {
            if (kv.Value?["path"]?.GetValue<string>() == path)
            {
                onOutput?.Invoke($"工作区已存在: {path}");
                return Task.FromResult(path);
            }
        }

        var id = Guid.NewGuid().ToString();
        var now = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        var title = path.TrimEnd('/').Split('/').LastOrDefault() ?? path;
        wsTable[id] = new System.Text.Json.Nodes.JsonObject
        {
            ["path"] = path,
            ["title"] = title,
            ["sessionIds"] = new System.Text.Json.Nodes.JsonArray(),
            ["createdAt"] = now,
            ["updatedAt"] = now,
        };
        ids.Add(id);
        tables["workspaces"] = wsTable;
        root["tables"] = tables;
        global["workspaceIds"] = ids;
        root["global"] = global;
        if (root["unit"] == null)
        {
            root["unit"] = new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = "workspace",
                ["version"] = 2,
            };
        }

        // base64 写回远端
        var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(root.ToJsonString()));
        var cmd = $"mkdir -p {dshHome}/storages && echo {b64} | base64 -d > {wsFile} && echo ok";
        var r = _runner.Exec(cmd, 60);
        if (!r.Contains("ok")) throw new InvalidOperationException("写入工作区失败: " + r.Trim().Replace("\n", " "));
        onOutput?.Invoke($"已添加远端工作区: {path} ({title})");
        return Task.FromResult(path);
    }
    public async Task<string> SyncFromLocalAsync(Action<string>? onOutput = null, CancellationToken ct = default)
    {
        if (_tunnel == null)
            throw new InvalidOperationException("SSH 未连接，请先连接服务器");
        var sb = new System.Text.StringBuilder();
        var pm = new PluginManager();

        // 1) 配置同步：$DSH_HOME（~/.dsh）根下的 dsh 配置文件（settings.yaml / .credentials.yaml / pet.json），
        //    排除 storages（会话/工作区缓存，含本机绝对路径，同步会导致远端 dsh 启动异常）、
        //    profiles（插件区，由插件同步处理）、sessions / attachments（会话与附件数据）
        var localHome = pm.DshHome;
        var remoteHome = _runner.Exec("echo ${DSH_HOME:-$HOME/.dsh}", 30).Trim();
        var configFiles = new List<string>();
        if (Directory.Exists(localHome))
        {
            configFiles.AddRange(Directory.GetFiles(localHome));
        }
        onOutput?.Invoke($"同步配置 {localHome} → {remoteHome} …");
        var configCount = 0;
        foreach (var file in configFiles)
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(localHome, file).Replace('\\', '/');
            if (rel.Contains("profiles", StringComparison.OrdinalIgnoreCase) ||
                rel.Contains("sessions", StringComparison.OrdinalIgnoreCase) ||
                rel.Contains("attachments", StringComparison.OrdinalIgnoreCase) ||
                rel.Contains("storages", StringComparison.OrdinalIgnoreCase) ||
                rel.Contains("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
            var dir = Path.GetDirectoryName(rel) ?? "";
            var b64 = Convert.ToBase64String(File.ReadAllBytes(file));
            // 凭据文件必须 owner-only（600），否则远端 dsh 安全校验拒绝启动
            var mode = rel.EndsWith(".credentials.yaml", StringComparison.OrdinalIgnoreCase) ? "600" : "644";
            var cmd = $"mkdir -p {remoteHome}/{dir} && echo {b64} | base64 -d > {remoteHome}/{rel} && chmod {mode} {remoteHome}/{rel} && echo ok";
            var r = _runner.Exec(cmd, 60);
            if (r.Contains("ok")) { configCount++; onOutput?.Invoke($"  配置 {rel} ✓"); }
            else onOutput?.Invoke($"  配置 {rel} 失败: {r.Trim().Replace("\n", " ")}");
        }
        sb.AppendLine($"配置: {configCount} 个文件");

        // 2) 插件同步：本地 dependencies 里的插件（有版本规格的）→ 远端逐个 dsh plugin add
        //    （注意：不能用 IsBundle 过滤 —— 用户装的插件也出现在 dsh 的 bundles 内置列表里）
        var plugins = pm.ListPlugins().Where(p => !string.IsNullOrEmpty(p.Spec)).ToList();
        onOutput?.Invoke(plugins.Count == 0
            ? "本地没有需要同步的插件"
            : $"同步插件: {plugins.Count} 个 → 远端 dsh plugin add…");
        var pluginCount = 0;
        foreach (var pl in plugins)
        {
            ct.ThrowIfCancellationRequested();
            var selectedVersion = pl.Version ?? pl.Spec;
            var spec = $"{pl.Package}@{selectedVersion}";
            onOutput?.Invoke($">>> dsh plugin --profile web add {spec}");
            var code = await RunPluginAsync(new[] { "add", spec }, onOutput, ct);
            if (code == 0) { pluginCount++; onOutput?.Invoke($"  插件 {pl.Package} ✓"); }
            else onOutput?.Invoke($"  插件 {pl.Package} 失败（exit {code}）");
        }
        sb.AppendLine($"插件: {pluginCount}/{plugins.Count} 个");
        return sb.ToString().Trim();
    }


    public Task<int> RunPluginAsync(string[] args, Action<string>? onOutput = null, CancellationToken ct = default)
    {
        string prefix;
        try { prefix = RemoteDshManager.ResolveLaunchSpec(_runner, _config).ExecPrefix; }
        catch { prefix = "dsh"; }
        var cmd = prefix + " plugin --profile web " + string.Join(" ", args.Select(a => RemoteDshManager.ShellQuote(a)));
        Log(">>> " + cmd);
        return _runner.ExecAsync(cmd, onOutput, line => onOutput?.Invoke("[err] " + line), ct);
    }

    public Task<string?> GetInstalledVersionAsync()
    {
        try
        {
            var spec = RemoteDshManager.ResolveLaunchSpec(_runner, _config, Log);
            var r = RemoteDshManager.CleanProbeLine(_runner.Exec($"{spec.ExecPrefix} --version 2>/dev/null || true", 30));
            if (!string.IsNullOrWhiteSpace(r))
            {
                Log($"远端 dsh 版本: {r} ({spec.Describe})");
                return Task.FromResult<string?>(r);
            }
            Log($"dsh 存在但版本探测为空 ({spec.Describe})");
            return Task.FromResult<string?>(null);
        }
        catch (Exception ex) { Log("版本探测异常: " + ex.Message); return Task.FromResult<string?>(null); }
    }

    public Task<int> UpdateDshAsync(Action<string>? onOutput = null, CancellationToken ct = default)
    {
        var node = RemoteDshManager.ResolveNode(_runner, _config);
        var nodeBinDir = !string.IsNullOrWhiteSpace(node) && node.Contains('/') ? node[..node.LastIndexOf('/')] : null;
        var pathPrefix = !string.IsNullOrWhiteSpace(nodeBinDir) ? $"PATH={RemoteDshManager.ShellQuote(nodeBinDir)}:\"$PATH\" " : "";
        var cmd = $"{pathPrefix}npm install -g @deepseek-ai/dsh@latest";
        Log(">>> " + cmd);
        return _runner.ExecAsync(cmd, onOutput, line => onOutput?.Invoke("[err] " + line), ct);
    }

    public async Task<string?> TestConnectionAsync(CancellationToken ct = default)
    {
        string detail = "";
        var ok = await Task.Run(() => _runner.TestConnection(out detail), ct);
        if (!ok) return "连接失败: " + detail;
        Log($"测试连接: SSH OK, 开始探测 dsh…");
        var version = await GetInstalledVersionAsync();
        Log($"测试连接结果: dsh={(version ?? "未安装")}");
        return $"SSH 连接正常 · 远端 dsh {(version ?? "未安装")}";
    }

    /// <summary>读取远端服务器 ~/.dsh-launcher/dsh-web.log 的最近日志。</summary>
    public Task<string> ReadRemoteDshLogTailAsync(int maxLines = 300, CancellationToken ct = default)
    {
        var lines = Math.Clamp(maxLines, 20, 2000);
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return _runner.Exec(
                $"if [ -f ~/.dsh-launcher/dsh-web.log ]; then tail -n {lines} ~/.dsh-launcher/dsh-web.log; else echo '[远端尚未生成 ~/.dsh-launcher/dsh-web.log]'; fi",
                15);
        }, ct);
    }

    // ── 状态与日志 ──
    private void SetState(HostState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }

    private void Log(string line)
    {
        var full = $"[{DateTime.Now:HH:mm:ss.fff}] {line}";
        try { Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!); File.AppendAllText(LogFile, full + Environment.NewLine); } catch { }
        LogLine?.Invoke(full);
    }

    public void AppendLog(string line) => Log(line);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopping = true;
        try { _tunnel?.Kill(entireProcessTree: true); _tunnel?.Dispose(); } catch { }
    }
}
