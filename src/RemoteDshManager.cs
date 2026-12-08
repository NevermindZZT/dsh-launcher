using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace DshLauncher;

/// <summary>
/// 远端 dsh 生命周期管理：通过系统 ssh 在服务器上启动/停止 dsh。
/// 分级策略：systemd --user（服务化，首选）→ launchctl（macOS）→ nohup 后台进程（兜底）。
/// 兼容旧系统上的自定义 Node（conda/miniforge/nvm）及包装脚本形式的 dsh 入口。
/// </summary>
public static class RemoteDshManager
{
    private const string ServiceUnit = "dsh-launcher.service";
    private const string LaunchAgentPath = "~/Library/LaunchAgents/com.dshlauncher.dsh.plist";
    private const string NohupDir = "~/.dsh-launcher";

    public sealed record RemoteLaunchSpec(string? NodePath, string DshPath, bool DshIsWrapper, string? NodeBinDir)
    {
        public string ExecPrefix => DshIsWrapper
            ? ShellQuote(DshPath)
            : $"{ShellQuote(NodePath!)} {ShellQuote(DshPath)}";

        public string Describe => DshIsWrapper
            ? DshPath
            : $"{NodePath} {DshPath}";
    }

    internal static string ShellQuote(string value) =>
        "'" + (value ?? string.Empty).Replace("'", "'\"'\"'") + "'";

    internal static string? CleanProbeLine(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        foreach (var line in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var s = line.Trim();
            if (s.Length == 0 || s.StartsWith("[exit ", StringComparison.OrdinalIgnoreCase)) continue;
            return s;
        }
        return null;
    }

