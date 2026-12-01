using System.Text.Json;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Mcp;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 配置存储：凭据 DPAPI 落盘、三态字段、前端视图无明文/密文、
/// 坏 JSON 回默认、校验规则与超时归一。
/// </summary>
public sealed class McpServerConfigStoreTests
{
    private static McpServerConfig Server(
        string id = "fs",
        string? command = "npx",
        string? url = null,
        string transport = McpTransports.Stdio,
        int timeout = 30
    ) =>
        new(
            id,
            "FileSystem",
            true,
            transport,
            command,
            new[] { "-y" },
            url,
            Array.Empty<McpCredential>(),
            Array.Empty<McpCredential>(),
            timeout,
            false,
            DateTimeOffset.UtcNow
        );

    [Fact]
    public void UpsertEncryptsSecretAndExposesMaskedViewOnly()
    {
        using var fixture = new McpTestFixture();
        string path = System.IO.Path.Combine(fixture.Root, "servers.json");
        var store = new McpServerConfigStore(path);

        var saved = store.Upsert(
            Server(),
            new Dictionary<string, string?> { ["TOKEN"] = "ghp_plain_value" }
        );

        var credential = Assert.Single(saved.Env);
        Assert.Equal("TOKEN", credential.Key);
        Assert.True(credential.HasValue);
        Assert.NotEqual("ghp_plain_value", credential.Encrypted);
        Assert.DoesNotContain("ghp_plain_value", credential.Masked);

        // 落盘文本不含明文。
        string disk = System.IO.File.ReadAllText(path);
        Assert.DoesNotContain("ghp_plain_value", disk);
        Assert.Contains("\"encrypted\"", disk);

        // 前端视图只有掩码。
        var views = store.GetCredentialViews(saved);
        var view = Assert.Single(views);
        Assert.Equal(credential.Masked, view.Masked);
        Assert.True(view.HasValue);
    }

    [Fact]
    public void GetSecretPlainDecryptsWhatWasProtected()
    {
        using var fixture = new McpTestFixture();
        var store = new McpServerConfigStore(System.IO.Path.Combine(fixture.Root, "servers.json"));
        store.Upsert(Server(), new Dictionary<string, string?> { ["TOKEN"] = "secret-1" });

        Assert.Equal("secret-1", store.GetSecretPlain("fs", "TOKEN"));
    }

    [Fact]
    public void EmptySecretValueClearsCredential()
    {
        using var fixture = new McpTestFixture();
        var store = new McpServerConfigStore(System.IO.Path.Combine(fixture.Root, "servers.json"));
        store.Upsert(Server(), new Dictionary<string, string?> { ["TOKEN"] = "v" });
        var saved = store.Upsert(Server(), new Dictionary<string, string?> { ["TOKEN"] = "" });

        Assert.Empty(saved.Env);
    }

    [Fact]
    public void BadJsonFallsBackToEmptyDocument()
    {
        using var fixture = new McpTestFixture();
        string path = System.IO.Path.Combine(fixture.Root, "servers.json");
        System.IO.Directory.CreateDirectory(fixture.Root);
        System.IO.File.WriteAllText(path, "{ not json");

        var store = new McpServerConfigStore(path);

        Assert.Empty(store.List());
    }

    [Fact]
    public void InvalidServerEntriesAreRejected()
    {
        using var fixture = new McpTestFixture();
        var store = new McpServerConfigStore(System.IO.Path.Combine(fixture.Root, "servers.json"));

        Assert.Throws<McpConfigValidationException>(() => store.Upsert(Server(id: "Bad Id"), null));
        Assert.Throws<McpConfigValidationException>(
            () => store.Upsert(Server(command: null), null)
        );
        Assert.Throws<McpConfigValidationException>(
            () => store.Upsert(Server(transport: "carrier-pigeon"), null)
        );
        Assert.Throws<McpConfigValidationException>(
            () => store.Upsert(Server(transport: McpTransports.Sse, url: "ftp://x"), null)
        );
    }

    [Fact]
    public void TimeoutOutOfRangeNormalizesToDefault()
    {
        using var fixture = new McpTestFixture();
        var store = new McpServerConfigStore(System.IO.Path.Combine(fixture.Root, "servers.json"));

        var saved = store.Upsert(Server(timeout: 9999), null);

        Assert.Equal(McpConfigDocumentParser.DefaultTimeoutSeconds, saved.TimeoutSeconds);
    }

