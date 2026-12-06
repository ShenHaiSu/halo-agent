using Host.Desktop.Mcp;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// stdio 启动隔离：launcher 重写、路径拒绝、白名单环境。纯函数单测，零磁盘 IO。
/// </summary>
public sealed class McpStdioLaunchTests
{
    private static McpServerConfig Config(string command, params string[] args) =>
        new(
            "demo",
            "Demo",
            true,
            McpTransports.Stdio,
            command,
            args,
            null,
            Array.Empty<McpCredential>(),
            Array.Empty<McpCredential>(),
            30,
            false,
            DateTimeOffset.UtcNow
        );

    private static IReadOnlyDictionary<string, string> EmptySecrets() =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void NpxRewrittenToNodeCliAbsolute()
    {
        const string nodeExe = @"C:\tools\node\node.exe";
        const string cli = @"C:\tools\node\node_modules\npm\bin\npx-cli.js";
        string? Finder(string query)
        {
            if (query.EndsWith("npx-cli.js", StringComparison.OrdinalIgnoreCase))
            {
                return cli;
            }

            if (string.Equals(query, "node", StringComparison.OrdinalIgnoreCase))
            {
                return nodeExe;
            }

            return null;
        }

        StdioLaunchPlan plan = McpStdioLaunch.Resolve(
            Config("npx", "-y", "mcp-server"),
            EmptySecrets(),
            "win32",
            @"C:\Users\u",
            @"C:\Windows\System32",
            Finder
        );

        Assert.Equal(nodeExe, plan.FileName);
        Assert.Equal(new[] { cli, "-y", "mcp-server" }, plan.Arguments.ToArray());
        Assert.StartsWith(
            @"C:\tools\node;",
            plan.Environment["PATH"],
            StringComparison.OrdinalIgnoreCase
        );
    }

    [Fact]
    public void UvxKeepsNameButPrependsRealUvDirectory()
    {
        const string uv = "/home/u/.local/bin/uv";
        string? Finder(string query) =>
            string.Equals(query, "uv", StringComparison.Ordinal) ? uv : null;

        StdioLaunchPlan plan = McpStdioLaunch.Resolve(
            Config("uvx", "mcp-server"),
            EmptySecrets(),
            "linux",
            "/home/u",
            "/usr/bin:/bin",
            Finder
        );

        Assert.Equal("uvx", plan.FileName);
        Assert.Equal(new[] { "mcp-server" }, plan.Arguments.ToArray());
        Assert.StartsWith(
            "/home/u/.local/bin:",
            plan.Environment["PATH"],
            StringComparison.Ordinal
        );
        Assert.Equal("/home/u", plan.Environment["HOME"]);
    }

    [Fact]
    public void PythonSkipsStoreShimAndFallsBackToLauncher()
    {
        const string shim = @"C:\Users\u\AppData\Local\Microsoft\WindowsApps\python.exe";
        const string launcher = @"C:\Windows\py.exe";
        string? Finder(string query)
        {
            if (string.Equals(query, "python", StringComparison.OrdinalIgnoreCase))
            {
                return shim;
            }

            if (string.Equals(query, "py", StringComparison.OrdinalIgnoreCase))
            {
                return launcher;
            }

            return null;
        }

        StdioLaunchPlan plan = McpStdioLaunch.Resolve(
            Config("python", "-m", "mcp_server"),
            EmptySecrets(),
            "win32",
            @"C:\Users\u",
            @"C:\Windows\System32",
            Finder
        );

        Assert.Equal(launcher, plan.FileName);
        Assert.Equal(new[] { "-3", "-m", "mcp_server" }, plan.Arguments.ToArray());
    }

