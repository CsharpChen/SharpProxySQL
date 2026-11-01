<!--
  主从延迟标签：复制断开判红；GTID 模式看 aligned（set 是否追平），FILE 模式看 seconds 与 threshold。
  props: seconds、threshold、mode（GTID/FILE）、aligned、running、effect、size。
-->
<template>
  <el-tag :type="meta.type" :effect="effect" :size="size" round class="lag-tag">
    <span class="lag-dot" />
    {{ meta.label }}
  </el-tag>
</template>

<script setup>
import { computed } from 'vue'

const props = defineProps({
  seconds: { type: [Number, String], default: null },
  threshold: { type: Number, default: 5 },
  mode: { type: String, default: 'FILE' },
  aligned: { type: Boolean, default: null },
  running: { type: Boolean, default: true },
  effect: { type: String, default: 'light' },
  size: { type: String, default: 'small' }
})

// GTID + MTS 下 seconds 可能为 NULL 或不准，故 GTID 模式只认 aligned，不按秒数判红
const meta = computed(() => {
  if (!props.running) return { label: '复制已断开', type: 'danger' }

  if (props.mode === 'GTID') {
    if (props.aligned === true) return { label: 'GTID 已追平', type: 'success' }
    if (props.aligned === false) return { label: '正在追平', type: 'warning' }
    return { label: 'GTID 未知', type: 'info' }
  }

  const seconds = props.seconds
  if (seconds === null || seconds === undefined || seconds === '') {
    return { label: '延迟未知', type: 'danger' }
  }
  const value = Number(seconds)
  if (Number.isNaN(value)) return { label: '延迟未知', type: 'danger' }
  if (value === 0) return { label: '已追平 · 0s', type: 'success' }
  if (value <= props.threshold) return { label: `延迟 ${value}s`, type: 'success' }
  return { label: `延迟 ${value}s`, type: 'warning' }
})
</script>

<style scoped>
.lag-tag {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-weight: 500;
}
.lag-dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: currentColor;
}
</style>
