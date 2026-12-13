# demo-toolbox 示例插件

演示「工具 + 桥方法 + 权限声明」的完整可运行示例。所有能力都由本地 Python 脚本真实实现（仅标准库，无第三方依赖）。

## 能力清单

| 类型 | 对外名 | 命令 | 说明 |
|---|---|---|---|
| 工具 | `plugin_demo-toolbox_echo` | `python tools/echo.py` | 回显 `text`，并返回字符数 |
| 工具 | `plugin_demo-toolbox_word-count` | `python tools/word_count.py` | 统计 `text` 的行数 / 词数 / 字符数 / 非空白字符数 |
| 桥方法 | `demo-toolbox.ping` | `python tools/ping.py` | 回显 `message`，并返回 Python 版本与当前工作目录 |

工具 `exposure` 均为 `hidden`：默认不进模型声明，需用户点名调用，符合「默认不生效」。

## 参数怎么传进脚本

宿主在插件目录内执行命令，归一化后的参数通过环境变量 `HALO_PLUGIN_ARGS` 传入（JSON 字符串），
脚本从 stdout 输出 JSON 结果。示例中的 `tools/_plugin_io.py` 封装了这套约定：

- `read_args()` 读取参数对象；
- `require_text(args, "text")` 取必填字符串，缺失时抛 `ValueError`；
- `emit(payload)` 输出单行 JSON；
- `run(main)` 统一兜底，把任何异常转成「非 0 退出码 + stderr 说明」，不泄露 traceback。

## 人工测试步骤

1. 把本目录压缩为 `demo-toolbox.zip`（zip 根目录直接放 `plugin.json`）。
2. 打开「设置与诊断中心 → 插件」→「安装插件」→ 选该 zip。
3. 确认弹窗应显示：能力（工具/桥方法）、权限（读取工作区文件）、将执行的命令（三条 `python tools/*.py`）。
4. 点「确认安装」→ 列表出现 `Demo Toolbox`，状态「已停用」。
5. 打开开关 → 点「详情」，工具对外名如上表。
6. 让模型点名调用 `plugin_demo-toolbox_echo`，参数 `{"text":"hi"}` → 返回 `{"ok":true,"tool":"echo","text":"hi","length":2}`。
7. 调用 `plugin_demo-toolbox_word-count`，参数 `{"text":"hello 世界  from halo"}` → 返回 `words=4, chars=19`。
8. 前端控制台执行 `window.hostBridge.invokePluginMethod('demo-toolbox.ping', '{"message":"hi"}')` → 返回成功信封。
9. 关闭开关或「卸载」：能力与 schema 成对撤销；卸载会留下 `.deleted-时间.bak` 备份。

## 前置依赖

- 需要本机安装 Python 3（`python` 或 `py` 在 PATH 中）。未安装时安装确认弹窗会给出与 `exec_command` 一致的引导文案。
- 若你的环境把 Python 装在自定义路径，可在设置中心配置 Python 路径后重启宿主。

## 说明

- `permissions` 声明了 `workspace.read`，用于演示确认弹窗的权限展示；示例脚本本身不读写工作区文件。
- 插件数据本地保存，不做上报。
- 脚本目录下的 `_plugin_io.py` 以下划线开头，表示它是内部共用模块，不是可单独调用的能力。