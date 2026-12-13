using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Tools;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Plugins;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>PluginStore：installed.json 读写、坏 JSON 回默认、三态凭据明文不落盘。</summary>
public sealed class PluginStoreTests
{
    [Fact]
    public void RoundTrip_UsingRealStore()
    {
        using var fx = new PluginTestFixture();
        var path = Path.Combine(fx.Root, "config", "plugins", "installed.json");
        var store = new PluginStore(path);

        store.SetEnabled("hello-world", true);
        store.SetSecret("hello-world", "apiKey", "sk-1234567890");

        var reloaded = new PluginStore(path);
        var entry = reloaded.Get("hello-world");
        Assert.NotNull(entry);
        Assert.True(entry!.Enabled);

        var json = File.ReadAllText(path);
        Assert.DoesNotContain("sk-1234567890", json, StringComparison.Ordinal);
        Assert.Contains("encrypted", json, StringComparison.OrdinalIgnoreCase);

        var views = reloaded.GetSecretViews("hello-world");
        Assert.Single(views);
        Assert.True(views[0].HasValue);
        Assert.DoesNotContain("1234567890", views[0].Masked, StringComparison.Ordinal);
    }

    [Fact]
    public void BadJson_FallsBackToEmpty()
    {
        using var fx = new PluginTestFixture();
        var path = Path.Combine(fx.Root, "installed.json");
        File.WriteAllText(path, "not a json");
        var store = new PluginStore(path);
        Assert.Empty(store.List());
    }

    [Fact]
    public void SetEnabledAndRemove_AreReflected()
    {
        using var fx = new PluginTestFixture();
        var store = new PluginStore(Path.Combine(fx.Root, "installed.json"));
        Assert.True(store.SetEnabled("a", true));
        Assert.False(store.SetEnabled("a", true));
        Assert.True(store.Contains("a"));
        Assert.True(store.Remove("a"));
        Assert.False(store.Contains("a"));
    }
}

