<!--
  连接字符串输入组件：结构化表单 ↔ 连接字符串双模式，v-model 为
  { server, port, database, uid, password, charset, extras }。
  约束：密码只用于拼接与提交，预览/复制一律打星；Database 与当前项目名不一致时黄色警示
  （项目名是代理路由键，跨库场景仍允许保存）。
  emits: update:modelValue（完整对象）、change（连接字段变化，父页面据此要求重新测试连接）。
-->
<template>
  <div class="conn-input">
    <div class="mode-switch">
      <el-radio-group v-model="mode" size="small" @change="handleModeChange">
        <el-radio-button value="form">结构化表单</el-radio-button>
        <el-radio-button value="string">连接字符串</el-radio-button>
      </el-radio-group>
      <span class="mode-tip">
        Database 默认 = 项目名
        <b v-if="projectName">{{ projectName }}</b>
      </span>
    </div>

    <div v-if="mode === 'form'" class="form-grid">
      <div class="field">
        <label>Server <i>*</i></label>
        <el-input
          :model-value="form.server"
          placeholder="127.0.0.1"
          :disabled="disabled"
          @update:model-value="setField('server', $event)"
        />
      </div>
      <div class="field">
        <label>Port</label>
        <el-input-number
          :model-value="form.port || 3306"
          :min="1"
          :max="65535"
          :controls="false"
          :disabled="disabled"
          style="width: 100%"
          @update:model-value="setField('port', $event)"
        />
      </div>
      <div class="field">
        <label>Database <i>*</i></label>
        <el-input
          :model-value="form.database"
          :placeholder="projectName || 'Aproject'"
          :disabled="disabled"
          @update:model-value="setField('database', $event)"
        />
        <span class="field-hint">默认带出当前项目名，跨库场景可手动覆盖</span>
      </div>
      <div class="field">
        <label>Uid <i>*</i></label>
        <el-input
          :model-value="form.uid"
          placeholder="root"
          :disabled="disabled"
          @update:model-value="setField('uid', $event)"
        />
      </div>
      <div class="field">
        <label>Pwd</label>
        <el-input
          :model-value="form.password"
          type="password"
          show-password
          placeholder="数据库密码"
          :disabled="disabled"
          @update:model-value="setField('password', $event)"
        />
      </div>
      <div class="field">
        <label>字符集</label>
        <el-select
          :model-value="form.charset || 'utf8mb4'"
          :disabled="disabled"
          style="width: 100%"
          @update:model-value="setField('charset', $event)"
        >
          <el-option label="utf8mb4" value="utf8mb4" />
          <el-option label="utf8" value="utf8" />
          <el-option label="gbk" value="gbk" />
          <el-option label="latin1" value="latin1" />
        </el-select>
      </div>
    </div>

    <div v-else class="string-mode">
      <el-input
        v-model="raw"
        type="textarea"
        :rows="4"
        :disabled="disabled"
        placeholder="Server=localhost;Port=3306;Database=Aproject;Uid=root;Pwd=123456;"
        @input="handleRawInput"
      />
      <div class="string-tip">
        键名不区分大小写，支持 SslMode / CharSet 等扩展键；输入时会实时解析回填。
      </div>
      <div v-if="parseError" class="parse-error">
        <el-icon><WarningFilled /></el-icon>
        {{ parseError }}
      </div>
    </div>

    <div class="conn-preview">
      <div class="preview-head">
        <span>连接字符串预览</span>
        <span class="preview-mask">密码已隐藏</span>
        <el-button text size="small" @click="copyPreview">
          <el-icon><CopyDocument /></el-icon>
          复制
        </el-button>
      </div>
      <code>{{ preview }}</code>
    </div>

    <div v-if="dbMismatch" class="conn-warning">
      <el-icon><WarningFilled /></el-icon>
      <span>
        项目名是代理路由键；此连接的 Database 已覆盖为
        <b>{{ form.database }}</b>，将与当前项目 <b>{{ projectName }}</b> 不一致。仅跨库场景使用，请确认。
      </span>
    </div>
  </div>
</template>

