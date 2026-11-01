<!--
  系统设置（/settings）：全局配置，不随项目切换，四个面板各自独立保存。
  数据来源：GET/PUT /api/settings、POST /api/settings/restart；管理员账号走 /api/admin-users（api/adminUser，AdminUsers 表）。
  关键交互：端口/最大连接数标注需重启生效、重启二次确认会断开现有连接、SQLite 路径只读、管理员用户名不可改、密码不回显。
-->
<template>
  <div class="page-container">
    <div class="page-header">
      <div>
        <h2 class="page-title">系统设置</h2>
        <p class="page-desc">全局配置 · 不随项目切换</p>
      </div>
      <div class="header-actions">
        <el-button :icon="Refresh" :loading="loading" @click="loadSettings">重新加载</el-button>
        <el-button type="danger" plain :icon="SwitchButton" :loading="restarting" @click="handleRestart">
          重启代理
        </el-button>
      </div>
    </div>

    <div v-loading="loading" class="settings-grid">
      <div class="panel">
        <div class="panel-head">
          <div>
            <div class="panel-title">代理服务</div>
            <div class="panel-sub">客户端连接代理监听端口的运行参数</div>
          </div>
          <el-button type="primary" :loading="saving.proxy" @click="saveProxy">保存</el-button>
        </div>
        <div class="panel-body">
          <el-form label-width="130px" label-position="left">
            <!-- 端口与最大连接数为运行期参数：保存只写库，需手动重启代理才生效 -->
            <el-form-item label="监听端口">
              <el-input-number v-model="proxy.port" :min="1" :max="65535" controls-position="right" />
              <span class="restart-hint">需重启代理生效</span>
            </el-form-item>
            <el-form-item label="最大连接数">
              <el-input-number v-model="proxy.maxConnections" :min="1" :max="100000" controls-position="right" />
              <span class="restart-hint">需重启代理生效</span>
            </el-form-item>
            <el-form-item label="连接超时">
              <el-input-number v-model="proxy.connectTimeoutSec" :min="1" :max="3600" controls-position="right" />
              <span class="form-unit">秒</span>
            </el-form-item>
          </el-form>
          <div class="hint-box">
            默认监听端口 33060；客户端连接串示例：
            <code>Server=127.0.0.1;Port={{ proxy.port }};Database={{ projectStore.currentProjectName || 'Aproject' }};Uid=root;Pwd=123456;</code>
          </div>
        </div>
      </div>

      <div class="panel">
        <div class="panel-head">
          <div>
            <div class="panel-title">数据存储</div>
            <div class="panel-sub">配置与项目元数据保存在本地 SQLite</div>
          </div>
          <el-button type="primary" :loading="saving.storage" @click="saveStorage">保存</el-button>
        </div>
        <div class="panel-body">
          <el-form label-width="130px" label-position="left">
            <el-form-item label="SQLite 路径">
              <el-input :model-value="storage.sqlitePath" readonly class="mono-input" />
              <div class="form-hint">路径由部署环境决定，控制台只读展示。</div>
            </el-form-item>
            <el-form-item label="配置自动备份">
              <el-switch v-model="storage.autoBackup" />
              <span class="form-hint">每日自动备份配置数据库</span>
            </el-form-item>
          </el-form>
        </div>
      </div>

      <div class="panel">
        <div class="panel-head">
          <div>
            <div class="panel-title">日志</div>
            <div class="panel-sub">运行日志级别与 SQL 审计保留策略</div>
          </div>
          <el-button type="primary" :loading="saving.logging" @click="saveLogging">保存</el-button>
        </div>
        <div class="panel-body">
          <el-form label-width="130px" label-position="left">
            <el-form-item label="日志级别">
              <el-select v-model="logging.level" class="level-select">
                <el-option v-for="level in LOG_LEVELS" :key="level" :label="level" :value="level" />
              </el-select>
            </el-form-item>
            <el-form-item label="审计保留天数">
              <el-input-number v-model="logging.auditRetentionDays" :min="1" :max="365" controls-position="right" />
              <span class="form-unit">天</span>
              <span class="form-hint">超过保留期的审计日志将自动清理</span>
            </el-form-item>
          </el-form>
        </div>
      </div>

      <div class="panel">
        <div class="panel-head">
          <div>
            <div class="panel-title">关于</div>
            <div class="panel-sub">SharpProxySQL 管理控制台</div>
          </div>
        </div>
        <div class="panel-body">
          <div class="about-row">
            <span class="about-label">当前版本</span>
            <span class="mono about-value">v{{ about.version || '—' }}</span>
          </div>
          <div class="about-row">
            <span class="about-label">技术栈</span>
            <span class="about-value">Vue 3 · Element Plus · .NET 10 后端</span>
          </div>
          <div class="about-row">
            <span class="about-label">代理端口</span>
            <span class="mono about-value">:{{ proxy.port }}</span>
          </div>
          <div class="hint-box about-hint">
            设置页为全局配置；复制、读写分离等业务配置仍按项目隔离。
          </div>
        </div>
      </div>

      <div class="panel admin-panel">
        <div class="panel-head">
          <div>
            <div class="panel-title">管理员账号</div>
            <div class="panel-sub">仅用于登录 Web 控制台，与代理连接账号完全独立</div>
          </div>
          <el-button type="primary" :icon="Plus" @click="openAdminCreate">新增管理员</el-button>
        </div>
        <div class="panel-body">
          <el-table v-loading="adminLoading" :data="adminUsers" size="small">
            <el-table-column label="用户名" min-width="140">
              <template #default="{ row }">
                <span class="mono admin-name">{{ row.username }}</span>
              </template>
            </el-table-column>
            <el-table-column label="状态" width="100">
              <template #default="{ row }">
                <StatusTag :status="row.enabled ? 'enabled' : 'disabled'" />
              </template>
            </el-table-column>
            <el-table-column label="创建时间" width="170">
              <template #default="{ row }">{{ formatDateTime(row.createdAt) }}</template>
            </el-table-column>
            <el-table-column label="操作" width="320" fixed="right">
              <template #default="{ row }">
                <el-button text type="primary" size="small" @click="openAdminEdit(row)">编辑</el-button>
                <el-button text type="warning" size="small" @click="openAdminReset(row)">重置密码</el-button>
                <el-button
                  text
                  :type="row.enabled ? 'info' : 'success'"
                  size="small"
                  @click="toggleAdminStatus(row)"
                >
                  {{ row.enabled ? '停用' : '启用' }}
                </el-button>
                <el-button text type="danger" size="small" @click="removeAdmin(row)">删除</el-button>
              </template>
            </el-table-column>
          </el-table>
          <div class="hint-box admin-security">
            管理员账号可登录控制台并修改全部配置；代理连接账号仅能连代理读写数据。两套账号独立，请分别妥善保管。
          </div>
        </div>
      </div>
    </div>

    <el-dialog
      v-model="adminDialog.visible"
      :title="adminDialog.mode === 'edit' ? '编辑管理员' : '新增管理员'"
      width="460px"
      destroy-on-close
    >
      <el-form ref="adminFormRef" :model="adminForm" :rules="adminFormRules" label-width="90px">
        <el-form-item label="用户名" prop="username">
          <el-input
            v-model="adminForm.username"
            :disabled="adminDialog.mode === 'edit'"
            placeholder="例如：ops_admin"
            class="mono-input"
          />
          <div v-if="adminDialog.mode === 'edit'" class="form-hint">用户名不可修改，改名请删除重建。</div>
        </el-form-item>
        <el-form-item label="密码" prop="password">
          <el-input
            v-model="adminForm.password"
            type="password"
            show-password
            :placeholder="adminDialog.mode === 'edit' ? '留空表示不修改密码' : '请输入密码'"
          />
          <div class="form-hint">密码以 bcrypt / argon2 哈希存储，接口不回显。</div>
        </el-form-item>
        <el-form-item label="状态">
          <el-switch v-model="adminForm.enabled" active-text="启用" inactive-text="停用" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="adminDialog.visible = false">取消</el-button>
        <el-button type="primary" :loading="adminDialog.submitting" @click="submitAdmin">保存</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Plus, Refresh, SwitchButton } from '@element-plus/icons-vue'
