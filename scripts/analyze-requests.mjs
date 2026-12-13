// scripts/analyze-requests.mjs
// 请求追踪分析工具。
//
// 读取请求追踪记录（JSONL / JSON 数组 / {traces: []}），按状态码、方法、端点、
// 延迟分布做汇总，输出文本报告或 JSON 报告，并可按错误率 / p95 延迟设门禁。
//
// 输入记录示例（每行一条 JSON）：
//   {"ts":"2026-12-12T10:00:00Z","method":"GET","path":"/api/v1/turns","statusCode":200,"durationMs":142,"requestId":"req_123","service":"gateway"}
// 字段别名：path/url/route，statusCode/status，durationMs/duration/latencyMs
//
// 用法：
//   node scripts/analyze-requests.mjs [--in <trace.ndjson>] [--out <report>] [--format text|json]
//       [--since <ISO>] [--until <ISO>] [--endpoint <glob>] [--method <GET|POST>]
//       [--status <200>] [--min-duration <ms>]
//       [--fail-on-error-rate <pct>] [--fail-on-p95 <ms>]
//
// 缺省输入：<workspace>/.tmp/<pkgSlug>/requests.ndjson（来自 shared.js 的包名派生默认值）
// 退出码：0 = 分析完成；1 = 输入/解析错误或门禁未通过

import { join, dirname } from 'node:path';
import { readFileSync, existsSync, writeFileSync, mkdirSync } from 'node:fs';

import shared from './shared.js';

const { log, info, warn, error, fail, DEFAULTS, parseArgs } = shared;

const SPEC = {
  in: { type: 'string', default: null, alias: ['i'] },
  out: { type: 'string', default: null, alias: ['o'] },
  format: { type: 'string', default: 'text', alias: ['f'] },
  since: { type: 'string', default: null },
  until: { type: 'string', default: null },
  endpoint: { type: 'string', default: null },
  method: { type: 'string', default: null },
  status: { type: 'string', default: null },
  'min-duration': { type: 'string', default: null },
  'fail-on-error-rate': { type: 'string', default: null },
  'fail-on-p95': { type: 'string', default: null },
};

function normPath(p) {
  return String(p || '').replace(/\\/g, '/');
}

function entryField(e, ...names) {
  for (const n of names) {
    if (e[n] !== undefined && e[n] !== null) return e[n];
  }
  return undefined;
}

function parseTs(v) {
  if (v == null) return null;
  const d = typeof v === 'number' ? new Date(v) : new Date(String(v));
  return isNaN(d.getTime()) ? null : d.getTime();
}

function loadTrace(inPath) {
  if (!existsSync(inPath)) return [];
  const text = readFileSync(inPath, 'utf8');
  const trimmed = text.trim();
  if (!trimmed) return [];
  // 先尝试整体 JSON（数组或 {traces: []} / {requests: []}）
  try {
    const v = JSON.parse(trimmed);
    if (Array.isArray(v)) return v;
    if (v && Array.isArray(v.traces)) return v.traces;
    if (v && Array.isArray(v.requests)) return v.requests;
    return [v];
  } catch (_) {
    // JSONL：逐行解析，损坏行跳过
    const rows = [];
    for (const line of trimmed.split(/\r?\n/)) {
      const t = line.trim();
      if (!t) continue;
      try { rows.push(JSON.parse(t)); } catch (_) { /* skip */ }
    }
    return rows;
  }
}

function percentile(sorted, p) {
  if (!sorted.length) return 0;
  const rank = (p / 100) * (sorted.length - 1);
  const lo = Math.floor(rank);
  const hi = Math.ceil(rank);
  if (lo === hi) return sorted[lo];
  return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
}

function globToRegex(glob) {
  let re = '';
  for (const ch of glob) {
    if (ch === '*') re += '.*';
    else if (ch === '?') re += '.';
    else if ('.+^$()[]{}|\\'.includes(ch)) re += '\\' + ch;
    else re += ch;
  }
  return `^${re}$`;
}

