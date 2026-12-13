using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Host.Desktop.Plugins;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 本地安装：清单读取（目录/zip）、路径穿越拒绝、解包剥离顶层目录、预检风险项。
/// 全部使用临时目录，不触碰真实数据根。
/// </summary>
public sealed class PluginPackageTests : IDisposable
{
    private readonly string _root;

    public PluginPackageTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "plugin-package-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    /// <summary>
    /// 用真实序列化器构造清单，避免手写多层转义。
    /// tools 传 null 表示默认回显工具；传字符串则原样作为 tools JSON。
    /// </summary>
    private static string Manifest(
        string id = "demo-toolbox",
        string? toolsJson = null,
        string? permissionsJson = null
    )
    {
        var document = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["name"] = "Demo",
            ["version"] = "0.1.0",
            ["capabilities"] = new Dictionary<string, object?>
            {
                ["tools"] =
                    toolsJson == null
                        ? new object[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["name"] = "echo",
                                ["description"] = "回显",
                                ["parametersJson"] = JsonSerializer.Serialize(
                                    new Dictionary<string, object?>
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new Dictionary<string, object?>
                                        {
                                            ["text"] = new Dictionary<string, object?>
                                            {
                                                ["type"] = "string"
                                            },
                                        },
                                    }
                                ),
                                ["exposure"] = "hidden",
                            },
                        }
                        : JsonSerializer.Deserialize<object[]>(toolsJson),
                ["bridgeMethods"] = Array.Empty<object>(),
                ["ui"] = Array.Empty<object>(),
            },
            ["permissions"] =
                permissionsJson == null
                    ? new[] { "workspace.read" }
                    : JsonSerializer.Deserialize<string[]>(permissionsJson),
        };
        return JsonSerializer.Serialize(document);
    }

    private string WritePluginDirectory(string id = "demo-toolbox", string? json = null)
    {
        string dir = Path.Combine(_root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), json ?? Manifest());
        return dir;
    }

    private string CreateZip(string name, params (string Entry, string Content)[] entries)
    {
        string path = Path.Combine(_root, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, content) in entries)
        {
            var item = archive.CreateEntry(entry);
            using var writer = new StreamWriter(item.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }

        return path;
    }

    [Fact]
    public void TryReadManifest_FromDirectory_Parses()
    {
        string dir = WritePluginDirectory();

        var manifest = PluginPackage.TryReadManifest(dir, out string? error);

        Assert.True(manifest != null, $"清单应可解析，实际错误：{error}");
        Assert.Null(error);
        Assert.Equal("demo-toolbox", manifest!.Id);
    }

    [Fact]
    public void TryReadManifest_FromZipAtRoot_Parses()
    {
        string zip = CreateZip("root.zip", ("plugin.json", Manifest()));

        var manifest = PluginPackage.TryReadManifest(zip, out string? error);

        Assert.NotNull(manifest);
        Assert.Null(error);
    }

    [Fact]
    public void TryReadManifest_FromZipWithSingleTopFolder_Parses()
    {
        string zip = CreateZip(
            "wrapped.zip",
            ("demo-toolbox/plugin.json", Manifest()),
            ("demo-toolbox/tools/echo.py", "print('hi')")
        );

        var manifest = PluginPackage.TryReadManifest(zip, out string? error);

        Assert.NotNull(manifest);
        Assert.Null(error);
    }

    [Fact]
    public void TryReadManifest_MissingManifest_Fails()
    {
        string dir = Path.Combine(_root, "empty");
        Directory.CreateDirectory(dir);

        var manifest = PluginPackage.TryReadManifest(dir, out string? error);

        Assert.Null(manifest);
        Assert.Contains("plugin.json", error);
    }

    [Fact]
    public void ExtractTo_WithTraversalEntry_Rejected()
    {
        string zip = CreateZip("evil.zip", ("plugin.json", Manifest()), ("../escape.txt", "pwned"));

        PluginPackageExtractResult result = PluginPackage.ExtractTo(
            zip,
            Path.Combine(_root, "out-evil")
        );

        Assert.False(result.Ok);
        Assert.Contains("穿越", result.Error);
    }

    [Fact]
    public void ExtractTo_StripsSingleTopFolder()
    {
        string zip = CreateZip(
            "strip.zip",
            ("demo-toolbox/plugin.json", Manifest()),
            ("demo-toolbox/tools/echo.py", "print('hi')")
        );
        string target = Path.Combine(_root, "out-strip");

        PluginPackageExtractResult result = PluginPackage.ExtractTo(zip, target);

        Assert.True(result.Ok);
        Assert.True(File.Exists(Path.Combine(target, "plugin.json")));
        Assert.True(File.Exists(Path.Combine(target, "tools", "echo.py")));
    }

    [Fact]
    public void BuildPlan_WithPermissionAndCommand_ListsWarnings()
    {
        string dir = WritePluginDirectory(
            "demo-toolbox",
            Manifest(
                toolsJson: JsonSerializer.Serialize(
                    new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["name"] = "run",
                            ["description"] = "跑",
                            ["parametersJson"] = "{\"type\":\"object\",\"properties\":{}}",
                            ["command"] = "python tools/run.py",
                        },
                    }
                ),
                permissionsJson: "[\"network.outbound\"]"
            )
        );

        var plan = PluginInstallPlanner.Build(
            PluginPackage.TryReadManifest(dir, out string? error)
                ?? throw new InvalidOperationException(error ?? "清单不合法。")
        );

        Assert.NotNull(plan);
        Assert.Null(error);
        Assert.Contains("network.outbound", plan.Permissions);
        Assert.Contains(plan.Commands, c => c.Contains("python"));
        Assert.True(plan.RequiresConfirmation);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }
}
