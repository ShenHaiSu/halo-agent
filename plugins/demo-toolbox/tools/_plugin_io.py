"""插件脚本共用 IO 助手。

宿主调用约定（与 TrustedPluginExecutor 一致）：
- 工作目录 = 插件目录，命令由 cmd.exe 执行；
- 归一化后的参数以 JSON 字符串放在环境变量 HALO_PLUGIN_ARGS；
- stdout 作为能力输出（宿主会再做脱敏与长度守卫）；
- 失败以非 0 退出码 + stderr 说明，宿主映射为 PLUGIN_EXEC_ERROR。

同目录脚本可直接 import 本模块（python 会把脚本所在目录放进 sys.path）。
"""

import json
import os
import sys

ARGS_ENV = "HALO_PLUGIN_ARGS"


def read_args():
    """读取并解析宿主传入的参数对象；缺失返回空字典。"""
    raw = (os.environ.get(ARGS_ENV) or "").strip()
    if not raw:
        return {}
    try:
        parsed = json.loads(raw)
    except ValueError:
        raise ValueError("参数不是合法 JSON：%s" % raw)
    if not isinstance(parsed, dict):
        raise ValueError("参数必须是 JSON 对象，实际是 %s" % type(parsed).__name__)
    return parsed


def require_text(args, key):
    """取出必填的非空字符串参数。"""
    value = args.get(key)
    if not isinstance(value, str) or not value.strip():
        raise ValueError("缺少必需参数 '%s'（要求非空字符串）" % key)
    return value


def optional_text(args, key, default=""):
    """取出可选字符串参数；类型不对时回退默认值。"""
    value = args.get(key)
    return value if isinstance(value, str) else default


def emit(payload):
    """把结果以 JSON 写到 stdout（单行，避免宿主帧解析歧义）。"""
    sys.stdout.write(json.dumps(payload, ensure_ascii=False))
    sys.stdout.write("\n")
    sys.stdout.flush()


def fail(message):
    """以非 0 退出码结束，错误说明走 stderr。"""
    sys.stderr.write(str(message) + "\n")
    sys.stderr.flush()
    sys.exit(1)


def run(main):
    """统一入口：捕获参数/业务异常并转成结构化失败，避免裸 traceback。"""
    try:
        main()
    except ValueError as exc:
        fail(str(exc))
    except Exception as exc:  # 兜底：任何未预期异常都不外泄 traceback
        fail("插件脚本异常：%s: %s" % (type(exc).__name__, exc))