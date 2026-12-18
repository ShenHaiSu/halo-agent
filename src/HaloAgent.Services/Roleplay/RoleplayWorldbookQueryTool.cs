using System.Text.Json;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Tools;

namespace HaloAgent.Services.Roleplay;

/// <summary>只读当前会话的世界书条目；会话身份由服务端注入，模型无法跨会话读取。</summary>
public sealed class RoleplayWorldbookQueryTool : IRoleplayDomainToolHandler
{
    public const string ToolName = "roleplay_worldbook_query";

    private const string Schema =
        "{\"type\":\"object\",\"properties\":{"
        + "\"query\":{\"type\":\"string\",\"description\":\"按 key/content 模糊匹配，空=全量\",\"maxLength\":128},"
        + "\"include_disabled\":{\"type\":\"boolean\",\"description\":\"是否包含禁用条目\"},"
        + "\"limit\":{\"type\":\"integer\",\"description\":\"返回条数上限\",\"minimum\":1,\"maximum\":100},"
        + "\"cursor\":{\"type\":\"string\",\"description\":\"游标条目 id，返回其后的条目\"}"
        + "},\"required\":[],\"additionalProperties\":false,\"strict\":true}";

    public string Name => ToolName;

    public string Description => "查询当前会话世界书条目（只读）";

    public ToolDefinition GetDefinition() =>
        new(Name, Description, Schema)
        {
            Strict = true,
            Category = "domain",
            PromptBrief = "查询当前会话的世界书条目，支持关键字、分页与禁用项。",
            PromptRules = new[]
            {
                "只读当前会话；不可传 session_id / scope / sql 等字段。",
                "query 为空表示全量；limit 不超过 100。",
            },
        };

    public Task<ToolResult> ExecuteAsync(
        ToolCallDto call,
        ToolContext context,
        CancellationToken ct = default
    ) =>
        Task.FromResult(
            ToolResult.FailCode(HaloErrorCodes.RoleplayToolNotAllowed, "领域工具必须经独立 registry 执行")
        );

    public async Task<ToolResult> ExecuteDomainAsync(
        ToolCallDto call,
        RoleplayToolIdentity identity,
        IRoleplayTurnStaging staging,
        CancellationToken ct = default
    )
    {
        if (
            !RoleplayToolArgumentGuard.TryParse(
                call.ArgumentsJson,
                new[] { "query", "include_disabled", "limit", "cursor" },
                out Dictionary<string, JsonElement> props,
                out ToolResult? failure
            )
        )
        {
            return failure!;
        }

        if (
            !RoleplayToolArgumentGuard.TryString(
                props,
                "query",
                false,
                0,
                128,
                out string? query,
                out failure
            )
            || !RoleplayToolArgumentGuard.TryBool(
                props,
                "include_disabled",
                out bool includeDisabled,
                out failure
            )
            || !RoleplayToolArgumentGuard.TryInt(props, "limit", 1, 100, out int limit, out failure)
            || !RoleplayToolArgumentGuard.TryString(
                props,
                "cursor",
                false,
                0,
                256,
                out string? cursor,
                out failure
            )
        )
        {
            return failure!;
        }

        try
        {
            WorldbookQueryProjection projection = await staging
                .QueryWorldbookAsync(
                    new WorldbookQuery
                    {
                        Query = query,
                        IncludeDisabled = includeDisabled,
                        Limit = limit == 0 ? 100 : limit,
                        Cursor = cursor,
                    },
                    ct
                )
                .ConfigureAwait(false);
            string json = RoleplayToolArgumentGuard.ToJson(projection);
            ToolResult ok = ToolResult.Ok(json);
            ok.SuccessPayloadJson = json;
            return ok;
        }
        catch (RoleplayDomainException ex)
        {
            return ToolResult.FailCode(ex.Code, ex.Message, ex.PayloadJson);
        }
    }
}