    [Fact]
    public void ScriptWrappedByCmdWithQuotedPayload()
    {
        string? Finder(string query) =>
            query.EndsWith("run me.cmd", StringComparison.OrdinalIgnoreCase) ? query : null;

        StdioLaunchPlan plan = McpStdioLaunch.Resolve(
            Config(@"C:\tools\run me.cmd", "a%b", "c^d", "e!f", "x&y"),
            EmptySecrets(),
            "win64",
            @"C:\Users\u",
            @"C:\Windows\System32",
            Finder
        );

        Assert.Equal("cmd.exe", plan.FileName);
        Assert.True(plan.WindowsHide);
        Assert.Equal(4, plan.Arguments.Count);
        Assert.Equal("/d", plan.Arguments[0]);
        Assert.Equal("/s", plan.Arguments[1]);
        Assert.Equal("/c", plan.Arguments[2]);
        Assert.Equal(plan.WindowsVerbatimPrefix, plan.Arguments[3]);
        Assert.Contains("\"a%b\"", plan.Arguments[3], StringComparison.Ordinal);
        Assert.Contains("\"c^d\"", plan.Arguments[3], StringComparison.Ordinal);
        Assert.Contains("\"e!f\"", plan.Arguments[3], StringComparison.Ordinal);
        Assert.Contains("\"x&y\"", plan.Arguments[3], StringComparison.Ordinal);
    }

    [Fact]
    public void ParentTraversalRejected()
    {
        var ex = Assert.Throws<McpTransportException>(
            () =>
                McpStdioLaunch.Resolve(
                    Config(@"..\evil\tool"),
                    EmptySecrets(),
                    "win32",
                    string.Empty,
                    @"C:\Windows\System32",
                    _ => null
                )
        );

        Assert.Contains("父目录", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RelativeSeparatorRejected()
    {
        Assert.Throws<McpTransportException>(
            () =>
                McpStdioLaunch.Resolve(
                    Config("tools/server"),
                    EmptySecrets(),
                    "win32",
                    string.Empty,
                    @"C:\Windows\System32",
                    _ => null
                )
        );
    }

    [Fact]
    public void MissingAbsoluteFailsFast()
    {
        var ex = Assert.Throws<McpTransportException>(
            () =>
                McpStdioLaunch.Resolve(
                    Config(@"C:\nope\missing-tool.exe"),
                    EmptySecrets(),
                    "win32",
                    string.Empty,
                    @"C:\Windows\System32",
                    _ => null
                )
        );

        Assert.Contains("不存在", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyCommandRejected()
    {
        Assert.Throws<McpTransportException>(
            () =>
                McpStdioLaunch.Resolve(
                    Config("  "),
                    EmptySecrets(),
                    "win32",
                    string.Empty,
                    @"C:\Windows\System32",
                    _ => null
                )
        );
    }

    [Fact]
    public void HostEnvironmentIsolatedToAllowlist()
    {
        const string leak = "HALO_LAUNCH_PROBE_UNLISTED";
        const string allowed = "VOLTA_HOME";
        string? previousLeak = Environment.GetEnvironmentVariable(leak);
        string? previousAllowed = Environment.GetEnvironmentVariable(allowed);
        Environment.SetEnvironmentVariable(leak, "leak-value");
        Environment.SetEnvironmentVariable(allowed, "allowed-value");
        try
        {
            StdioLaunchPlan plan = McpStdioLaunch.Resolve(
                Config("myserver", "--flag", "x"),
                EmptySecrets(),
                "win32",
                string.Empty,
                @"C:\bin",
                _ => null
            );

            Assert.Equal("myserver", plan.FileName);
            Assert.Equal(new[] { "--flag", "x" }, plan.Arguments.ToArray());
            Assert.False(plan.Environment.ContainsKey(leak));
            Assert.Equal("allowed-value", plan.Environment[allowed]);
            Assert.Equal(@"C:\bin", plan.Environment["PATH"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(leak, previousLeak);
            Environment.SetEnvironmentVariable(allowed, previousAllowed);
        }
    }

    [Fact]
    public void SecretsOverrideEverything()
    {
        var secrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MY_TOKEN"] = "s3cr3t",
            ["PATH"] = "/custom/bin",
        };

        StdioLaunchPlan plan = McpStdioLaunch.Resolve(
            Config("myserver"),
            secrets,
            "linux",
            "/home/u",
            "/login/bin",
            _ => null
        );

        Assert.Equal("s3cr3t", plan.Environment["MY_TOKEN"]);
        Assert.Equal("/custom/bin", plan.Environment["PATH"]);

        string expectedNodeEnv = Environment.GetEnvironmentVariable("NODE_ENV") ?? string.Empty;
        if (string.IsNullOrEmpty(expectedNodeEnv))
        {
            expectedNodeEnv = "production";
        }

        Assert.Equal(expectedNodeEnv, plan.Environment["NODE_ENV"]);
    }
}
