#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 角色卡解析器：JSON 与 PNG 内嵌两路。
/// PNG 依据 docs/p013-roleplay/extract_roleplay_card.py 实现：
/// 遍历 PNG chunk -> tEXt/zTXt/iTXt -> (zlib 解压) -> Base64 -> UTF-8 -> JSON，
/// 识别 chara_card_v3 / chara_card_v2。
/// 只解析 key 为 chara 或 ccv3 的文本块；同一 key 多次出现取最后一次（文件尾部 canonical）。
/// </summary>
public sealed class RoleCardParser
{
    private static readonly byte[] PngSignature =
    {
        0x89,
        0x50,
        0x4E,
        0x47,
        0x0D,
        0x0A,
        0x1A,
        0x0A
    };

    /// <summary>角色卡预览结果。</summary>
    public sealed class PreviewResult
    {
        public bool Ok { get; init; }
        public string? Code { get; init; }
        public string? Reason { get; init; }
        public string? Name { get; init; }
        public IReadOnlyDictionary<string, string>? PersonalityFields { get; init; }
    }

    /// <summary>解析错误：携带结构化错误码与可读文案。</summary>
    public sealed class ParseError : Exception
    {
        public string Code { get; }

        public ParseError(string code, string message)
            : base(message) => Code = code;
    }

    // 边界上限（与 docs/p002/02-backend-mode-engine.md §2.2 对齐）
    private const int MaxCardBytes = 2 * 1024 * 1024; // 2MB
    private const int MaxJsonDepth = 32;
    private const int MaxTextTotalChars = 200 * 1024; // 200KB

    private static readonly Regex NameFieldRegex =
        new(
            @"^(name|description|personality|scenario|first_mes|mes_example)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase
        );

    /// <summary>解析 JSON 角色卡文本。</summary>
    public static PreviewResult ParseJson(string raw, string fileName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Fail("ROLECARD_EMPTY", "角色卡内容为空");

        try
        {
            using var doc = JsonDocument.Parse(
                raw,
                new JsonDocumentOptions { AllowTrailingCommas = true }
            );
            return BuildPreview(doc.RootElement, fileName);
        }
        catch (JsonException ex)
        {
            return Fail("ROLECARD_BAD_JSON", $"角色卡不是合法 JSON：{ex.Message}");
        }
    }

