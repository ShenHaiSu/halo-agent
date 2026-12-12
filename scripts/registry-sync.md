# scripts/registry-sync.md

# 服务注册表同步运行维手册

本文档说明 `scripts/` 下三条维护脚本的职责、缺省值来源、运行方式、门禁与回退流程。所有脚本均位于仓库根 `scripts/`，可在 `develop/` 目录下直接运行。

## 1. 概览

| 脚本 | 用途 | 类型 | 缺省输入 | 缺省输出 |
| --- | --- | --- | --- | --- |
| `shared.js` | 共享基础：工作区根定位、包名派生默认值、CLI/IO 工具 | CommonJS | — | — |
| `analyze-requests.mjs` | 请求追踪分析：按状态码/方法/端点/延迟汇总，支持门禁 | ESM (`.mjs`) | `.tmp/<pkgSlug>/requests.ndjson` | 文本 / JSON 报告 |
| `check-perf-regressions.mjs` | 性能回归检查：当前指标 vs 基线，超阈值标记退化 | ESM (`.mjs`) | `.tmp/<pkgSlug>/perf-current.json`<br>基线 `artifacts/<pkgSlug>/perf-baseline.json` | 文本 / JSON 报告 |

`<pkgSlug>` 由 `shared.js` 从最近的 `package.json` `name` 字段派生。当前仓库取自 `src/Web.Client/package.json` 的 `halo-agent-web-client`，故：

- `pkgName` = `halo-agent-web-client`
- `pkgShort` / `pkgSlug` = `web-client`
- 日志前缀 = `[web-client]`
- 缺省输出目录 = `.tmp/web-client`
- 缺注册表名 = `halo-web-client`

可通过环境变量 `HALO_<KEY>` 覆盖任何 `DEFAULTS` 项（如 `HALO_OUT_DIR`、`HALO_TIMEOUT_MS`）。

## 2. 前提条件

- Node.js >= 22（与 `src/Web.Client/package.json` `engines.node` 一致）。
- 在 `develop/` 仓库根下执行，或确保 `git rev-parse --show-toplevel` 能定位到仓库根（`shared.js` 依赖此定位工作区）。

## 3. analyze-requests.mjs —— 请求追踪分析

### 3.1 输入格式

支持以下任一种（自动探测）：

1. **JSONL**（推荐）：每行一条 JSON 对象。
2. **JSON 数组**：`[{...}, {...}]`。
3. **包装对象**：`{ traces: [...] }` 或 `{ requests: [...] }`。

记录字段（别名均可）：

| 语义 | 主字段 | 别名 |
| --- | --- | --- |
| 时间戳 | `ts` | `timestamp`, `time` |
| HTTP 方法 | `method` | `httpMethod` |
| 路径 | `path` | `url`, `route` |
| 状态码 | `statusCode` | `status` |
| 延迟(ms) | `durationMs` | `duration`, `latencyMs` |
| 请求 ID | `requestId` | — |

示例（JSONL）：

```json
{"ts":"2026-12-12T10:00:00Z","method":"GET","path":"/api/v1/turns","statusCode":200,"durationMs":142,"requestId":"req_123","service":"gateway"}
{"ts":"2026-12-12T10:00:01Z","method":"POST","path":"/api/v1/turns","statusCode":500,"durationMs":810,"requestId":"req_124","service":"gateway"}
```

### 3.2 常用命令

```sh
# 分析缺省追踪文件，输出文本报告
node scripts/analyze-requests.mjs

# 指定输入文件，并写入 JSON 报告
node scripts/analyze-requests.mjs --in traces.ndjson --out report.json --format json

# 仅看某端点、某方法、最近一小时的慢请求
node scripts/analyze-requests.mjs --endpoint "/api/v1/turns*" --method POST --since "2026-12-12T09:00:00Z"

# 门禁：错误率超 1% 或 p95 延迟超 500ms 时退出码 1（适合 CI）
node scripts/analyze-requests.mjs --fail-on-error-rate 1 --fail-on-p95 500
```

### 3.3 输出

