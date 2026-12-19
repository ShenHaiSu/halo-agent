<template>
  <PromptComposerView
    :can-send="canSend"
    :is-generating="c.isGenerating"
    :ask-masked="c.askMasked"
    :sub-waiting="false"
    :sub-done="0"
    :sub-total="0"
    :drag-over="c.dragOver"
    :vision-warn="c.visionWarn"
    :over-limit-warn="c.overLimitWarn"
    :oversize-warn="c.oversizeWarn"
    :max-images="c.maxImages"
    :send-key-mode="c.sendKeyMode"
    :slash-visible="c.slash.active"
    :slash-candidates="c.slash.candidates"
    :slash-index="c.slash.index"
    :slash-error="c.slash.error"
    :slash-loading="c.slash.loading"
    @ready="onReady"
    @editor-input="c.onEditorInput()"
    @editor-click="c.onEditorClick($event)"
    @before-input="c.onBeforeInput($event)"
    @keydown="c.onKeydown($event)"
    @paste="c.onPaste($event)"
    @drop="c.onDrop($event)"
    @drag-over="c.onDragOver($event)"
    @drag-leave="c.onDragLeave()"
    @picker-change="c.onPickerChange()"
    @open-picker="c.openPicker()"
    @send="onSend"
    @stop="onStop"
    @slash-select="c.slash.select($event)"
    @slash-hover="c.slash.index = $event"
    @slash-close="c.slash.close()"
  />
</template>
<script setup lang="ts">
import { computed, reactive, ref } from 'vue';
import { useMessage } from 'naive-ui';
import { haloEventBus } from '@shared/bridge/hostBridge';
import PromptComposerView from './PromptComposerView.vue';
import { useComposer } from '../composables/useComposer';
import type { ComposerOptions } from '../composables/composerOptions';

const props = defineProps<{ options: ComposerOptions }>();
const message = useMessage();
const editorRef = ref<HTMLElement | null>(null);
const fileRef = ref<HTMLInputElement | null>(null);
const raw = useComposer(editorRef, fileRef);
const c = reactive(raw);
const canSend = computed(() => !c.isGenerating && !c.askMasked && (c.textLen > 0 || c.attachmentList.length > 0));

function onReady(ed: HTMLElement | null, fi: HTMLInputElement | null): void {
  editorRef.value = ed;
  fileRef.value = fi;
}
function onStop(): void {
  // 停止生成按 SpaceKind 接入属后续阶段；本阶段仅提示，不触碰 coding turn 路径。
  message.info('已请求停止生成');
}
async function onSend(): Promise<void> {
  if (c.isGenerating || c.askMasked) return;
  c.readEditorToDraft();
  if (c.isEmptyDraft()) return;
  const pre = await props.options.preflight();
  if (!pre.ok) {
    haloEventBus.emitLocal('roleplay:config-incomplete', { missing: pre.missing });
    message.warning(pre.missing.length > 0 ? `缺少必要配置：${pre.missing.join('、')}` : '配置未就绪，无法发送');
    return;
  }
  const res = await props.options.submit(c.plainTextOfDraft());
  if (res.ok) c.clearDraft();
  else if (res.message) message.error(res.message);
}
c.bindSend({ onSend: () => void onSend(), onStop: onStop });
</script>
