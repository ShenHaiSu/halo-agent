using HaloAgent.Bridge.Contracts;
using HaloAgent.Tools;

namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 领域工具集的唯一装配入口：编译期固定四个 handler，名字集合不精确匹配即返回 Empty
/// （fail-closed）。Empty 声明零工具、分发一律拒绝，绝不回退到 workspace 全量工具。
/// </summary>
public static class RoleplayDomainToolSet
{
    public static IReadOnlyList<string> CanonicalNames { get; } =
        Array.AsReadOnly(
            new[]
            {
                RoleplayWorldbookQueryTool.ToolName,
                RoleplayWorldbookUpsertTool.ToolName,
                RoleplayEventQueryTool.ToolName,
                RoleplayEventAppendTool.ToolName,
            }
        );

    public static IRoleplayDomainToolRegistry Empty { get; } = new EmptyRegistry();

    public static bool IsDomainTool(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && CanonicalNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>构造默认四工具集；调用方无需自行 new handler。</summary>
    public static IRoleplayDomainToolRegistry CreateDefault() =>
        Create(
            new IRoleplayDomainToolHandler[]
            {
                new RoleplayWorldbookQueryTool(),
                new RoleplayWorldbookUpsertTool(),
                new RoleplayEventQueryTool(),
                new RoleplayEventAppendTool(),
            }
        );

    /// <summary>
    /// 校验 handler 名字集合恰好等于四个规范名（大小写不敏感、无重复、无缺失），
    /// 任一不满足或构造异常 → Empty。
    /// </summary>
    public static IRoleplayDomainToolRegistry Create(
        IEnumerable<IRoleplayDomainToolHandler> handlers
    )
    {
        try
        {
            if (handlers == null)
            {
                return Empty;
            }
            List<IRoleplayDomainToolHandler> list = handlers.Where(h => h != null).ToList();
            if (list.Count != CanonicalNames.Count)
            {
                return Empty;
            }
            var names = list.Select(h => h.Name).ToList();
            if (names.Any(string.IsNullOrWhiteSpace))
            {
                return Empty;
            }
            var nameSet = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            if (nameSet.Count != CanonicalNames.Count || !nameSet.SetEquals(CanonicalNames))
            {
                return Empty;
            }

            var definitions = new List<ToolDefinition>(list.Count);
            foreach (IRoleplayDomainToolHandler handler in list)
            {
                ToolDefinition definition = handler.GetDefinition();
                if (
                    definition == null
                    || !string.Equals(
                        definition.Name,
                        handler.Name,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    return Empty;
                }
                definitions.Add(definition);
            }
            return new FixedRegistry(definitions, list);
        }
        catch
        {
            return Empty;
        }
    }

    private sealed class FixedRegistry : IRoleplayDomainToolRegistry
    {
        private readonly IReadOnlyList<ToolDefinition> _definitions;
        private readonly Dictionary<string, IRoleplayDomainToolHandler> _handlers;

        internal FixedRegistry(
            List<ToolDefinition> definitions,
            List<IRoleplayDomainToolHandler> handlers
        )
        {
            _definitions = definitions.AsReadOnly();
            _handlers = new Dictionary<string, IRoleplayDomainToolHandler>(
                StringComparer.OrdinalIgnoreCase
            );
            foreach (IRoleplayDomainToolHandler handler in handlers)
            {
                _handlers[handler.Name] = handler;
            }
        }

        public IReadOnlyList<ToolDefinition> GetDefinitions() => _definitions;

        public async Task<ToolResult> DispatchAsync(
            ToolCallDto call,
            RoleplayToolIdentity identity,
            IRoleplayTurnStaging staging,
            CancellationToken ct = default
        )
        {
            if (
                call == null
                || string.IsNullOrWhiteSpace(call.Name)
                || !_handlers.TryGetValue(call.Name, out IRoleplayDomainToolHandler? handler)
            )
            {
                return ToolResult.FailCode(
                    HaloErrorCodes.RoleplayToolNotAllowed,
                    "未知领域工具：" + (call?.Name ?? string.Empty)
                );
            }
            try
            {
                return await handler
                    .ExecuteDomainAsync(call, identity, staging, ct)
                    .ConfigureAwait(false);
            }
            catch (RoleplayDomainException ex)
            {
                return ToolResult.FailCode(ex.Code, ex.Message, ex.PayloadJson);
            }
            catch (Exception ex)
            {
                return ToolResult.FailCode(HaloErrorCodes.Internal, "领域工具执行失败：" + ex.Message);
            }
        }
    }

    private sealed class EmptyRegistry : IRoleplayDomainToolRegistry
    {
        public IReadOnlyList<ToolDefinition> GetDefinitions() => Array.Empty<ToolDefinition>();

        public Task<ToolResult> DispatchAsync(
            ToolCallDto call,
            RoleplayToolIdentity identity,
            IRoleplayTurnStaging staging,
            CancellationToken ct = default
        ) =>
            Task.FromResult(ToolResult.FailCode(HaloErrorCodes.RoleplayToolNotAllowed, "领域工具集不可用"));
    }
}
