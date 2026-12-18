using System;
using System.Collections.Generic;
using HaloAgent.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace HaloAgent.Services.Spaces;

/// <summary>
/// 编译期封闭的空间定义装配：四种空间类型各一条定义，未知类型回退工作台。
/// </summary>
public static class SpaceRegistry
{
    private static readonly Lazy<ISpaceRegistry> Registry = new(CreateRegistry);

    /// <summary>全局唯一注册表实例，首次访问时完成封闭装配。</summary>
    public static ISpaceRegistry Instance => Registry.Value;

    private static ISpaceRegistry CreateRegistry()
    {
        var definitions = new Dictionary<SpaceKind, ISpaceDefinition>
        {
            [SpaceKind.Workbench] = new AlwaysReadyDefinition(
                SpaceKind.Workbench,
                ViewKey.Workbench
            ),
            [SpaceKind.Roleplay] = new RoleplayDefinition(),
            [SpaceKind.ServerCtrl] = new AlwaysReadyDefinition(
                SpaceKind.ServerCtrl,
                ViewKey.ServerCtrl
            ),
            [SpaceKind.Multimedia] = new AlwaysReadyDefinition(
                SpaceKind.Multimedia,
                ViewKey.Multimedia
            ),
        };

        return new FixedSpaceRegistry(definitions);
    }

    private sealed class FixedSpaceRegistry : ISpaceRegistry
    {
        private readonly IReadOnlyDictionary<SpaceKind, ISpaceDefinition> _definitions;

        public FixedSpaceRegistry(IReadOnlyDictionary<SpaceKind, ISpaceDefinition> definitions)
        {
            _definitions = definitions ?? throw new ArgumentNullException(nameof(definitions));
        }

        public ISpaceDefinition Get(SpaceKind kind) =>
            _definitions.TryGetValue(kind, out ISpaceDefinition? definition)
                ? definition
                : _definitions[SpaceKind.Workbench];
    }

    private sealed class AlwaysReadyDefinition : ISpaceDefinition
    {
        public AlwaysReadyDefinition(SpaceKind kind, ViewKey viewKey)
        {
            Kind = kind;
            Capabilities = new SpaceCapabilities(
                ToolPolicyKind.WorkspaceDefault,
                Array.Empty<string>(),
                Array.Empty<string>(),
                viewKey,
                false,
                Array.Empty<ConfigSectionKey>()
            );
        }

        public SpaceKind Kind { get; }

        public SpaceCapabilities Capabilities { get; }

        public ISpaceStoreFactory? StoreFactory => null;

        public SpacePreflightResult ValidatePreflight(
            SqliteConnection? connection,
            string sessionId
        ) => SpacePreflightResult.Succeeded();
    }

    private sealed class RoleplayDefinition : ISpaceDefinition
    {
        private static readonly ConfigSectionKey[] AllSections =
        {
            ConfigSectionKey.ActiveCard,
            ConfigSectionKey.Worldbook,
            ConfigSectionKey.Events,
        };

        public SpaceKind Kind => SpaceKind.Roleplay;

        public SpaceCapabilities Capabilities { get; } =
            new(
                ToolPolicyKind.None,
                DomainToolPolicy.RoleplayToolNames,
                DomainToolPolicy.RoleplayToolNames,
                ViewKey.Roleplay,
                true,
                Array.AsReadOnly(AllSections)
            );

        public ISpaceStoreFactory? StoreFactory => null;

        public SpacePreflightResult ValidatePreflight(
            SqliteConnection? connection,
            string sessionId
        )
        {
            if (connection is null)
            {
                return FailAll();
            }

            try
            {
                using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT setup_complete, active_card_id FROM session_config"
                    + " WHERE session_id = $sessionId LIMIT 1;";
                command.Parameters.AddWithValue("$sessionId", sessionId ?? string.Empty);

                object? setupComplete = null;
                object? activeCardId = null;
                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        setupComplete = reader.IsDBNull(0) ? null : reader.GetValue(0);
                        activeCardId = reader.IsDBNull(1) ? null : reader.GetValue(1);
                    }
                }

                bool worldbookReady = setupComplete != null && Convert.ToInt32(setupComplete) == 1;
                bool activeCardReady =
                    activeCardId is string card && !string.IsNullOrWhiteSpace(card);

                if (worldbookReady && activeCardReady)
                {
                    return SpacePreflightResult.Succeeded();
                }

                var missing = new List<ConfigSectionKey>(AllSections.Length);
                if (!activeCardReady)
                {
                    missing.Add(ConfigSectionKey.ActiveCard);
                }

                if (!worldbookReady)
                {
                    missing.Add(ConfigSectionKey.Worldbook);
                    missing.Add(ConfigSectionKey.Events);
                }

                return new SpacePreflightResult(false, missing);
            }
            catch
            {
                return FailAll();
            }
        }

        private static SpacePreflightResult FailAll() => SpacePreflightResult.Fail(AllSections);
    }
}
