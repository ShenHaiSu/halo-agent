// 测试前置守卫：确保 vitest 运行在仓库约定的 Node 主版本上。
// Node 版本漂移会让 jsdom 环境的 localStorage 挂不上，产生大量难以定位的假红；
// 与其让测试跑出一堆误导性失败，不如在启动前给出明确报错。
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const nvmrcPath = resolve(here, '../.nvmrc');

const currentMajor = process.versions.node.split('.')[0];
const expectedMajor = readFileSync(nvmrcPath, 'utf8').trim().replace(/^v/i, '');

if (currentMajor !== expectedMajor) {
  console.error(`[assert-test-node-version] Node 版本不匹配：当前主版本 ${currentMajor}，期望 ${expectedMajor}（见 .nvmrc）。`);
  console.error(
    `[assert-test-node-version] 请切换版本后重试：fnm use ${expectedMajor}；如需永久生效：fnm alias ${expectedMajor} default。`
  );
  process.exit(1);
}
