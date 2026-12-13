using System.Collections;
using System.Text;

namespace Host.Desktop.Mcp;

/// <summary>
/// stdio 子进程启动方案：可执行文件名、参数表、隔离后环境。
/// 由传输层在 spawn 前求解，传输层只负责按方案启动，不再解读配置。
/// </summary>
public sealed record StdioLaunchPlan(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    bool WindowsHide,
    string? WindowsVerbatimPrefix
);

/// <summary>
/// stdio 启动环境隔离与启动器重写：白名单继承宿主环境、登录 PATH 修复、按 launcher 改写命令。
/// 凭证明文只在本函数内流转，不写日志、不落盘；文件探测全部经 fileFinder 注入，本体不碰磁盘。
/// 旧系统说明：ProcessStartInfo.ArgumentList 在 net6.0 下 Win7 SP1 可用；
/// cmd.exe /d /s /c 引号规则与 Win10/11 一致，登录 PATH 取 HKEY_CURRENT_USER\Environment\PATH，
/// 取不到时回退进程 PATH 并由调用方记 warn。
/// </summary>
public static class McpStdioLaunch
{
    private static readonly HashSet<string> AllowedNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "PATH",
            "SystemRoot",
            "windir",
            "TEMP",
            "TMP",
            "TMPDIR",
            "LANG",
            "LC_ALL",
            "HOME",
            "USER",
            "LOGNAME",
            "USERPROFILE",
            "HOMEDRIVE",
            "HOMEPATH",
            "APPDATA",
            "LOCALAPPDATA",
            "ProgramData",
            "PATHEXT",
            "ComSpec",
            "FNM_DIR",
            "NVM_HOME",
            "VOLTA_HOME",
            "CARGO_HOME",
        };

    private static readonly string[] AllowedPrefixes = { "ProgramFiles", "XDG_" };

    private static readonly IReadOnlyDictionary<string, string> EmptySecrets = new Dictionary<
        string,
        string
    >(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] NodeLaunchers = { "node", "npm", "npx", "pnpm", "yarn" };

    private static readonly string[] KnownScriptExtensions = { ".cmd", ".bat" };

    private static readonly string[] KnownLauncherExtensions = { ".exe", ".cmd", ".bat", ".ps1" };

    /// <summary>
    /// 按配置求解启动方案：先校验路径策略，再重写 launcher，最后组装隔离环境。
    /// platform 取 win32/win64/windows/linux/darwin 等字符串，调用方负责传入，本体只做字符串分支以便单测。
    /// </summary>
    public static StdioLaunchPlan Resolve(
        McpServerConfig config,
        IReadOnlyDictionary<string, string> decryptedSecrets,
        string platform,
        string home,
        string loginPath,
        Func<string, string?> fileFinder
    )
    {
        if (config is null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        if (fileFinder is null)
        {
            throw new ArgumentNullException(nameof(fileFinder));
        }

        string raw = (config.Command ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            throw new McpTransportException("MCP server 的 command 为空。");
        }

        if (raw.Contains("..", StringComparison.Ordinal))
        {
            throw new McpTransportException($"MCP server '{config.Id}' 的 command 不得包含父目录引用。");
        }

        bool isWindows = IsWindowsPlatform(platform);
        bool rooted = Path.IsPathRooted(raw);
        if (!rooted && raw.IndexOfAny(new[] { '/', '\\' }) >= 0)
        {
            throw new McpTransportException(
                $"MCP server '{config.Id}' 的 command 须为裸名或绝对路径：'{raw}'。"
            );
        }

        string normalizedAbsolute = string.Empty;
        if (rooted)
        {
            string full;
            try
            {
                full = Path.GetFullPath(raw);
            }
            catch (Exception ex)
            {
                throw new McpTransportException(
                    $"MCP server '{config.Id}' 的 command 不是合法路径：'{raw}'。",
                    ex
                );
            }

            if (SafeFind(fileFinder, full) is null)
            {
                throw new McpTransportException(
                    $"MCP server '{config.Id}' 指向的程序不存在，已拒绝连接：'{full}'。"
                );
            }

            normalizedAbsolute = full;
        }

        List<string> args = new();
        foreach (string item in config.Args ?? Array.Empty<string>())
        {
            args.Add(item ?? string.Empty);
        }

        string launcher = GetLauncherName(raw);
        bool isScript = IsScriptFile(raw);
        var secrets = decryptedSecrets ?? EmptySecrets;

        Dictionary<string, string> env = BuildIsolatedEnvironment(secrets, home, loginPath);

        if (isScript)
        {
            string payload = BuildCmdPayload(rooted ? normalizedAbsolute : raw, args);
            return new StdioLaunchPlan(
                "cmd.exe",
                new List<string> { "/d", "/s", "/c", payload },
                env,
                true,
                payload
            );
        }

        if (IsNodeLauncher(launcher))
        {
            return ResolveNodeLaunch(
                launcher,
                rooted,
                rooted ? normalizedAbsolute : raw,
                args,
                env,
                isWindows,
                fileFinder
            );
        }
        if (
            string.Equals(launcher, "uv", StringComparison.OrdinalIgnoreCase)
            || string.Equals(launcher, "uvx", StringComparison.OrdinalIgnoreCase)
        )
        {
            return ResolveUvLaunch(
                launcher,
                rooted,
                rooted ? normalizedAbsolute : raw,
                args,
                env,
                isWindows,
                fileFinder
            );
        }

        if (
            string.Equals(launcher, "python", StringComparison.OrdinalIgnoreCase)
            || string.Equals(launcher, "python3", StringComparison.OrdinalIgnoreCase)
        )
        {
            return ResolvePythonLaunch(
                launcher,
                rooted,
                rooted ? normalizedAbsolute : raw,
                args,
                env,
                isWindows,
                fileFinder
            );
        }

        string trustedFile = rooted ? normalizedAbsolute : SafeFind(fileFinder, raw) ?? raw;
        return new StdioLaunchPlan(trustedFile, args, env, isWindows, null);
    }

    private static StdioLaunchPlan ResolveNodeLaunch(
        string launcher,
        bool rooted,
        string command,
        List<string> args,
        Dictionary<string, string> env,
        bool isWindows,
        Func<string, string?> fileFinder
    )
    {
        string? nodeExe = SafeFind(fileFinder, "node");
        if (nodeExe is null)
        {
            string fallback = rooted ? command : SafeFind(fileFinder, command) ?? command;
            return new StdioLaunchPlan(fallback, args, env, isWindows, null);
        }

        PrependToPath(env, GetDirectory(nodeExe), isWindows);

        if (
            string.Equals(launcher, "npx", StringComparison.OrdinalIgnoreCase)
            || string.Equals(launcher, "npm", StringComparison.OrdinalIgnoreCase)
        )
        {
            string cliFile = string.Equals(launcher, "npx", StringComparison.OrdinalIgnoreCase)
                ? "npx-cli.js"
                : "npm-cli.js";
            string? cliPath = FindNodeCli(nodeExe, cliFile, fileFinder);
            if (cliPath != null)
            {
                var rewritten = new List<string> { cliPath };
                rewritten.AddRange(args);
                return new StdioLaunchPlan(nodeExe, rewritten, env, isWindows, null);
            }
        }

        if (string.Equals(launcher, "node", StringComparison.OrdinalIgnoreCase))
        {
            return new StdioLaunchPlan(nodeExe, args, env, isWindows, null);
        }

        string own = rooted ? command : SafeFind(fileFinder, command) ?? command;
        return new StdioLaunchPlan(own, args, env, isWindows, null);
    }

    private static StdioLaunchPlan ResolveUvLaunch(
        string launcher,
        bool rooted,
        string command,
        List<string> args,
        Dictionary<string, string> env,
        bool isWindows,
        Func<string, string?> fileFinder
    )
    {
        string? uvExe = SafeFind(fileFinder, "uv");
        if (uvExe != null)
        {
            PrependToPath(env, GetDirectory(uvExe), isWindows);
        }

        if (string.Equals(launcher, "uv", StringComparison.OrdinalIgnoreCase))
        {
            string file = uvExe ?? (rooted ? command : SafeFind(fileFinder, command) ?? command);
            return new StdioLaunchPlan(file, args, env, isWindows, null);
        }

        string? uvxExe = SafeFind(fileFinder, "uvx");
        if (uvxExe != null)
        {
            PrependToPath(env, GetDirectory(uvxExe), isWindows);
            return new StdioLaunchPlan(uvxExe, args, env, isWindows, null);
        }

        return new StdioLaunchPlan(command, args, env, isWindows, null);
    }

    private static string? FindNodeCli(
        string nodeExe,
        string cliFile,
        Func<string, string?> fileFinder
    )
    {
        string dir = GetDirectory(nodeExe);
        if (string.IsNullOrEmpty(dir))
        {
            return null;
        }

        string? parent = GetDirectory(dir.TrimEnd('/', '\\'));
        var candidates = new List<string>
        {
            JoinCliPath(dir, "node_modules", "npm", "bin", cliFile),
            JoinCliPath(dir, "..", "lib", "node_modules", "npm", "bin", cliFile),
        };
        if (!string.IsNullOrEmpty(parent))
        {
            candidates.Add(JoinCliPath(parent, "lib", "node_modules", "npm", "bin", cliFile));
            candidates.Add(JoinCliPath(parent, "node_modules", "npm", "bin", cliFile));
        }

        foreach (string candidate in candidates)
        {
            string? hit = SafeFind(fileFinder, candidate);
            if (hit != null)
            {
                return hit;
            }
        }

        return null;
    }

    private static StdioLaunchPlan ResolvePythonLaunch(
        string launcher,
        bool rooted,
        string command,
        List<string> args,
        Dictionary<string, string> env,
        bool isWindows,
        Func<string, string?> fileFinder
    )
    {
        if (!rooted)
        {
            string first = string.Equals(launcher, "python3", StringComparison.OrdinalIgnoreCase)
                ? "python3"
                : "python";
            string second = first == "python3" ? "python" : "python3";
            string? hit =
                SkipWindowsApps(SafeFind(fileFinder, first), isWindows)
                ?? SkipWindowsApps(SafeFind(fileFinder, second), isWindows);
            if (hit != null)
            {
                return new StdioLaunchPlan(hit, args, env, isWindows, null);
            }

            string? launcherExe = SafeFind(fileFinder, "py");
            if (isWindows && launcherExe != null)
            {
                var rewritten = new List<string> { "-3" };
                rewritten.AddRange(args);
                return new StdioLaunchPlan(launcherExe, rewritten, env, isWindows, null);
            }
        }

        return new StdioLaunchPlan(command, args, env, isWindows, null);
    }

    private static Dictionary<string, string> BuildIsolatedEnvironment(
        IReadOnlyDictionary<string, string> secrets,
        string home,
        string loginPath
    )
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string name || entry.Value is not string value)
            {
                continue;
            }

            if (IsAllowedHostName(name))
            {
                env[name] = value;
            }
        }

        string hostNodeEnv = System.Environment.GetEnvironmentVariable("NODE_ENV") ?? string.Empty;
        env["NODE_ENV"] = string.IsNullOrEmpty(hostNodeEnv) ? "production" : hostNodeEnv;

        if (!string.IsNullOrEmpty(loginPath))
        {
            env["PATH"] = loginPath;
        }

        if (!string.IsNullOrEmpty(home))
        {
            env["HOME"] = home;
        }

        foreach (var pair in secrets)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                continue;
            }

            env[pair.Key] = pair.Value ?? string.Empty;
        }

        return env;
    }

    private static bool IsAllowedHostName(string name)
    {
        if (AllowedNames.Contains(name))
        {
            return true;
        }

        foreach (string prefix in AllowedPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void PrependToPath(Dictionary<string, string> env, string dir, bool isWindows)
    {
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        char separator = isWindows ? ';' : ':';
        env.TryGetValue("PATH", out string? current);
        current ??= string.Empty;

        StringComparison compare = isWindows
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (string part in current.Split(separator))
        {
            if (string.Equals(part.Trim(), dir.Trim(), compare))
            {
                return;
            }
        }

        env["PATH"] = string.IsNullOrEmpty(current) ? dir : dir + separator + current;
    }

    private static string BuildCmdPayload(string file, List<string> args)
    {
        var builder = new StringBuilder();
        builder.Append(QuoteWindowsCmdArg(file));
        foreach (string arg in args)
        {
            builder.Append(' ');
            builder.Append(QuoteWindowsCmdArg(arg));
        }

        return builder.ToString();
    }

    /// <summary>
    /// cmd 引号转义：含空格或特殊字符时包双引号，内嵌引号按 C 运行时规则转义。
    /// 触发集覆盖百分号、引号、空格与 shell 元字符，包住后在 cmd /c 下按字面传递。
    /// </summary>
    private static string QuoteWindowsCmdArg(string value)
    {
        if (value.Length == 0)
        {
            return "\"\"";
        }

        bool plain = true;
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || "\"%&|<>()^!".IndexOf(c) >= 0)
            {
                plain = false;
                break;
            }
        }

        if (plain)
        {
            return value;
        }

        var builder = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }

            if (c == '"')
            {
                builder.Append('\\', slashes * 2 + 1);
                builder.Append('"');
            }
            else
            {
                builder.Append('\\', slashes);
                builder.Append(c);
            }

            slashes = 0;
        }

        builder.Append('\\', slashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    private static string GetLauncherName(string command)
    {
        string tail = command;
        int slash = Math.Max(tail.LastIndexOf('/'), tail.LastIndexOf('\\'));
        if (slash >= 0 && slash + 1 < tail.Length)
        {
            tail = tail.Substring(slash + 1);
        }

        string lower = tail.ToLowerInvariant();
        foreach (string ext in KnownLauncherExtensions)
        {
            if (lower.EndsWith(ext, StringComparison.Ordinal) && lower.Length > ext.Length)
            {
                return lower.Substring(0, lower.Length - ext.Length);
            }
        }

        return lower;
    }

    private static bool IsScriptFile(string command)
    {
        foreach (string ext in KnownScriptExtensions)
        {
            if (command.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNodeLauncher(string launcher)
    {
        foreach (string name in NodeLaunchers)
        {
            if (string.Equals(launcher, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWindowsPlatform(string platform)
    {
        string normalized = (platform ?? string.Empty).Trim().ToLowerInvariant();
        return normalized.StartsWith("win", StringComparison.Ordinal)
            || normalized.StartsWith("windows", StringComparison.Ordinal);
    }

    private static string GetDirectory(string absolutePath)
    {
        if (string.IsNullOrEmpty(absolutePath))
        {
            return string.Empty;
        }

        int slash = System.Math.Max(absolutePath.LastIndexOf('/'), absolutePath.LastIndexOf('\\'));
        if (slash < 0)
        {
            return string.Empty;
        }

        if (slash == 0)
        {
            return absolutePath.Substring(0, 1);
        }

        return absolutePath.Substring(0, slash);
    }

    private static string JoinCliPath(string dir, params string[] parts)
    {
        char separator = dir.IndexOf('\\') >= 0 ? '\\' : '/';
        var builder = new StringBuilder(dir.TrimEnd('/', '\\'));
        foreach (string part in parts)
        {
            builder.Append(separator);
            builder.Append(part);
        }

        return builder.ToString();
    }

    private static string? SkipWindowsApps(string? candidate, bool isWindows)
    {
        if (candidate is null)
        {
            return null;
        }

        if (isWindows && candidate.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return null;
        }

        return candidate;
    }

    private static string? SafeFind(Func<string, string?> fileFinder, string query)
    {
        try
        {
            string? hit = fileFinder(query);
            return string.IsNullOrEmpty(hit) ? null : hit;
        }
        catch
        {
            return null;
        }
    }
}
