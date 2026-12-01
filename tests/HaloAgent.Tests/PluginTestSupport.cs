using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Host.Desktop.Plugins;
using Host.Desktop.Tools;

namespace HaloAgent.Tests;

/// <summary>内存插件注册表替身（仿 InMemoryPluginStore）。</summary>
public sealed class InMemoryPluginStore : IPluginStore
{
    private readonly Dictionary<string, PluginInstallEntry> _entries =
        new(StringComparer.OrdinalIgnoreCase);

    public string RegistryPath => "in-memory://installed.json";
    public IReadOnlyList<PluginInstallEntry> Entries => _entries.Values.ToList();

    public PluginInstallEntry? Get(string id) =>
        id != null && _entries.TryGetValue(id, out var e) ? e : null;

    public IReadOnlyList<PluginInstallEntry> List() => Entries;

    public bool Contains(string id) => id != null && _entries.ContainsKey(id);

    public PluginInstallEntry Upsert(string id, bool enabled)
    {
        if (!_entries.TryGetValue(id, out var e))
        {
            e = new PluginInstallEntry { Id = id };
            _entries[id] = e;
        }
        e.Enabled = enabled;
        return e;
    }

    public bool SetEnabled(string id, bool enabled)
    {
        var e = Upsert(id, enabled);
        return e.Enabled == enabled;
    }

    public bool Remove(string id) => id != null && _entries.Remove(id);

    public void SetSecret(string id, string key, string? plain)
    {
        if (!_entries.TryGetValue(id, out var e))
        {
            e = new PluginInstallEntry { Id = id };
            _entries[id] = e;
        }
        if (string.IsNullOrEmpty(plain))
        {
            e.Secrets.Remove(key);
        }
        else
        {
            e.Secrets[key] = new PluginSecretField
            {
                Encrypted = "cipher:" + plain,
                Masked = "masked:" + key,
                HasValue = true,
            };
        }
    }

    public string GetSecretPlain(string id, string key) => string.Empty;

    public IReadOnlyList<PluginSecretViewDto> GetSecretViews(string id)
    {
        var e = Get(id);
        return e == null
            ? Array.Empty<PluginSecretViewDto>()
            : e
                .Secrets.Select(kv => new PluginSecretViewDto(
                    kv.Key,
                    kv.Value.Masked,
                    kv.Value.HasValue
                ))
                .ToList();
    }
}

/// <summary>内存文件系统替身。</summary>
public sealed class FakePluginFileSystem : IFileSystem
{
    public Dictionary<string, string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool DirectoryExists(string path) => Directories.ContainsKey(path);

    public void EnsureDirectory(string path)
    {
        if (!Directories.ContainsKey(path))
        {
            Directories[path] = path;
        }
    }

    public IReadOnlyList<string> EnumerateDirectories(string path) =>
        Directories
            .Keys.Where(k =>
                string.Equals(Path.GetDirectoryName(k), path, StringComparison.OrdinalIgnoreCase)
            )
            .ToList();

    public bool FileExists(string path) => Files.ContainsKey(path);

    public string? ReadAllText(string path) => Files.TryGetValue(path, out var v) ? v : null;

    public void MoveDirectory(string source, string destination)
    {
        if (!Directories.ContainsKey(source))
        {
            throw new DirectoryNotFoundException(source);
        }
        Directories.Remove(source);
        Directories[destination] = destination;
    }

    public void DeleteDirectory(string path, bool recursive) => Directories.Remove(path);
}

/// <summary>录制事件的网关替身。</summary>
public sealed class RecordingEventSink : IBridgeEventSink
{
    public List<(string Type, object? Payload)> Events { get; } = new();

    public void Publish(string eventType, object? payload) => Events.Add((eventType, payload));
}

/// <summary>可控执行器替身。</summary>
public sealed class StubPluginExecutor : IPluginExecutor
{
    public Func<
        PluginToolDeclaration,
        string,
        ToolContext,
        CancellationToken,
        PluginExecResult
    >? Handler { get; set; }

    public Task<PluginExecResult> ExecuteAsync(
        PluginToolDeclaration declaration,
        string normalizedArgsJson,
        ToolContext context,
        CancellationToken ct
    ) =>
        Task.FromResult(
            Handler?.Invoke(declaration, normalizedArgsJson, context, ct)
                ?? PluginExecResult.Ok(normalizedArgsJson)
        );
}

public sealed class StubExecutorFactory : IPluginExecutorFactory
{
    public IPluginExecutor Executor { get; set; } = new StubPluginExecutor();

    public IPluginExecutor Create(string pluginDirectory) => Executor;
}

/// <summary>共享测试夹具：临时目录 + 业务语义命名（无施工编号）。</summary>
public sealed class PluginTestFixture : IDisposable
{
    public string Root { get; }

    public PluginTestFixture()
    {
        Root = Path.Combine(Path.GetTempPath(), "plugin-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string PluginDir(string id)
    {
        var dir = Path.Combine(Root, "plugins", id);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void WriteManifest(string id, string json)
    {
        var dir = PluginDir(id);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), json);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }
}