import StatusTag from '@/components/StatusTag.vue'
import { formatDateTime } from '@/utils/format'
import { getSettings, saveSettings, restartProxy } from '@/api/settings'
import {
  createAdminUser,
  deleteAdminUser,
  listAdminUsers,
  updateAdminUser
} from '@/api/adminUser'
import { useProjectStore } from '@/stores/project'

const projectStore = useProjectStore()

const LOG_LEVELS = ['Verbose', 'Debug', 'Information', 'Warning', 'Error', 'Fatal']

const loading = ref(false)
const restarting = ref(false)

const proxy = reactive({ port: 33060, maxConnections: 500, connectTimeoutSec: 10 })
const storage = reactive({ sqlitePath: '', autoBackup: true })
// 级别白名单与后端 LoggingSettingsDto 对齐（Serilog 用 Information，而非 Info）
const logging = reactive({ level: 'Information', auditRetentionDays: 30 })
const about = reactive({ version: '' })

// 三个面板独立 loading，避免一个面板保存时锁住其他面板的按钮
const saving = reactive({ proxy: false, storage: false, logging: false })

/* ------------------------------ 管理员账号 ------------------------------ */

const adminUsers = ref([])
const adminLoading = ref(false)
const adminFormRef = ref(null)
const adminDialog = reactive({ visible: false, mode: 'create', id: null, submitting: false })
const adminForm = reactive({ username: '', password: '', enabled: true })

