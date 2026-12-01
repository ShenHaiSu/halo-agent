"""ping 桥方法：回显消息并带上宿主环境信息，用于验证 invokePluginMethod 链路。

用法（由宿主调用）：
    HALO_PLUGIN_ARGS='{"message":"hi"}' python tools/ping.py
输出：
    {"ok":true,"method":"ping","message":"hi","python":"3.11.4","cwd":"..."}
"""

import os
import sys

import _plugin_io as io


def main():
    args = io.read_args()
    message = io.optional_text(args, "message", "") or "(空消息)"
    io.emit(
        {
            "ok": True,
            "method": "ping",
            "message": message,
            "python": sys.version.split()[0],
            "cwd": os.getcwd(),
        }
    )


if __name__ == "__main__":
    io.run(main)