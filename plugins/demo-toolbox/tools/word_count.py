"""word-count 工具：统计文本的字符数、词数与非空白字符数。

词数口径：按 Unicode 空白切分（中文整段算 1 词，英文按空格分词），
对中英混排给出 line/word/char 三个维度，避免单一口径误导。

用法（由宿主调用）：
    HALO_PLUGIN_ARGS='{"text":"hello 世界"}' python tools/word_count.py
输出：
    {"ok":true,"tool":"word-count","lines":1,"words":2,"chars":8,"charsNoSpaces":7}
"""

import re

import _plugin_io as io

_SPACE_RE = re.compile(r"\s+")


def count(text):
    """返回 (lines, words, chars, chars_no_spaces)。"""
    lines = text.count("\n") + 1 if text else 0
    words = len([w for w in _SPACE_RE.split(text.strip()) if w]) if text.strip() else 0
    chars = len(text)
    chars_no_spaces = len(_SPACE_RE.sub("", text))
    return lines, words, chars, chars_no_spaces


def main():
    args = io.read_args()
    text = io.require_text(args, "text")
    lines, words, chars, chars_no_spaces = count(text)
    io.emit(
        {
            "ok": True,
            "tool": "word-count",
            "lines": lines,
            "words": words,
            "chars": chars,
            "charsNoSpaces": chars_no_spaces,
        }
    )


if __name__ == "__main__":
    io.run(main)