    /// <summary>解析 PNG 角色卡字节（tEXt/zTXt/iTXt × chara/ccv3）。</summary>
    public static PreviewResult ParsePng(byte[] bytes, string fileName)
    {
        if (bytes == null || bytes.Length == 0)
            return Fail("ROLECARD_EMPTY", "角色卡内容为空");

        if (bytes.Length > MaxCardBytes)
            return Fail("ROLECARD_TOO_LARGE", $"文件超过 {MaxCardBytes / 1024 / 1024}MB 上限");

        if (!StartsWithPngSignature(bytes))
            return Fail("ROLECARD_BAD_PNG", "PNG 签名无效，非法 PNG 文件");

        var textChunks = new List<(string Key, string Text, int Index)>();
        int pos = 8; // 跳过 PNG 签名
        int idx = 0;

        while (pos + 8 <= bytes.Length)
        {
            int length = ReadBigEndianInt32(bytes, pos);
            if (pos + 4 + length + 4 > bytes.Length)
                break; // 残留/截断 chunk，停止解析

            string type = Encoding.Latin1.GetString(bytes, pos + 4, 4);
            byte[] payload = new byte[length];
            if (length > 0)
                Array.Copy(bytes, pos + 8, payload, 0, length);
            idx++;

            if (IsTextChunkType(type))
            {
                try
                {
                    var decoded = DecodeTextPayload(type, payload);
                    if (
                        !string.IsNullOrEmpty(decoded.Key)
                        && (
                            decoded.Key.Equals("chara", StringComparison.OrdinalIgnoreCase)
                            || decoded.Key.Equals("ccv3", StringComparison.OrdinalIgnoreCase)
                        )
                    )
                    {
                        textChunks.Add((decoded.Key, decoded.Text, idx));
                    }
                }
                catch
                {
                    // 单个文本块解码失败不中断整体，继续下一个 chunk
                }
            }

            pos += 12 + length; // 长度(4) + 类型(4) + 数据(length) + CRC(4)
            if (type == "IEND")
                break;
        }

        if (textChunks.Count == 0)
            return Fail("ROLECARD_NO_CHARA_BLOCK", "PNG 中未找到 chara 或 ccv3 角色卡文本块");

        // 同一 key 多次出现取最后一次（文件尾部 canonical）
        var lastByKey = new Dictionary<string, (string Text, int Index)>(
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var chunk in textChunks)
            lastByKey[chunk.Key] = (chunk.Text, chunk.Index);

        // 优先 chara，其次 ccv3
        string? chosenText = null;
        if (lastByKey.TryGetValue("chara", out var chara))
            chosenText = chara.Text;
        else if (lastByKey.TryGetValue("ccv3", out var ccv3))
            chosenText = ccv3.Text;

        if (string.IsNullOrEmpty(chosenText))
            return Fail("ROLECARD_NO_CHARA_BLOCK", "PNG 中未找到可识别的 chara/ccv3 角色卡内容");

        // 先尝试直接 JSON，失败则 Base64
        string jsonText;
        try
        {
            JsonDocument.Parse(chosenText);
            jsonText = chosenText;
        }
        catch
        {
            try
            {
                var decodedBytes = Convert.FromBase64String(chosenText.Trim());
                jsonText = Encoding.UTF8.GetString(decodedBytes);
                JsonDocument.Parse(jsonText); // 再校验一次
            }
            catch (Exception) // Base64 或二次 JSON 校验失败
            {
                return Fail("ROLECARD_BAD_FORMAT", "PNG 内嵌内容不是合法 JSON，也不是 Base64(JSON)");
            }
        }

        using var doc = JsonDocument.Parse(
            jsonText,
            new JsonDocumentOptions { AllowTrailingCommas = true }
        );
        return BuildPreview(doc.RootElement, fileName);
    }

    private static PreviewResult BuildPreview(JsonElement root, string fileName)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return Fail("ROLECARD_BAD_SHAPE", "角色卡根节点不是对象");

        // v2/v3（chara_card_v2/v3）把字段包在 data 子对象里；v1 扁平卡无 data，仍以 root 为字段源。
        // 与 docs/p013-roleplay/extract_roleplay_card.py 的 card_data() 对齐。
        JsonElement fields = root;
        if (
            root.TryGetProperty("data", out var dataElem)
            && dataElem.ValueKind == JsonValueKind.Object
        )
            fields = dataElem;

        // 可识别字段：name/description/personality 命中任一即视为可识别的角色卡
        bool recognizable = false;
        foreach (var field in new[] { "name", "description", "personality" })
        {
            if (
                fields.TryGetProperty(field, out var val)
                && val.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(val.GetString())
            )
            {
                recognizable = true;
                break;
            }
        }
        if (!recognizable)
            return Fail(
                "ROLECARD_NO_RECOGNIZABLE_FIELD",
                "缺少可识别的角色卡字段（name/description/personality）"
            );

        var personalityFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? name = null;

