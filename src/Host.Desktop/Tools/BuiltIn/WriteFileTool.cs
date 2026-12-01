using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Host.Desktop.Tools.Safety;
using Host.Desktop.Tools.Validation;

namespace Host.Desktop.Tools.BuiltIn;

/// <summary>
/// write_file：新建或全量覆写文件 + need15 安全护栏。
/// P0-2：覆盖需 allow_overwrite + size 上限 + expected_hash + 备份；
/// P2-1 dry_run；P1-3 hash 回吐。
/// need22-P0 S1：越界一律拒绝（无警告放行）；S3：NormalizedJson 单次解析；S5：错误回显相对路径。
/// </summary>
[HaloAgent.Tools.Tool("write_file")]
public sealed class WriteFileTool : IToolHandler
{
    /// <summary>need15 P0-2：默认上限 250KB（约 256_000 字节），可热调。</summary>
    internal static int DefaultMaxWriteBytes = 256_000;

    /// <summary>need15 P0-2：硬上限 1MB，max_bytes 不得超过。</summary>
    internal const int HardMaxWriteBytes = 1_000_000;

    public string Name => "write_file";

    // NEED17 PromptBrief: Create or fully overwrite a file
    // NEED17 PromptRules: write_file for new/full rewrite only.
    public string Description =>
        "Create a new file, or fully overwrite an existing file ONLY when allow_overwrite:true is passed. "
        + "For partial edits prefer edit_file/edit_lines. Overwrites are backed up. "
        + "Example: {\"file_path\":\"src/new.ts\",\"content\":\"export const x = 1;\\n\"} (new file)";

    public ToolDefinition GetDefinition()
    {
        string schema = new ToolSchemaBuilder()
            .AddString(
                "file_path",
                "Relative path from workspace root or absolute file path.",
                required: true
            )
            .AddString(
                "content",
                "Full file content (not a patch). Existing files >250KB must use edit_* instead; truncated content is rejected. Overwriting an existing file requires allow_overwrite:true. Ticket confirm may omit content (see confirm_token)."
            )
            .AddString(
                "confirm_token",
                "One-time ticket from NEED_CONFIRM_OVERWRITE (ErrorPayloadJson.confirm_token). Short confirm: file_path+allow_overwrite:true+confirm_token, no content."
            )
            .AddBoolean(
                "allow_overwrite",
                "Required true to overwrite an existing file.",
                defaultValue: false
            )
            .AddString(
                "expected_hash",
                "Optional sha256 of the existing file bytes; mismatch rejects the overwrite."
            )
            .AddInteger(
                "max_bytes",
                "Optional override of the size cap (bytes). Must not exceed 1000000 (HardMaxWriteBytes).",
                maximum: 1000000
            )
            .AddBoolean("dry_run", "If true, only validate and preview without writing.")
            .AddString(
                "eol",
                "Newline style for a newly created file: auto (workspace convention, CRLF fallback), crlf, or lf. Overwrites always inherit the existing file style.",
                enumValues: new[] { "auto", "crlf", "lf" },
                defaultValue: "auto"
            )
            .Build();
        return new(Name, Description, schema);
    }

