<!--
  SQL / ini 代码块：标题 + 语言角标 + 一键复制，纯展示组件，不执行任何代码。
  props: code（原文）、title、language。
-->
<template>
  <div class="code-block">
    <div class="code-head">
      <div class="code-dots"><span /><span /><span /></div>
      <div class="code-title">
        <span v-if="title">{{ title }}</span>
        <span v-if="language" class="code-lang">{{ language }}</span>
      </div>
      <el-button size="small" text class="code-copy" @click="handleCopy">
        <el-icon><CopyDocument /></el-icon>
        <span>复制</span>
      </el-button>
    </div>
    <pre class="code-body"><code>{{ code }}</code></pre>
  </div>
</template>

<script setup>
import { ElMessage } from 'element-plus'
import { CopyDocument } from '@element-plus/icons-vue'
import { copyToClipboard } from '@/utils/format'

const props = defineProps({
  code: { type: String, default: '' },
  title: { type: String, default: '' },
  language: { type: String, default: '' }
})

// 复制走通用工具，兼容非 HTTPS（无 Clipboard API）的部署环境
function handleCopy() {
  copyToClipboard(props.code)
    .then(() => ElMessage.success('已复制到剪贴板'))
    .catch(() => ElMessage.error('复制失败'))
}
</script>

<style scoped>
.code-block {
  border: 1px solid rgba(148, 163, 184, 0.18);
  border-radius: 10px;
  overflow: hidden;
  background: var(--app-code-bg);
}
.code-head {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 8px 12px;
  border-bottom: 1px solid rgba(148, 163, 184, 0.14);
}
.code-dots {
  display: flex;
  gap: 5px;
}
.code-dots span {
  width: 8px;
  height: 8px;
  border-radius: 50%;
  background: rgba(148, 163, 184, 0.35);
}
.code-dots span:first-child { background: #f56c6c; }
.code-dots span:nth-child(2) { background: #e6a23c; }
.code-dots span:nth-child(3) { background: #67c23a; }
.code-title {
  flex: 1;
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 12px;
  color: #a9b7c9;
  min-width: 0;
}
.code-lang {
  padding: 1px 6px;
  border-radius: 4px;
  background: rgba(148, 163, 184, 0.14);
  font-size: 11px;
  color: #93a4ba;
}
.code-copy {
  color: #a9b7c9;
}
.code-copy:hover {
  color: #ffffff;
}
.code-body {
  margin: 0;
  padding: 14px 16px;
  max-height: 340px;
  overflow: auto;
  font-family: 'JetBrains Mono', 'Cascadia Code', Consolas, monospace;
  font-size: 12.5px;
  line-height: 1.75;
  color: #d7e3f4;
  white-space: pre;
}
</style>