        foreach (var prop in fields.EnumerateObject())
        {
            string key = prop.Name;
            if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                    name = prop.Value.GetString();
                continue;
            }
            if (key.Equals("activeCardId", StringComparison.OrdinalIgnoreCase))
                continue; // 卡标识不进入预览

            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                personalityFields[key] = prop.Value.GetString() ?? string.Empty;
            }
            else if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                personalityFields[key] = prop.Value.GetRawText();
            }
        }

        return new PreviewResult
        {
            Ok = true,
            Name = string.IsNullOrWhiteSpace(name)
                ? Path.GetFileNameWithoutExtension(fileName)
                : name,
            PersonalityFields = personalityFields
        };
    }

    private static PreviewResult Fail(string code, string reason) =>
        new()
        {
            Ok = false,
            Code = code,
            Reason = reason
        };

    private static bool StartsWithPngSignature(byte[] bytes)
    {
        if (bytes.Length < PngSignature.Length)
            return false;
        for (int i = 0; i < PngSignature.Length; i++)
            if (bytes[i] != PngSignature[i])
                return false;
        return true;
    }

    private static bool IsTextChunkType(string type) =>
        type == "tEXt" || type == "zTXt" || type == "iTXt";

    private static int ReadBigEndianInt32(byte[] bytes, int offset) =>
        (bytes[offset] << 24)
        | (bytes[offset + 1] << 16)
        | (bytes[offset + 2] << 8)
        | bytes[offset + 3];

    /// <summary>解码文本块 payload，返回 (Key, Text)。</summary>
    private static (string Key, string Text) DecodeTextPayload(string type, byte[] payload)
    {
        int sep = IndexOfZeroByte(payload);
        if (sep < 0)
            throw new InvalidDataException("文本块无 0x00 分隔符");

        string key = Encoding.Latin1.GetString(payload, 0, sep);
        int dataStart = sep + 1;

        byte[] textBytes;
        if (type == "tEXt")
        {
            textBytes = new byte[payload.Length - dataStart];
            if (textBytes.Length > 0)
                Array.Copy(payload, dataStart, textBytes, 0, textBytes.Length);
        }
        else if (type == "zTXt")
        {
            if (dataStart >= payload.Length)
                throw new InvalidDataException("zTXt 缺少压缩方法字节");
            int method = payload[dataStart];
            if (method != 0)
                throw new InvalidDataException($"zTXt 不支持的压缩方法：{method}");
            textBytes = ZlibDecompress(payload, dataStart + 1);
        }
        else if (type == "iTXt")
        {
            if (dataStart + 2 >= payload.Length)
                throw new InvalidDataException("iTXt 字段不完整");
            int compressionFlag = payload[dataStart];
            int compressionMethod = payload[dataStart + 1];
            if (compressionMethod != 0)
                throw new InvalidDataException($"iTXt 不支持的压缩方法：{compressionMethod}");

            int restStart = dataStart + 2;
            int langSep = IndexOfZeroByteFrom(payload, restStart);
            int langEnd = langSep < 0 ? payload.Length : langSep;
            int transKeywordStart = langEnd + 1;
            int transKeywordSep = IndexOfZeroByteFrom(payload, transKeywordStart);
            int textStart = transKeywordSep < 0 ? payload.Length : transKeywordSep + 1;

            byte[] textSegment = new byte[payload.Length - textStart];
            if (textSegment.Length > 0)
                Array.Copy(payload, textStart, textSegment, 0, textSegment.Length);

            if (compressionFlag != 0)
                textBytes = ZlibDecompress(textSegment, 0);
            else
                textBytes = textSegment;
        }
        else
        {
            throw new InvalidDataException($"未知文本块类型 {type}");
        }

        string text = Encoding.UTF8.GetString(textBytes).Trim();
        return (key, text);
    }

    private static int IndexOfZeroByte(byte[] payload)
    {
        for (int i = 0; i < payload.Length; i++)
            if (payload[i] == 0)
                return i;
        return -1;
    }

    private static int IndexOfZeroByteFrom(byte[] payload, int start)
    {
        for (int i = start; i < payload.Length; i++)
            if (payload[i] == 0)
                return i;
        return -1;
    }

    private static byte[] ZlibDecompress(byte[] input, int offset)
    {
        using var ms = new MemoryStream(input, offset, input.Length - offset);
        using var zs = new DeflateStream(ms, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        zs.CopyTo(outMs);
        return outMs.ToArray();
    }
}