    public Task<ToolResult> ExecuteAsync(
        ToolCallDto call,
        ToolContext context,
        CancellationToken ct = default
    )
    {
        var sw = Stopwatch.StartNew();
        try
        {
            string? filePathArg = null;
            string? content = null;
            bool hasContent = false;
            bool allowOverwrite = false;
            string? confirmToken = null;
            string? expectedHash = null;
            int? maxBytesReq = null;
            bool dryRun = false;
            string? eolArg = null;
            try
            {
                using var args = ToolArgs.Parse(call.ArgumentsJson);
                JsonElement root = args.Root;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    filePathArg = args.GetString("file_path");

                    if (
                        root.TryGetProperty("content", out JsonElement contentEl)
                        && contentEl.ValueKind == JsonValueKind.String
                    )
                    {
                        content = contentEl.GetString();
                        hasContent = true;
                    }

                    if (args.TryGetBool("allow_overwrite", out bool ow))
                    {
                        allowOverwrite = ow;
                    }

                    confirmToken = args.GetString("confirm_token")?.Trim();
                    expectedHash = args.GetString("expected_hash");

                    if (args.TryGetInt32("max_bytes", out int parsedMax))
                    {
                        maxBytesReq = parsedMax;
                    }

                    if (args.TryGetBool("dry_run", out bool dry))
                    {
                        dryRun = dry;
                    }

                    eolArg = args.GetString("eol");
                }
            }
            catch (JsonException ex)
            {
                return Task.FromResult(
                    ToolResult.Fail(
                        $"参数 JSON 解析失败：{ex.Message}。请检查 file_path/content 字段后重试。",
                        durationMs: sw.ElapsedMilliseconds
                    )
                );
            }

            if (string.IsNullOrWhiteSpace(filePathArg))
            {
                return Task.FromResult(
                    ToolResult.Fail("缺少必需参数 'file_path'。", durationMs: sw.ElapsedMilliseconds)
                );
            }

            // 票据重放短调用允许缺 content（content:"" 仍视为显式 body，走普通全量，不消费票据）。
            bool isTicketReplayCall =
                !hasContent && allowOverwrite && !string.IsNullOrWhiteSpace(confirmToken);
            if ((!hasContent || content == null) && !isTicketReplayCall)
            {
                return Task.FromResult(
                    ToolResult.Fail(
                        "缺少必需参数 'content'（如需清空文件请传空字符串 \"\"）。",
                        durationMs: sw.ElapsedMilliseconds
                    )
                );
            }

            string workspaceRoot = string.IsNullOrWhiteSpace(context.WorkspaceRoot)
                ? Directory.GetCurrentDirectory()
                : context.WorkspaceRoot;
            // need22-P0 S1：越界一律拒绝（无警告放行分支）
            var (allowed, error, fullPath, _) = PathSafetyValidator.ValidateWrite(
                workspaceRoot,
                filePathArg
            );
            if (!allowed)
            {
                return Task.FromResult(ToolResult.Fail(error!, durationMs: sw.ElapsedMilliseconds));
            }

            bool isNew = !File.Exists(fullPath);
            int effectiveMax = DefaultMaxWriteBytes;
            if (maxBytesReq.HasValue)
            {
                if (maxBytesReq.Value > HardMaxWriteBytes)
                {
                    return Task.FromResult(
                        ToolResult.FailCode(
                            "CONTENT_TOO_LARGE",
                            $"CONTENT_TOO_LARGE：max_bytes={maxBytesReq.Value} 超过硬上限 {HardMaxWriteBytes}。请改用 edit_file/edit_lines 分片改。",
                            durationMs: sw.ElapsedMilliseconds
                        )
                    );
                }

                if (maxBytesReq.Value > 0)
                {
                    effectiveMax = maxBytesReq.Value;
                }
            }

            Encoding encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            string encodingLabel = "UTF-8";
            string newLineLabel = "LF";
            byte[] preamble = Array.Empty<byte>();
            string payload = content ?? string.Empty;
            FileToolShared.DetectedText? detected = null;

            if (!isNew)
            {
                // 覆盖已存在文件：继承原编码与换行符风格
                try
                {
                    detected = FileToolShared.ReadAllTextWithDetection(fullPath);
                    encoding = detected.Encoding;
                    encodingLabel = detected.EncodingLabel;
                    preamble = detected.Preamble;
                    if (hasContent)
                    {
                        payload = FileToolShared.ConvertNewLines(
                            content ?? string.Empty,
                            detected.NewLine
                        );
                    }
                    newLineLabel = detected.NewLineLabel;
                }
                catch (Exception ex)
                {
                    return Task.FromResult(
                        ToolResult.Fail(
                            $"读取原文件编码失败，写入已中止以防损坏：{ex.Message}",
                            durationMs: sw.ElapsedMilliseconds
                        )
                    );
                }

                // A. 票据重放路径：content 缺失 && allow_overwrite && confirm_token 非空。
                //    快照取出后 content/hasContent 回填，后续与普通全量走同一条落盘路径。
                //    dry_run 预览用 TryPeek 只读验票，不烧票。
                if (isTicketReplayCall)
                {
                    string token = (confirmToken ?? string.Empty).Trim();
                    if (!IsTicketFormatValid(token))
                    {
                        return Task.FromResult(
                            ToolResult.FailCode(
                                "CONFIRM_TOKEN_INVALID",
                                "CONFIRM_TOKEN_INVALID：票据格式非法（应为 wpend_ + 16 位 hex）。请全量重发 content+allow_overwrite:true，或重新触发一次确认拿新票据。",
                                durationMs: sw.ElapsedMilliseconds
                            )
                        );
                    }

                    PendingConsumeOutcome ticketOutcome;
                    PendingOverwriteStore.PendingOverwrite? ticketEntry;
                    if (dryRun)
                    {
                        (ticketOutcome, ticketEntry) = PendingOverwriteStore.TryPeek(
                            token,
                            context.SessionId,
                            context.WorkspaceId
                        );
                    }
                    else
                    {
                        (ticketOutcome, ticketEntry) = PendingOverwriteStore.TryConsume(
                            token,
                            context.SessionId,
                            context.WorkspaceId
                        );
                    }
                    if (ticketOutcome == PendingConsumeOutcome.Expired)
                    {
                        return Task.FromResult(
                            ToolResult.FailCode(
                                "CONFIRM_TOKEN_EXPIRED",
                                "CONFIRM_TOKEN_EXPIRED：票据已过期（默认 600s 有效）。请全量重发 content+allow_overwrite:true，或重新触发一次确认拿新票据。",
                                durationMs: sw.ElapsedMilliseconds
                            )
                        );
                    }
                    if (ticketOutcome == PendingConsumeOutcome.NotFound || ticketEntry == null)
                    {
                        return Task.FromResult(
                            ToolResult.FailCode(
                                "CONFIRM_TOKEN_INVALID",
                                "CONFIRM_TOKEN_INVALID：票据不存在、已使用或已过期其一。请全量重发 content+allow_overwrite:true，或重新触发一次确认拿新票据。",
                                durationMs: sw.ElapsedMilliseconds
                            )
                        );
                    }
                    if (ticketOutcome == PendingConsumeOutcome.SessionMismatch)
                    {
                        return Task.FromResult(
                            ToolResult.FailCode(
                                "CONFIRM_TOKEN_INVALID",
                                "CONFIRM_TOKEN_INVALID：票据归属会话/工作区对不上。请用票据所属会话确认，或全量重发 content+allow_overwrite:true。",
                                durationMs: sw.ElapsedMilliseconds
                            )
                        );
                    }
                    if (
                        !string.Equals(
                            ticketEntry.AbsolutePath,
                            fullPath,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        return Task.FromResult(
                            ToolResult.FailCode(
                                "CONFIRM_TOKEN_MISMATCH",
                                $"CONFIRM_TOKEN_MISMATCH：票据与文件路径对不上（票据文件：{ticketEntry.DisplayPath}）。请用票据内 file 重发短调用，或全量重发。",
                                durationMs: sw.ElapsedMilliseconds
                            )
                        );
                    }
                    string curHashNow;
                    try
                    {
                        curHashNow = FileToolShared.ComputeHash(File.ReadAllBytes(fullPath));
                    }
                    catch
                    {
                        curHashNow = FileToolShared.ComputeTextHash(detected.Content, detected);
                    }
                    if (
                        !string.Equals(
                            curHashNow,
                            ticketEntry.ContentHashAtReject,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        return Task.FromResult(
                            ToolResult.FailCode(
                                "EXPECTED_HASH_MISMATCH",
                                $"EXPECTED_HASH_MISMATCH：文件在确认期间已变化（当前 hash: {FileToolShared.TruncateHash(curHashNow)}）。旧票据已作废且不附新票据；请 read_file 重看后重新全量触发；此前成功写入已有 bak，可 undo_edit 恢复。",
                                durationMs: sw.ElapsedMilliseconds
                            )
                        );
                    }

                    // 快照回填：调用方本次显式值优先，缺省用快照值。
                    content = ticketEntry.Content;
                    hasContent = true;
                    if (string.IsNullOrWhiteSpace(eolArg))
                    {
                        eolArg = ticketEntry.EolArg;
                    }
                    if (!maxBytesReq.HasValue)
                    {
                        maxBytesReq = ticketEntry.MaxBytesReq;
                    }
                    if (string.IsNullOrWhiteSpace(expectedHash))
                    {
                        expectedHash = ticketEntry.ExpectedHash;
                    }
                    else
                    {
                        string wantNow = NormalizeHash(expectedHash);
                        if (!string.Equals(wantNow, curHashNow, StringComparison.OrdinalIgnoreCase))
                        {
                            return Task.FromResult(
                                ToolResult.FailCode(
                                    "EXPECTED_HASH_MISMATCH",
                                    $"EXPECTED_HASH_MISMATCH：目标文件已变化（当前文件 hash: {FileToolShared.TruncateHash(curHashNow)}，完整 hash 请用 read_file 查看；期望: {wantNow}）。请用 read_file 重新确认内容后重试，或不传 expected_hash。",
                                    durationMs: sw.ElapsedMilliseconds
                                )
                            );
                        }
                    }
                    if (maxBytesReq.HasValue)
                    {
                        effectiveMax = maxBytesReq.Value > 0 ? maxBytesReq.Value : effectiveMax;
                    }
                    payload = FileToolShared.ConvertNewLines(
                        content ?? string.Empty,
                        detected.NewLine
                    );
                }
                else if (hasContent && content != null)
                {
                    payload = FileToolShared.ConvertNewLines(content, detected.NewLine);
                }

                // P0-2 按序校验：size → expected_hash(显式) → allow_overwrite/confirm_token 分流 → 发票据
                long contentBytes = encoding.GetByteCount(payload) + preamble.Length;
                if (contentBytes > effectiveMax)
                {
                    return Task.FromResult(
                        ToolResult.FailCode(
                            "CONTENT_TOO_LARGE",
                            $"CONTENT_TOO_LARGE：全量内容 {contentBytes} 字节超过上限 {effectiveMax} 字节（默认 256000）。请改用 edit_file/edit_lines 分片改。",
                            durationMs: sw.ElapsedMilliseconds
                        )
                    );
                }

                bool confirmed = false;
                if (!string.IsNullOrWhiteSpace(expectedHash) && hasContent)
                {
                    string currentHash;
                    try
                    {
                        currentHash = FileToolShared.ComputeHash(File.ReadAllBytes(fullPath));
                    }
                    catch
                    {
                        currentHash = FileToolShared.ComputeTextHash(detected.Content, detected);
                    }

                    string want = NormalizeHash(expectedHash);
                    if (!string.Equals(want, currentHash, StringComparison.OrdinalIgnoreCase))
                    {
                        return Task.FromResult(
                            ToolResult.FailCode(
                                "EXPECTED_HASH_MISMATCH",
                                $"EXPECTED_HASH_MISMATCH：目标文件已变化（当前文件 hash: {FileToolShared.TruncateHash(currentHash)}，完整 hash 请用 read_file 查看；期望: {want}）。请用 read_file 重新确认内容后重试，或不传 expected_hash。",
                                durationMs: sw.ElapsedMilliseconds
                            )
                        );
                    }
                    confirmed = true;
                }

                if (!allowOverwrite && !confirmed)
                {
                    // 普通拒绝发票据路径：先过硬上限（超大 body 不进内存池），再存快照。
                    if (hasContent && content != null)
                    {
                        long rawBytes = encoding.GetByteCount(
                            FileToolShared.ConvertNewLines(content, detected.NewLine)
                        );
                        if (rawBytes + preamble.Length > HardMaxWriteBytes)
                        {
                            return Task.FromResult(
                                ToolResult.FailCode(
                                    "CONTENT_TOO_LARGE",
                                    $"CONTENT_TOO_LARGE：全量内容 {rawBytes + preamble.Length} 字节超过硬上限 {HardMaxWriteBytes}。请分片写入。",
                                    durationMs: sw.ElapsedMilliseconds
                                )
                            );
                        }
                    }

                    long curBytes;
                    string curHash;
                    int curLines;
                    try
                    {
                        byte[] curRaw = File.ReadAllBytes(fullPath);
                        curBytes = curRaw.Length;
                        curHash = FileToolShared.ComputeHash(curRaw);
                        curLines =
                            detected.Content.Length == 0
                                ? 0
                                : detected.Content.Replace("\r\n", "\n").Split('\n').Length;
                    }
                    catch
                    {
                        curBytes = -1;
                        curHash = "unknown";
                        curLines = -1;
                    }

                    string displayTicket = PathSafetyValidator.GetWorkspaceRelativePath(
                        workspaceRoot,
                        fullPath
                    );
                    var ticket = PendingOverwriteStore.TryCreate(
                        context.SessionId,
                        context.WorkspaceId,
                        workspaceRoot,
                        filePathArg,
                        content ?? string.Empty,
                        curHash,
                        eolArg,
                        maxBytesReq,
                        string.IsNullOrWhiteSpace(expectedHash) ? null : expectedHash
                    );
                    string shortCall =
                        "{\"file_path\":\""
                        + displayTicket.Replace("\\", "/").Replace("\"", "\\\"")
                        + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                        + ticket.ConfirmToken
                        + "\"}";
                    string payloadJson = System.Text.Json.JsonSerializer.Serialize(
                        new
                        {
                            confirm_token = ticket.ConfirmToken,
                            file = displayTicket,
                            hash = curHash,
                            expires_sec = 600,
                        }
                    );
                    return Task.FromResult(
                        ToolResult.FailCode(
                            "NEED_CONFIRM_OVERWRITE",
                            $"NEED_CONFIRM_OVERWRITE：目标已存在（{curLines} 行/{curBytes} 字节/hash:{FileToolShared.TruncateHash(curHash)}，完整 hash 请用 read_file 查看）。confirm_token: {ticket.ConfirmToken}（600s 有效，一次性）。凭 token 短调用确认，无需重发 content；确认调用：{shortCall}；局部改请用 edit_file/edit_lines。",
                            payloadJson,
                            durationMs: sw.ElapsedMilliseconds
                        )
                    );
                }
            }
            else
            {
                // 新建文件：按目标风格归一化换行（auto 走工作区约定，兜底 CRLF）
                string target = ResolveEolForNewFile(eolArg, workspaceRoot, detected: null);
                payload = FileToolShared.ConvertNewLines(payload, target);
                newLineLabel =
                    target == "\r\n"
                        ? "CRLF"
                        : target == "\r"
                            ? "CR"
                            : "LF";

                // 仍受硬上限保护（防 OOM），默认上限不拦截新建以保持兼容
                long contentBytes = encoding.GetByteCount(payload);
                if (contentBytes > HardMaxWriteBytes)
                {
                    return Task.FromResult(
                        ToolResult.FailCode(
                            "CONTENT_TOO_LARGE",
                            $"CONTENT_TOO_LARGE：全量内容 {contentBytes} 字节超过硬上限 {HardMaxWriteBytes}。请分片写入。",
                            durationMs: sw.ElapsedMilliseconds
                        )
                    );
                }
            }

            // P2-1 dry_run：校验通过，只预览不写盘
            if (dryRun)
            {
                string previewHash =
                    detected != null
                        ? FileToolShared.ComputeTextHash(payload, detected)
                        : FileToolShared.ComputeHash(encoding.GetBytes(payload));
                int lineCount = string.IsNullOrEmpty(payload)
                    ? 0
                    : payload.Replace("\r\n", "\n").Split('\n').Length;
                long byteSize = encoding.GetByteCount(payload) + preamble.Length;
                var preview = new StringBuilder();
                preview
                    .Append("DRY_RUN：")
                    .Append(isNew ? "新建" : "覆盖")
                    .Append("预览（未写盘），")
                    .Append(lineCount)
                    .Append(" 行/")
                    .Append(byteSize)
                    .Append(" 字节，hash_preview: ")
                    .AppendLine(previewHash);
                if (!isNew)
                {
                    preview.AppendLine("（dry_run 不产生备份；实写时将自动备份原文件。）");
                }

                return Task.FromResult(
                    ToolResult.Ok(preview.ToString(), durationMs: sw.ElapsedMilliseconds)
                );
            }

            // P0-2/P2-2：落盘前备份（覆盖场景；备份失败阻塞）
            string? backupShown = null;
            if (!isNew)
            {
                try
                {
                    var (bakPath, _, _) = BackupStore.WriteBackup(
                        fullPath,
                        context.DataRoot,
                        context.WorkspaceId,
                        context.SessionId,
                        "write_file"
                    );
                    if (bakPath != null)
                    {
                        backupShown = GetBackupDisplay(context.DataRoot, bakPath);
                    }
                }
                catch (Exception ex)
                {
                    return Task.FromResult(
                        ToolResult.Fail(
                            $"备份失败，写入已中止以防无退路覆盖：{ex.Message}。",
                            durationMs: sw.ElapsedMilliseconds
                        )
                    );
                }
            }

            try
            {
                string? dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                FileToolShared.AtomicWriteAllText(fullPath, payload, encoding, preamble);
            }
            catch (Exception ex)
            {
                return Task.FromResult(
                    ToolResult.Fail($"文件写入失败：{ex.Message}。", durationMs: sw.ElapsedMilliseconds)
                );
            }

            int finalLines = string.IsNullOrEmpty(payload)
                ? 0
                : payload.Replace("\r\n", "\n").Split('\n').Length;
            long byteSizeFinal = new FileInfo(fullPath).Length;
            string display = PathSafetyValidator.GetWorkspaceRelativePath(workspaceRoot, fullPath);
            string action = isNew ? "已创建新文件" : "已覆盖文件";
            string finalHash;
            try
            {
                finalHash = FileToolShared.ComputeHash(File.ReadAllBytes(fullPath));
            }
            catch
            {
                finalHash =
                    detected != null
                        ? FileToolShared.ComputeTextHash(payload, detected)
                        : "unknown";
            }

            var sb = new StringBuilder();
            sb.Append(action)
                .Append(" '")
                .Append(display)
                .Append("'：")
                .Append(finalLines)
                .Append(" 行 / ")
                .Append(byteSizeFinal)
                .Append(" 字节")
                .Append(" (Encoding: ")
                .Append(encodingLabel)
                .Append(", LineEndings: ")
                .Append(newLineLabel)
                .Append(", hash: ")
                .Append(finalHash);
            if (backupShown != null)
            {
                sb.Append(", backup: ").Append(backupShown);
            }

            sb.Append(')');

            var ok = ToolResult.Ok(sb.ToString(), durationMs: sw.ElapsedMilliseconds);
            ok.FileBytes = byteSizeFinal;
            // C. 普通全量/票据重放成功后：清同文件其他残票，防旧票据复活。
            if (!isNew)
            {
                try
                {
                    PendingOverwriteStore.InvalidateByFile(fullPath);
                }
                catch { }
            }
            return Task.FromResult(ok);
        }
        catch (Exception ex)
        {
            return Task.FromResult(
                ToolResult.Fail(
                    $"write_file 执行异常：{ex.Message}。请修正参数后重试。",
                    durationMs: sw.ElapsedMilliseconds
                )
            );
        }
        finally
        {
            sw.Stop();
        }
    }

    /// <summary>票据格式守卫：wpend_ + 16 位 hex（快速拒绝拼写错 token，不碰字典）。</summary>
    internal static bool IsTicketFormatValid(string? token)
    {
        string t = (token ?? string.Empty).Trim();
        if (!t.StartsWith(PendingOverwriteStore.TokenPrefix, StringComparison.Ordinal))
        {
            return false;
        }
        string tail = t.Substring(PendingOverwriteStore.TokenPrefix.Length);
        if (tail.Length != 16)
        {
            return false;
        }
        foreach (char c in tail)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex)
            {
                return false;
            }
        }
        return true;
    }

    private static string NormalizeHash(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring("sha256:".Length).Trim();
        }

        return trimmed;
    }

    private static string GetBackupDisplay(string dataRoot, string bakAbsPath)
    {
        try
        {
            string root = string.IsNullOrWhiteSpace(dataRoot)
                ? Path.GetTempPath()
                : Path.GetFullPath(dataRoot);
            string rel = Path.GetRelativePath(root, bakAbsPath);
            if (!rel.StartsWith("..", StringComparison.Ordinal))
            {
                return rel;
            }
        }
        catch { }

        return bakAbsPath;
    }

    /// <summary>
    /// 解析新建文件的目标换行：显式 eol 优先；auto 时扫描工作区样本或读 .gitattributes，兜底 CRLF。
    /// </summary>
    internal static string ResolveEolForNewFile(
        string? eolArg,
        string workspaceRoot,
        FileToolShared.DetectedText? detected
    )
    {
        if (detected != null)
        {
            return detected.NewLine;
        }

        string requested = string.IsNullOrWhiteSpace(eolArg)
            ? "auto"
            : eolArg!.Trim().ToLowerInvariant();
        switch (requested)
        {
            case "crlf":
                return "\r\n";
            case "lf":
                return "\n";
            case "cr":
                return "\r";
            default:
                string fromWorkspace = DetectWorkspaceEol(workspaceRoot);
                return string.IsNullOrEmpty(fromWorkspace) ? "\r\n" : fromWorkspace;
        }
    }

    /// <summary>
    /// 采样工作区文本文件推断主流换行；样本上限受控，无法判定返回空串交给调用方兜底。
    /// </summary>
    private static string DetectWorkspaceEol(string workspaceRoot)
    {
        const int SampleLimit = 64;
        string fromAttributes = ReadEolFromGitAttributes(workspaceRoot);
        if (!string.IsNullOrEmpty(fromAttributes))
        {
            return fromAttributes;
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            return string.Empty;
        }

        string[] extensions = new[] { ".cs", ".ts", ".tsx", ".js", ".jsx", ".vue", ".json", ".py" };
        int sampled = 0;
        int crlf = 0;
        int lf = 0;
        int cr = 0;
        try
        {
            foreach (
                string file in Directory.EnumerateFiles(
                    workspaceRoot,
                    "*",
                    SearchOption.TopDirectoryOnly
                )
            )
            {
                if (sampled >= SampleLimit)
                {
                    break;
                }

                string ext = Path.GetExtension(file);
                if (Array.IndexOf(extensions, ext) < 0 || FileToolShared.LooksBinary(file))
                {
                    continue;
                }

                string text;
                try
                {
                    text = File.ReadAllText(file);
                }
                catch
                {
                    continue;
                }

                var profile = FileToolShared.EolProfile.Of(text);
                if (profile.Crlf + profile.BareLf + profile.BareCr == 0)
                {
                    continue;
                }

                sampled++;
                crlf += profile.Crlf;
                lf += profile.BareLf;
                cr += profile.BareCr;
            }
        }
        catch
        {
            return string.Empty;
        }

        if (sampled == 0)
        {
            return string.Empty;
        }

        return crlf >= lf && crlf >= cr
            ? "\r\n"
            : lf >= cr
                ? "\n"
                : "\r";
    }

    /// <summary>
    /// 读取仓库根 .gitattributes 的全局 eol= 约定；只认作用于全部文本的规则，避免误伤例外文件。
    /// </summary>
    private static string ReadEolFromGitAttributes(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return string.Empty;
        }

        string path = Path.Combine(workspaceRoot, ".gitattributes");
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                // 只解析 "* text=auto eol=..." 这类全局规则；带具体 glob 的例外跳过。
                if (!line.StartsWith("* ", StringComparison.Ordinal))
                {
                    continue;
                }

                int idx = line.IndexOf("eol=", StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                    continue;
                }

                string value = line.Substring(idx + "eol=".Length).Trim();
                if (value.StartsWith("crlf", StringComparison.OrdinalIgnoreCase))
                {
                    return "\r\n";
                }

                if (value.StartsWith("lf", StringComparison.OrdinalIgnoreCase))
                {
                    return "\n";
                }

                if (value.StartsWith("cr", StringComparison.OrdinalIgnoreCase))
                {
                    return "\r";
                }
            }
        }
        catch
        {
            return string.Empty;
        }

        return string.Empty;
    }
}
