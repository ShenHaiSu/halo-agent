using System;
using System.Collections.Generic;
using Host.Desktop.Plugins;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>UI 路径校验：槽位白名单、entry 穿越/绝对路径拒绝、目录登记（分册 08 §5）。</summary>
public sealed class PluginUiValidationTests
{
    [Theory]
    [InlineData("ui/panel.js", true)]
    [InlineData("panel.js", true)]
    [InlineData("ui/panel.mjs", true)]
    [InlineData("../secret.js", false)]
    [InlineData("ui/../../secret.js", false)]
    [InlineData("/abs/panel.js", false)]
    [InlineData("C:\\abs\\panel.js", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void IsSafeEntry_RejectsTraversalAndAbsolute(string entry, bool expected)
    {
        Assert.Equal(expected, PluginUiRegistry.IsSafeEntry(entry));
    }

    [Fact]
    public void Sanitize_OnlyKeepsSupportedSlotAndSafeEntry()
    {
        var declarations = new List<PluginUiDeclaration>
        {
            new("plugin-panel", "ui/panel.js"),
            new("other-slot", "ui/other.js"),
            new("plugin-panel", "../evil.js"),
        };

        var safe = PluginUiRegistry.Sanitize(declarations);

        Assert.Single(safe);
        Assert.Equal("ui/panel.js", safe[0].Entry);
    }

    [Fact]
    public void RegisterThenGet_ReturnsOnlySafeDeclarations()
    {
        var registry = new PluginUiRegistry();
        registry.Register(
            "demo",
            new List<PluginUiDeclaration>
            {
                new("plugin-panel", "ui/panel.js"),
                new("plugin-panel", "../evil.js"),
            }
        );

        var list = registry.Get("demo");
        Assert.Single(list);
        Assert.Equal("ui/panel.js", list[0].Entry);

        registry.Unregister("demo");
        Assert.Empty(registry.Get("demo"));
    }

    [Fact]
    public void Register_IsCaseInsensitiveOnSlot()
    {
        var safe = PluginUiRegistry.Sanitize(
            new[] { new PluginUiDeclaration("PLUGIN-PANEL", "ui/panel.js") }
        );
        Assert.Single(safe);
    }
}
