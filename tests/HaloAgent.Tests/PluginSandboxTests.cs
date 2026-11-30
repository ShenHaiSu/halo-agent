using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Host.Desktop.Plugins;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests
{
    /// <summary>可控沙箱进程替身：stdout 预置帧队列，Kill 后读循环立即 EOF（模拟崩溃）。</summary>
    internal sealed class FakeSandboxHandle : ISandboxProcessHandle
    {
        private readonly Queue<string?> _lines;
        private StringWriter? _input;

        public FakeSandboxHandle(params string?[] lines)
        {
            _lines = new Queue<string?>(lines);
        }

        public bool Killed { get; private set; }
        public TextWriter StandardInput => _input ??= new StringWriter();
        public TextReader StandardOutput => new QueueLineReader(this);
        public bool HasExited => Killed;

        public string? NextLine() => _lines.Count > 0 ? _lines.Dequeue() : null;

        public void Kill() => Killed = true;

        public ValueTask DisposeAsync()
        {
            Killed = true;
            return ValueTask.CompletedTask;
        }

        private sealed class QueueLineReader : TextReader
        {
            private readonly FakeSandboxHandle _owner;

            public QueueLineReader(FakeSandboxHandle owner) => _owner = owner;

            public override string? ReadLine() => _owner.NextLine();

            public override Task<string?> ReadLineAsync() => Task.FromResult(_owner.NextLine());
        }
    }

    /// <summary>无响应进程替身：stdout 读永不返回（直到 Kill），用于触发超时。</summary>
    internal sealed class BlockingSandboxHandle : ISandboxProcessHandle
    {
        public BlockingSandboxHandle()
        {
            StandardOutput = new BlockingLineReader(() => Killed);
        }

        public bool Killed { get; private set; }
        public TextWriter StandardInput { get; } = new StringWriter();
        public TextReader StandardOutput { get; }
        public bool HasExited => Killed;

        public void Kill() => Killed = true;

        public ValueTask DisposeAsync()
        {
            Killed = true;
            return ValueTask.CompletedTask;
        }

        private sealed class BlockingLineReader : TextReader
        {
            private readonly Func<bool> _shouldEnd;

            public BlockingLineReader(Func<bool> shouldEnd) => _shouldEnd = shouldEnd;

            public override string? ReadLine() => null;

            public override async Task<string?> ReadLineAsync()
            {
                while (!_shouldEnd())
                {
                    await Task.Delay(20).ConfigureAwait(false);
                }
                return null;
            }
        }
    }

    internal sealed class FakeSandboxFactory : ISandboxProcessFactory
    {
        private readonly Queue<ISandboxProcessHandle> _handles = new();

        public void Enqueue(ISandboxProcessHandle handle) => _handles.Enqueue(handle);

        public ISandboxProcessHandle Start(string pluginDirectory) =>
            _handles.Count > 0 ? _handles.Dequeue() : new FakeSandboxHandle();
    }

    /// <summary>进程沙箱：正常回包、崩溃隔离、超时 kill、Dispose 清理（分册 09 §3.3）。</summary>
    public sealed class PluginSandboxTests
    {
        private static PluginToolDeclaration Decl() =>
            new("echo", "echo", "{\"type\":\"object\",\"properties\":{}}", "direct", null);

        [Fact]
        public async Task ResponseFrame_ReturnsOk()
        {
            var handle = new FakeSandboxHandle("{\"id\":1,\"ok\":true,\"output\":\"done\"}");
            var factory = new FakeSandboxFactory();
            factory.Enqueue(handle);
            await using var sandbox = new PluginSandbox(factory);

            var result = await sandbox.ExecuteAsync("p", "dir", Decl(), "{}");

            Assert.True(result.Success);
            Assert.Equal("done", result.Output);
        }

        [Fact]
        public async Task ChannelEof_MapsToHostCrashed()
        {
            var handle = new FakeSandboxHandle((string?)null);
            var factory = new FakeSandboxFactory();
            factory.Enqueue(handle);
            await using var sandbox = new PluginSandbox(factory, defaultTimeoutMs: 5000);

            var result = await sandbox.ExecuteAsync("p", "dir", Decl(), "{}");

            Assert.False(result.Success);
            Assert.Equal(PluginErrorCodes.HostCrashed, result.ErrorCode);
        }

        [Fact]
        public async Task Timeout_KillsProcessAndReturnsTimeout()
        {
            var handle = new BlockingSandboxHandle();
            var factory = new FakeSandboxFactory();
            factory.Enqueue(handle);
            await using var sandbox = new PluginSandbox(factory, defaultTimeoutMs: 80);

            var result = await sandbox.ExecuteAsync("p", "dir", Decl(), "{}");

            Assert.False(result.Success);
            Assert.Equal(PluginErrorCodes.Timeout, result.ErrorCode);
            Assert.True(handle.Killed);
        }

        [Fact]
        public async Task DisposeAsync_KillsSession()
        {
            var handle = new BlockingSandboxHandle();
            var factory = new FakeSandboxFactory();
            factory.Enqueue(handle);
            var sandbox = new PluginSandbox(factory, defaultTimeoutMs: 10_000);
            _ = sandbox.ExecuteAsync("p", "dir", Decl(), "{}");

            await sandbox.DisposeAsync();

            Assert.True(handle.Killed);
        }
    }
}
