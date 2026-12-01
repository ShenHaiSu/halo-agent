using System.Text.Json;

namespace Host.Desktop.Tools.Validation;

/// <summary>
/// need17-02/05：条件必填（随 mode/action 变化的 required）。
/// - `edit` 分发器：mode=text→old_string/new_string；mode=lines→offset/limit/new_text（mode 缺失按 text）。
/// - `memory_tool`：action=set→name +（body 或 content 二选一，content 是 body 存量别名）。
/// - need22-P0 S3：`skill_tool` create→name+content、update/delete/enable/disable→name；
///   `memory_tool` create→name+body/content、update/delete/enable/disable→name；
///   `goal_tool` add_milestone→title、complete_milestone→milestone。
/// 码复用 MISSING_REQUIRED_PARAM；缺 body 且缺 content 时上报缺失名为 body。
/// </summary>
public static class ConditionalRequired
{
    /// <summary>
    /// 返回指定工具在当前参数下额外要求的必填字段（已去重、保持稳定顺序）。
    /// </summary>
    public static IReadOnlyList<string> GetAdditionalRequired(
        string toolName,
        Dictionary<string, JsonElement> args
    )
    {
        string tool = (toolName ?? string.Empty).Trim();
        if (string.Equals(tool, "write_file", StringComparison.OrdinalIgnoreCase))
        {
            return WriteFileBranch(args);
        }
        if (string.Equals(tool, "edit", StringComparison.OrdinalIgnoreCase))
        {
            return EditBranch(args);
        }
        if (string.Equals(tool, "edit_batch", StringComparison.OrdinalIgnoreCase))
        {
            return EditBatchBranch(args);
        }
        if (string.Equals(tool, "memory_tool", StringComparison.OrdinalIgnoreCase))
        {
            return MemoryBranch(args);
        }
        if (string.Equals(tool, "skill_tool", StringComparison.OrdinalIgnoreCase))
        {
            return SkillBranch(args);
        }
        if (string.Equals(tool, "goal_tool", StringComparison.OrdinalIgnoreCase))
        {
            return GoalBranch(args);
        }
        return Array.Empty<string>();
    }

    /// <summary>
    /// write_file 票据确认免 content：allow_overwrite=true + confirm_token 非空时 content 可缺；
    /// 其余缺 content（仅 missing/null/undefined；空串视为清空语义已提供）追必填。
    /// </summary>
    private static IReadOnlyList<string> WriteFileBranch(Dictionary<string, JsonElement> args)
    {
        bool allow = IsTrue(args, "allow_overwrite");
        bool hasToken = HasNonBlankString(args, "confirm_token");
        if (allow && hasToken)
        {
            return Array.Empty<string>();
        }
        return IsContentProvided(args) ? Array.Empty<string>() : new[] { "content" };
    }

    private static bool IsTrue(Dictionary<string, JsonElement> args, string name)
    {
        return args.TryGetValue(name, out var el)
            && (
                el.ValueKind == JsonValueKind.True
                || (
                    el.ValueKind == JsonValueKind.String
                    && string.Equals(
                        (el.GetString() ?? string.Empty).Trim(),
                        "true",
                        StringComparison.OrdinalIgnoreCase
                    )
                )
            );
    }

    private static bool HasNonBlankString(Dictionary<string, JsonElement> args, string name)
    {
        return args.TryGetValue(name, out var el)
            && el.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(el.GetString());
    }

    private static bool IsContentProvided(Dictionary<string, JsonElement> args)
    {
        // content:"" 视为已提供（清空语义）；仅 missing/null/undefined 算缺失。
        if (!args.TryGetValue("content", out var el))
        {
            return false;
        }
        return el.ValueKind != JsonValueKind.Null && el.ValueKind != JsonValueKind.Undefined;
    }

    private static IReadOnlyList<string> EditBranch(Dictionary<string, JsonElement> args)
    {
        string mode = "text";
        if (args.TryGetValue("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String)
        {
            string m = (modeEl.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            if (m == "lines" || m == "text")
            {
                mode = m;
            }
        }

        return mode == "lines"
            ? new[] { "old_string", "new_string", "offset", "limit", "new_text" }[2..]
            : new[] { "old_string", "new_string" };
    }

    private static IReadOnlyList<string> EditBatchBranch(Dictionary<string, JsonElement> args)
    {
        // Batch items are validated by the handler with indexed error codes;
        // central check keeps only the envelope so deep errors carry edits[i] context.
        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> MemoryBranch(Dictionary<string, JsonElement> args)
    {
        if (
            !args.TryGetValue("action", out var actionEl)
            || actionEl.ValueKind != JsonValueKind.String
        )
        {
            return Array.Empty<string>();
        }
        string act = (actionEl.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        if (
            string.Equals(act, "set", StringComparison.OrdinalIgnoreCase)
            || string.Equals(act, "create", StringComparison.OrdinalIgnoreCase)
        )
        {
            return MemoryBodyRequired(args);
        }
        if (act is "update" or "delete" or "enable" or "disable")
        {
            return IsBlank(args, "name") ? new[] { "name" } : Array.Empty<string>();
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> MemoryBodyRequired(Dictionary<string, JsonElement> args)
    {
        var missing = new List<string>(2);
        if (IsBlank(args, "name"))
        {
            missing.Add("name");
        }
        // body/content 二选一：仅当两者皆空才要求 body（上报名 body，handler 侧同样认 content 别名）。
        if (IsBlank(args, "body") && IsBlank(args, "content"))
        {
            missing.Add("body");
        }
        return missing;
    }

    private static IReadOnlyList<string> SkillBranch(Dictionary<string, JsonElement> args)
    {
        if (
            !args.TryGetValue("action", out var actionEl)
            || actionEl.ValueKind != JsonValueKind.String
        )
        {
            return Array.Empty<string>();
        }
        string act = (actionEl.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        if (string.Equals(act, "create", StringComparison.OrdinalIgnoreCase))
        {
            var missing = new List<string>(2);
            if (IsBlank(args, "name"))
            {
                missing.Add("name");
            }
            if (IsBlank(args, "content"))
            {
                missing.Add("content");
            }
            return missing;
        }
        if (act is "update" or "delete" or "enable" or "disable")
        {
            return IsBlank(args, "name") ? new[] { "name" } : Array.Empty<string>();
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> GoalBranch(Dictionary<string, JsonElement> args)
    {
        if (
            !args.TryGetValue("action", out var actionEl)
            || actionEl.ValueKind != JsonValueKind.String
        )
        {
            return Array.Empty<string>();
        }
        string act = (actionEl.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        if (string.Equals(act, "add_milestone", StringComparison.OrdinalIgnoreCase))
        {
            return IsBlank(args, "title") ? new[] { "title" } : Array.Empty<string>();
        }
        if (string.Equals(act, "complete_milestone", StringComparison.OrdinalIgnoreCase))
        {
            return IsBlank(args, "milestone") ? new[] { "milestone" } : Array.Empty<string>();
        }

        return Array.Empty<string>();
    }

    private static bool IsBlank(Dictionary<string, JsonElement> args, string name)
    {
        if (!args.TryGetValue(name, out var el))
        {
            return true;
        }
        if (el.ValueKind == JsonValueKind.Null || el.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }
        if (el.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(el.GetString()))
        {
            return true;
        }
        return false;
    }
}
