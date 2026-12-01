using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;

namespace HaloAgent.Tests;

// 可脚本化的传输替身：请求结果由外部函数给定，便于单测编排。
internal sealed class FakeMcpTransport : IMcpTransport
{
    private readonly Func<string, JsonElement?, JsonElement> _responder;
    private readonly NotificationHub _hub = new();
    private int _nextId;
    private readonly object _lock = new();

    public FakeMcpTransport(Func<string, JsonElement?, JsonElement> responder)
    {
        _responder = responder ?? throw new ArgumentNullException(nameof(responder));
    }

    // 已发送的消息（含请求与通知），元素为（方法名，参数）。
    public List<(string Method, JsonElement? Params)> Sent { get; } = new();

    public bool Opened { get; private set; }

    public bool Closed { get; private set; }

    public IObservable<JsonElement> Notifications => _hub;

    public Task OpenAsync(CancellationToken ct)
    {
        Opened = true;
        return Task.CompletedTask;
    }

    public Task<JsonElement> SendRequestAsync(
        string method,
        JsonElement? parameters,
        CancellationToken ct
    )
    {
        Record(method, parameters);
        // 脚本抛异常时直接透传，不包装。
        JsonElement result = _responder(method, parameters);
        // 帧序号自增占位（返回结果体本身，不返回整包）。
        Interlocked.Increment(ref _nextId);
        // 克隆后返回，避免外部文档释放导致访问失效。
        return Task.FromResult(
            result.ValueKind == JsonValueKind.Undefined ? result : result.Clone()
        );
    }

    public Task SendNotificationAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        Record(method, parameters);
        return Task.CompletedTask;
    }

    public Task CloseAsync(CancellationToken ct)
    {
        Closed = true;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Closed = true;
        return ValueTask.CompletedTask;
    }

    // 供测试推送服务端通知。
    public void PublishNotification(JsonElement n)
    {
        _hub.Publish(n.Clone());
    }

    // 结束通知流，此后推送不再触达订阅者。
    public void CompleteNotifications()
    {
        _hub.Complete();
    }

    private void Record(string method, JsonElement? parameters)
    {
        JsonElement? snapshot = parameters.HasValue ? parameters.Value.Clone() : null;
        lock (_lock)
        {
            Sent.Add((method, snapshot));
        }
    }

    // 极小发布器：维护订阅者列表，支持推送与结束。
    private sealed class NotificationHub : IObservable<JsonElement>
    {
        private readonly List<IObserver<JsonElement>> _observers = new();
        private readonly object _gate = new();
        private bool _done;

        public void Publish(JsonElement item)
        {
            List<IObserver<JsonElement>> snapshot;
            lock (_gate)
            {
                if (_done)
                {
                    return;
                }

                snapshot = new List<IObserver<JsonElement>>(_observers);
            }

            foreach (IObserver<JsonElement> o in snapshot)
            {
                o.OnNext(item);
            }
        }

        public void Complete()
        {
            List<IObserver<JsonElement>> snapshot;
            lock (_gate)
            {
                if (_done)
                {
                    return;
                }

                _done = true;
                snapshot = new List<IObserver<JsonElement>>(_observers);
                _observers.Clear();
            }

            foreach (IObserver<JsonElement> o in snapshot)
            {
                o.OnCompleted();
            }
        }

        public IDisposable Subscribe(IObserver<JsonElement> observer)
        {
            if (observer is null)
            {
                throw new ArgumentNullException(nameof(observer));
            }

            lock (_gate)
            {
                if (_done)
                {
                    observer.OnCompleted();
                    return new NoopRelease();
                }

                _observers.Add(observer);
            }

            return new Release(this, observer);
        }

        private sealed class Release : IDisposable
        {
            private readonly NotificationHub _owner;
            private IObserver<JsonElement>? _target;

            public Release(NotificationHub owner, IObserver<JsonElement> target)
            {
                _owner = owner;
                _target = target;
            }

            public void Dispose()
            {
                IObserver<JsonElement>? t = Interlocked.Exchange(ref _target, null);
                if (t is null)
                {
                    return;
                }

                lock (_owner._gate)
                {
                    _owner._observers.Remove(t);
                }
            }
        }

        private sealed class NoopRelease : IDisposable
        {
            public void Dispose() { }
        }
    }
}

