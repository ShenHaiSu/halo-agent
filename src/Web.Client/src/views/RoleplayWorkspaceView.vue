<template>
  <div
    class="flex-1 min-h-0 flex flex-col items-center justify-center bg-app text-secondary overflow-auto"
    data-testid="roleplay-workspace-view"
  >
    <div class="w-full max-w-md px-6 py-8 space-y-5">
      <div class="text-center space-y-2">
        <Drama class="w-8 h-8 mx-auto text-accent" />
        <div class="text-sm font-semibold text-primary">角色扮演</div>
        <div class="text-xs text-secondary">从一张角色卡开始，开启一段故事</div>
      </div>

      <ol class="space-y-3">
        <li class="flex items-start gap-3 rounded-md border border-subtle bg-surface px-4 py-3">
          <BookOpen class="w-4 h-4 mt-0.5 text-accent shrink-0" />
          <div class="space-y-1">
            <div class="text-xs font-medium text-primary">① 选卡</div>
            <div class="text-[11px] text-secondary">挑选或新建一张角色卡，作为本次扮演的人格底稿</div>
          </div>
        </li>
        <li class="flex items-start gap-3 rounded-md border border-subtle bg-surface px-4 py-3">
          <ScrollText class="w-4 h-4 mt-0.5 text-accent shrink-0" />
          <div class="space-y-1">
            <div class="text-xs font-medium text-primary">② 确认书 / 事件</div>
            <div class="text-[11px] text-secondary">补全世界书与事件，为故事定下初始世界状态</div>
          </div>
        </li>
        <li class="flex items-start gap-3 rounded-md border border-subtle bg-surface px-4 py-3">
          <MessageCircle class="w-4 h-4 mt-0.5 text-accent shrink-0" />
          <div class="space-y-1">
            <div class="text-xs font-medium text-primary">③ 对话</div>
            <div class="text-[11px] text-secondary">配置完成后即可进入对话，时间线与输入舱随后接入</div>
          </div>
        </li>
      </ol>
    </div>
  </div>
</template>
<script setup lang="ts">
import { BookOpen, Drama, MessageCircle, ScrollText } from 'lucide-vue-next';
</script>
