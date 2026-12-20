#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HaloAgent.Services.Roleplay;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 角色卡解析：v1 扁平卡与 v2/v3 data 包裹卡都应识别；人格字段摘要取自真实字段源，
/// 卡标识不透传；data 非对象时回退 root；PNG tEXt(chara) 内嵌 Base64(v3 JSON) 可解析。
/// 全部内联构造，不依赖外部样本文件。
/// </summary>
public sealed class RoleCardParserTests
{
    private static string V3Json(string name = "小雨", string description = "温柔的助手") =>
        "{\"spec\":\"chara_card_v3\",\"spec_version\":\"3.0\",\"data\":{"
        + "\"name\":\""
        + name
        + "\",\"description\":\""
        + description
        + "\","
        + "\"personality\":\"认真\",\"scenario\":\"工作台\","
        + "\"activeCardId\":\"card_should_not_leak\"}}";

    [Fact]
    public void ParseJson_v1扁平卡_仍可识别且摘要取自根节点()
    {
        var result = RoleCardParser.ParseJson(
            "{\"name\":\"小雨\",\"description\":\"温柔\",\"personality\":\"认真\"}",
            "card.json"
        );

        Assert.True(result.Ok);
        Assert.Equal("小雨", result.Name);
        Assert.Equal("温柔", result.PersonalityFields!["description"]);
        Assert.Equal("认真", result.PersonalityFields!["personality"]);
    }

    [Fact]
    public void ParseJson_v2v3嵌套data_可识别且摘要取自data()
    {
        var result = RoleCardParser.ParseJson(V3Json(), "card.json");

        Assert.True(result.Ok);
        Assert.Equal("小雨", result.Name);
        Assert.Equal("温柔的助手", result.PersonalityFields!["description"]);
        Assert.Equal("认真", result.PersonalityFields!["personality"]);
        Assert.Equal("工作台", result.PersonalityFields!["scenario"]);
        // spec/spec_version 在根节点，不应进入人格摘要
        Assert.False(result.PersonalityFields!.ContainsKey("spec"));
        Assert.False(result.PersonalityFields!.ContainsKey("spec_version"));
        // 卡标识不透传
        Assert.False(result.PersonalityFields!.ContainsKey("activeCardId"));
    }

    [Fact]
    public void ParseJson_data非对象_回退根节点()
    {
        var result = RoleCardParser.ParseJson(
            "{\"data\":\"not-object\",\"name\":\"小雨\",\"description\":\"温柔\"}",
            "card.json"
        );

        Assert.True(result.Ok);
        Assert.Equal("小雨", result.Name);
        Assert.Equal("温柔", result.PersonalityFields!["description"]);
    }

    [Fact]
    public void ParseJson_缺少可识别字段_返回错误码()
    {
        var result = RoleCardParser.ParseJson("{\"foo\":\"bar\"}", "card.json");

        Assert.False(result.Ok);
        Assert.Equal("ROLECARD_NO_RECOGNIZABLE_FIELD", result.Code);
    }

    [Fact]
    public void ParsePng_tEXt内嵌Base64的v3卡_可识别()
    {
        string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(V3Json("Zelda", "海拉尔的公主")));
        byte[] png = BuildPngWithText("chara", base64);

        var result = RoleCardParser.ParsePng(png, "card.png");

        Assert.True(result.Ok);
        Assert.Equal("Zelda", result.Name);
        Assert.Equal("海拉尔的公主", result.PersonalityFields!["description"]);
    }

    [Fact]
    public void ParsePng_无chara块_返回错误码()
    {
        byte[] png = BuildPngWithText("author", "someone");

        var result = RoleCardParser.ParsePng(png, "card.png");

        Assert.False(result.Ok);
        Assert.Equal("ROLECARD_NO_CHARA_BLOCK", result.Code);
    }

    /// <summary>构造最小合法 PNG：签名 + IHDR(1x1) + 一个 tEXt 块 + IEND（CRC 置 0，解析器不校验 CRC）。</summary>
    private static byte[] BuildPngWithText(string key, string text)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        WriteChunk(ms, "IHDR", new byte[] { 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0 });

        byte[] keyBytes = Encoding.Latin1.GetBytes(key);
        byte[] textBytes = Encoding.UTF8.GetBytes(text);
        var payload = new byte[keyBytes.Length + 1 + textBytes.Length];
        Array.Copy(keyBytes, 0, payload, 0, keyBytes.Length);
        payload[keyBytes.Length] = 0;
        Array.Copy(textBytes, 0, payload, keyBytes.Length + 1, textBytes.Length);
        WriteChunk(ms, "tEXt", payload);

        WriteChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WriteChunk(MemoryStream ms, string type, byte[] payload)
    {
        byte[] len = BitConverter.GetBytes(payload.Length);
        if (BitConverter.IsLittleEndian)
            Array.Reverse(len); // PNG 大端长度
        ms.Write(len);
        ms.Write(Encoding.Latin1.GetBytes(type));
        ms.Write(payload);
        ms.Write(new byte[4]); // CRC 占位
    }
}
