using System.Diagnostics;
using System.Text;

namespace V6Meter.App;

/// <summary>
/// “热点分流”功能的宿主：真正的网络切换逻辑放在 exe 同目录的
/// 热点分流\热点分流.ps1（检测热点、改 metric、加路由、还原，已单独测试）。
/// 这里的职责是：权限检查、启动/停止监控进程、查询状态、退出时还原。
/// </summary>
internal static class HotspotSplit
{
    public static string ScriptDir => Path.Combine(AppContext.BaseDirectory, "热点分流");
    public static string ScriptPath => Path.Combine(ScriptDir, "热点分流.ps1");

    public static bool ScriptReady => File.Exists(ScriptPath);

    public static bool IsAdmin
    {
        get
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
    }

    private static Process? _watcher;

    /// <summary>热点分流当前是否已生效（脚本 state.json 的 applied=true）。
    /// 生效期间所有 IPv4 都经手机热点，不计入校园网计费，v6meter 应停止计费统计/告警。</summary>
    public static bool IsApplied
    {
        get
        {
            try
            {
                string state = Path.Combine(ScriptDir, "state.json");
                if (!File.Exists(state))
                    return false;
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(state));
                return doc.RootElement.TryGetProperty("applied", out var v)
                    && v.ValueKind == System.Text.Json.JsonValueKind.True;
            }
            catch
            {
                return false;
            }
        }
    }

    public static bool IsRunning
    {
        get
        {
            try { return _watcher is { HasExited: false }; }
            catch { return false; }
        }
    }

    /// <summary>Starts the watcher. Returns null on success, otherwise an error message.</summary>
    public static string? Start()
    {
        if (!ScriptReady)
            return "找不到热点分流脚本：\n" + ScriptPath + "\n\n请确认 exe 同目录下有“热点分流”文件夹。";
        if (!IsAdmin)
            return "需要以管理员身份运行 v6meter（完整模式）才能修改路由。\n请右键 v6meter →【以管理员身份运行】。";
        if (IsRunning)
            return null;

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + ScriptPath + "\" -Action watch",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            _watcher = Process.Start(psi);
            return _watcher == null ? "启动热点分流监控失败。" : null;
        }
        catch (Exception ex)
        {
            return "启动热点分流监控失败：" + ex.Message;
        }
    }

    /// <summary>Stops the watcher and asks the script to restore the original network settings.</summary>
    public static string? StopAndRestore()
    {
        try
        {
            if (_watcher is { HasExited: false })
            {
                _watcher.Kill(entireProcessTree: true);
                _watcher.WaitForExit(5000);
            }
        }
        catch { }
        _watcher = null;
        return RunAction("restore", out _);
    }

    public static string RunStatus()
    {
        string? err = RunAction("status", out string output);
        return err == null ? output.Trim() : err;
    }

    private static string? RunAction(string action, out string output)
    {
        output = "";
        if (!ScriptReady)
            return "找不到热点分流脚本：\n" + ScriptPath;
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + ScriptPath + "\" -Action " + action,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        try
        {
            using var p = Process.Start(psi);
            if (p == null)
                return "启动脚本失败。";
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(30000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return "脚本执行超时。";
            }
            output = stdout + stderr;
            return null;
        }
        catch (Exception ex)
        {
            return "执行脚本失败：" + ex.Message;
        }
    }

    /// <summary>Hidden CLI entry point for testing: v6meter.exe --hotspot-split status|start|stop</summary>
    public static int RunCli(string action)
    {
        string result;
        switch (action)
        {
            case "start":
                result = Start() ?? "OK: 监控已启动";
                break;
            case "stop":
                result = StopAndRestore() ?? "OK: 已停止并还原";
                break;
            case "status":
            default:
                result = RunStatus();
                break;
        }
        try
        {
            string log = Path.Combine(Path.GetTempPath(), "v6meter-hotspot-split.log");
            File.WriteAllText(log,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] action={action}\r\n{result}\r\n", Encoding.UTF8);
        }
        catch { }
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine(result);
        return result.StartsWith("找不到") || result.StartsWith("执行") || result.StartsWith("启动") ? 2 : 0;
    }
}
