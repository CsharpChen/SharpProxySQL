<!--
  通用状态标签：把后端状态词映射为中文与颜色（设计 7 章配色：成功绿 / 异常红 / 待执行黄 / 未知灰）。
  纯展示组件，不发起请求；props: status、label（覆盖默认文案）、effect、size、dot。
-->
<template>
  <el-tag :type="meta.type" :effect="effect" :size="size" round class="status-tag">
    <span v-if="dot" class="status-dot" />
    {{ label || meta.label }}
  </el-tag>
</template>

<script setup>
import { computed } from 'vue'

const props = defineProps({
  status: { type: String, default: 'unknown' },
  label: { type: String, default: '' },
  effect: { type: String, default: 'light' },
  size: { type: String, default: 'small' },
  dot: { type: Boolean, default: true }
})

// 状态词 → 文案/颜色；未收录的状态原样展示并回落为灰色，避免新增状态时页面空白
const STATUS_MAP = {
  running: { label: '运行中', type: 'success' },
  stopped: { label: '已停止', type: 'info' },
  enabled: { label: '启用', type: 'success' },
  disabled: { label: '停用', type: 'info' },
  ok: { label: '正常', type: 'success' },
  healthy: { label: '健康', type: 'success' },
  error: { label: '异常', type: 'danger' },
  failed: { label: '失败', type: 'danger' },
  pending: { label: '待执行', type: 'warning' },
  connected: { label: '已连接', type: 'success' },
  disconnected: { label: '未连接', type: 'danger' },
  unknown: { label: '未知', type: 'info' },
  none: { label: '未配置', type: 'info' },
  configured: { label: '已配置', type: 'success' },
  master: { label: '主库', type: 'warning' },
  slave: { label: '从库', type: 'success' },
  yes: { label: '是', type: 'success' },
  no: { label: '否', type: 'danger' },
  catching: { label: '正在追平', type: 'warning' },
  success: { label: '成功', type: 'success' }
}

const meta = computed(() => STATUS_MAP[props.status] || { label: props.status || '未知', type: 'info' })
</script>

<style scoped>
.status-tag {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-weight: 500;
}
.status-dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: currentColor;
  flex: none;
}
</style>