// 可脚本化的协议调用替身：默认返回成功文本。
internal sealed class StubProtocolInvoker : IMcpProtocolInvoker
{
    // 调用记录，元素为（远端工具名，参数）。
    public List<(string RemoteName, JsonElement Args)> Calls { get; } = new();

    private readonly object _lock = new();

    public Func<string, JsonElement, CancellationToken, CallToolResult> Handler { get; set; } =
        (name, args, ct) => new CallToolResult { Text = "ok" };

    public Task<CallToolResult> CallToolAsync(
        string remoteName,
        JsonElement arguments,
        CancellationToken ct
    )
    {
        lock (_lock)
        {
            Calls.Add((remoteName, arguments.Clone()));
        }

        Func<string, JsonElement, CancellationToken, CallToolResult> h =
            Handler ?? ((name, args, token) => new CallToolResult { Text = "ok" });
        return Task.FromResult(h(remoteName, arguments, ct));
    }
}

// 测试用临时目录夹具：提供隔离写盘与上下文构造。
internal sealed class McpTestFixture : IDisposable
{
    public McpTestFixture()
    {
        Root = Path.Combine(Path.GetTempPath(), "mcp-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    // 脚本路径：优先构建输出目录，其次回退仓库源目录（未纳入 csproj 内容项）。
    public string ServerScriptPath
    {
        get
        {
            string relative = Path.Combine("TestData", "mcp-stdio-server.py");
            string? dir = AppContext.BaseDirectory;
            for (int i = 0; i < 12 && dir != null; i++)
            {
                string candidate = Path.Combine(dir, relative);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                if (File.Exists(Path.Combine(dir, "HaloAgent.sln")))
                {
                    string source = Path.Combine(dir, "tests", "HaloAgent.Tests", relative);
                    if (File.Exists(source))
                    {
                        return source;
                    }

                    break;
                }

                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
            }

            return Path.Combine(AppContext.BaseDirectory, relative);
        }
    }

    // 启动测试服务器进程的启动信息（python 优先，回退 py 启动器）。
    public ProcessStartInfo CreateServerStartInfo()
    {
        string script = ServerScriptPath;
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new System.Text.UTF8Encoding(false),
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
            StandardErrorEncoding = new System.Text.UTF8Encoding(false),
        };
        if (OperatingSystem.IsWindows())
        {
            string python = FindOnPath("python.exe") ?? FindOnPath("py.exe") ?? string.Empty;
            if (python.EndsWith("py.exe", StringComparison.OrdinalIgnoreCase))
            {
                psi.FileName = python;
                psi.ArgumentList.Add("-3");
            }
            else
            {
                psi.FileName = string.IsNullOrEmpty(python) ? "python" : python;
            }
        }
        else
        {
            psi.FileName = "python3";
        }

        psi.ArgumentList.Add(script);
        return psi;
    }

    private static string? FindOnPath(string fileName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }

        foreach (
            var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        )
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // 非法路径片段忽略。
            }
        }

        return null;
    }

    // 写文件到临时根下，返回绝对路径。
    public string WriteFile(string relativePath, string content)
    {
        string full = Path.GetFullPath(Path.Combine(Root, relativePath));
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(full, content);
        return full;
    }

    // 构造工具上下文：固定工作区分组与会话标识，数据根指向临时根。
    public ToolContext Ctx(string workspaceRoot)
    {
        return new ToolContext
        {
            WorkspaceRoot = workspaceRoot,
            WorkspaceId = "ws",
            SessionId = "ss",
            DataRoot = Root,
        };
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, true);
            }
        }
        catch
        {
            // 清理失败不影响用例结果，忽略。
        }
    }
}
