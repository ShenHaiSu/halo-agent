/**
 * 本地全量测试并行入口：同时启动后端 .NET 测试与前端 vitest，缩短串行等待。
 * 只用 Node 内置模块；两个子进程的输出带标签转发，退出码取两者的合取。
 */
import { spawn } from 'node:child_process';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, '..');

const tasks = [
  {
    label: 'backend',
    command: 'dotnet',
    args: ['test', 'HaloAgent.sln', '-c', 'Debug', '--logger', 'console;verbosity=minimal'],
    cwd: root,
  },
  {
    label: 'frontend',
    command: 'pnpm',
    // 限制前端 worker 数，避免占满 CPU 让后端的时间预算类断言偶发超时。
    // vitest 2.x 的 minWorkers 默认值会与更小的 maxWorkers 冲突，需同时指定。
    args: ['test', '--minWorkers=4', '--maxWorkers=4'],
    cwd: join(root, 'src', 'Web.Client'),
  },
];

function forwardLabeled(stream, label) {
  let pending = '';
  stream.setEncoding('utf8');
  stream.on('data', (chunk) => {
    pending += chunk;
    let newline;
    while ((newline = pending.indexOf('\n')) >= 0) {
      const line = pending.slice(0, newline).replace(/\r$/, '');
      pending = pending.slice(newline + 1);
      console.log(`[${label}] ${line}`);
    }
  });
  stream.on('end', () => {
    if (pending.trim()) console.log(`[${label}] ${pending.replace(/\r$/, '')}`);
  });
}

function run(task) {
  return new Promise((resolveResult) => {
    const started = Date.now();
    const child = spawn(task.command, task.args, {
      cwd: task.cwd,
      shell: true,
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    let settled = false;
    const finish = (code) => {
      if (settled) return;
      settled = true;
      const seconds = ((Date.now() - started) / 1000).toFixed(1);
      console.log(`[${task.label}] 退出码 ${code}，墙钟 ${seconds}s`);
      resolveResult(code);
    };
    child.on('error', (error) => {
      console.error(`[${task.label}] 启动失败：${error.message}`);
      finish(1);
    });
    child.on('close', (code) => finish(code ?? 1));
    forwardLabeled(child.stdout, task.label);
    forwardLabeled(child.stderr, task.label);
  });
}

const started = Date.now();
const codes = await Promise.all(tasks.map(run));
const seconds = ((Date.now() - started) / 1000).toFixed(1);
const allPassed = codes.every((code) => code === 0);
console.log(`[runner] 总墙钟 ${seconds}s，结果：${allPassed ? '全部通过' : '存在失败'}`);
process.exit(allPassed ? 0 : 1);
