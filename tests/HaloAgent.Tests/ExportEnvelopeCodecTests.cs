using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloAgent.Core.Models;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Storage;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 迁移信封编解码单测：往返一致、口令错误、魔数篡改、空口令混淆、版本超前。
/// </summary>
public sealed class ExportEnvelopeCodecTests
{
    private const string SamplePassword = "halo-transfer-passphrase";

    private static string SamplePlainJson() =>
        JsonSerializer.Serialize(
            new ProviderExportDocument
            {
                SchemaVersion = 1,
                ExportedAtUtc = DateTime.UtcNow.ToString("O"),
                SourceMachine = "DEV-MACHINE",
                Providers = new()
                {
                    new ProviderExportItem
                    {
                        Name = "OpenAI 兼容",
                        Enabled = true,
                        BaseUrl = "https://api.openai.com/v1",
                        Models = new()
                        {
                            new ModelConfig { Id = "gpt-4o", DisplayName = "GPT-4o" }
                        }
                    }
                }
            },
            HaloJsonOptions.CompactCamelCase
        );

    [Fact]
    public void EncodeThenDecode_ShouldRoundTripPlainJson()
    {
        string plain = SamplePlainJson();

        string fileContent = ExportEnvelopeCodec.Encode(plain, SamplePassword);
        string decoded = ExportEnvelopeCodec.Decode(fileContent, SamplePassword);

        Assert.Equal(plain, decoded);
        Assert.DoesNotContain(plain, fileContent, StringComparison.Ordinal);
    }

    [Fact]
    public void DecodeWithWrongPassword_ShouldThrowDecryptFailed()
    {
        string fileContent = ExportEnvelopeCodec.Encode(SamplePlainJson(), SamplePassword);

        var ex = Assert.Throws<ExportEnvelopeException>(
            () => ExportEnvelopeCodec.Decode(fileContent, "wrong-passphrase")
        );

        Assert.Equal(ExportEnvelopeCodec.CodeDecryptFailed, ex.Code);
    }

    [Fact]
    public void DecodeWithTamperedMagic_ShouldThrowEnvelopeInvalid()
    {
        string fileContent = ExportEnvelopeCodec.Encode(SamplePlainJson(), SamplePassword);
        string tampered = MutateEnvelopeJson(fileContent, "magic", "NOTEXPORT");

        var ex = Assert.Throws<ExportEnvelopeException>(
            () => ExportEnvelopeCodec.Decode(tampered, SamplePassword)
        );

        Assert.Equal(ExportEnvelopeCodec.CodeEnvelopeInvalid, ex.Code);
    }

    [Fact]
    public void DecodeWithGarbageContent_ShouldThrowEnvelopeInvalid()
    {
        var ex = Assert.Throws<ExportEnvelopeException>(
            () => ExportEnvelopeCodec.Decode("这不是导出文件", SamplePassword)
        );

        Assert.Equal(ExportEnvelopeCodec.CodeEnvelopeInvalid, ex.Code);
    }

    [Fact]
    public void EmptyPassword_ShouldObfuscateAndStillRoundTrip()
    {
        string plain = SamplePlainJson();

        string fileContent = ExportEnvelopeCodec.Encode(plain, string.Empty);
        string decoded = ExportEnvelopeCodec.Decode(fileContent, string.Empty);

        Assert.Equal(plain, decoded);
        Assert.True(ReadEnvelope(fileContent).Obfuscated);
    }

    [Fact]
    public void EncodeTwiceWithSamePassword_ShouldProduceDifferentCipher()
    {
        string plain = SamplePlainJson();

        string first = ExportEnvelopeCodec.Encode(plain, SamplePassword);
        string second = ExportEnvelopeCodec.Encode(plain, SamplePassword);

        Assert.NotEqual(first, second);
        Assert.NotEqual(ReadEnvelope(first).Salt, ReadEnvelope(second).Salt);
        Assert.NotEqual(ReadEnvelope(first).Iv, ReadEnvelope(second).Iv);
    }

    [Fact]
    public void DecodeWithFutureVersion_ShouldThrowSchemaUnsupported()
    {
        string fileContent = ExportEnvelopeCodec.Encode(SamplePlainJson(), SamplePassword);
        string bumped = MutateEnvelopeJson(fileContent, "version", JsonValue.Create(99));

        var ex = Assert.Throws<ExportEnvelopeException>(
            () => ExportEnvelopeCodec.Decode(bumped, SamplePassword)
        );

        Assert.Equal(ExportEnvelopeCodec.CodeSchemaUnsupported, ex.Code);
    }

    private static ExportEnvelope ReadEnvelope(string fileContent)
    {
        string json = Encoding.UTF8.GetString(Convert.FromBase64String(fileContent.Trim()));
        return JsonSerializer.Deserialize<ExportEnvelope>(json, HaloJsonOptions.CompactCamelCase)!;
    }

    /// <summary>改写信封 JSON 的顶层字段后重新 Base64 封装（用于构造非法信封）。</summary>
    private static string MutateEnvelopeJson(string fileContent, string field, JsonNode? value)
    {
        string json = Encoding.UTF8.GetString(Convert.FromBase64String(fileContent.Trim()));
        JsonNode node = JsonNode.Parse(json)!;
        node[field] = value;
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(node.ToJsonString()));
    }
}
