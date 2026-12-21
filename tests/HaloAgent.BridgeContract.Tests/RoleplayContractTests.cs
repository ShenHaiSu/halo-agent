using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Storage;
using Xunit;

namespace HaloAgent.BridgeContract.Tests;

/// <summary>
/// 空间会话桥契约：协议版本、前后端错误码一一对应、全部方法 Task&lt;T&gt; 签名与 DTO camelCase 冻结。
/// </summary>
public sealed class RoleplayContractTests
{
    private static readonly string[] FrozenRoleplayCodes =
    {
        "ROLEPLAY_BRANCH_NO_SNAPSHOT",
        "ROLEPLAY_BRANCH_UNCONFIGURED",
        "ROLEPLAY_CARD_LOCKED",
        "ROLEPLAY_CONFIG_REQUIRED",
        "ROLEPLAY_CROSS_SESSION_WRITE",
        "ROLEPLAY_FIELD_NOT_WRITABLE",
        "ROLEPLAY_QUOTA_EXCEEDED",
        "ROLEPLAY_STAGING_UNAVAILABLE",
        "ROLEPLAY_TOOL_NOT_ALLOWED",
        "ROLEPLAY_TOOL_PARAM_DENIED",
        "ROLEPLAY_WRITE_CONFLICT",
    };

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 12 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "HaloAgent.sln")))
                return dir;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }

        throw new DirectoryNotFoundException("找不到 HaloAgent.sln（无法定位仓库根）。");
    }

    private static string[] BackendRoleplayCodes() =>
        typeof(HaloErrorCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(string))
            .Select(f => (string?)f.GetRawConstantValue())
            .Where(v => v != null && v.StartsWith("ROLEPLAY_", StringComparison.Ordinal))
            .Select(v => v!)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();

    [Fact]
    public void ProtocolVersionIsThree()
    {
        Assert.Equal(3, BridgeVersion.ProtocolVersion);
        Assert.Equal("1.0.0", BridgeVersion.Version);
    }

    [Fact]
    public void BackendRoleplayErrorCodesMatchFrozenList()
    {
        Assert.Equal(FrozenRoleplayCodes, BackendRoleplayCodes());
    }

    [Fact]
    public void FrontendRoleplayErrorCodesMatchBackend()
    {
        string path = Path.Combine(
            FindRepoRoot(),
            "src",
            "Web.Client",
            "src",
            "shared",
            "bridge",
            "protocol",
            "errors.ts"
        );
        string text = File.ReadAllText(path);
        Match union = Regex.Match(
            text,
            @"export type BridgeErrorCode\s*=(?<body>.*?);",
            RegexOptions.Singleline
        );
        Assert.True(union.Success, "前端未找到 BridgeErrorCode union");

        string[] frontend = Regex
            .Matches(union.Groups["body"].Value, @"'([A-Z0-9_]+)'")
            .Select(m => m.Groups[1].Value)
            .Where(v => v.StartsWith("ROLEPLAY_", StringComparison.Ordinal))
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(11, frontend.Length);
        Assert.Equal(BackendRoleplayCodes(), frontend);
    }

    [Fact]
    public void QuotaExceededIsRegisteredWithoutThrowPoint()
    {
        Assert.Equal("ROLEPLAY_QUOTA_EXCEEDED", HaloErrorCodes.RoleplayQuotaExceeded);

        string repoRoot = FindRepoRoot();
        string declaration = Path.Combine(
            repoRoot,
            "src",
            "HaloAgent.Bridge.Contracts",
            "HaloErrorCodes.cs"
        );
        string[] usages = Directory
            .EnumerateFiles(Path.Combine(repoRoot, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !string.Equals(p, declaration, StringComparison.OrdinalIgnoreCase))
            .Where(p =>
                File.ReadAllText(p).Contains("RoleplayQuotaExceeded", StringComparison.Ordinal)
            )
            .ToArray();

        Assert.Empty(usages);
    }

    [Fact]
    public void SpaceSessionBridgeDeclaresAllAsyncMethods()
    {
        string[] expected =
        {
            "BranchSpaceSession",
            "CreateSpaceSession",
            "GetSpaceConfig",
            "ImportRoleplayCard",
            "ListSpaceSessions",
            "PreviewSpacePrompt",
            "SaveSpaceConfig",
        };
        MethodInfo[] methods = typeof(ISpaceSessionBridge).GetMethods();
        Assert.Equal(
            expected,
            methods.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray()
        );

        foreach (MethodInfo method in methods)
        {
            Assert.True(
                method.ReturnType.IsGenericType
                    && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>),
                $"{method.Name} 必须返回 Task<T>（禁同步阻塞）"
            );
            Type payload = method.ReturnType.GetGenericArguments()[0];
            Assert.True(
                payload.IsGenericType
                    && payload.GetGenericTypeDefinition() == typeof(BridgeResponse<>),
                $"{method.Name} 必须以 BridgeResponse<T> 封装"
            );
        }
    }

    [Fact]
    public void SpaceSessionDtosSerializeInCamelCase()
    {
        string json = JsonSerializer.Serialize(
            new SpaceConfigDto
            {
                SessionId = "rp_session",
                SetupComplete = true,
                CardLocked = false,
                ActiveCardId = "card_1",
                WorldbookOrder = new[] { "entry_1" },
                UpdatedAtUtc = "2026-12-18T00:00:00.0000000Z",
            },
            HaloJsonOptions.CompactCamelCase
        );

        Assert.Contains("\"sessionId\":\"rp_session\"", json);
        Assert.Contains("\"setupComplete\":true", json);
        Assert.Contains("\"cardLocked\":false", json);
        Assert.Contains("\"activeCardId\":\"card_1\"", json);
        Assert.Contains("\"worldbookOrder\":[\"entry_1\"]", json);
        Assert.Contains("\"updatedAtUtc\":\"2026-12-18T00:00:00.0000000Z\"", json);
        Assert.DoesNotContain("SessionId", json);
        Assert.DoesNotContain("SetupComplete", json);
    }
}
