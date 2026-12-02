using System;
using Host.Desktop.Tools.Validation;
using Xunit;

namespace HaloAgent.Tests;

// 动态工具校验收敛验收：未知字段剥离、安全字段硬失败、$ref 降级、cmd/timeout/file 原样、null 透传。
public sealed class DynamicSchemaConvergenceTests
{
    private const string SimpleSchema =
        "{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"integer\"}},\"required\":[\"a\"]}";

    private static void Register(string name, string schema)
    {
        ToolCallValidator.RegisterDynamicSchema(name, schema);
    }

    [Fact]
    public void UnknownField_Stripped_WithWarning()
    {
        Register("dyn_strip", SimpleSchema);
        try
        {
            var r = ToolCallValidator.Validate(
                "dyn_strip",
                "{\"a\":1,\"_meta\":{},\"examples\":[]}"
            );
            Assert.True(r.Success, r.Message);
            Assert.Contains(r.Warnings, w => w.Contains("STRIPPED_UNKNOWN_PARAM"));
            Assert.Contains("\"a\":1", r.NormalizedJson);
            Assert.DoesNotContain("_meta", r.NormalizedJson);
            Assert.DoesNotContain("examples", r.NormalizedJson);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema("dyn_strip");
        }
    }

    [Fact]
    public void SafetyField_StillHardFail()
    {
        Register("dyn_safety", SimpleSchema);
        try
        {
            var r = ToolCallValidator.Validate("dyn_safety", "{\"a\":1,\"allow_overwrite\":true}");
            Assert.False(r.Success);
            Assert.Equal("UNKNOWN_ARGUMENT", r.Code);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema("dyn_safety");
        }
    }

    [Fact]
    public void ComboSchema_Degraded_NotDropped()
    {
        // inputSchema 含 oneOf：旧行为丢工具（RegisterDynamicSchema 抛），新行为降级保留。
        Register(
            "dyn_combo",
            "{\"type\":\"object\",\"oneOf\":[{\"required\":[\"a\"]},{\"required\":[\"b\"]}],\"properties\":{\"a\":{\"type\":\"string\"},\"b\":{\"type\":\"string\"}},\"required\":[\"a\"]}"
        );
        try
        {
            var ok = ToolCallValidator.Validate("dyn_combo", "{\"a\":\"x\"}");
            Assert.True(ok.Success, ok.Message);

            var missing = ToolCallValidator.Validate("dyn_combo", "{}");
            Assert.False(missing.Success);
            Assert.Equal("MISSING_REQUIRED_PARAM", missing.Code);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema("dyn_combo");
        }
    }

    [Fact]
    public void AdditionalPropertiesFalse_UnknownField_HardFail()
    {
        Register(
            "dyn_strict",
            "{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"a\":{\"type\":\"integer\"}},\"required\":[\"a\"]}"
        );
        try
        {
            var r = ToolCallValidator.Validate("dyn_strict", "{\"a\":1,\"extra\":2}");
            Assert.False(r.Success);
            Assert.Equal("UNKNOWN_ARGUMENT", r.Code);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema("dyn_strict");
        }
    }

    [Fact]
    public void DynamicTool_CommandTimeoutFile_Passthrough()
    {
        Register(
            "dyn_passthru",
            "{\"type\":\"object\",\"properties\":{\"cmd\":{\"type\":\"string\"},\"timeout\":{\"type\":\"integer\"},\"file\":{\"type\":\"string\"},\"path\":{\"type\":\"string\"}}}"
        );
        try
        {
            var r = ToolCallValidator.Validate(
                "dyn_passthru",
                "{\"cmd\":\"x\",\"timeout\":1,\"file\":\"y\",\"path\":\"z\"}"
            );
            Assert.True(r.Success, r.Message);
            Assert.Contains("\"cmd\"", r.NormalizedJson);
            Assert.Contains("\"timeout\":1", r.NormalizedJson);
            Assert.Contains("\"file\"", r.NormalizedJson);
            Assert.Contains("\"path\"", r.NormalizedJson);
            Assert.DoesNotContain("file_path", r.NormalizedJson);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema("dyn_passthru");
        }
    }

    [Fact]
    public void DynamicTool_NullInSpec_Passthrough()
    {
        Register(
            "dyn_null",
            "{\"type\":\"object\",\"properties\":{\"filter\":{\"type\":\"string\"}},\"required\":[\"filter\"]}"
        );
        try
        {
            var r = ToolCallValidator.Validate("dyn_null", "{\"filter\":null}");
            Assert.True(r.Success, r.Message);
            Assert.Contains("\"filter\":null", r.NormalizedJson);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema("dyn_null");
        }
    }

    [Fact]
    public void DynamicTool_NullNotInSpec_Stripped()
    {
        Register("dyn_null2", SimpleSchema);
        try
        {
            var r = ToolCallValidator.Validate("dyn_null2", "{\"a\":1,\"other\":null}");
            Assert.True(r.Success, r.Message);
            Assert.DoesNotContain("other", r.NormalizedJson);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema("dyn_null2");
        }
    }

    [Fact]
    public void Builtin_ExecCommandAlias_Unchanged()
    {
        var r = ToolCallValidator.Validate("exec_command", "{\"cmd\":\"dir\",\"timeout\":\"30s\"}");
        Assert.True(r.Success, r.Message);
        Assert.Contains("\"command\":\"dir\"", r.NormalizedJson);
        Assert.Contains("\"timeout_ms\":30000", r.NormalizedJson);
    }
}
