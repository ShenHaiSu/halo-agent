#nullable enable
using Host.Desktop.Tools.Validation;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>write_file 票据确认校验形状：短调用放行 / 缺参仍拒 / 空串清空语义 / 拼写护栏。</summary>
public sealed class WriteFileConfirmTokenValidationTests
{
    [Fact(DisplayName = "短调用无 content 通过中央校验")]
    public void ShortCall_WithoutContent_Passes()
    {
        var r = ToolCallValidator.Validate(
            "write_file",
            "{\"file_path\":\"a.txt\",\"allow_overwrite\":true,\"confirm_token\":\"wpend_0123456789abcdef\"}"
        );
        Assert.True(r.Success, r.Message);
        Assert.Contains("confirm_token", r.NormalizedJson);
    }

    [Fact(DisplayName = "缺 content 无 token 仍 MISSING_REQUIRED_PARAM")]
    public void MissingContent_WithoutToken_Rejected()
    {
        var r = ToolCallValidator.Validate("write_file", "{\"file_path\":\"a.txt\"}");
        Assert.False(r.Success);
        Assert.Equal("MISSING_REQUIRED_PARAM", r.Code);
        Assert.Contains("content", r.Message);
    }

    [Fact(DisplayName = "content 空串 + flag 通过校验（清空语义保留）")]
    public void EmptyContent_WithFlag_Passes()
    {
        var r = ToolCallValidator.Validate(
            "write_file",
            "{\"file_path\":\"a.txt\",\"content\":\"\",\"allow_overwrite\":true}"
        );
        Assert.True(r.Success, r.Message);
    }

    [Fact(DisplayName = "拼写接近 confirm_token 被猜测拒绝")]
    public void TypoToken_Guessed_NotStripped()
    {
        var r = ToolCallValidator.Validate(
            "write_file",
            "{\"file_path\":\"a.txt\",\"content\":\"x\",\"allow_overwrite\":true,\"comfirm_token\":\"wpend_0123456789abcdef\"}"
        );
        Assert.False(r.Success);
        Assert.Equal("UNKNOWN_ARGUMENT", r.Code);
        Assert.Contains("confirm_token", r.Message);
    }
}
