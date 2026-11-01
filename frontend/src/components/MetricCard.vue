<!--
  高亮指标卡：label + 数值 + 可选复制按钮/说明，默认插槽可追加自定义内容。
  tone 决定左侧色条与数值颜色（success 绿 / danger 红 / warning 黄 / info、primary 蓝）：
  props: label、value、tone、hint、copyable、small。
-->
<template>
  <div class="metric-card" :class="[`tone-${tone}`, { 'is-small': small }]">
    <div class="metric-top">
      <span class="metric-label">{{ label }}</span>
      <el-tooltip v-if="copyable" content="复制" placement="top">
        <el-button text size="small" class="metric-copy" @click="handleCopy">
          <el-icon><CopyDocument /></el-icon>
        </el-button>
      </el-tooltip>
    </div>
    <div class="metric-value mono" :class="{ 'is-small': small }">{{ displayValue }}</div>
    <div v-if="hint" class="metric-hint">{{ hint }}</div>
    <slot />
  </div>
</template>

<script setup>
import { computed } from 'vue'
import { ElMessage } from 'element-plus'
import { CopyDocument } from '@element-plus/icons-vue'
import { copyToClipboard } from '@/utils/format'

// tone 只负责配色；是否“正常/告警”的阈值判断由调用方算好后传入，组件不感知业务
const props = defineProps({
  label: { type: String, required: true },
  value: { type: [String, Number], default: null },
  tone: { type: String, default: 'neutral' },
  hint: { type: String, default: '' },
  copyable: { type: Boolean, default: false },
  small: { type: Boolean, default: false }
})

const displayValue = computed(() => {
  if (props.value === null || props.value === undefined || props.value === '') return '—'
  return props.value
})

// 坐标/位点类数值常需复制，空值不展示复制入口
function handleCopy() {
  copyToClipboard(props.value)
    .then(() => ElMessage.success('已复制'))
    .catch(() => ElMessage.error('复制失败'))
}
</script>

<style scoped>
.metric-card {
  position: relative;
  padding: 14px 16px 13px;
  border: 1px solid var(--app-border);
  border-radius: 10px;
  background: var(--app-panel);
  box-shadow: var(--app-shadow);
  overflow: hidden;
}
.metric-card::before {
  content: '';
  position: absolute;
  left: 0;
  top: 12px;
  bottom: 12px;
  width: 3px;
  border-radius: 0 3px 3px 0;
  background: var(--el-color-info);
}
.tone-success::before { background: #67c23a; }
.tone-danger::before { background: #f56c6c; }
.tone-warning::before { background: #e6a23c; }
.tone-info::before,
.tone-primary::before { background: #409eff; }
.tone-neutral::before { background: var(--app-border); }

.metric-top {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}
.metric-label {
  font-size: 12px;
  color: var(--app-text-secondary);
  letter-spacing: 0.2px;
}
.metric-copy {
  padding: 0;
  height: 18px;
}
.metric-value {
  margin-top: 7px;
  font-size: 24px;
  font-weight: 650;
  line-height: 1.2;
  color: var(--el-color-info);
  word-break: break-all;
}
.metric-value.is-small {
  font-size: 13px;
  line-height: 1.6;
  font-weight: 500;
}
.tone-success .metric-value { color: #67c23a; }
.tone-danger .metric-value { color: #f56c6c; }
.tone-warning .metric-value { color: #e6a23c; }
.tone-info .metric-value,
.tone-primary .metric-value { color: #409eff; }
.tone-neutral .metric-value { color: var(--app-text); }

.metric-hint {
  margin-top: 6px;
  font-size: 12px;
  color: var(--app-text-secondary);
}
</style>
