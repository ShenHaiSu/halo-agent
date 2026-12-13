# n-select clearable 清空发 null，字符串 ref 直接 trim 会抛错

- 日期：2026-12-13
- 环境：Win10 x64 / .NET6 / CefSharp 109.1.110 / Vue 3.5 / naive-ui 2.45.3 / Node 22
- 现象：把承载工作区 ID 的 `n-input` 换成 `n-select filterable clearable` 后，点清空（或测试里 `emit('update:value', null)`）瞬间，依赖该值的 computed 抛 `TypeError: Cannot read properties of null (reading 'trim')`，「清空回默认工作区」链路直接崩。
- 复现步骤：
  1. `const target = ref('')` 绑定到 `<n-select v-model:value="target" clearable ... />`。
  2. 选一个选项后清空。
  3. computed 里 `target.value.trim()` 读空值，运行时异常。
- 根因：`n-input` 的清空产出 `''`，而 `n-select clearable` 的清空产出 `null`；`ref('')` 的 TS 类型是 `Ref<string>`，编译期不会提示 null 分支，但运行时值确实变成 null。凡是对该 ref 做字符串方法（`trim` / `toLowerCase` / `slice`）的地方都会中招。
- 解法（最小改动）：在读取处做 null 兜底，如 `const input = (target.value ?? '').trim()`；默认解析语义（空 → 首个可用项）不变。不要改下游业务函数体，也不要把 ref 类型改成联合再到处收窄——读取点兜底最小、最稳。测试里用 `select.vm.$emit('update:value', null)` 可稳定复现并验证。
- 关联提交 / PR：本仓 develop 分支「维护目标改为带名称可筛选下拉」提交。
- 教训（下次如何避开）：任何 `v-model` 从输入类控件迁到选择类控件时，先核对清空事件的产出值（`''` vs `null` vs `undefined`），并给所有下游字符串读取点加兜底；`vue-tsc` 因 ref 初始类型推断为 `string` 不会报警，必须靠「清空路径」单测覆盖，不能只测选中路径。
