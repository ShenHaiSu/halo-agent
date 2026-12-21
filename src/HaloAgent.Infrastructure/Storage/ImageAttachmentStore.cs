using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;

namespace HaloAgent.Infrastructure.Storage;

/// <summary>
/// 会话图片附件存储（引用落消息区，字节落 attachments/；按内容去重；只存引用不存原文）。
/// 由仓储与图片工具共享。
/// </summary>
public static class ImageAttachmentStore
{
    // S4 单图 raw 上限（十进制，对齐 provider 单图 10MB；参考 D361）；
    // 前端 composerModel.MAX_IMAGE_BYTES 须同值（跨语言硬编码镜像，见参考 01-ingest-limits §4）。
    public const long MaxImageBytes = 10_000_000;
    public const int NormalizeMaxEdge = 2048;
    public const int ThumbnailMaxEdge = 256;
    private static readonly string[] AllowedExtensions = { ".jpg", ".jpeg", ".png", ".webp" };
    private static readonly object _writeLock = new();

    /// <summary>need09-05：支持的 mime（jpg/png/webp）。</summary>
    public static bool IsSupportedExtension(string? fileName)
    {
        string ext = (
            Path.GetExtension(fileName ?? string.Empty) ?? string.Empty
        ).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp";
    }

    /// <summary>need09-05：按扩展名推断 mime。</summary>
    public static string MimeFromExtension(string? fileName)
    {
        string ext = (
            Path.GetExtension(fileName ?? string.Empty) ?? string.Empty
        ).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            _ => "image/jpeg",
        };
    }

    /// <summary>need09-05：魔数校验（FFD8/PNG89/RIFF-WEBP）。</summary>
    public static bool CheckMagic(byte[] bytes, string mime)
    {
        if (bytes == null || bytes.Length < 12)
            return false;
        if (mime == "image/png")
            return bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
        if (mime == "image/jpeg")
            return bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
        if (mime == "image/webp")
            return bytes[0] == (byte)'R'
                && bytes[1] == (byte)'I'
                && bytes[2] == (byte)'F'
                && bytes[3] == (byte)'F'
                && bytes[8] == (byte)'W'
                && bytes[9] == (byte)'E'
                && bytes[10] == (byte)'B'
                && bytes[11] == (byte)'P';
        return false;
    }

    /// <summary>need09-05：SHA256 hex 前 16 位（去重键）。</summary>
    public static string ComputeSha16(byte[] bytes)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        byte[] hash = sha.ComputeHash(bytes ?? Array.Empty<byte>());
        var sb = new System.Text.StringBuilder(16);
        for (int i = 0; i < 8; i++)
            sb.Append(hash[i].ToString("x2"));
        return sb.ToString();
    }

    /// <summary>need09-05：文件名清洗（非法字符→_，限长 64，空回退 image）。</summary>
    public static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "image";
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(name.Trim().Length);
        foreach (char c in name.Trim())
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        string r = sb.ToString().Trim('.', ' ');
        if (string.IsNullOrWhiteSpace(r))
            r = "image";
        return r.Length > 64 ? r.Substring(0, 64) : r;
    }

    /// <summary>
    /// 会话文件根目录的唯一分流点：rp: scope 落角色扮演空间目录（空间与会话一对一，
    /// 目录已是 roleplay/&lt;rpWs&gt;，不再拼一层 sessionId），其余逐字节保持原行为。
    /// 空数据根回退系统临时目录，与历史行为一致。
    /// </summary>
    private static string GetSessionRootDir(string dataRoot, string workspaceId, string sessionId)
    {
        string root = string.IsNullOrWhiteSpace(dataRoot) ? Path.GetTempPath() : dataRoot;
        return RoleplayWorkspaceScope.TryDecodeWorkspaceId(workspaceId, out string rpWs)
            ? Path.Combine(root, RoleplayWorkspaceScope.DataDirectoryName, rpWs)
            : Path.Combine(root, "sessions", workspaceId, sessionId);
    }

    public static string GetAttachmentsDir(string dataRoot, string workspaceId, string sessionId) =>
        Path.Combine(GetSessionRootDir(dataRoot, workspaceId, sessionId), "attachments");

    /// <summary>
    /// S7-E2 §4.2：全局内容寻址区（跨会话同字节只落一份）。
    /// 布局 `&lt;dataRoot&gt;/attachments/&lt;sha16&gt;/&lt;sha16&gt;_&lt;safeName&gt;`：
    /// 用 sha16 建子目录而不是把百万文件平铺在一层（Windows 单目录文件多会拖慢枚举）。
    /// 全局 blob 只是**副本**，会话目录仍保留自己的引用文件——这样单会话删除/TTL 清理不会
    /// 让别的会话图片失效（硬链接方案在非 NTFS / 跨卷时不可靠，见 E2 落地记录）。
    /// </summary>
    public static string GetGlobalAttachmentsDir(string dataRoot) =>
        Path.Combine(
            string.IsNullOrWhiteSpace(dataRoot) ? Path.GetTempPath() : dataRoot,
            "attachments"
        );

    /// <summary>S7-E2：全局 blob 目录（按 sha16 分子目录）。</summary>
    public static string GetGlobalBlobDir(string dataRoot, string sha16) =>
        Path.Combine(GetGlobalAttachmentsDir(dataRoot), sha16 ?? string.Empty);

    /// <summary>S7-E2：查全局 blob（跨会话去重命中）。找不到返回 null。</summary>
    public static string? FindGlobalBlob(string dataRoot, string sha16)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sha16))
                return null;
            string dir = GetGlobalBlobDir(dataRoot, sha16);
            if (!Directory.Exists(dir))
                return null;
            string[] hits = Directory.GetFiles(dir, sha16 + "_*");
            return hits.Length == 0 ? null : hits.OrderBy(h => h, StringComparer.Ordinal).First();
        }
        catch
        { /* 查找永不抛 */
        }
        return null;
    }

    /// <summary>
    /// S7-E2：确保全局 blob 存在（跨会话内容寻址的唯一写入点）。
    /// 命中即返回（不重复写）；未命中按 `CreateNew + EEXIST 复用` 抢写，并发同字节只留一份。
    /// 返回 blob 绝对路径或 null（IO 异常不影响主链路：会话文件才是读取源，blob 只做去重与统计）。
    /// </summary>
    public static string? EnsureGlobalBlob(
        string dataRoot,
        string sha16,
        string safeName,
        byte[] bytes
    )
    {
        if (string.IsNullOrWhiteSpace(sha16) || bytes == null || bytes.Length == 0)
            return null;
        try
        {
            string? hit = FindGlobalBlob(dataRoot, sha16);
            if (hit != null)
                return hit;
            string dir = GetGlobalBlobDir(dataRoot, sha16);
            Directory.CreateDirectory(dir);
            string abs = Path.Combine(dir, sha16 + "_" + SanitizeFileName(safeName));
            WriteFileCreateNewOrReuse(abs, bytes);
            return abs;
        }
        catch (Exception ex)
        {
            try
            {
                HaloLogger.App.Warn("[Image] 全局 blob 写入失败（不影响会话落盘）：" + sha16 + " " + ex.Message);
            }
            catch { }
            return null;
        }
    }

    /// <summary>
    /// S7-E2 §4.2-3 / 验收 E2-2：独占创建语义（并发安全）。
    /// 先用 `FileMode.CreateNew` 抢写；若目标已存在（IOException/EEXIST，说明并发下别的线程已写好），
    /// 直接复用既有文件、不重复写、不写坏。写失败（非 EEXIST）则清理半成品后抛出，由上层决定降级。
    /// </summary>
    internal static void WriteFileCreateNewOrReuse(string absPath, byte[] bytes)
    {
        try
        {
            using var fs = new FileStream(
                absPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                useAsync: false
            );
            fs.Write(bytes, 0, bytes.Length);
        }
        catch (IOException)
        {
            // EEXIST（并发同字节）：别人已经写好，直接复用；长度对得上就认为可用。
            if (File.Exists(absPath))
            {
                try
                {
                    var fi = new FileInfo(absPath);
                    if (fi.Length == bytes.LongLength)
                        return;
                }
                catch
                { /* 读元数据失败按下方清理处理 */
                }
                HaloLogger.App.Warn("[Image] 全局 blob 已存在但长度不符，重建：" + Path.GetFileName(absPath));
                try
                {
                    File.Delete(absPath);
                }
                catch { }
                using var fs2 = new FileStream(
                    absPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                );
                fs2.Write(bytes, 0, bytes.Length);
                return;
            }
            throw;
        }
        catch
        {
            // 其它失败：清掉可能写了一半的文件，避免留下坏 blob 被后续命中去重
            try
            {
                if (File.Exists(absPath))
                    File.Delete(absPath);
            }
            catch { }
            throw;
        }
    }

    /// <summary>need09-05：按 imageId 扫描附件目录（跨日期去重命中即复用）。</summary>
    public static string? FindImagePath(
        string dataRoot,
        string workspaceId,
        string sessionId,
        string imageId
    )
    {
        try
        {
            string dir = GetAttachmentsDir(dataRoot, workspaceId, sessionId);
            if (!Directory.Exists(dir))
                return null;
            foreach (string dateDir in Directory.GetDirectories(dir))
            {
                string[] hits = Directory.GetFiles(dateDir, imageId + "_*");
                if (hits.Length > 0)
                    return hits.OrderBy(h => h, StringComparer.Ordinal).First();
            }
        }
        catch
        { /* 查找永不抛 */
        }
        return null;
    }

    /// <summary>图片 ID 白名单：拒绝路径分隔符、通配符与相对片段，只接受字母数字下划线与连字符。</summary>
    public static bool IsSafeImageId(string? imageId)
    {
        if (string.IsNullOrWhiteSpace(imageId))
            return false;
        foreach (char c in imageId)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-'))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 把保留前缀引用的图片文件复制到目标会话，按 imageId 与安全文件名生成目标路径。
    /// 单张缺失或损坏只计入 missing，不阻断整次分支；目标目录随目标会话一起回滚。
    /// </summary>
    public static (int Copied, int Missing) CopyToSession(
        string dataRoot,
        string sourceWorkspaceId,
        string sourceSessionId,
        string targetWorkspaceId,
        string targetSessionId,
        IReadOnlyList<ChatImageRef> images
    )
    {
        int copied = 0;
        int missing = 0;
        if (images == null || images.Count == 0)
            return (copied, missing);
        string targetRoot = GetAttachmentsDir(dataRoot, targetWorkspaceId, targetSessionId);
        foreach (var image in images)
        {
            if (image == null || !IsSafeImageId(image.ImageId))
            {
                missing++;
                continue;
            }
            string? sourcePath = FindImagePath(
                dataRoot,
                sourceWorkspaceId,
                sourceSessionId,
                image.ImageId
            );
            string mime = string.IsNullOrWhiteSpace(image.Mime)
                ? MimeFromExtension(image.FileName)
                : image.Mime;
            if (
                string.IsNullOrWhiteSpace(sourcePath)
                || !File.Exists(sourcePath)
                || !TryReadBounded(sourcePath, MaxImageBytes, out var bytes)
                || bytes == null
                || !CheckMagic(bytes, mime)
            )
            {
                missing++;
                continue;
            }
            try
            {
                string dateDir = Path.Combine(targetRoot, DateTime.UtcNow.ToString("yyyyMMdd"));
                Directory.CreateDirectory(dateDir);
                string targetPath = Path.Combine(
                    dateDir,
                    image.ImageId + "_" + SanitizeFileName(image.FileName)
                );
                string fullTarget = Path.GetFullPath(targetPath);
                string fullRoot = Path.GetFullPath(targetRoot) + Path.DirectorySeparatorChar;
                if (!fullTarget.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    missing++;
                    continue;
                }
                File.Copy(sourcePath!, fullTarget, overwrite: true);
                copied++;
            }
            catch
            {
                missing++;
            }
        }
        return (copied, missing);
    }

    /// <summary>S2 有界读原语（take(limit+1) 语义，参考 pi-desktop 03-context-hydration Step 3）：
    /// 限长读，最多读 limit+1 字节；读到 limit+1 即判超限并放弃，不把超限字节送进下游。
    /// ok=false 表示超限或 IO 失败或空文件，调用方按“放弃该图”处理（null/Fail/continue，不抛、不中断整轮）。
    /// 读盘与 stat 之间不一致（读中变大/变小）同样按放弃处理 + Warn 可观测。</summary>
    public static bool TryReadBounded(string absPath, long limitBytes, out byte[]? bytes)
    {
        bytes = null;
        if (string.IsNullOrWhiteSpace(absPath) || limitBytes <= 0)
            return false;
        try
        {
            using var fs = new FileStream(
                absPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                useAsync: false
            );
            using var ms = new MemoryStream();
            byte[] buf = new byte[4096];
            long total = 0;
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            {
                // take(limit+1)：累计超过 limit 即停并判超限。
                if (total + n > limitBytes)
                {
                    try
                    {
                        HaloLogger.App.Warn(
                            "[Image] bounded-read reject path="
                                + Path.GetFileName(absPath)
                                + " reason=over-limit"
                        );
                    }
                    catch { }
                    return false;
                }
                ms.Write(buf, 0, n);
                total += n;
            }
            if (total == 0)
            {
                try
                {
                    HaloLogger.App.Warn(
                        "[Image] bounded-read reject path="
                            + Path.GetFileName(absPath)
                            + " reason=empty"
                    );
                }
                catch { }
                return false;
            }
            bytes = ms.ToArray();
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                HaloLogger.App.Warn(
                    "[Image] bounded-read reject path="
                        + Path.GetFileName(absPath)
                        + " reason=io "
                        + ex.Message
                );
            }
            catch { }
            bytes = null;
            return false;
        }
    }

    /// <summary>S2 base64 侧有界原语（给 SaveTurnAttachments 用）：先按字符串长度 O(1) 前置快筛
    /// （base64 约 4/3 膨胀：b64trim.Length &gt; limit*4/3 + 4 即拒，防超大 string 直接解码进内存），
    /// 再 FromBase64String，解出后仍按同值复核长度。false 按“跳过该附件”处理。</summary>
    public static bool TryDecodeBase64Bounded(string b64trim, long limitBytes, out byte[]? bytes)
    {
        bytes = null;
        if (string.IsNullOrEmpty(b64trim) || limitBytes <= 0)
            return false;
        try
        {
            long maxB64Len = limitBytes * 4L / 3L + 4L;
            if ((long)b64trim.Length > maxB64Len)
            {
                try
                {
                    HaloLogger.App.Warn(
                        "[Image] bounded-read reject path=base64 reason=over-limit len="
                            + b64trim.Length
                    );
                }
                catch { }
                return false;
            }
            byte[] raw;
            try
            {
                raw = Convert.FromBase64String(b64trim);
            }
            catch (Exception ex)
            {
                try
                {
                    HaloLogger.App.Warn(
                        "[Image] bounded-read reject path=base64 reason=io " + ex.Message
                    );
                }
                catch { }
                return false;
            }
            if (raw.Length == 0 || (long)raw.Length > limitBytes)
            {
                try
                {
                    HaloLogger.App.Warn(
                        "[Image] bounded-read reject path=base64 reason=over-limit bytes="
                            + raw.Length
                    );
                }
                catch { }
                return false;
            }
            bytes = raw;
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                HaloLogger.App.Warn(
                    "[Image] bounded-read reject path=base64 reason=io " + ex.Message
                );
            }
            catch { }
            bytes = null;
            return false;
        }
    }

    public static string? ResolveDataUrl(
        string dataRoot,
        string workspaceId,
        string sessionId,
        ChatImageRef img
    )
    {
        try
        {
            if (img == null || string.IsNullOrWhiteSpace(img.ImageId))
                return null;
            string? abs = FindImagePath(dataRoot, workspaceId, sessionId, img.ImageId.Trim());
            if (abs == null || !File.Exists(abs))
                return null;
            if (!TryReadBounded(abs, MaxImageBytes, out byte[]? bytes) || bytes == null)
                return null;
            string mime = MimeFromExtension(abs);
            if (!CheckMagic(bytes, mime))
                return null;
            return ToDataUrl(bytes, mime);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>need09-05：保存图片附件（sha16 去重；返回引用，IsNew 标识是否新落盘）。</summary>
    public static (ChatImageRef Ref, bool IsNew) SaveImage(
        string dataRoot,
        string workspaceId,
        string sessionId,
        string fileName,
        string mime,
        byte[] bytes,
        int width,
        int height
    )
    {
        string sha16 = ComputeSha16(bytes);
        string imageId = "img_" + sha16;
        lock (_writeLock)
        {
            // S7-E2：先落全局 blob（跨会话同字节只写一次），再落会话引用文件。
            // 全局 blob 只是副本，会话文件仍是读取主路径（FindImagePath 不变），
            // 这样 TTL/会话删除不会让别的会话图失效（不用硬链接，规避 NTFS/跨卷限制）。
            EnsureGlobalBlob(dataRoot, sha16, SanitizeFileName(fileName), bytes);
            string? existing = FindImagePath(dataRoot, workspaceId, sessionId, imageId);
            if (existing != null)
            {
                var fi = new FileInfo(existing);
                string rel = Path.GetRelativePath(
                        GetSessionRootDir(dataRoot, workspaceId, sessionId),
                        existing
                    )
                    .Replace(Path.DirectorySeparatorChar, '/');
                return (
                    new ChatImageRef
                    {
                        ImageId = imageId,
                        FileName = Path.GetFileName(existing).Substring(imageId.Length + 1),
                        Mime = MimeFromExtension(existing),
                        RelPath = rel,
                        Width = width,
                        Height = height,
                        SizeBytes = fi.Length,
                        Sha16 = sha16
                    },
                    false
                );
            }
            string safe = SanitizeFileName(fileName);
            string date = DateTime.UtcNow.ToString("yyyyMMdd");
            string dir = Path.Combine(GetAttachmentsDir(dataRoot, workspaceId, sessionId), date);
            Directory.CreateDirectory(dir);
            string abs = Path.Combine(dir, imageId + "_" + safe);
            // S7-E2 §4.2-3：会话文件同样用 CreateNew 语义（并发同字节抢写时复用已存在文件，
            // 不重复写、不写坏；长度不符才重建），替代原 File.WriteAllBytes 的覆盖语义。
            WriteFileCreateNewOrReuse(abs, bytes);
            string sessionDir = GetSessionRootDir(dataRoot, workspaceId, sessionId);
            string relPath = Path.GetRelativePath(sessionDir, abs)
                .Replace(Path.DirectorySeparatorChar, '/');
            return (
                new ChatImageRef
                {
                    ImageId = imageId,
                    FileName = safe,
                    Mime = mime,
                    RelPath = relPath,
                    Width = width,
                    Height = height,
                    SizeBytes = bytes.LongLength,
                    Sha16 = sha16
                },
                true
            );
        }
    }

    /// <summary>need09-05：解析图片宽高（PNG-IHDR / JPEG-SOF / WEBP-VP8 系；失败返回 0,0）。</summary>
    public static (int Width, int Height) TryParseDimensions(byte[] bytes, string mime)
    {
        try
        {
            if (bytes == null || bytes.Length < 24)
                return (0, 0);
            if (mime == "image/png" && bytes.Length >= 24)
            {
                int w = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
                int h = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
                return (w > 0 && w < 100000 && h > 0 && h < 100000) ? (w, h) : (0, 0);
            }
            if (mime == "image/jpeg")
            {
                int i = 2;
                while (i + 8 < bytes.Length)
                {
                    if (bytes[i] != 0xFF)
                        break;
                    byte marker = bytes[i + 1];
                    if (marker == 0xD8 || marker == 0xD9)
                    {
                        i += 2;
                        continue;
                    }
                    if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                    {
                        i += 2;
                        continue;
                    }
                    int len = (bytes[i + 2] << 8) | bytes[i + 3];
                    if (len < 2)
                        break;
                    bool isSof = (
                        marker >= 0xC0
                        && marker <= 0xCF
                        && marker != 0xC4
                        && marker != 0xC8
                        && marker != 0xCC
                    );
                    if (isSof && i + 8 < bytes.Length)
                    {
                        int h = (bytes[i + 5] << 8) | bytes[i + 6];
                        int w = (bytes[i + 7] << 8) | bytes[i + 8];
                        return (w > 0 && h > 0) ? (w, h) : (0, 0);
                    }
                    i += 2 + len;
                }
                return (0, 0);
            }
            if (mime == "image/webp" && bytes.Length >= 30)
            {
                string chunk = System.Text.Encoding.ASCII.GetString(bytes, 12, 4);
                if (chunk == "VP8X" && bytes.Length >= 30)
                {
                    int w = (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1;
                    int h = (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1;
                    return (w > 0 && h > 0) ? (w, h) : (0, 0);
                }
                if (chunk == "VP8 " && bytes.Length >= 30)
                {
                    int w = bytes[26] | (bytes[27] << 8);
                    int h = bytes[28] | (bytes[29] << 8);
                    w &= 0x3FFF;
                    h &= 0x3FFF;
                    return (w > 0 && h > 0) ? (w, h) : (0, 0);
                }
                if (chunk == "VP8L" && bytes.Length >= 25)
                {
                    int b0 = bytes[21],
                        b1 = bytes[22],
                        b2 = bytes[23],
                        b3 = bytes[24];
                    int w = ((b1 & 0x3F) << 8 | b0) + 1;
                    int h = ((b3 & 0x0F) << 10 | (b2 << 2) | ((b1 & 0xC0) >> 6)) + 1;
                    return (w > 0 && h > 0 && w < 100000 && h < 100000) ? (w, h) : (0, 0);
                }
            }
        }
        catch
        { /* 解析永不抛 */
        }
        return (0, 0);
    }

    /// <summary>need09-fix：无损入库（tool 读图与贴图统一入口）：原字节直存，仅解析宽高作元数据，永不缩放/转码。
    /// detail 只影响发往模型的清晰度参数，不影响落盘字节；同图重读 sha 一致，直接命中去重缓存。</summary>
    public static (byte[] Bytes, string Mime, int Width, int Height) PrepareLossless(
        byte[] bytes,
        string mime
    )
    {
        var (w, h) = TryParseDimensions(bytes, mime);
        if (w <= 0 || h <= 0)
        {
            try
            {
                using var probe = System.Drawing.Image.FromStream(
                    new MemoryStream(bytes, writable: false)
                );
                w = probe.Width;
                h = probe.Height;
            }
            catch
            { /* 维度解析失败保留 0,0，不阻断入库 */
            }
        }
        return (bytes, mime, w, h);
    }

    /// <summary>need09-05：归一化（长边≤maxEdge 才原样；超限则 System.Drawing 等比缩放转 JPEG q85；失败回退原图）。
    /// need09-fix：已停用——tool/贴图入库统一走 PrepareLossless 无损直存，避免历史降质与缓存 key 失配。本方法仅保留兼容历史附件读取。</summary>
    public static (byte[] Bytes, string Mime, int Width, int Height) NormalizeImage(
        byte[] bytes,
        string mime,
        int maxEdge = NormalizeMaxEdge
    )
    {
        var (w, h) = TryParseDimensions(bytes, mime);
        try
        {
            if (w <= 0 || h <= 0)
            {
                using var probe = System.Drawing.Image.FromStream(
                    new MemoryStream(bytes, writable: false)
                );
                w = probe.Width;
                h = probe.Height;
            }
            if (w > 0 && h > 0 && System.Math.Max(w, h) <= maxEdge)
                return (bytes, mime, w, h);
            using var src = System.Drawing.Image.FromStream(
                new MemoryStream(bytes, writable: false)
            );
            double scale = (double)maxEdge / System.Math.Max(src.Width, src.Height);
            int nw = System.Math.Max(1, (int)(src.Width * scale));
            int nh = System.Math.Max(1, (int)(src.Height * scale));
            using var bmp = new System.Drawing.Bitmap(nw, nh);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, 0, 0, nw, nh);
            }
            var codec =
                System
                    .Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                    .FirstOrDefault(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid)
                ?? System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()[0];
            using var ms = new MemoryStream();
            using (var ep = new System.Drawing.Imaging.EncoderParameters(1))
            {
                ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(
                    System.Drawing.Imaging.Encoder.Quality,
                    85L
                );
                bmp.Save(ms, codec, ep);
            }
            return (ms.ToArray(), "image/jpeg", nw, nh);
        }
        catch
        {
            return (bytes, mime, w, h);
        }
    }

    /// <summary>need09-05：缩略图 dataURL（长边≤256 PNG；失败返回 null）。</summary>
    public static string? MakeThumbnailDataUrl(byte[] bytes, int maxEdge = ThumbnailMaxEdge)
    {
        try
        {
            using var src = System.Drawing.Image.FromStream(
                new MemoryStream(bytes, writable: false)
            );
            double scale = (double)maxEdge / System.Math.Max(src.Width, src.Height);
            int nw = src.Width,
                nh = src.Height;
            if (scale < 1.0)
            {
                nw = System.Math.Max(1, (int)(src.Width * scale));
                nh = System.Math.Max(1, (int)(src.Height * scale));
            }
            using var bmp = new System.Drawing.Bitmap(nw, nh);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, 0, 0, nw, nh);
            }
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
        }
        catch
        {
            return null;
        }
    }

    public static string ToDataUrl(byte[] bytes, string mime) =>
        "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
}