    public static string? ResolveNode(SshRunner runner, SshConnectionConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.RemoteNode))
            return cfg.RemoteNode.Trim();

        const string probe =
            "for p in \"$(command -v node 2>/dev/null)\" " +
            "\"$HOME/miniforge3/envs/dsh/bin/node\" " +
            "\"$HOME/miniconda3/envs/dsh/bin/node\" " +
            "\"$HOME/anaconda3/envs/dsh/bin/node\" " +
            "\"$HOME/miniforge3/bin/node\" " +
            "\"$HOME/miniconda3/bin/node\" " +
            "\"$HOME/.local/bin/node\" " +
            "\"$HOME/usr/bin/node\" " +
            "\"$HOME/bin/node\" " +
            "/usr/local/bin/node " +
            "\"$HOME\"/.nvm/versions/node/*/bin/node " +
            "\"$HOME\"/miniforge3/envs/*/bin/node " +
            "\"$HOME\"/miniconda3/envs/*/bin/node; do " +
            "if [ -n \"$p\" ] && [ -x \"$p\" ] && [ ! -d \"$p\" ]; then printf '%s\\n' \"$p\"; break; fi; " +
            "done";

        return CleanProbeLine(runner.Exec(probe, 20));
    }

    public static RemoteLaunchSpec ResolveLaunchSpec(SshRunner runner, SshConnectionConfig cfg, Action<string>? log = null)
    {
        var node = ResolveNode(runner, cfg);
        log?.Invoke($"探测 node => [{node ?? "未找到"}]");

        var nodeBinDir = !string.IsNullOrWhiteSpace(node) ? Path.GetDirectoryName(node.Replace('/', '\\'))?.Replace('\\', '/') : null;
        if (!string.IsNullOrWhiteSpace(node) && node.Contains('/'))
        {
            var idx = node.LastIndexOf('/');
            nodeBinDir = idx > 0 ? node[..idx] : "/";
        }

        if (!string.IsNullOrWhiteSpace(cfg.RemoteDshBin))
        {
            var explicitDsh = cfg.RemoteDshBin.Trim();
            if (!FileExists(runner, explicitDsh))
                throw new InvalidOperationException($"指定的远端 dsh 路径不存在: {explicitDsh}");

            var isWrapper = !IsJavaScriptEntry(runner, explicitDsh);
            if (!isWrapper && string.IsNullOrWhiteSpace(node))
                throw new InvalidOperationException("远端未检测到 Node.js，请在 SSH 连接配置中填写远端 Node 路径。");

            return new RemoteLaunchSpec(node, explicitDsh, isWrapper, nodeBinDir);
        }

        // 1) 优先检查 PATH 中的 dsh（例如指向包装脚本 /home/.../usr/bin/dsh 或 npm bin/dsh 软链）
        var dshCmd = CleanProbeLine(runner.Exec("command -v dsh 2>/dev/null || true", 20));
        if (!string.IsNullOrWhiteSpace(dshCmd) && FileExists(runner, dshCmd))
        {
            var resolved = CleanProbeLine(runner.Exec($"readlink -f {ShellQuote(dshCmd)} 2>/dev/null || printf '%s' {ShellQuote(dshCmd)}", 20)) ?? dshCmd;
            if (!IsJavaScriptEntry(runner, resolved))
            {
                log?.Invoke($"dsh 包装脚本/可执行文件 => [{dshCmd}]");
                return new RemoteLaunchSpec(node, dshCmd, DshIsWrapper: true, nodeBinDir);
            }
            if (!string.IsNullOrWhiteSpace(node))
            {
                log?.Invoke($"dshBin => [{resolved}]");
                return new RemoteLaunchSpec(node, resolved, DshIsWrapper: false, nodeBinDir);
            }
        }

        // 2) 通过已探测的 node 所在目录探测 npm root -g 与 lib/node_modules/@deepseek-ai/dsh/lib/bin.js
        if (!string.IsNullOrWhiteSpace(node))
        {
            var pathPrefix = !string.IsNullOrWhiteSpace(nodeBinDir) ? $"PATH={ShellQuote(nodeBinDir)}:\"$PATH\" " : "";
            var npmRoot = CleanProbeLine(runner.Exec($"{pathPrefix}npm root -g 2>/dev/null || true", 20));
            log?.Invoke($"探测 npmRoot => [{npmRoot ?? ""}]");
            if (!string.IsNullOrWhiteSpace(npmRoot))
            {
                var binJs = $"{npmRoot.TrimEnd('/')}/@deepseek-ai/dsh/lib/bin.js";
                if (FileExists(runner, binJs))
                {
                    log?.Invoke($"dshBin => [{binJs}]");
                    return new RemoteLaunchSpec(node, binJs, DshIsWrapper: false, nodeBinDir);
                }
            }

            if (!string.IsNullOrWhiteSpace(nodeBinDir))
            {
                var envDir = nodeBinDir.EndsWith("/bin", StringComparison.Ordinal) ? nodeBinDir[..^4] : nodeBinDir;
                var candidate = $"{envDir}/lib/node_modules/@deepseek-ai/dsh/lib/bin.js";
                if (FileExists(runner, candidate))
                {
                    log?.Invoke($"dshBin => [{candidate}]");
                    return new RemoteLaunchSpec(node, candidate, DshIsWrapper: false, nodeBinDir);
                }
            }
        }

        throw new InvalidOperationException("远端未检测到 dsh（需安装 Node.js 并执行 npm install -g @deepseek-ai/dsh，或在连接配置中填写远端 Node/dsh 路径）");
    }

    private static bool IsJavaScriptEntry(SshRunner runner, string path)
    {
        if (path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".cjs", StringComparison.OrdinalIgnoreCase))
            return true;

        var head = CleanProbeLine(runner.Exec($"head -n 1 {ShellQuote(path)} 2>/dev/null || true", 15)) ?? "";
        return head.StartsWith("#!", StringComparison.Ordinal) &&
               head.Contains("node", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>在远端启动 dsh（systemd 优先，launchctl / nohup 降级），返回使用的方式。调用方随后等待本地转发端口就绪。</summary>
    public static string StartRemote(SshRunner runner, SshConnectionConfig cfg, int remotePort, Action<string> log)
    {
        if (IsRemoteReady(runner, remotePort))
        {
            log($"远端 dsh 已在运行 (端口 {remotePort})，直接复用");
            return "ready";
        }

        var spec = ResolveLaunchSpec(runner, cfg, log);
        log($"远端 dsh 启动命令: {spec.Describe}");
        ResetStartupLog(runner);

        if (TrySystemd(runner, spec, remotePort, log)) return "systemd";
        if (TryLaunchctl(runner, spec, remotePort, log)) return "launchctl";
        if (IsRemoteReady(runner, remotePort))
        {
            log("远端 dsh 已就绪，跳过 nohup");
            return "ready";
        }
        StartNohup(runner, spec, remotePort, log);
        return "nohup";
    }

    /// <summary>返回 200/401 仅当响应正文确认为 DSH；其他 HTTP 服务不视为可复用实例。</summary>
    public static int ProbeRemoteStatus(SshRunner runner, int port)
    {
        if (port is <= 0 or >= 65536) return 0;
        try
        {
            var response = runner.Exec(
                $"curl -sS --max-time 3 -w '\\n__DSH_HTTP__%{{http_code}}' http://127.0.0.1:{port}/ 2>/dev/null || true",
                15);
            const string marker = "\n__DSH_HTTP__";
            var markerIndex = response.LastIndexOf(marker, StringComparison.Ordinal);
            if (markerIndex < 0) return 0;
            var body = response[..markerIndex];
            var statusText = response[(markerIndex + marker.Length)..].Trim();
            if (!int.TryParse(statusText, out var status)) return 0;
            return DshStartupUrl.IsDshResponse((HttpStatusCode)status, body) ? status : 0;
        }
        catch { return 0; }
    }

    public static bool IsRemoteReady(SshRunner runner, int port)
    {
        var status = ProbeRemoteStatus(runner, port);
        return status == (int)HttpStatusCode.OK || status == (int)HttpStatusCode.Unauthorized;
    }

    public static string? TryReadStartupUrl(SshRunner runner, int remotePort)
    {
        try
        {
            var raw = runner.Exec("grep 'dsh web:' ~/.dsh-launcher/dsh-web.log 2>/dev/null | tail -1 | sed -n 's/.*dsh web: \\(http[^ ]*\\).*/\\1/p' || true", 15).Trim();
            return ParseStartupUrl(raw, remotePort);
        }
        catch { return null; }
    }

    public static string? WaitForStartupUrl(
        SshRunner runner,
        int remotePort,
        Action<string> log,
        TimeSpan? timeout = null,
        CancellationToken ct = default,
        string? launchMethod = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var parsed = TryReadStartupUrl(runner, remotePort);
            if (parsed != null)
            {
                log(DshStartupUrl.HasToken(parsed)
                    ? "已从远端 dsh 启动日志捕获 startup URL（token 已隐藏）"
                    : "远端 dsh 启动日志没有 token，将尝试复用现有 WebView 会话");
                return parsed;
            }

            if (launchMethod == "nohup" && (DateTime.UtcNow - start) >= TimeSpan.FromSeconds(4))
            {
                var alive = CleanProbeLine(runner.Exec($"pid=$(cat {NohupDir}/dsh.pid 2>/dev/null); [ -n \"$pid\" ] && kill -0 \"$pid\" 2>/dev/null && echo alive || echo dead", 10));
                if (alive == "dead")
                {
                    var tail = ReadRedactedRemoteLogTail(runner, 15);
                    if (!string.IsNullOrWhiteSpace(tail))
                        log("远端 nohup 进程已提前退出，日志输出：\n" + tail);
                    return null;
                }
            }

            Thread.Sleep(1000);
        }

        var timeoutTail = ReadRedactedRemoteLogTail(runner, 15);
        if (!string.IsNullOrWhiteSpace(timeoutTail))
            log("等待远端 startup URL 超时，远端日志尾部：\n" + timeoutTail);
        else
            log("等待远端 startup URL 超时；不会再次启动同一 DSH 实例");
        return null;
    }

    private static string ReadRedactedRemoteLogTail(SshRunner runner, int lines)
    {
        try
        {
            var raw = runner.Exec($"tail -n {lines} ~/.dsh-launcher/dsh-web.log 2>/dev/null | sed 's/token=[^ &)]*/token=[redacted]/g' || true", 15).Trim();
            return raw.StartsWith("[exit ", StringComparison.OrdinalIgnoreCase) ? "" : raw;
        }
        catch { return ""; }
    }

    private static string? ParseStartupUrl(string raw, int remotePort)
    {
        var candidate = raw.Trim().TrimEnd(',', ')', ';');
        var match = Regex.Match(candidate, @"^https?://127\.0\.0\.1:(?<port>\d+)(?:/[^\s]*)?$", RegexOptions.IgnoreCase);
        if (!match.Success || !int.TryParse(match.Groups["port"].Value, out var port) || port != remotePort) return null;
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            && uri.Scheme == "http"
            && uri.Host == "127.0.0.1"
            && uri.Port == remotePort
            ? candidate
            : null;
    }

    private static void ResetStartupLog(SshRunner runner)
    {
        var result = runner.Exec(
            "umask 077; mkdir -p ~/.dsh-launcher && mv -f ~/.dsh-launcher/dsh-web.log ~/.dsh-launcher/dsh-web.log.1 2>/dev/null; : > ~/.dsh-launcher/dsh-web.log && chmod 600 ~/.dsh-launcher/dsh-web.log && echo startup-log-ready",
            20);
        if (!result.Contains("startup-log-ready", StringComparison.Ordinal))
            throw new InvalidOperationException("无法准备远端 DSH startup URL 日志；为避免错误复用旧 token，已取消启动。");
        try { runner.Exec("chmod 600 ~/.dsh-launcher/dsh-web.log.1 2>/dev/null || true", 15); } catch { }
    }

    /// <summary>尝试 launchctl（macOS）启动；非 Darwin 或失败返回 false。</summary>
    private static bool TryLaunchctl(SshRunner runner, RemoteLaunchSpec spec, int remotePort, Action<string> log)
    {
        var uname = CleanProbeLine(runner.Exec("uname -s 2>/dev/null || echo unknown")) ?? "unknown";
        if (uname != "Darwin") return false;
        try
        {
            var home = CleanProbeLine(runner.Exec("echo $HOME"));
            if (string.IsNullOrEmpty(home)) return false;
            var plistPath = $"{home}/Library/LaunchAgents/com.dshlauncher.dsh.plist";
            var argItems = spec.DshIsWrapper
                ? $"        <string>{spec.DshPath}</string>"
                : $"        <string>{spec.NodePath}</string>\n        <string>{spec.DshPath}</string>";
            var plist = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<!DOCTYPE plist PUBLIC ""-//Apple//DTD PLIST 1.0//EN"" ""http://www.apple.com/DTDs/PropertyList-1.0.dtd"">
<plist version=""1.0"">
<dict>
    <key>Label</key><string>com.dshlauncher.dsh</string>
    <key>ProgramArguments</key>
    <array>
{argItems}
        <string>web</string>
        <string>--host</string><string>127.0.0.1</string>
        <string>--port</string><string>{remotePort}</string>
        <string>--no-open</string>
    </array>
    <key>RunAtLoad</key><true/>
    <key>KeepAlive</key><true/>
    <key>StandardOutPath</key><string>{home}/.dsh-launcher/dsh-web.log</string>
    <key>StandardErrorPath</key><string>{home}/.dsh-launcher/dsh-web.log</string>
</dict>
</plist>";
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(plist));
            var setup = $"mkdir -p {home}/Library/LaunchAgents {home}/.dsh-launcher && echo {b64} | base64 -d > {plistPath} && launchctl unload {plistPath} 2>/dev/null; launchctl load {plistPath} && echo launchctl-ok";
            var result = runner.Exec(setup);
            if (result.Contains("launchctl-ok"))
            {
                log("远端 dsh 已通过 launchctl（macOS）启动");
                return true;
            }
            log("launchctl 启动失败（" + result.Trim().Replace("\n", " ") + "），降级 nohup");
        }
        catch (Exception ex)
        {
            log("launchctl 异常（" + ex.Message + "），降级 nohup");
        }
        return false;
    }

    private static bool TrySystemd(SshRunner runner, RemoteLaunchSpec spec, int remotePort, Action<string> log)
    {
        var systemdOk = runner.Exec("systemctl --user show-environment >/dev/null 2>&1 && echo ok || echo no").Trim() == "ok";
        if (!systemdOk) return false;
        try
        {
            var home = CleanProbeLine(runner.Exec("printf '%s' \"$HOME\"", 15));
            if (string.IsNullOrWhiteSpace(home)) return false;

            var cleanHome = home.TrimEnd('/');
            var launcherScript = $"{cleanHome}/.dsh-launcher/run-dsh.sh";
            var logFile = $"{cleanHome}/.dsh-launcher/dsh-web.log";
            var pathExport = !string.IsNullOrWhiteSpace(spec.NodeBinDir)
                ? $"export PATH={ShellQuote(spec.NodeBinDir)}:\"$PATH\"\n"
                : "";
            // 通过包装脚本重定向日志：兼容 Ubuntu 18.04 (systemd 237) 等不支持 StandardOutput=append: 的旧版 systemd
            var scriptContent =
                "#!/bin/sh\n" +
                "umask 077\n" +
                pathExport +
                $"exec {spec.ExecPrefix} web --host 127.0.0.1 --port {remotePort} --no-open >> {ShellQuote(logFile)} 2>&1\n";
            var envLine = !string.IsNullOrWhiteSpace(spec.NodeBinDir)
                ? $"Environment=\"PATH={spec.NodeBinDir}:/usr/local/bin:/usr/bin:/bin\"\n"
                : "";
            var service = $@"[Unit]
Description=DshLauncher - DeepSeek Harness (dsh)
After=network.target

[Service]
Type=simple
{envLine}ExecStart=""{launcherScript}""
Restart=on-failure
RestartSec=3

[Install]
WantedBy=default.target";
            var scriptB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(scriptContent));
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(service));
            var setup =
                $"mkdir -p ~/.config/systemd/user ~/.dsh-launcher && " +
                $"echo {scriptB64} | base64 -d > {ShellQuote(launcherScript)} && chmod 700 {ShellQuote(launcherScript)} && " +
                $"echo {b64} | base64 -d > ~/.config/systemd/user/{ServiceUnit} && " +
                $"systemctl --user daemon-reload && (systemctl --user enable {ServiceUnit} >/dev/null 2>&1 || true) && systemctl --user restart {ServiceUnit} 2>&1 && echo systemd-ok";
            var result = runner.Exec(setup);
            if (result.Contains("systemd-ok"))
            {
                log("远端 dsh 已通过 systemd --user 启动");
                return true;
            }
            log("systemd 启动失败（" + result.Trim().Replace("\n", " ") + "），降级 nohup");
        }
        catch (Exception ex)
        {
            log("systemd 异常（" + ex.Message + "），降级 nohup");
        }
        return false;
    }

    private static void StartNohup(SshRunner runner, RemoteLaunchSpec spec, int remotePort, Action<string> log)
    {
        var pathPrefix = !string.IsNullOrWhiteSpace(spec.NodeBinDir) ? $"export PATH={ShellQuote(spec.NodeBinDir)}:\"$PATH\"; " : "";
        var cmd = $"mkdir -p {NohupDir} && ({pathPrefix}nohup {spec.ExecPrefix} web --host 127.0.0.1 --port {remotePort} --no-open > {NohupDir}/dsh-web.log 2>&1 & echo $! > {NohupDir}/dsh.pid) && echo nohup-started";
        var result = runner.Exec(cmd);
        if (!result.Contains("nohup-started"))
        {
            throw new InvalidOperationException("远端 dsh 启动失败（nohup）：" + result.Trim().Replace("\n", " "));
        }
        log("远端 dsh 已通过 nohup 启动（日志: " + NohupDir + "/dsh-web.log）");
    }

    /// <summary>停止远端 dsh（systemd 优先，回退 nohup kill）。</summary>
    public static void StopRemote(SshRunner runner, SshConnectionConfig cfg)
    {
        try { runner.Exec($"systemctl --user stop {ServiceUnit} 2>/dev/null; rm -f ~/.config/systemd/user/{ServiceUnit} ~/.dsh-launcher/run-dsh.sh; systemctl --user daemon-reload 2>/dev/null", 30); } catch { }
        try { runner.Exec($"launchctl unload {LaunchAgentPath} 2>/dev/null; rm -f {LaunchAgentPath}", 30); } catch { }
        try { runner.Exec($"kill $(cat {NohupDir}/dsh.pid 2>/dev/null) 2>/dev/null; rm -f {NohupDir}/dsh.pid", 30); } catch { }
    }

    private static bool FileExists(SshRunner runner, string path)
    {
        var r = runner.Exec($"test -f {ShellQuote(path)} && echo yes || echo no", 30).Trim();
        return r == "yes";
    }
}
