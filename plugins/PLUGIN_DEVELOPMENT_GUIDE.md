# Halo-Agent 插件开发规范

> 适用版本：宿主 `0.6.10` 及以上（`minHostVersion` 可声明更高要求）。
> 本规范是插件作者的唯一入口：目录结构、清单字段、能力声明、权限、调试与发布一次讲清。
> 架构与内核约束见仓库根 `docs/CEFSHARP_ARCHITECTURE_STANDARD.md`（下称「宪章」）。

---

## 1. 一分钟最小示例

```
my-plugin/
  plugin.json          # 必需：清单
  tools/               # 可选：能力实现脚本
  ui/                  # 可选：界面资源（仅 sandboxed 插件）
```

`plugin.json`：

```json
{
  "id": "my-plugin",
  "name": "My Plugin",
  "version": "0.1.0",
  "description": "最小示例：一个回显工具",
  "kind": "trusted",
  "capabilities": {
    "tools": [
      {
        "name": "echo",
        "description": "回显文本",
        "parametersJson": "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"],\"additionalProperties\":false}",
        "exposure": "hidden"
      }
    ],
    "bridgeMethods": [],
    "ui": []
  },
  "permissions": [],
  "minHostVersion": "0.6.10"
}
```

把目录放进数据根的 `plugins/` 下（默认 `C:\HaloAgentData\plugins\`），重启宿主或点面板「刷新」，即可在「设置与诊断中心 → 插件」看到它。

---

## 2. 安装方式

| 方式 | 操作 | 说明 |
|---|---|---|
| 面板安装（推荐） | 插件页 → 「安装插件」→ 选 zip 包 → 核对权限/命令 → 确认 | 安装包为 zip 时自动解包；默认停用 |
| 手动放置 | 把目录复制到 `<DataRoot>/plugins/<id>/` | 目录名必须等于清单 `id` |
| 卸载 | 面板「卸载」 | 目录备份为 `<id>.deleted-<时间>.bak` 后移除 |

**安装包结构**：zip 根目录直接放 `plugin.json`，或只包一层唯一顶层目录（自动剥离）。禁止包含 `..`、绝对路径、盘符条目，条目数与解压体积超上限会被拒绝。

---

## 3. 清单字段（`plugin.json`）

| 字段 | 类型 | 必填 | 约束 |
|---|---|---|---|
| `id` | string | 是 | 2~48 位 `[a-z0-9-]`，字母/数字开头，**必须与目录名一致** |
| `name` | string | 是 | ≤80 字 |
| `version` | string | 是 | 语义化 `MAJOR.MINOR.PATCH` |
| `description` | string | 否 | ≤200 字 |
| `kind` | string | 否 | `trusted`（默认）或 `sandboxed` |
| `capabilities` | object | 是 | 见 §4 |
| `permissions` | string[] | 否 | 见 §5 |
| `minHostVersion` | string | 否 | 语义化版本，高于当前宿主会被拒绝加载 |

失败隔离：坏清单只让该插件进入 `error` 状态并记录日志，**不影响宿主启动与其它插件**。

---

## 4. 三类能力声明

### 4.1 工具（`capabilities.tools[]`）

| 字段 | 说明 |
|---|---|
| `name` | 工具短名，最终对外名为 `plugin_<id>_<name>` |
| `description` | 给模型看的能力说明 |
| `parametersJson` | JSON Schema 字符串，必须是**顶层 object**：`properties` + `required` + 基础类型（`string`/`integer`/`number`/`boolean`/`array`/`object`） |
| `exposure` | `hidden`（默认，不进模型声明，需点名调用）或 `direct`（进声明） |
| `command` | 可选。留空 = 纯声明式能力，宿主原样回显归一化参数（便于联调）；填写则在插件目录内执行该命令 |

命令通过环境变量 `HALO_PLUGIN_ARGS` 接收归一化后的参数 JSON，**不要**用 shell 拼接参数。

命令在插件目录内执行，首 token 限 `python` / `py` / `python3` / `node` / `cmd` / `echo`；
其余可执行文件会被拒绝执行（返回 `PLUGIN_PERMISSION_DENIED`）。

脚本侧推荐约定（可直接照抄 `demo-toolbox/tools/_plugin_io.py`）：

| 约定 | 说明 |
|---|---|
| 参数读取 | 从 `HALO_PLUGIN_ARGS` 解析 JSON 对象；缺失按空对象处理 |
| 成功输出 | 往 stdout 写**单行 JSON**，便于宿主与前端稳定解析 |
| 失败处理 | 非 0 退出码 + stderr 一行说明；不要抛裸 traceback |
| 退出码 | `0` 成功；非 `0` 宿主映射为 `PLUGIN_EXEC_ERROR` |
| 编码 | 宿主已注入 `PYTHONIOENCODING=utf-8` / `PYTHONUTF8=1`，脚本无需自行处理 |

最小脚本骨架：

```python
import json, os, sys

def main():
    raw = (os.environ.get("HALO_PLUGIN_ARGS") or "").strip()
    args = json.loads(raw) if raw else {}
    text = args.get("text")
    if not isinstance(text, str) or not text.strip():
        sys.stderr.write("缺少必需参数 'text'\n")
        sys.exit(1)
    sys.stdout.write(json.dumps({"ok": True, "text": text}, ensure_ascii=False) + "\n")

if __name__ == "__main__":
    main()
