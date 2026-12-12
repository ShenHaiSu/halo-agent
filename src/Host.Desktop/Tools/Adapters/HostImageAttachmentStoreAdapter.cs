using HaloAgent.Core.Models;
using HaloAgent.Tools;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.Tools.Adapters;

/// <summary>
/// IImageAttachmentStore 宿主适配器：转发到未迁的宿主静态类 ImageAttachmentStore。
/// D5：方向为 宿主 → HaloAgent.Tools（消费端接口），Tools 侧不引用宿主 Infrastructure.Storage。
/// </summary>
public sealed class HostImageAttachmentStoreAdapter : IImageAttachmentStore
{
    public bool IsSupportedExtension(string? fileName) =>
        ImageAttachmentStore.IsSupportedExtension(fileName);

    public string MimeFromExtension(string? fileName) =>
        ImageAttachmentStore.MimeFromExtension(fileName);

    public bool CheckMagic(byte[] bytes, string mime) =>
        ImageAttachmentStore.CheckMagic(bytes, mime);

    public bool TryReadBounded(string absPath, long limitBytes, out byte[]? bytes) =>
        ImageAttachmentStore.TryReadBounded(absPath, limitBytes, out bytes);

    public (byte[] bytes, string mime, int width, int height) PrepareLossless(
        byte[] bytes,
        string mime
    ) => ImageAttachmentStore.PrepareLossless(bytes, mime);

    public (ChatImageRef reference, bool isNew) SaveImage(
        string dataRoot,
        string workspaceId,
        string sessionId,
        string fileName,
        string mime,
        byte[] bytes,
        int width,
        int height
    ) =>
        ImageAttachmentStore.SaveImage(
            dataRoot,
            workspaceId,
            sessionId,
            fileName,
            mime,
            bytes,
            width,
            height
        );
}