// 仅新增管理员时密码必填；编辑留空表示保持原密码不变
const adminFormRules = {
  username: [{ required: true, message: '请填写用户名', trigger: 'blur' }],
  password: [
    {
      validator: (rule, value, callback) => {
        if (adminDialog.mode === 'create' && !value) callback(new Error('请填写密码'))
        else callback()
      },
      trigger: 'blur'
    }
  ]
}

async function loadAdminUsers() {
  adminLoading.value = true
  try {
    adminUsers.value = await listAdminUsers()
  } catch {
    adminUsers.value = []
  } finally {
    adminLoading.value = false
  }
}

function openAdminCreate() {
  adminDialog.mode = 'create'
  adminDialog.id = null
  adminForm.username = ''
  adminForm.password = ''
  adminForm.enabled = true
  adminDialog.visible = true
}

function openAdminEdit(row) {
  adminDialog.mode = 'edit'
  adminDialog.id = row.id
  adminForm.username = row.username
  adminForm.password = ''
  adminForm.enabled = Boolean(row.enabled)
  adminDialog.visible = true
}

// 编辑时只提交启用状态与可选密码：用户名不可改，改名需删除重建
async function submitAdmin() {
  if (!adminFormRef.value) return
  try {
    await adminFormRef.value.validate()
  } catch {
    return
  }
  adminDialog.submitting = true
  try {
    if (adminDialog.mode === 'edit') {
      const payload = { enabled: adminForm.enabled }
      if (adminForm.password) payload.password = adminForm.password
      await updateAdminUser(adminDialog.id, payload)
      ElMessage.success('管理员账号已更新')
    } else {
      await createAdminUser({
        username: adminForm.username.trim(),
        password: adminForm.password,
        enabled: adminForm.enabled
      })
      ElMessage.success('管理员账号已创建')
    }
    adminDialog.visible = false
    await loadAdminUsers()
  } catch {
    /* 拦截器已提示 */
  } finally {
    adminDialog.submitting = false
  }
}

async function toggleAdminStatus(row) {
  try {
    await updateAdminUser(row.id, { enabled: !row.enabled })
    row.enabled = !row.enabled
    ElMessage.success(row.enabled ? '管理员已启用' : '管理员已停用')
  } catch {
    /* 拦截器已提示 */
  }
}

// 用 prompt 输入新密码（不回显旧密码）；取消会 reject，直接返回即可
async function openAdminReset(row) {
  let value
  try {
    const result = await ElMessageBox.prompt(
      `为管理员 ${row.username} 设置新密码，保存后旧密码立即失效。`,
      '重置密码',
      {
        inputType: 'password',
        inputValidator: (input) => (input ? true : '请输入新密码'),
        confirmButtonText: '确认重置',
        cancelButtonText: '取消'
      }
    )
    value = result.value
  } catch {
    return
  }
  try {
    await updateAdminUser(row.id, { password: value })
    ElMessage.success('密码已重置')
  } catch {
    /* 拦截器已提示 */
  }
}