/// <summary>凭据隐私：落盘密文、前端 DTO 无明文/密文、掩码正确。</summary>
public sealed class PluginSecretStorageTests
{
    [Fact]
    public void FrontendViews_NeverExposePlainOrCipher()
    {
        using var fx = new PluginTestFixture();
        var path = Path.Combine(fx.Root, "installed.json");
        var store = new PluginStore(path);
        store.SetEnabled("with-secret", true);
        store.SetSecret("with-secret", "token", "sk-abcdefghijklmnop");

        var views = store.GetSecretViews("with-secret");
        var serialized = System.Text.Json.JsonSerializer.Serialize(views);
        Assert.DoesNotContain("abcdefghijklmnop", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("encrypted", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("sk-****(len=19)", views[0].Masked);
    }
}

/// <summary>PluginLoader：Discover 逐插件隔离、默认 Disabled、Enable/Disable 幂等、卸载备份单份。</summary>
public sealed class PluginLoaderTests
{
    private const string GoodManifest =
        "{\"id\":\"hello-world\",\"name\":\"Hello\",\"version\":\"0.1.0\",\"description\":\"示例\","
        + "\"capabilities\":{\"tools\":[{\"name\":\"echo\",\"description\":\"回显\","
        + "\"parametersJson\":\"{\\\"type\\\":\\\"object\\\",\\\"properties\\\":{\\\"text\\\":{\\\"type\\\":\\\"string\\\"}},\\\"required\\\":[\\\"text\\\"]}\","
        + "\"exposure\":\"hidden\"}]},"
        + "\"permissions\":[\"workspace.read\"]}";

    private static (
        PluginLoader loader,
        InMemoryPluginStore store,
        RecordingEventSink events,
        PluginMethodRegistry methods,
        PluginUiRegistry ui,
        ToolRegistry tools,
        FakePluginFileSystem fs
    ) Build(string root)
    {
        var store = new InMemoryPluginStore();
        var events = new RecordingEventSink();
        var methods = new PluginMethodRegistry();
        var ui = new PluginUiRegistry();
        var tools = new ToolRegistry(registerBuiltIns: false);
        var registrar = new PluginCapabilityRegistrar(tools);
        var fs = new FakePluginFileSystem();
        var loader = new PluginLoader(
            store,
            fs,
            registrar,
            methods,
            ui,
            new StubExecutorFactory(),
            events,
            Path.Combine(root, "plugins")
        );
        return (loader, store, events, methods, ui, tools, fs);
    }

    /// <summary>在内存文件系统里放一个插件（不触碰真实磁盘）。</summary>
    private static void Seed(FakePluginFileSystem fs, string root, string id, string json)
    {
        var dir = Path.Combine(root, "plugins", id);
        fs.EnsureDirectory(dir);
        fs.Files[Path.Combine(dir, "plugin.json")] = json;
    }

    [Fact]
    public async Task Discover_DefaultsDisabled_AndToolsNotRegistered()
    {
        var root = Path.Combine(Path.GetTempPath(), "plugin-tests" + Guid.NewGuid().ToString("N"));
        var (loader, _, _, _, _, tools, fs) = Build(root);
        Seed(fs, root, "hello-world", GoodManifest);
        var list = await loader.DiscoverAndRestoreAsync();
        Assert.Single(list);
        Assert.Equal(PluginStatus.Disabled, list[0].Status);
        Assert.DoesNotContain("plugin_hello-world_echo", tools.ToolNames);
    }

    [Fact]
    public async Task Enable_RegistersToolAndIsIdempotent()
    {
        var root = Path.Combine(Path.GetTempPath(), "plugin-tests" + Guid.NewGuid().ToString("N"));
        var (loader, store, events, _, _, tools, fs) = Build(root);
        Seed(fs, root, "hello-world", GoodManifest);
        await loader.DiscoverAndRestoreAsync();

        var r1 = await loader.EnableAsync("hello-world");
        Assert.True(r1.Ok);
        Assert.Contains("plugin_hello-world_echo", tools.ToolNames);
        Assert.True(store.Get("hello-world")!.Enabled);
        Assert.Contains(events.Events, e => e.Type == "config:plugins-changed");

        // 幂等：重复启用不重复注册（工具名仍唯一）。
        var r2 = await loader.EnableAsync("hello-world");
        Assert.True(r2.Ok);
        Assert.Single(tools.ToolNames.Where(n => n == "plugin_hello-world_echo"));
    }

    [Fact]
    public async Task Disable_UnregistersAndIsIdempotent()
    {
        var root = Path.Combine(Path.GetTempPath(), "plugin-tests" + Guid.NewGuid().ToString("N"));
        var (loader, store, _, _, _, tools, fs) = Build(root);
        Seed(fs, root, "hello-world", GoodManifest);
        await loader.DiscoverAndRestoreAsync();
        await loader.EnableAsync("hello-world");
        Assert.Contains("plugin_hello-world_echo", tools.ToolNames);

        var r1 = await loader.DisableAsync("hello-world");
        Assert.True(r1.Ok);
        Assert.DoesNotContain("plugin_hello-world_echo", tools.ToolNames);
        Assert.False(store.Get("hello-world")!.Enabled);

        var r2 = await loader.DisableAsync("hello-world");
        Assert.True(r2.Ok);
    }

    [Fact]
    public async Task Discover_BadPluginDoesNotBlockGoodOne()
    {
        var root = Path.Combine(Path.GetTempPath(), "plugin-tests" + Guid.NewGuid().ToString("N"));
        var (loader, _, _, _, _, _, fs) = Build(root);
        Seed(fs, root, "good-one", GoodManifest.Replace("hello-world", "good-one"));
        Seed(fs, root, "bad-one", "not json at all");
        var list = await loader.DiscoverAndRestoreAsync();
        Assert.Equal(2, list.Count);
        Assert.Contains(list, d => d.Id == "good-one" && d.Status == PluginStatus.Disabled);
        Assert.Contains(list, d => d.Id == "bad-one" && d.Status == PluginStatus.Error);
    }

    [Fact]
    public async Task Uninstall_RemovesRegistryAndIsIdempotent()
    {
        var root = Path.Combine(Path.GetTempPath(), "plugin-tests" + Guid.NewGuid().ToString("N"));
        var (loader, store, _, _, _, tools, fs) = Build(root);
        Seed(fs, root, "hello-world", GoodManifest);
        await loader.DiscoverAndRestoreAsync();
        await loader.EnableAsync("hello-world");

        var r = await loader.UninstallAsync("hello-world");
        Assert.True(r.Ok);
        Assert.Null(loader.Get("hello-world"));
        Assert.DoesNotContain("plugin_hello-world_echo", tools.ToolNames);
        Assert.False(store.Contains("hello-world"));
        // 幂等
        Assert.True((await loader.UninstallAsync("hello-world")).Ok);
    }
}

/// <summary>Adapter：曝光/Category、路径越界码、执行异常→FailCode、无路径权限拒绝。</summary>
public sealed class PluginToolAdapterTests
{
    private static ToolContext Ctx(string ws) =>
        new()
        {
            WorkspaceRoot = ws,
            WorkspaceId = "ws",
            SessionId = "ss",
            DataRoot = Path.GetTempPath(),
        };

    private static PluginToolDeclaration Decl(
        string parameters = "{\"type\":\"object\",\"properties\":{}}"
    ) => new("echo", "回显", parameters, "hidden", null);

    [Fact]
    public void Definition_HiddenExposureAndPluginCategory()
    {
        var executor = new StubPluginExecutor();
        var adapter = new PluginToolAdapter(
            "plugin_x_echo",
            "x",
            Decl(),
            Array.Empty<string>(),
            executor
        );
        var def = adapter.GetDefinition();
        Assert.Equal(ToolExposure.Hidden, def.Exposure);
        Assert.Equal("plugin", def.Category);
        Assert.Contains("[Plugin:x]", def.Description);
    }

    [Fact]
    public async Task ExecThrows_MappedToFailCode()
    {
        var executor = new StubPluginExecutor
        {
            Handler = (_, _, _, _) =>
                throw new InvalidOperationException("boom sk-abcdefgh12345678 end"),
        };
        var adapter = new PluginToolAdapter(
            "plugin_x_echo",
            "x",
            Decl(),
            Array.Empty<string>(),
            executor
        );
        var r = await adapter.ExecuteAsync(
            new ToolCallDto("c", "plugin_x_echo", "{}"),
            Ctx(Path.GetTempPath())
        );
        Assert.False(r.Success);
        Assert.Equal("PLUGIN_EXEC_ERROR", r.ErrorCode);
        Assert.DoesNotContain("abcdefgh12345678", r.Error ?? string.Empty);
    }

    [Fact]
    public async Task PathArgWithoutPermission_Denied()
    {
        var schema =
            "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}";
        var executor = new StubPluginExecutor();
        var adapter = new PluginToolAdapter(
            "plugin_x_read",
            "x",
            Decl(schema),
            Array.Empty<string>(),
            executor
        );
        var r = await adapter.ExecuteAsync(
            new ToolCallDto("c", "plugin_x_read", "{\"path\":\"a.txt\"}"),
            Ctx(Path.GetTempPath())
        );
        Assert.False(r.Success);
        Assert.Equal("PLUGIN_PERMISSION_DENIED", r.ErrorCode);
    }

    [Fact]
    public async Task PathArgWithReadPermission_OutsideWorkspace_Denied()
    {
        using var fx = new PluginTestFixture();
        var schema =
            "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}";
        var executor = new StubPluginExecutor();
        var adapter = new PluginToolAdapter(
            "plugin_x_read",
            "x",
            Decl(schema),
            new[] { "workspace.read" },
            executor
        );
        var outside = Path.Combine(Path.GetTempPath(), "..", "outside-secret.txt");
        var r = await adapter.ExecuteAsync(
            new ToolCallDto(
                "c",
                "plugin_x_read",
                $"{{\"path\":\"{outside.Replace("\\", "\\\\")}\"}}"
            ),
            Ctx(fx.Root)
        );
        Assert.False(r.Success);
        Assert.Equal("PLUGIN_PATH_OUTSIDE_WORKSPACE", r.ErrorCode);
    }

    [Fact]
    public async Task NoPathArg_ExecutesOk()
    {
        var executor = new StubPluginExecutor();
        var adapter = new PluginToolAdapter(
            "plugin_x_echo",
            "x",
            Decl(),
            Array.Empty<string>(),
            executor
        );
        var r = await adapter.ExecuteAsync(
            new ToolCallDto("c", "plugin_x_echo", "{}"),
            Ctx(Path.GetTempPath())
        );
        Assert.True(r.Success);
    }
}

/// <summary>数据根迁移白名单包含 plugins（AC-10）。</summary>
public sealed class PluginDataRootMigrationTests
{
    [Fact]
    public void PluginsDirectory_IsManagedAndMigratable()
    {
        Assert.Contains("plugins", StoragePathManager.ManagedSubDirectoryNames);
        Assert.Contains("plugins", StoragePathManager.MigratableSubDirectoryNames);
    }
}
