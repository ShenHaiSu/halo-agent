using System.Text.Json;
using Host.Desktop.Mcp;
using Host.Desktop.Services;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>按需可见链路：参数归一、发现摘要、发现即激活、按需名单。</summary>
// 动态校验注册表与桥事件队列是进程级全局共享：多管理器同名工具键会互相覆盖与清理，
// 并行会把在测 schema 提前反注册成 UNKNOWN_TOOL 抖动，故与其它管理器用例共用串行集合。
[Collection("HostBridgeEventQueue")]
public sealed class McpOnDemandTests
{
    private const string ReadFileSchema =
        "{\"type\":\"object\",\"properties\":{\"file_path\":{\"type\":\"string\"},\"encoding\":{\"type\":\"string\"}},\"required\":[\"file_path\"]}";

    private static ToolContext Ctx() =>
        new()
        {
            WorkspaceRoot = Path.GetTempPath(),
            WorkspaceId = "w",
            SessionId = "s",
            DataRoot = Path.GetTempPath(),
        };

    private static McpDiscoverTool DiscoverWith(
        IReadOnlyList<McpToolViewDto> tools,
        Action<IEnumerable<string>>? onDiscovered = null
    ) => new(() => Array.Empty<McpServerListItemDto>(), _ => tools, onDiscovered);

    private static Task<ToolResult> DiscoverServerAsync(McpDiscoverTool tool, string serverId) =>
        tool.ExecuteAsync(
            new ToolCallDto("1", "mcp_discover", "{\"serverId\":\"" + serverId + "\"}"),
            Ctx()
        );