<script setup>
import { computed, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { CopyDocument, WarningFilled } from '@element-plus/icons-vue'
import {
  buildConnectionString,
  copyToClipboard,
  maskConnectionString,
  parseConnectionString
} from '@/utils/format'

// props：modelValue 为结构化连接对象；projectName 用于 Database 默认值提示与一致性校验；disabled 用于只读回显
const props = defineProps({
  modelValue: {
    type: Object,
    default: () => ({ server: '', port: 3306, database: '', uid: '', password: '', charset: 'utf8mb4', extras: {} })
  },
  projectName: { type: String, default: '' },
  disabled: { type: Boolean, default: false }
})

const emit = defineEmits(['update:modelValue', 'change'])

// 两种模式仅是输入方式，真实值始终以 modelValue 为准
const mode = ref('form')
const raw = ref('')
const parseError = ref('')

const form = computed(() => props.modelValue || {})

// 预览前先把密码替换为 ******，避免复制/截图泄露真实凭据
const preview = computed(() => {
  const conn = { ...form.value, password: form.value.password ? '******' : '' }
  return maskConnectionString(buildConnectionString(conn))
})

// Database 与项目名大小写不敏感比较；不一致仅提示，不阻止保存（跨库）
const dbMismatch = computed(() => {
  const project = props.projectName || ''
  const database = form.value.database || ''
  if (!project || !database) return false
  return project.toLowerCase() !== database.toLowerCase()
})

// 任一键值变化都回写完整对象并通知父页面（父页面据此判定需重新测试连接）
function setField(key, value) {
  emit('update:modelValue', { ...form.value, [key]: value })
  emit('change')
}

// 切到字符串模式时用当前结构化值回填，保证两模式内容一致
function handleModeChange(value) {
  parseError.value = ''
  if (value === 'string') {
    raw.value = buildConnectionString(props.modelValue)
  }
}

// 实时解析回填结构化字段；不含 '=' 的片段单独提示，但不阻断输入
function handleRawInput(value) {
  const parsed = parseConnectionString(value)
  const invalid = value
    .split(';')
    .map((item) => item.trim())
    .filter((item) => item && !item.includes('='))
  parseError.value = invalid.length ? `存在无法识别的片段：${invalid.join('、')}` : ''
  emit('update:modelValue', {
    server: parsed.server,
    port: parsed.port,
    database: parsed.database,
    uid: parsed.uid,
    password: parsed.password,
    charset: parsed.charset,
    extras: parsed.extras
  })
  emit('change')
}

function copyPreview() {
  copyToClipboard(preview.value)
    .then(() => ElMessage.success('已复制（密码已隐藏）'))
    .catch(() => ElMessage.error('复制失败'))
}
</script>

<style scoped>
.conn-input {
  display: flex;
  flex-direction: column;
  gap: 14px;
}
.mode-switch {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  flex-wrap: wrap;
}
.mode-tip {
  font-size: 12px;
  color: var(--app-text-secondary);
}
.mode-tip b {
  color: var(--el-color-primary);
  font-weight: 600;
}
.form-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 14px 16px;
}
.field {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}
.field label {
  font-size: 13px;
  color: var(--app-text);
  font-weight: 500;
}
.field label i {
  color: #f56c6c;
  font-style: normal;
}
.field-hint {
  font-size: 11px;
  color: var(--app-text-secondary);
}
.string-mode {
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.string-mode :deep(textarea) {
  font-family: 'JetBrains Mono', Consolas, monospace;
  font-size: 12.5px;
}
.string-tip {
  font-size: 12px;
  color: var(--app-text-secondary);
}
.parse-error {
  display: flex;
  align-items: center;
  gap: 6px;
  color: #e6a23c;
  font-size: 12px;
}
.conn-preview {
  border: 1px dashed var(--app-border);
  border-radius: 8px;
  padding: 10px 12px;
  background: var(--app-panel-soft);
}
.preview-head {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 12px;
  color: var(--app-text-secondary);
  margin-bottom: 6px;
}
.preview-head .el-button {
  margin-left: auto;
}
.preview-mask {
  font-size: 11px;
  padding: 1px 6px;
  border-radius: 4px;
  background: rgba(230, 162, 60, 0.12);
  color: #e6a23c;
}
.conn-preview code {
  display: block;
  font-family: 'JetBrains Mono', Consolas, monospace;
  font-size: 12px;
  color: var(--app-text);
  word-break: break-all;
  line-height: 1.6;
}
.conn-warning {
  display: flex;
  gap: 8px;
  padding: 10px 12px;
  border-radius: 8px;
  background: rgba(230, 162, 60, 0.1);
  border: 1px solid rgba(230, 162, 60, 0.3);
  color: var(--app-text);
  font-size: 12.5px;
  line-height: 1.7;
}
.conn-warning .el-icon {
  color: #e6a23c;
  margin-top: 3px;
  flex: none;
}
@media (max-width: 720px) {
  .form-grid {
    grid-template-columns: 1fr;
  }
}
</style>
