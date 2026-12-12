// scripts/shared.js
// 脚本共享基础模块（CommonJS，兼容 ESM import）。
//
// 职责：
//   1. 定位工作区根（优先 `git rev-parse --show-toplevel`，失败则退回到脚本所在目录的上一级）。
//   2. 派生包名默认值：就近读取 package.json（仓库根 -> src/Web.Client），从 `name` 字段派出
//      全名 / 短名 / Slug，作为后续脚本的默认日志前缀、输出目录、注册表名。
//   3. 提供统一的 CLI 解析、日志、命令执行、JSON 读写工具，保证各脚本行为一致。
//
// 用法（CommonJS）：const shared = require('./scripts/shared.js');
// 用法（ESM）：import shared from './scripts/shared.js';
//
// 环境变量：HALO_<KEY> 可覆盖 DEFAULTS 中同名项（如 HALO_OUT_DIR、HALO_TIMEOUT_MS）。

'use strict';

const { execSync } = require('child_process');
const { readFileSync, writeFileSync, existsSync, mkdirSync } = require('fs');
const { join, resolve, dirname } = require('path');

// ---------- 工作区根 ----------
const HERE = dirname(__filename);
function detectWorkspaceRoot() {
  try {
    const top = execSync('git rev-parse --show-toplevel', {
      encoding: 'utf8',
      stdio: ['pipe', 'pipe', 'ignore'],
    }).trim().replace(/\\/g, '/');
    if (top) return top;
  } catch (_) { /* 非 git 场景，退回到脚本目录的上一级 */ }
  return resolve(HERE, '..');
}
const WORKSPACE_ROOT = detectWorkspaceRoot();

// ---------- 包名派生 ----------
function findPackageJson() {
  const candidates = [
    join(WORKSPACE_ROOT, 'package.json'),
    join(WORKSPACE_ROOT, 'src', 'Web.Client', 'package.json'),
  ];
  for (const c of candidates) if (existsSync(c)) return c;
  return null;
}
const PKG_JSON_PATH = findPackageJson();
let PKG = {};
try {
  if (PKG_JSON_PATH) PKG = JSON.parse(readFileSync(PKG_JSON_PATH, 'utf8'));
} catch (_) { PKG = {}; }

const RAW_NAME = String(PKG.name || 'halo-agent');
function toShortName(name) {
  const base = name.startsWith('@') ? name.split('/').pop() : name;
  let s = base.replace(/^halo-agent-/, '');
  s = s.replace(/[^a-z0-9]+/gi, '-').replace(/^-+|-+$/g, '');
  return s || 'halo-agent';
}
const PKG_NAME = RAW_NAME;              // 如 "halo-agent-web-client"
const PKG_SHORT = toShortName(RAW_NAME);// 如 "web-client"
const PKG_SLUG = PKG_SHORT.toLowerCase();// 如 "web-client"

// ---------- 默认值（均可被环境变量 / CLI 覆盖） ----------
const DEFAULTS = {
  pkgName: PKG_NAME,
  pkgShort: PKG_SHORT,
  pkgSlug: PKG_SLUG,
  pkgJsonPath: PKG_JSON_PATH || null,
  logPrefix: `[${PKG_SHORT}]`,
  workspaceRoot: WORKSPACE_ROOT,
  outDir: join(WORKSPACE_ROOT, '.tmp', PKG_SLUG),
  artifactsDir: join(WORKSPACE_ROOT, 'artifacts', PKG_SLUG),
  registryName: `halo-${PKG_SLUG}`,
  timeoutMs: 60000,
  cwd: WORKSPACE_ROOT,
  node: process.execPath,
};

function envOverride(key) {
  const env = process.env[`HALO_${key.toUpperCase()}`];
  return env !== undefined ? env : undefined;
}

// ---------- 日志 ----------
function log(...args) { console.log(DEFAULTS.logPrefix, ...args); }
function info(...args) { console.info(DEFAULTS.logPrefix, ...args); }
function warn(...args) { console.warn(DEFAULTS.logPrefix, ...args); }
function error(...args) { console.error(DEFAULTS.logPrefix, ...args); }

function fail(code, message) {
  error(message);
  process.exit(code !== undefined ? code : 1);
}

// ---------- 文件/目录 ----------
function ensureDir(dirPath) {
  if (!existsSync(dirPath)) mkdirSync(dirPath, { recursive: true });
  return dirPath;
}

function readJson(filePath, fallback) {
  if (!existsSync(filePath)) return fallback;
  try { return JSON.parse(readFileSync(filePath, 'utf8')); } catch (_) { return fallback; }
}

function writeJson(filePath, data) {
  ensureDir(dirname(filePath));
  writeFileSync(filePath, JSON.stringify(data, null, 2) + '\n', 'utf8');
  return filePath;
}

// ---------- 命令执行 ----------
function runCommand(command, { cwd = WORKSPACE_ROOT, stdio = 'inherit', timeout = DEFAULTS.timeoutMs } = {}) {
  try {
    const out = execSync(command, { cwd, encoding: 'utf8', timeout, maxBuffer: 50 * 1024 * 1024 });
    return { ok: true, stdout: out, stderr: '', code: 0 };
  } catch (e) {
    return {
      ok: false,
      stdout: e.stdout != null ? String(e.stdout) : '',
      stderr: e.stderr != null ? String(e.stderr) : '',
      code: e.status != null ? e.status : 1,
    };
  }
}

// ---------- 字符串 ----------
function slugify(text) {
  return String(text)
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '');
}

// ---------- CLI 参数 ----------
// spec: { [name]: { type: 'string' | 'boolean', default, alias?: string[] } }
// 返回解析后的值，positional 参数放在 result._。
function parseArgs(argv, spec) {
  // 支持 --key=value 与 --key value（string 类型）两种形式，positional 参数放在 result._。
  const result = {};
  for (const [name, def] of Object.entries(spec)) result[name] = def.default;
  result._ = [];
  for (let i = 2; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--') { result._.push(...argv.slice(i + 1)); break; }
    const m = a.match(/^--([^=]+)(=(.*))?$/);
    if (m) {
      const name = m[1];
      const def = spec[name];
      if (def === undefined) continue; // 未知长选项，忽略
      if (m[3] !== undefined) {
        // --key=value
        result[name] = def.type === 'boolean' ? m[3] !== 'false' : m[3];
      } else if (def.type === 'string') {
        // --key value：消费下一个非选项参数作为值
        if (i + 1 < argv.length && !argv[i + 1].startsWith('-')) {
          result[name] = argv[++i];
        } else {
          result[name] = '';
        }
      } else {
        // --key 布尔标志
        result[name] = true;
      }
    } else if (a.startsWith('-') && a.length > 1) {
      // 短选项，单字符（布尔）
      for (let j = 1; j < a.length; j++) {
        const key = Object.keys(spec).find((k) => (spec[k].alias || []).includes(a[j]));
        if (key) result[key] = true;
      }
    } else {
      result._.push(a);
    }
  }
  return result;
}

module.exports = {
  WORKSPACE_ROOT,
  HERE,
  PKG,
  PKG_JSON_PATH,
  PKG_NAME,
  PKG_SHORT,
  PKG_SLUG,
  DEFAULTS,
  defaults: DEFAULTS,
  envOverride,
  log, info, warn, error, fail,
  ensureDir, readJson, writeJson, runCommand, slugify, parseArgs,
};