function main() {
  const args = parseArgs(process.argv, SPEC);
  const inPath = args.in || join(DEFAULTS.workspaceRoot, '.tmp', DEFAULTS.pkgSlug, 'requests.ndjson');

  let entries;
  try {
    entries = loadTrace(inPath);
  } catch (e) {
    fail(1, `无法读取追踪文件 ${inPath}: ${e.message}`);
  }

  const since = args.since ? parseTs(args.since) : null;
  const until = args.until ? parseTs(args.until) : null;
  const endpointRe = args.endpoint ? new RegExp(globToRegex(args.endpoint), 'i') : null;
  const method = args.method ? String(args.method).toUpperCase() : null;
  const status = args.status ? Number(args.status) : null;
  const minDuration = args['min-duration'] ? Number(args['min-duration']) : null;

  const filtered = entries.filter((e) => {
    const t = parseTs(entryField(e, 'ts', 'timestamp', 'time'));
    if (t == null) return true;
    if (since != null && t < since) return false;
    if (until != null && t > until) return false;
    const p = normPath(entryField(e, 'path', 'url', 'route'));
    if (endpointRe && !endpointRe.test(p)) return false;
    if (method && String(entryField(e, 'method', 'httpMethod')).toUpperCase() !== method) return false;
    if (status != null && Number(entryField(e, 'statusCode', 'status')) !== status) return false;
    const dur = Number(entryField(e, 'durationMs', 'duration', 'latencyMs') || 0);
    if (minDuration != null && dur < minDuration) return false;
    return true;
  });

  const total = filtered.length;
  const byStatus = {};
  const byMethod = {};
  const byEndpoint = {};
  const durations = [];
  let errors = 0;

  for (const e of filtered) {
    const sc = Number(entryField(e, 'statusCode', 'status') || 0);
    const m = String(entryField(e, 'method', 'httpMethod') || 'UNKNOWN').toUpperCase();
    const p = normPath(entryField(e, 'path', 'url', 'route') || '-');
    const dur = Number(entryField(e, 'durationMs', 'duration', 'latencyMs') || 0);
    byStatus[sc] = (byStatus[sc] || 0) + 1;
    byMethod[m] = (byMethod[m] || 0) + 1;
    byEndpoint[p] = (byEndpoint[p] || 0) + 1;
    durations.push(dur);
    if (sc >= 400 || sc === 0) errors++;
  }

  durations.sort((a, b) => a - b);
  const p50 = percentile(durations, 50);
  const p95 = percentile(durations, 95);
  const p99 = percentile(durations, 99);
  const max = durations.length ? durations[durations.length - 1] : 0;
  const avg = durations.length ? durations.reduce((a, b) => a + b, 0) / durations.length : 0;
  const errorRate = total ? (errors / total) * 100 : 0;

  const topEndpoints = Object.entries(byEndpoint)
    .sort((a, b) => b[1] - a[1])
    .slice(0, 10)
    .map(([path, count]) => ({ path, count }));

  const report = {
    generatedAt: new Date().toISOString(),
    input: inPath,
    total,
    errorRate: Math.round(errorRate * 100) / 100,
    errors,
    latencyMs: {
      p50: Math.round(p50),
      p95: Math.round(p95),
      p99: Math.round(p99),
      avg: Math.round(avg),
      max: Math.round(max),
    },
    byStatus,
    byMethod,
    topEndpoints,
  };

  const gateFailures = [];
  if (args['fail-on-error-rate'] != null && errorRate > Number(args['fail-on-error-rate'])) {
    gateFailures.push(`errorRate ${errorRate.toFixed(2)}% > ${args['fail-on-error-rate']}%`);
  }
  if (args['fail-on-p95'] != null && p95 > Number(args['fail-on-p95'])) {
    gateFailures.push(`p95 latency ${Math.round(p95)}ms > ${args['fail-on-p95']}ms`);
  }

  const format = String(args.format).toLowerCase();
  if (format === 'json') {
    console.log(JSON.stringify({ report, gateFailures }, null, 2));
  } else {
    log(`请求追踪分析报告（输入：${inPath}）`);
    log(`  总请求数：${total}`);
    log(`  错误数：${errors}，错误率：${report.errorRate}%`);
    log(`  延迟(ms)：avg=${report.latencyMs.avg} p50=${report.latencyMs.p50} p95=${report.latencyMs.p95} p99=${report.latencyMs.p99} max=${report.latencyMs.max}`);
    log(`  按状态码：${Object.entries(byStatus).map(([s, c]) => `${s}:${c}`).join(' ')}`);
    log(`  按方法：${Object.entries(byMethod).map(([m, c]) => `${m}:${c}`).join(' ')}`);
    log(`  热门端点：`);
    for (const { path, count } of topEndpoints) log(`    - ${path} x${count}`);
    if (gateFailures.length) {
      error(`门禁未通过：`);
      for (const g of gateFailures) error(`  - ${g}`);
    } else {
      info(`所有门禁通过。`);
    }
  }

  if (args.out) {
    mkdirSync(dirname(args.out), { recursive: true });
    writeFileSync(args.out, JSON.stringify({ report, gateFailures }, null, 2) + '\n', 'utf8');
    info(`报告已写入：${args.out}`);
  }

  if (gateFailures.length) process.exit(1);
}

try {
  main();
} catch (e) {
  error(`异常：${e.message}`);
  process.exit(1);
}