    [Fact]
    public void SetEnabledAndRemovePersist()
    {
        using var fixture = new McpTestFixture();
        string path = System.IO.Path.Combine(fixture.Root, "servers.json");
        var store = new McpServerConfigStore(path);
        store.Upsert(Server(), null);

        Assert.True(store.SetEnabled("fs", false));

        // 重新打开同一文件：状态已落盘。
        var reopened = new McpServerConfigStore(path);
        Assert.False(reopened.Get("fs")!.Enabled);

        Assert.True(reopened.Remove("fs"));
        Assert.False(reopened.Contains("fs"));
    }

    [Fact]
    public void TryParseRejectsFutureVersion()
    {
        bool ok = McpConfigDocumentParser.TryParse(
            "{\"version\":99,\"servers\":[]}",
            out var doc,
            out string? error
        );

        Assert.False(ok);
        Assert.NotNull(error);
        Assert.Empty(doc.Servers);
    }

    [Fact]
    public void TryParseKeepsValidEntriesAndReportsRejected()
    {
        string json =
            "{\"version\":1,\"servers\":["
            + "{\"id\":\"fs\",\"name\":\"FS\",\"enabled\":true,\"transport\":\"stdio\",\"command\":\"npx\","
            + "\"args\":[],\"env\":[],\"headers\":[],\"timeoutSeconds\":30,\"requireConfirm\":false,"
            + "\"createdAtUtc\":\"2026-11-30T15:00:00Z\"},"
            + "{\"id\":\"bad id\",\"name\":\"X\",\"enabled\":true,\"transport\":\"stdio\",\"command\":\"npx\","
            + "\"args\":[],\"env\":[],\"headers\":[],\"timeoutSeconds\":30,\"requireConfirm\":false,"
            + "\"createdAtUtc\":\"2026-11-30T15:00:00Z\"}]}";

        bool ok = McpConfigDocumentParser.TryParse(json, out var doc, out string? error);

        Assert.True(ok);
        var server = Assert.Single(doc.Servers);
        Assert.Equal("fs", server.Id);
        Assert.NotNull(error);
    }

    [Fact]
    public void CredentialWithoutValueIsNotUsable()
    {
        var credential = new McpCredential("K", null, string.Empty, string.Empty, false);
        var config = Server() with { Env = new[] { credential } };
        var store = new McpServerConfigStore(
            System.IO.Path.Combine(new McpTestFixture().Root, "servers.json")
        );

        Assert.Equal(string.Empty, store.GetSecretPlain("fs", "K"));
        Assert.Single(store.GetCredentialViews(config));
    }

    [Fact]
    public void SecretPayloadReaderReadsPlaintextMap()
    {
        string json = "{\"id\":\"fs\",\"secrets\":{\"TOKEN\":\"ghp_x\",\"EMPTY\":\"\"}}";

        var secrets = McpSecretPayloadReader.TryRead(json);

        Assert.NotNull(secrets);
        Assert.Equal("ghp_x", secrets!["TOKEN"]);
        Assert.Equal(string.Empty, secrets["EMPTY"]);
    }

    [Fact]
    public void SecretPayloadReaderReturnsNullWhenAbsent()
    {
        Assert.Null(McpSecretPayloadReader.TryRead("{\"id\":\"fs\"}"));
        Assert.Null(McpSecretPayloadReader.TryRead("{ not json"));
    }

    [Fact]
    public void UpsertWithoutSecretsKeepsExistingCredential()
    {
        using var fixture = new McpTestFixture();
        var store = new McpServerConfigStore(System.IO.Path.Combine(fixture.Root, "servers.json"));
        var saved = store.Upsert(Server(), new Dictionary<string, string?> { ["TOKEN"] = "v1" });

        // 编辑时前端回传完整配置（含凭据项），secrets 为空 → 原密文保留。
        var reSaved = store.Upsert(saved, null);

        Assert.Equal("v1", store.GetSecretPlain("fs", "TOKEN"));
        Assert.Single(reSaved.Env);
    }
}
