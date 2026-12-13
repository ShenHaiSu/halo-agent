using HaloAgent.Core.Models;

namespace HaloAgent.Tools;

/// <summary>
/// ViewImageTool 消费端接口（D5：接口定义在消费方工程 HaloAgent.Tools）。
/// 宿主静态类 ImageAttachmentStore 通过 HostImageAttachmentStoreAdapter 实现本接口；
/// Tools 侧不引用宿主 Infrastructure.Storage。签名逐方法对齐宿主实际形状（含 out 参数个数与元组元素）。
/// </summary>
public interface IImageAttachmentStore
{
    bool IsSupportedExtension(string? fileName);

    string MimeFromExtension(string? fileName);

    bool CheckMagic(byte[] bytes, string mime);

    /// <summary>宿主实际签名只有一个 out 参数（超限/IO/空文件均返回 false，bytes 为 null）。</summary>
    bool TryReadBounded(string absPath, long limitBytes, out byte[]? bytes);

    (byte[] bytes, string mime, int width, int height) PrepareLossless(byte[] bytes, string mime);

    /// <summary>宿主实际第二返回值为 bool IsNew（是否新落盘），非 spilled 文本。</summary>
    (ChatImageRef reference, bool isNew) SaveImage(
        string dataRoot,
        string workspaceId,
        string sessionId,
        string fileName,
        string mime,
        byte[] bytes,
        int width,
        int height
    );
}

/// <summary>
/// 单图 raw 上限——与宿主 ImageAttachmentStore.MaxImageBytes 同源硬编码镜像（一字不改：10_000_000）。
/// 前端 composerModel.MAX_IMAGE_BYTES 亦须同值（跨语言镜像，见 01-ingest-limits §4）。
/// </summary>
public static class ImageAttachmentLimits
{
    public const long MaxImageBytes = 10_000_000;
}
