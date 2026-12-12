// scripts/check-perf-regressions.mjs
// 性能回归检查工具。
//
// 将当前运行的性能指标与基线比较，标记超过阈值的退化，并输出报告。
// 指标文件为扁平 JSON（{metric: value}）或 {metrics: {...}}。
//
// 用法：
//   node scripts/check-perf-regressions.mjs [--current <json>] [--baseline <json>]
//       [--out <report>] [--threshold <pct>] [--metric <name>] (可重复，逗号分隔)
//       [--fail-on-regression]
//
// 缺省：current = <workspace>/.tmp/<pkgSlug>/perf-current.json
//       baseline = <workspace>/artifacts/<pkgSlug>/perf-baseline.json
//      （<pkgSlug> 来自 shared.js 的包名派生默认值，当前为 "web-client"）
// 退出码：0 = 无退化；1 = 发现退化且 --fail-on-regression，或基线缺失

import { join, dirname } from 'node:path';
import { readFileSync, existsSync, writeFileSync, mkdirSync } from 'node:fs';

import shared from './shared.js';

const { log, info, warn, fail, DEFAULTS, parseArgs } = shared;

const SPEC = {
  current: { type: 'string', default: null },
  baseline: { type: 'string', default: null },
  out: { type: 'string', default: null },
  threshold: { type: 'string', default: '5' },
  metric: { type: 'string', default: null, alias: ['m'] },
  'fail-on-regression': { type: 'boolean', default: false },
};

function loadMetrics(path) {
  if (!existsSync(path)) return null;
  try {
    const v = JSON.parse(readFileSync(path, 'utf8'));
    if (v && v.metrics && typeof v.metrics === 'object' && !Array.isArray(v.metrics)) return v.metrics;
    if (v && typeof v === 'object' && !Array.isArray(v)) return v;
    return null;
  } catch (e) {
    warn(`无法解析指标文件 ${path}: ${e.message}`);
    return null;
  }
}

function main() {
  const args = parseArgs(process.argv, SPEC);
  const currentPath = args.current || join(DEFAULTS.workspaceRoot, '.tmp', DEFAULTS.pkgSlug, 'perf-current.json');
  const baselinePath = args.baseline || join(DEFAULTS.workspaceRoot, 'artifacts', DEFAULTS.pkgSlug, 'perf-baseline.json');
  const threshold = Number(args.threshold) || 5;
  const onlyMetrics = args.metric
    ? String(args.metric).split(',').map((s) => s.trim()).filter(Boolean)
    : null;

  const baseline = loadMetrics(baselinePath);
  const current = loadMetrics(currentPath);

  if (!baseline) {
    fail(1, `基线不存在或不可读：${baselinePath}（请先生成基线，见 scripts/registry-sync.md）`);
  }
  if (!current) {
    warn(`当前指标不存在：${currentPath}，将仅输出基线快照，不做回归比较。`);
  }

  const names = new Set();
  if (baseline) for (const k of Object.keys(baseline)) names.add(k);
  if (current) for (const k of Object.keys(current)) names.add(k);
  if (onlyMetrics) for (const k of onlyMetrics) names.add(k);

  const results = [];
  let regressions = 0;
  let improvements = 0;

  for (const name of [...names].sort()) {
    if (onlyMetrics && !onlyMetrics.includes(name)) continue;
    const b = baseline ? Number(baseline[name]) : NaN;
    const c = current ? Number(current[name]) : NaN;
    if (!isFinite(b) || !isFinite(c)) {
      results.push({ name, baseline: b, current: c, status: 'missing', changePct: null });
      continue;
    }
    const changePct = b === 0 ? (c === 0 ? 0 : Infinity) : ((c - b) / b) * 100;
    let status = 'stable';
    if (changePct > threshold) {
      status = 'regression';
      regressions++;
    } else if (changePct < -threshold) {
      status = 'improvement';
      improvements++;
    }
    results.push({
      name,
      baseline: b,
      current: c,
      status,
      changePct: changePct === Infinity ? null : Math.round(changePct * 100) / 100,
    });
  }

  const report = {
    generatedAt: new Date().toISOString(),
    baseline: baselinePath,
    current: currentPath,
    thresholdPct: threshold,
    regressions,
    improvements,
    results,
  };

  log(`性能回归检查（阈值 ±${threshold}%）`);
  log(`  基线：${baselinePath}`);
  log(`  当前：${currentPath}`);
  for (const r of results) {
    const mark =
      r.status === 'regression'
        ? 'REGRESSION'
        : r.status === 'improvement'
        ? 'improvement'
        : 'stable';
    const changeStr = r.changePct === null ? 'n/a' : `${r.changePct}%`;
    log(`  ${r.name.padEnd(30)} baseline=${r.baseline} current=${r.current} change=${changeStr.padEnd(6)} ${mark}`);
  }
  log(`  退化：${regressions}，改善：${improvements}`);

  if (args.out) {
    mkdirSync(dirname(args.out), { recursive: true });
    writeFileSync(args.out, JSON.stringify(report, null, 2) + '\n', 'utf8');
    info(`报告已写入：${args.out}`);
  }

  if (regressions > 0 && args['fail-on-regression']) {
    warn(`检测到 ${regressions} 项性能退化，退出码 1。`);
    process.exit(1);
  }
  info('无性能退化。');
}

try {
  main();
} catch (e) {
  warn(`异常：${e.message}`);
  process.exit(1);
}