    [Fact]
    public void Normalize_AddsMissingRequiredArrays()
    {
        const string schema =
            "{\"type\":\"object\",\"properties\":{\"file_path\":{\"type\":\"string\"}}}";

        string normalized = McpSchemaNormalizer.Normalize(schema);

        using var doc = JsonDocument.Parse(normalized);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("required", out var rootRequired));
        Assert.Equal(JsonValueKind.Array, rootRequired.ValueKind);
        Assert.Equal(0, rootRequired.GetArrayLength());
        Assert.True(
            root.GetProperty("properties")
                .GetProperty("file_path")
                .TryGetProperty("required", out _)
        );
    }

    [Fact]
    public void Normalize_KeepsExistingRequired()
    {
        const string schema =
            "{\"type\":\"object\",\"properties\":{\"file_path\":{\"type\":\"string\"}},\"required\":[\"file_path\"]}";

        string normalized = McpSchemaNormalizer.Normalize(schema);

        using var doc = JsonDocument.Parse(normalized);
        var required = doc.RootElement.GetProperty("required");
        Assert.Equal(
            new[] { "file_path" },
            required.EnumerateArray().Select(e => e.GetString()).ToArray()
        );
    }

    [Fact]
    public void Normalize_WalksNestedSchemas()
    {
        const string schema =
            "{\"type\":\"object\",\"properties\":{"
            + "\"tags\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},"
            + "\"choice\":{\"anyOf\":[{\"type\":\"string\"},{\"type\":\"object\",\"properties\":{\"deep\":{\"type\":\"boolean\"}}}]},"
            + "\"extra\":{\"additionalProperties\":{\"type\":\"integer\"}},"
            + "\"pair\":{\"prefixItems\":[{\"type\":\"number\"},{\"type\":\"object\"}]}}}";

        string normalized = McpSchemaNormalizer.Normalize(schema);

        var missing = new List<string>();
        WalkSchemaNode(JsonDocument.Parse(normalized).RootElement, "$", missing);
        Assert.Empty(missing);
    }

    [Fact]
    public void Normalize_IsIdempotent()
    {
        const string schema =
            "{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"b\":{\"anyOf\":[{\"type\":\"integer\"}]}}}";

        string once = McpSchemaNormalizer.Normalize(schema);
        string twice = McpSchemaNormalizer.Normalize(once);

        Assert.Equal(once, twice);
    }

    [Theory]
    [InlineData("{not json", "{not json")]
    [InlineData("[1,2]", "[1,2]")]
    [InlineData("42", "42")]
    public void Normalize_BadJson_ReturnsOriginal(string input, string expected)
    {
        Assert.Equal(expected, McpSchemaNormalizer.Normalize(input));
    }

    [Fact]
    public async Task DiscoverSummary_ShowsRequiredAndProps()
    {
        var discover = DiscoverWith(
            new[]
            {
                new McpToolViewDto("mcp_fs_read_file", "read_file", "Read a file", ReadFileSchema),
            }
        );

        var result = await DiscoverServerAsync(discover, "fs");

        Assert.True(result.Success);
        Assert.Contains("required:[file_path]", result.Output);
        Assert.Contains("file_path:string", result.Output);
        Assert.Contains("encoding?:string", result.Output);
    }

    [Fact]
    public async Task DiscoverSummary_BadSchema_ReturnsEmptyParams()
    {
        var discover = DiscoverWith(
            new[] { new McpToolViewDto("mcp_fs_broken", "broken", "Broken", "{not json"), }
        );

        var result = await DiscoverServerAsync(discover, "fs");

        Assert.True(result.Success);
        Assert.Contains("params: {}", result.Output);
    }

    [Fact]
    public async Task DiscoverSummary_TruncatesLongPropList()
    {
        string props = string.Join(
            ",",
            Enumerable
                .Range(0, 12)
                .Select(i => "\"p" + i.ToString("D2") + "\":{\"type\":\"string\"}")
        );
        var discover = DiscoverWith(
            new[]
            {
                new McpToolViewDto(
                    "mcp_fs_many",
                    "many",
                    "Many",
                    "{\"type\":\"object\",\"properties\":{" + props + "}}"
                ),
            }
        );

        var result = await DiscoverServerAsync(discover, "fs");

        Assert.True(result.Success);
        Assert.Contains("...2 more", result.Output);
    }

    [Fact]
    public async Task DiscoverSummary_TruncatesLongToolLine()
    {
        var discover = DiscoverWith(
            new[] { new McpToolViewDto("mcp_fs_big", "big", new string('x', 500), ReadFileSchema), }
        );

        var result = await DiscoverServerAsync(discover, "fs");

        Assert.True(result.Success);
        string? line = result.Output.Split('\n').FirstOrDefault(l => l.Contains("mcp_fs_big"));
        Assert.NotNull(line);
        Assert.True(line!.TrimEnd('\r').Length <= 300);
    }

    [Fact]
    public async Task DiscoverSummary_CapsTotalLength()
    {
        var tools = Enumerable
            .Range(0, 150)
            .Select(i => new McpToolViewDto(
                "mcp_fs_tool_" + i.ToString("D3"),
                "tool",
                "desc " + new string('y', 120),
                ReadFileSchema
            ))
            .ToList();
        var discover = DiscoverWith(tools);

        var result = await DiscoverServerAsync(discover, "fs");

        Assert.True(result.Success);
        Assert.True(result.Output.Length <= 8000);
        Assert.Contains("分查", result.Output);
    }

    [Fact]
    public async Task DiscoverSummary_CallbackReportsDiscoveredNames()
    {
        var seen = new List<string>();
        var discover = DiscoverWith(
            new[]
            {
                new McpToolViewDto("mcp_fs_a", "a", "A", ReadFileSchema),
                new McpToolViewDto("mcp_fs_b", "b", "B", ReadFileSchema),
            },
            names => seen.AddRange(names)
        );

        var result = await DiscoverServerAsync(discover, "fs");

        Assert.True(result.Success);
        Assert.Equal(new[] { "mcp_fs_a", "mcp_fs_b" }, seen.OrderBy(n => n).ToArray());
    }

    [Fact]
    public void Activation_RevealsHiddenToolNextRound()
    {
        var registry = new ToolRegistry(registerBuiltIns: false);
        registry.Register(new HiddenStub("mcp_fs_read_file"));

        var coding = ToolPreset.ResolveActiveSet(registry.ToolNames, null);
        Assert.DoesNotContain(
            registry.GetActiveDefinitions(coding),
            d => d.Name == "mcp_fs_read_file"
        );

        registry.ActivateDiscovered(new[] { "mcp_fs_read_file" });

        var nextRound = ToolPreset.ResolveActiveSet(
            registry.ToolNames,
            null,
            new HashSet<string>(registry.DiscoverActivatedNames, StringComparer.OrdinalIgnoreCase)
        );
        var def = Assert.Single(
            registry.GetActiveDefinitions(nextRound),
            d => d.Name == "mcp_fs_read_file"
        );
        Assert.Contains("file_path", def.ParametersJson);
    }

    [Fact]
    public void Activation_LostOnUnregister()
    {
        var registry = new ToolRegistry(registerBuiltIns: false);
        registry.Register(new HiddenStub("mcp_fs_read_file"));
        registry.ActivateDiscovered(new[] { "mcp_fs_read_file" });
        Assert.Contains(registry.GetActiveDefinitions(null), d => d.Name == "mcp_fs_read_file");

        registry.Unregister("mcp_fs_read_file");

        Assert.DoesNotContain(
            registry.GetActiveDefinitions(null),
            d => d.Name == "mcp_fs_read_file"
        );
    }

    [Fact]
    public void Activation_DeactivateRestoresHidden()
    {
        var registry = new ToolRegistry(registerBuiltIns: false);
        registry.Register(new HiddenStub("mcp_fs_read_file"));
        registry.ActivateDiscovered(new[] { "MCP_FS_READ_FILE" });
        Assert.Contains(registry.GetActiveDefinitions(null), d => d.Name == "mcp_fs_read_file");

        registry.DeactivateDiscovered("mcp_fs_read_file");

        Assert.DoesNotContain(
            registry.GetActiveDefinitions(null),
            d => d.Name == "mcp_fs_read_file"
        );
    }

    [Fact]
    public void Preset_MergesDiscoveredIntoActiveSet()
    {
        var registered = new[] { "read_file", "mcp_fs_read_file" };

        var plain = ToolPreset.ResolveActiveSet(registered, null);
        Assert.DoesNotContain(plain, n => n == "mcp_fs_read_file");

        var merged = ToolPreset.ResolveActiveSet(
            registered,
            null,
            new HashSet<string>(
                new[] { "mcp_fs_read_file", "mcp_fs_gone" },
                StringComparer.OrdinalIgnoreCase
            )
        );
        Assert.Contains("mcp_fs_read_file", merged);
        Assert.DoesNotContain("mcp_fs_gone", merged);
    }

    [Fact]
    public async Task Manager_DiscoverActivatesNextRound()
    {
        var store = TempStore("fs");
        var registry = new ToolRegistry(registerBuiltIns: false);
        await using var manager = new McpClientManager(store, registry, _ => TwoToolTransport());
        Assert.True((await manager.ConnectAsync("fs")).Ok);

        var before = ToolPreset.ResolveActiveSet(registry.ToolNames, null);
        Assert.DoesNotContain(
            registry.GetActiveDefinitions(before),
            d => d.Name == "mcp_fs_read_file"
        );

        var discovered = await registry.DispatchAsync(
            new ToolCallDto("c1", "mcp_discover", "{\"serverId\":\"fs\"}"),
            Ctx()
        );
        Assert.True(discovered.Success, discovered.Error);
        Assert.Contains("required:[file_path]", discovered.Output);

        var nextRound = ToolPreset.ResolveActiveSet(
            registry.ToolNames,
            null,
            new HashSet<string>(registry.DiscoverActivatedNames, StringComparer.OrdinalIgnoreCase)
        );
        var readFile = Assert.Single(
            registry.GetActiveDefinitions(nextRound),
            d => d.Name == "mcp_fs_read_file"
        );
        Assert.Contains("file_path", readFile.ParametersJson);
        var listDir = Assert.Single(
            registry.GetActiveDefinitions(nextRound),
            d => d.Name == "mcp_fs_list_dir"
        );
        Assert.Contains("required", listDir.ParametersJson);
    }

    [Fact]
    public async Task Manager_DisconnectDeactivates()
    {
        var store = TempStore("fs");
        var registry = new ToolRegistry(registerBuiltIns: false);
        await using var manager = new McpClientManager(store, registry, _ => TwoToolTransport());
        Assert.True((await manager.ConnectAsync("fs")).Ok);

        var discovered = await registry.DispatchAsync(
            new ToolCallDto("c1", "mcp_discover", "{\"serverId\":\"fs\"}"),
            Ctx()
        );
        Assert.True(discovered.Success, discovered.Error);
        Assert.Contains(registry.GetActiveDefinitions(null), d => d.Name == "mcp_fs_read_file");

        Assert.True((await manager.DisconnectAsync("fs")).Ok);
        Assert.DoesNotContain(
            registry.GetActiveDefinitions(null),
            d => d.Name == "mcp_fs_read_file"
        );
    }

    [Fact]
    public void OnDemandSection_GroupsAndCaps()
    {
        var servers = new[]
        {
            ServerItem("fs", "connected"),
            ServerItem("web", "connected"),
            ServerItem("off", "disconnected"),
        };
        IReadOnlyList<McpToolViewDto> ListTools(string id) =>
            id == "fs"
                ? Enumerable
                    .Range(0, 12)
                    .Select(i => new McpToolViewDto(
                        "mcp_fs_tool_" + i.ToString("D2"),
                        "tool_" + i,
                        "[MCP:FS] File tool number " + i
                    ))
                    .ToList()
                : new[]
                {
                    new McpToolViewDto(
                        "mcp_web_fetch",
                        "fetch",
                        "Fetch a url",
                        "{\"type\":\"object\",\"properties\":{\"url\":{\"type\":\"string\"}}}"
                    ),
                };

        string section = SystemPromptBuilder.BuildMcpOnDemandSection(servers, ListTools);

        Assert.Contains("# On-demand tools", section);
        Assert.Contains("mcp_discover", section);
        var rows = section.Split('\n').Where(l => l.StartsWith("- mcp_")).ToList();
        Assert.Equal(11, rows.Count);
        Assert.DoesNotContain(rows, r => r.Contains("mcp_fs_tool_10"));
        Assert.DoesNotContain(rows, r => r.Contains("off"));
        Assert.Contains(rows, r => r.Contains("File tool number 0 (server fs)"));
    }

    [Fact]
    public void OnDemandSection_TruncatesLongBrief()
    {
        var servers = new[] { ServerItem("fs", "connected") };
        string section = SystemPromptBuilder.BuildMcpOnDemandSection(
            servers,
            _ =>
                new[]
                {
                    new McpToolViewDto("mcp_fs_big", "big", new string('d', 100), string.Empty)
                }
        );

        string? row = section.Split('\n').FirstOrDefault(l => l.StartsWith("- mcp_fs_big"));
        Assert.NotNull(row);
        Assert.Contains("…", row);
    }

    [Fact]
    public void OnDemandSection_OmitsOverflowNote()
    {
        var servers = Enumerable.Range(0, 5).Select(i => ServerItem("s" + i, "connected")).ToList();
        IReadOnlyList<McpToolViewDto> ListTools(string id) =>
            Enumerable
                .Range(0, 10)
                .Select(n => new McpToolViewDto(
                    "mcp_" + id + "_t" + n.ToString("D2"),
                    "t",
                    "d",
                    string.Empty
                ))
                .ToList();

        string section = SystemPromptBuilder.BuildMcpOnDemandSection(servers, ListTools);

        var rows = section.Split('\n').Where(l => l.StartsWith("- mcp_")).ToList();
        Assert.Equal(30, rows.Count);
        Assert.Contains("more; call mcp_discover", section);
    }

    [Fact]
    public void OnDemandSection_EmptyWhenNoConnected()
    {
        Assert.Equal(
            string.Empty,
            SystemPromptBuilder.BuildMcpOnDemandSection(
                Array.Empty<McpServerListItemDto>(),
                _ => Array.Empty<McpToolViewDto>()
            )
        );
        Assert.Equal(
            string.Empty,
            SystemPromptBuilder.BuildMcpOnDemandSection(null, _ => Array.Empty<McpToolViewDto>())
        );
        Assert.Equal(
            string.Empty,
            SystemPromptBuilder.BuildMcpOnDemandSection(
                new[] { ServerItem("fs", "disconnected") },
                _ => Array.Empty<McpToolViewDto>()
            )
        );
        Assert.Equal(
            string.Empty,
            SystemPromptBuilder.BuildMcpOnDemandSection(
                new[] { ServerItem("fs", "connected") },
                null
            )
        );

        var section = SystemPromptBuilder.BuildAvailableToolsSection(
            new HashSet<string>(ToolPreset.Coding, StringComparer.OrdinalIgnoreCase)
        );
        Assert.DoesNotContain("# On-demand tools", section);
    }

    [Fact]
    public void AvailableToolsSection_AppendsOnDemandAtEnd()
    {
        var servers = new[] { ServerItem("fs", "connected") };
        IReadOnlyList<McpToolViewDto> ListTools(string id) =>
            new[]
            {
                new McpToolViewDto("mcp_fs_read_file", "read_file", "Read a file", string.Empty)
            };

        string section = SystemPromptBuilder.BuildAvailableToolsSection(
            new HashSet<string>(ToolPreset.Coding, StringComparer.OrdinalIgnoreCase),
            servers,
            ListTools
        );

        Assert.Contains("## Available Tools", section);
        Assert.Contains("# On-demand tools", section);
        Assert.True(
            section.IndexOf("# On-demand tools", StringComparison.Ordinal)
                > section.IndexOf("## Available Tools", StringComparison.Ordinal)
        );
        Assert.Contains("- mcp_fs_read_file: Read a file (server fs)", section);
    }

    private static McpServerListItemDto ServerItem(string id, string status) =>
        new(id, "Name-" + id, true, McpTransports.Stdio, status, 2, null);

    private static McpServerConfig Config(string id) =>
        new(
            id,
            id,
            true,
            McpTransports.Stdio,
            "cmd",
            Array.Empty<string>(),
            null,
            Array.Empty<McpCredential>(),
            Array.Empty<McpCredential>(),
            30,
            false,
            DateTimeOffset.UtcNow
        );

    private static FakeMcpTransport TwoToolTransport() =>
        new(
            (method, _) =>
                method == McpProtocolClient.Methods.ToolsList
                    ? JsonDocument
                        .Parse(
                            "{\"tools\":["
                                + "{\"name\":\"read_file\",\"description\":\"Read a file\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"file_path\":{\"type\":\"string\"},\"encoding\":{\"type\":\"string\"}},\"required\":[\"file_path\"]}},"
                                + "{\"name\":\"list_dir\",\"description\":\"List a directory\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"dir\":{\"type\":\"string\"}}}}"
                                + "]}"
                        )
                        .RootElement
                    : JsonDocument.Parse("{\"protocolVersion\":\"2024-11-05\"}").RootElement
        );

    private static IMcpServerConfigStore TempStore(string id)
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "mcp-ondemand-" + Guid.NewGuid().ToString("N") + ".json"
        );
        var store = new McpServerConfigStore(path);
        store.Upsert(Config(id), null);
        return store;
    }

    private sealed class HiddenStub : IToolHandler
    {
        public HiddenStub(string name) => Name = name;

        public string Name { get; }

        public string Description => "stub tool";

        public ToolDefinition GetDefinition() =>
            new(
                Name,
                Description,
                "{\"type\":\"object\",\"properties\":{\"file_path\":{\"type\":\"string\"}}}"
            )
            {
                Exposure = ToolExposure.Hidden,
            };

        public Task<ToolResult> ExecuteAsync(
            ToolCallDto call,
            ToolContext context,
            CancellationToken ct = default
        ) => Task.FromResult(ToolResult.Ok("ok"));
    }

    private static void WalkSchemaNode(JsonElement node, string path, List<string> missing)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (!node.TryGetProperty("required", out _))
        {
            missing.Add(path);
        }

        if (
            node.TryGetProperty("properties", out var props)
            && props.ValueKind == JsonValueKind.Object
        )
        {
            foreach (var prop in props.EnumerateObject())
            {
                WalkSchemaNode(prop.Value, path + "." + prop.Name, missing);
            }
        }

        WalkSchemaChild(node, "items", path, missing);
        WalkSchemaChild(node, "additionalProperties", path, missing);
        foreach (string key in new[] { "anyOf", "oneOf", "allOf", "prefixItems" })
        {
            if (node.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var item in list.EnumerateArray())
                {
                    WalkSchemaNode(item, path + "." + key + "[" + index + "]", missing);
                    index++;
                }
            }
        }
    }

    private static void WalkSchemaChild(
        JsonElement node,
        string key,
        string path,
        List<string> missing
    )
    {
        if (!node.TryGetProperty(key, out var child))
        {
            return;
        }

        if (child.ValueKind == JsonValueKind.Object)
        {
            WalkSchemaNode(child, path + "." + key, missing);
        }
        else if (child.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (var item in child.EnumerateArray())
            {
                WalkSchemaNode(item, path + "." + key + "[" + index + "]", missing);
                index++;
            }
        }
    }
}
