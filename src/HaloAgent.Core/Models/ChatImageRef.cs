using System.Text.Json.Serialization;

namespace HaloAgent.Core.Models;

/// <summary>
/// 会话内图片引用（消息区只存引用不存 base64；字节落盘 attachments/）。
/// </summary>
public sealed class ChatImageRef
{
    /// <summary>图片唯一 ID（img_ + sha16）。</summary>
    public string ImageId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;

    /// <summary>image/jpeg | image/png | image/webp。</summary>
    public string Mime { get; set; } = string.Empty;

    /// <summary>会话内相对路径 attachments/日期/imageId_safeName。</summary>
    public string RelPath { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public long SizeBytes { get; set; }

    /// <summary>图片字节 SHA256 hex 前 16 位（去重键）。</summary>
    public string Sha16 { get; set; } = string.Empty;

    /// <summary>运行时丢失标记（文件被删）；JsonIgnore 永不落盘，读时重算。</summary>
    [JsonIgnore]
    public bool IsMissing { get; set; }
}