// 删除后该账号将无法登录控制台，必须二次确认
async function removeAdmin(row) {
  try {
    await ElMessageBox.confirm(
      `确定删除管理员 ${row.username} ？删除后该账号将无法登录控制台。`,
      '删除管理员',
      { type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消' }
    )
  } catch {
    return
  }
  try {
    await deleteAdminUser(row.id)
    ElMessage.success('管理员账号已删除')
    await loadAdminUsers()
  } catch {
    /* 拦截器已提示 */
  }
}

// 字段缺失时用 ?? 兜底，避免后端未下发时把表单置空。
// 保存接口回传完整设置，这里拆成按面板的应用函数：只回写刚保存的面板，
// 避免“保存代理面板”把日志面板尚未保存的编辑内容冲掉。
function applyProxy(data) {
  if (!data?.proxy) return
  proxy.port = data.proxy.port ?? 33060
  proxy.maxConnections = data.proxy.maxConnections ?? 500
  proxy.connectTimeoutSec = data.proxy.connectTimeoutSec ?? 10
}

function applyStorage(data) {
  if (!data?.storage) return
  storage.sqlitePath = data.storage.sqlitePath || ''
  storage.autoBackup = Boolean(data.storage.autoBackup)
}

function applyLogging(data) {
  if (!data?.logging) return
  logging.level = data.logging.level || 'Information'
  logging.auditRetentionDays = data.logging.auditRetentionDays ?? 30
}

function applyAbout(data) {
  if (data?.about) about.version = data.about.version || ''
}

// 首次加载/手动刷新时整页覆盖：此时没有“未保存的编辑”需要保护
function applyAll(data) {
  applyProxy(data)
  applyStorage(data)
  applyLogging(data)
  applyAbout(data)
}

async function loadSettings() {
  loading.value = true
  try {
    applyAll(await getSettings())
  } catch {
    /* 拦截器已提示 */
  } finally {
    loading.value = false
  }
}

// 保存只落库；监听端口、最大连接数属运行期参数，需重启代理才真正生效
async function saveProxy() {
  saving.proxy = true
  try {
    const data = await saveSettings({
      proxy: {
        port: proxy.port,
        maxConnections: proxy.maxConnections,
        connectTimeoutSec: proxy.connectTimeoutSec
      }
    })
    applyProxy(data)
    ElMessage.success(
      data?.restartRequired ? '代理服务设置已保存，端口/连接数需重启代理后生效' : '代理服务设置已保存'
    )
  } catch {
    /* 拦截器已提示 */
  } finally {
    saving.proxy = false
  }
}

async function saveStorage() {
  saving.storage = true
  try {
    applyStorage(await saveSettings({ storage: { autoBackup: storage.autoBackup } }))
    ElMessage.success('数据存储设置已保存')
  } catch {
    /* 拦截器已提示 */
  } finally {
    saving.storage = false
  }
}

async function saveLogging() {
  saving.logging = true
  try {
    applyLogging(
      await saveSettings({
        logging: {
          level: logging.level,
          auditRetentionDays: logging.auditRetentionDays
        }
      })
    )
    ElMessage.success('日志设置已保存')
  } catch {
    /* 拦截器已提示 */
  } finally {
    saving.logging = false
  }
}

async function handleRestart() {
  try {
    await ElMessageBox.confirm(
      '重启期间现有客户端连接会断开（收到 ERROR 2013 Lost connection），建议在业务低峰期操作。是否继续？',
      '重启代理',
      { type: 'warning', confirmButtonText: '重启', cancelButtonText: '取消' }
    )
  } catch {
    return
  }
  restarting.value = true
  try {
    const data = await restartProxy()
    ElMessage.success(`代理正在重启（${data?.restartedAt || '已提交'}），请稍后重新连接`)
  } catch {
    /* 拦截器已提示 */
  } finally {
    restarting.value = false
  }
}

// 一期无更新检查接口，不做“假检查”：只展示当前版本，避免给出误导性的“已是最新”结论
onMounted(() => {
  loadSettings()
  loadAdminUsers()
})
</script>

<style scoped>
.settings-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(420px, 1fr));
  gap: 16px;
}
.settings-grid .panel {
  height: fit-content;
}
.admin-panel {
  grid-column: 1 / -1;
}
.admin-name {
  font-weight: 600;
}
.admin-security {
  margin-top: 14px;
}
.restart-hint {
  margin-left: 12px;
  font-size: 12px;
  color: #e6a23c;
}
.form-unit {
  margin-left: 8px;
  font-size: 13px;
  color: var(--app-text-secondary);
}
.form-hint {
  margin-left: 12px;
  font-size: 12px;
  color: var(--app-text-secondary);
}
.mono-input :deep(input) {
  font-family: 'JetBrains Mono', Consolas, monospace;
}
.level-select {
  width: 160px;
}
.about-row {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 16px;
  padding: 10px 0;
  border-bottom: 1px dashed var(--app-border);
}
.about-row:last-of-type {
  border-bottom: none;
}
.about-label {
  font-size: 13px;
  color: var(--app-text-secondary);
}
.about-value {
  font-size: 13px;
  font-weight: 500;
}
.about-hint {
  margin-top: 16px;
}
.hint-box code {
  font-family: 'JetBrains Mono', Consolas, monospace;
  font-size: 12px;
  word-break: break-all;
}
</style>
