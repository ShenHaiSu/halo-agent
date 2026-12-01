"""echo 工具：回显传入的文本。

用法（由宿主调用）：
    HALO_PLUGIN_ARGS='{"text":"hi"}' python tools/echo.py
输出：
    {"ok":true,"tool":"echo","text":"hi","length":2}
"""

import _plugin_io as io


def main():
    args = io.read_args()
    text = io.require_text(args, "text")
    io.emit({"ok": True, "tool": "echo", "text": text, "length": len(text)})


if __name__ == "__main__":
    io.run(main)