```

### 4.2 桥方法（`capabilities.bridgeMethods[]`）

| 字段 | 说明 |
|---|---|
| `method` | 方法短名，对外名为 `<id>.<method>` |
| `parametersJson` | 同上，顶层 object schema |
| `command` | 可选，语义同工具 |

前端统一经 `invokePluginMethod('<id>.<method>', argsJson)` 调用，不占用 `window.hostBridge` 一等公民位置（宪章 §4）。

### 4.3 界面（`capabilities.ui[]`）

| 字段 | 说明 |
|---|---|
| `slot` | 目前只支持 `plugin-panel` |
| `entry` | 相对路径，如 `ui/panel.js`；禁止 `..`、绝对路径、盘符；扩展名限 `.js/.mjs/.ts/.vue` |

界面只在插件**已启用且 `kind=sandboxed`** 时于详情弹窗的插件面板槽位懒加载；插件与后端交互只经 `invokePluginMethod`。

---

## 5. 权限枚举

| 权限 | 含义 | 何时校验 |
|---|---|---|
| `workspace.read` | 读取工作区文件 | 工具参数含路径类键时 |
| `workspace.write` | 写入工作区文件 | 同上 |
| `network.outbound` | 发起出站网络请求 | 执行前提示 + 日志 |
| `secret.use` | 使用已配置凭据 | 凭据注入前 |
| `ui.render` | 渲染界面组件 | 加载组件前 |

未在清单声明却实际使用的能力会被拒绝，并返回结构化错误码（如 `PLUGIN_PERMISSION_DENIED`）。**安装前的确认弹窗会把这些权限与将执行的命令逐条列出**，请如实告知用户。

---

## 6. `kind` 怎么选

| kind | 执行方式 | 适用 |
|---|---|---|
| `trusted` | 宿主进程内按 `command` 直接执行 | 你自己编写、来源可信的插件 |
| `sandboxed` | 独立子进程 + 回环 JSON 帧通信，崩溃不影响宿主 | 第三方来源、需要更强隔离 |

诚实边界：`trusted` 插件本质等同「用户主动安装的外部程序」，宿主无法保证其行为；安全目标是「不因插件崩溃宿主或泄漏凭据」，不是「完全阻拦恶意代码」。

---

## 7. 凭据与隐私

- 凭据由宿主 DPAPI 加密落盘（`installed.json`），前端只见掩码与「是否已配置」。
- 插件输出会经脱敏（Bearer / `sk-` / AKIA 等模式）后再回模型与前端。
- **插件数据全部本地保存，宿主不做任何上报**；需要网络的插件必须声明 `network.outbound`。

---

## 8. 错误码（前端可预期）

| 码 | 场景 |
|---|---|
| `INVALID_ARGS` | 参数缺失或校验失败 |
| `PLUGIN_NOT_FOUND` | id 不存在 |
| `PLUGIN_DISABLED` | 插件未启用仍调用 |
| `PLUGIN_METHOD_NOT_FOUND` | 桥方法未注册 |
| `PLUGIN_PERMISSION_DENIED` | 权限不足 |
| `PLUGIN_TIMEOUT` / `CANCELLED` | 超时 / 取消 |
| `PLUGIN_HOST_CRASHED` | 沙箱子进程退出（宿主不受影响） |
| `PLUGIN_PACKAGE_INVALID` | 安装包结构或清单不合法 |
| `PLUGIN_ALREADY_INSTALLED` | 同 id 已安装 |

---

## 9. 调试清单

1. 面板「插件」页能看到条目，状态为「已停用」→ 清单被成功解析。
2. 状态 `error` → 展开错误详情，常见原因：id 与目录名不一致、版本非语义化、`minHostVersion` 过高、`parametersJson` 非顶层 object。
3. 打开开关 → 详情里能看到工具对外名 `plugin_<id>_<name>`。
4. 让模型点名调用该工具；参数缺失应被校验拦下（与内置工具一致）。
5. 依赖 `python`/`node` 的插件：若安装确认弹窗提示「未检测到运行时」，请先安装对应运行时并重启宿主。

---

## 10. 发布前自检

- [ ] `id` 与目录名一致，版本号语义化
- [ ] `parametersJson` 均为顶层 object schema，坏能力已被移除
- [ ] `permissions` 只声明真正需要的项
- [ ] `exposure` 默认 `hidden`（除非确需进模型声明）
- [ ] 无明文密钥；需要凭据的走 `secret.use`
- [ ] 图标用 SVG，不用 Emoji 功能图标（宪章 §6.5）
- [ ] 界面资源只走 `plugin-panel` 槽位与相对路径
- [ ] 已用「安装插件」流程与人工点名调用各验证一次

---

## 11. 示例插件

仓库 `plugins/` 目录下提供两个可直接测试的示例：

| 目录 | 演示内容 |
|---|---|
| `hello-world/` | 最小声明式链路：发现→启用→调用→停用撤销（无外部命令） |
| `demo-toolbox/` | **真实可执行**：两个 Python 工具 + 一个 Python 桥方法 + 权限声明 + 依赖提示 |

`demo-toolbox` 的能力都由脚本真实实现，适合验证「命令是否真的跑通」：

| 能力 | 命令 | 验证点 |
|---|---|---|
| `plugin_demo-toolbox_echo` | `python tools/echo.py` | 回显文本 + 字符数 |
| `plugin_demo-toolbox_word-count` | `python tools/word_count.py` | 中英混排的行/词/字符统计 |
| `demo-toolbox.ping` | `python tools/ping.py` | `invokePluginMethod` 链路 + 环境信息 |

把任一目录压缩为 zip，用面板「安装插件」走一遍，即可验证本地安装与确认 UX。
`demo-toolbox` 需要本机有 Python 3；缺运行时会在确认弹窗给出提示。