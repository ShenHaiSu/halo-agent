#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
架构门禁脚本（Stage 2.4）。
只读检查，不修改文件；有命中即非零退出，供 CI/本地 pre-commit 调用。
检查项：
  1. 命名空间纪律：src/HaloAgent.* 禁止出现 namespace Host.Desktop.*
  2. 依赖方向：解析 6 外部 csproj + 宿主 csproj 的 ProjectReference，拦截逆边（环）、外部工程->宿主反向引用、预加空边
  3. 孤儿公开类型：枚举外部工程 public 类型，src/ + tests/ 短名+全限定双查；双零者列单（只报告，不自动判红）
  4. 线缆冻结哨兵：由 BridgeVersionTests 守，本脚本不重复实现
"""
from __future__ import annotations

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "src"
TESTS = ROOT / "tests"

EXTERNAL_PROJECTS = [
    "HaloAgent.Bridge.Contracts",
    "HaloAgent.Core",
    "HaloAgent.Tools",
    "HaloAgent.Infrastructure",
    "HaloAgent.LlmGateway",
    "HaloAgent.Services",
]
HOST_PROJECT = "Host.Desktop"
ALL_PROJECTS = EXTERNAL_PROJECTS + [HOST_PROJECT]

# 豁免台账（脚本内注释字典维护，增删须在 docs/p009/07 分册留痕）：
#   BridgeVersion：测试锚点型，BridgeVersionTests 断言 ProtocolVersion=3 与前端 version.ts 对齐，生产可零引用。
#   解耦完成后豁免台账仅保留测试锚点型条目；新增豁免须经评审登记并注明理由。
EXEMPT_ORPHANS = {
    "BridgeVersion": "测试锚点型：BridgeVersionTests 断言 ProtocolVersion=3 与前端 version.ts 对齐（预期：永久豁免）",
}

failures: list[str] = []
reports: list[str] = []  # 只报告，不计入 failures


def fail(msg: str) -> None:
    failures.append(msg)


def report(msg: str) -> None:
    reports.append(msg)


# ---------------------------------------------------------------- helpers ----

def read_text(path: Path) -> str:
    try:
        return path.read_text(encoding="utf-8", errors="ignore")
    except OSError:
        return ""


def csproj_of(project: str) -> Path:
    return SRC / project / f"{project}.csproj"


def parse_project_references(csproj_path: Path) -> list[str]:
    """返回被引用工程名列表（按目录名/工程名识别）。"""
    text = read_text(csproj_path)
    refs: list[str] = []
    for m in re.finditer(
        r'<ProjectReference\s+Include="\.\\([^\\]+)\\([^\\]+)\.csproj"', text
    ):
        refs.append(m.group(2))
    return refs


def cs_files_of(project: str) -> list[Path]:
    d = SRC / project
    if not d.exists():
        return []
    return sorted(d.rglob("*.cs"))


NAMESPACE_RE = re.compile(r"^\s*namespace\s+([\w.]+)", re.M)

PUBLIC_TYPE_RE = re.compile(
    r"^\s*(?:\[[^\]]*\]\s*)*public\s+(?:abstract\s+|sealed\s+|static\s+|partial\s+)*\s*"
    r"(?:class|interface|struct|enum|record)\s+([A-Za-z_]\w*)",
    re.M,
)


# ---------------------------------------------------------- check 1: ns ----

def check_namespace_discipline() -> None:
    for project in EXTERNAL_PROJECTS:
        for cs in cs_files_of(project):
            text = read_text(cs)
            for m in NAMESPACE_RE.finditer(text):
                ns = m.group(1)
                if ns == "Host.Desktop" or ns.startswith("Host.Desktop."):
                    line = text[: m.start()].count("\n") + 1
                    fail(f"[命名空间纪律] {cs.relative_to(ROOT)}:{line} 外部工程出现借宿主命名空间 {ns}")


# ------------------------------------------------------- check 2: deps -----

def build_reference_graph() -> dict[str, list[str]]:
    graph: dict[str, list[str]] = {p: [] for p in ALL_PROJECTS}
    for project in ALL_PROJECTS:
        cp = csproj_of(project)
        if not cp.exists():
            continue
        for ref in parse_project_references(cp):
            if ref in ALL_PROJECTS:
                graph[project].append(ref)
    return graph


def has_cycle(graph: dict[str, list[str]]) -> bool:
    WHITE, GRAY, BLACK = 0, 1, 2
    color = {p: WHITE for p in graph}

    def dfs(node: str) -> bool:
        color[node] = GRAY
        for nxt in graph.get(node, []):
            if color[nxt] == GRAY:
                return True
            if color[nxt] == WHITE and dfs(nxt):
                return True
        color[node] = BLACK
        return False

    return any(color[p] == WHITE and dfs(p) for p in graph)


def check_dependency_direction(graph: dict[str, list[str]]) -> None:
    # 2a 环（逆边）
    if has_cycle(graph):
        fail(f"[依赖方向] 出现循环依赖：{graph}")

    # 2b 外部工程禁止反向引用宿主
    for project in EXTERNAL_PROJECTS:
        if HOST_PROJECT in graph.get(project, []):
            fail(
                f"[依赖方向] 外部工程 {project} 反向引用宿主 {HOST_PROJECT}，违反单向依赖"
            )

    # 2c 预加空边：A->B 但 A 源码未使用 B 的任何 public 类型/命名空间
    public_types_cache: dict[str, list[str]] = {}
    for project in ALL_PROJECTS:
        public_types_cache[project] = []
        for cs in cs_files_of(project):
            public_types_cache[project].extend(PUBLIC_TYPE_RE.findall(read_text(cs)))

    for a, bs in graph.items():
        a_texts = [read_text(cs) for cs in cs_files_of(a)]
        a_joined = "\n".join(a_texts)
        for b in bs:
            used = False
            b_ns_prefix = f"HaloAgent.{b}." if b != HOST_PROJECT else "Host.Desktop."
            if b_ns_prefix in a_joined:
                used = True
            if not used:
                for t in public_types_cache.get(b, []):
                    if re.search(rf"\b{re.escape(t)}\b", a_joined):
                        used = True
                        break
            if not used:
                fail(
                    f"[依赖方向] 预加空边 {a} -> {b}：{a} 源码未使用 {b} 的任何 public 类型或命名空间，建议删边"
                )


# ------------------------------------------------------- check 3: orphans ----

def check_orphan_public_types() -> None:
    all_src_tests = [cs for p in ALL_PROJECTS for cs in cs_files_of(p)] + sorted(
        TESTS.rglob("*.cs")
    )
    all_text = "\n".join(read_text(cs) for cs in all_src_tests)

    for project in EXTERNAL_PROJECTS:
        for cs in cs_files_of(project):
            for m in PUBLIC_TYPE_RE.finditer(read_text(cs)):
                type_name = m.group(1)
                full_name = f"HaloAgent.{project}.{type_name}"
                if type_name in EXEMPT_ORPHANS:
                    continue
                short_hit = re.search(rf"\b{re.escape(type_name)}\b", all_text) is not None
                full_hit = full_name in all_text
                if not short_hit and not full_hit:
                    report(
                        f"[孤儿公开类型] {cs.relative_to(ROOT)} public {type_name} "
                        f"({full_name}) 在 src/ + tests/ 无生产与测试引用"
                    )


# ------------------------------------------------------------ main ---------

def main() -> int:
    print("[architecture] check-architecture.py starting ...")
    check_namespace_discipline()
    graph = build_reference_graph()
    check_dependency_direction(graph)
    check_orphan_public_types()

    if reports:
        print("[architecture] 报告（不判红）：")
        for r in reports:
            print(f"  - {r}")
    if failures:
        print("[architecture] 架构门禁失败：")
        for f in failures:
            print(f"  - {f}")
        print(f"[architecture] {len(failures)} 失败，{len(reports)} 报告")
        return 1
    print(f"[architecture] all checks passed ({len(reports)} 报告)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