文本模式打印：总请求数、错误数/错误率、avg/p50/p95/p99/max 延迟、按状态码与方法分布、热门 Top 10 端点。JSON 模式额外输出 `gateFailures` 列表。

### 3.4 退出码

- `0` 分析完成且所有门禁通过（或未设门禁）。
- `1` 输入/解析错误，或 `--fail-on-*` 门禁未通过。

## 4. check-perf-regressions.mjs —— 性能回归检查

### 4.1 指标文件格式

扁平 JSON 对象，键为指标名，值为数字：

```json
// artifacts/web-client/perf-baseline.json（基线，提交到仓库）
{
  "startupTimeMs": 1200,
  "p95LatencyMs": 320,
  "bundleSizeKb": 1850,
  "memoryRssMb": 95
}
```

也支持包装形式 `{ metrics: {...} }`。

### 4.2 常用命令

```sh
# 对比当前运行结果与基线，阈值 ±5%
node scripts/check-perf-regressions.mjs

# 指定当前/基线文件，自定义阈值，仅检查两个指标
node scripts/check-perf-regressions.mjs \
  --current .tmp/web-client/perf-current.json \
  --baseline artifacts/web-client/perf-baseline.json \
  --threshold 3 \
  --metric startupTimeMs,p95LatencyMs

# CI 门禁：发现退化即退出码 1
node scripts/check-perf-regressions.mjs --fail-on-regression
```

### 4.3 判定规则

- 退化：`current > baseline * (1 + threshold/100)` → 标记 `REGRESSION`
- 改善：`current < baseline * (1 - threshold/100)` → 标记 `improvement`
- 其余：`stable`
- 任一侧缺失该指标：标记 `missing`

### 4.4 退出码

- `0` 无退化。
- `1` 基线缺失，或 `--fail-on-regression` 且发现退化。

## 5. 基线的建立与更新（注册表同步核心流程）

性能回归检查依赖一份提交到仓库的基线 `artifacts/<pkgSlug>/perf-baseline.json`。建议流程：

1. 在稳定版本（如 `main` / 最近一次发布 tag）上跑一次性能测试，把结果保存为 `perf-current.json`。
2. 将其复制为 `artifacts/<pkgSlug>/perf-baseline.json` 并提交。
3. 每次合入前，在分支上跑性能测试产出新的 `perf-current.json`，执行 `check-perf-regressions.mjs --fail-on-regression`。
4. 如有合理的性能改变（如新特性带来的合理延迟增加），人工确认后更新基线并一并提交。

**基线文件应随代码一起版本控制，不可只存在于本地。**

## 6. 门禁与 CI 集成建议

- `analyze-requests.mjs --fail-on-error-rate <pct> --fail-on-p95 <ms>`：部署后 smoke 测试的请求质量门禁。
- `check-perf-regressions.mjs --fail-on-regression`：性能回归门禁，接入 PR/CI 构建。
- 两脚本均可将报告写入 `--out`，作为构建产物上传。

## 7. 回退与故障排查

| 现象 | 可能原因 | 处理 |
| --- | --- | --- |
| `基线不存在或不可读` | `artifacts/<pkgSlug>/perf-baseline.json` 缺失 | 先按 §5 生成并提交基线；或用 `--baseline` 指定临时基线 |
| `当前指标不存在` | 本次运行未产出 `perf-current.json` | 确认性能测试已跑并写入缺省路径，或用 `--current` 指定 |
| 追踪文件为空 / 解析 0 条 | 路径错误、或文件非 JSONL/JSON | 检查 `--in` 路径与文件格式（见 §3.1） |
| 包名派生不符合预期 | 未找到 `package.json` 或 `name` 字段缺失 | 确认在 `develop/` 下运行；或设 `HALO_PKG_NAME`（`shared.js` 读取 `name` 后可扩展） |

如需临时改用其它包名作默认前缀，可在运行前设置环境变量，或直接在命令里通过 `--in` / `--baseline` / `--current` 显式指定路径（优先级高于缺省值）。

## 8. 变更记录

- 初版：引入 `shared.js`、`analyze-requests.mjs`、`check-perf-regressions.mjs` 与本运行维文档。
