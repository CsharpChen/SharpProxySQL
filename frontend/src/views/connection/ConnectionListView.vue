<!--
  数据库连接（/connections）：当前项目 1 个主库 + N 个从库，连接串中的 Database 默认带出项目名（代理路由键）。
  数据来源：GET/POST/PUT/DELETE /api/projects/{projectId}/connections、/test、/{id}/test（api/connection）。
  关键交互：已有主库时禁用主库选项、编辑时角色不可改、新建或改动连接串字段后必须先测试成功才能保存、删除主库二次确认。
-->
<template>
  <div class="page-container">
    <div class="page-header">
      <div>
        <h2 class="page-title">数据库连接</h2>
        <p class="page-desc">
          当前项目：<b class="project-ref">{{ projectStore.currentProjectName }}</b>
          · 每个项目恰好 1 个主库 + N 个从库，连接串中的 Database 默认带出项目名。
        </p>
      </div>
      <div class="header-actions">
        <el-button :icon="Refresh" @click="loadData">刷新</el-button>
        <el-button type="primary" :icon="Plus" @click="openCreate">添加连接</el-button>
      </div>
    </div>

    <div class="stat-strip">
      <span>
        <strong :class="{ danger: masterCount === 0 }">{{ masterCount }}/1</strong>主库
      </span>
      <span class="stat-divider" />
      <span><strong>{{ slaveCount }}</strong>从库</span>
      <span class="stat-divider" />
      <span><strong>{{ connectedCount }}</strong>连接正常</span>
      <span class="stat-divider" />
      <span class="text-muted">连接状态每 15 秒自动检测</span>
      <span class="stat-divider" />
      <span class="text-muted">删除主库将终止该项目所有从库复制</span>
    </div>

    <div class="panel">
      <div class="toolbar">
        <el-radio-group v-model="roleFilter" size="default">
          <el-radio-button value="all">全部</el-radio-button>
          <el-radio-button value="master">主库</el-radio-button>
          <el-radio-button value="slave">从库</el-radio-button>
        </el-radio-group>
        <el-input
          v-model="keyword"
          placeholder="搜索名称 / 地址 / Database / Uid"
          clearable
          :prefix-icon="Search"
          class="search-input"
        />
        <div class="toolbar-spacer" />
        <span class="text-muted table-count">共 {{ filteredConnections.length }} 条</span>
      </div>

      <el-table v-loading="loading" :data="filteredConnections" row-key="id">
        <el-table-column label="名称" min-width="150">
          <template #default="{ row }">
            <div class="conn-name">
              <span>{{ row.name }}</span>
              <el-tag v-if="!row.enabled" size="small" type="info" effect="plain">停用</el-tag>
              <!-- 故障转移降级后的旧主库：由后台自动 fencing 并重建复制，追平后自动启用 -->
              <el-tooltip
                v-if="row.pendingRejoin"
                :content="row.rejoinMessage || '等待旧主库恢复后自动回归'"
                placement="top"
              >
                <el-tag size="small" type="warning" effect="plain">待回归</el-tag>
              </el-tooltip>
              <!-- 自动回归已追平、正在等待稳定窗口后切回主库 -->
              <el-tooltip
                v-if="row.failbackPending && !row.pendingRejoin"
                content="旧主库已追平，稳定窗口结束后自动切回为主库"
                placement="top"
              >
                <el-tag size="small" type="success" effect="plain">待切回</el-tag>
              </el-tooltip>
            </div>
            <div v-if="row.note" class="conn-note">{{ row.note }}</div>
          </template>
        </el-table-column>
        <el-table-column label="Server:Port" min-width="160">
          <template #default="{ row }">
            <span class="mono">{{ row.server }}:{{ row.port }}</span>
          </template>
        </el-table-column>
        <el-table-column label="Database" min-width="120">
          <template #default="{ row }">
            <span class="mono">{{ row.database }}</span>
            <el-tooltip
              v-if="row.database && row.database.toLowerCase() !== projectStore.currentProjectName.toLowerCase()"
              content="Database 与项目名不一致，仅跨库场景使用"
              placement="top"
            >
              <el-icon class="db-warning"><WarningFilled /></el-icon>
            </el-tooltip>
          </template>
        </el-table-column>
        <el-table-column label="Uid" width="100" prop="uid" />
        <el-table-column label="角色" width="88">
          <template #default="{ row }">
            <StatusTag :status="row.role" />
          </template>
        </el-table-column>
        <el-table-column label="连接状态" width="110">
          <template #default="{ row }">
            <StatusTag :status="row.status" />
          </template>
        </el-table-column>
        <el-table-column label="MySQL 版本" width="115">
          <template #default="{ row }">
            <span class="mono text-muted">{{ row.serverVersion || '—' }}</span>
          </template>
        </el-table-column>
        <el-table-column label="平台" width="96">
          <template #default="{ row }">
            <el-tooltip
              v-if="row.platform"
              content="复制配置片段与检查项按此平台生成"
              placement="top"
            >
              <el-tag size="small" effect="plain">{{ row.platform }}</el-tag>
            </el-tooltip>
            <span v-else class="text-muted">—</span>
          </template>
        </el-table-column>
        <el-table-column label="最近测试" width="165">
          <template #default="{ row }">
            <span class="text-muted">{{ formatDateTime(row.lastTestedAt) }}</span>
          </template>
        </el-table-column>
        <el-table-column label="操作" width="220" fixed="right">
          <template #default="{ row }">
            <el-button link type="primary" :loading="testingId === row.id" @click="testRow(row)">
              测试
            </el-button>
            <el-button link @click="openEdit(row)">编辑</el-button>
            <!-- 待回归 / 待切回的旧主库可一键退役：机器不再回接时用它收尾，避免巡检长期悬挂 -->
            <el-button v-if="isRetirable(row)" link type="warning" @click="retireOldMaster(row)">
              退役
            </el-button>
            <el-button link type="danger" @click="removeConnection(row)">删除</el-button>
          </template>
        </el-table-column>
        <template #empty>
          <div class="empty-block">
            <el-icon :size="46" class="empty-icon"><Connection /></el-icon>
            <div class="empty-title">当前项目还没有数据库连接</div>
            <div class="empty-desc">先添加 1 个主库，再添加 N 个从库，复制向导需要至少一个主库连接。</div>
            <el-button type="primary" :icon="Plus" @click="openCreate">添加第一个连接</el-button>
          </div>
        </template>
      </el-table>
    </div>

    <el-dialog
      v-model="dialogVisible"
      :title="editingId ? '编辑连接' : '添加连接'"
      width="720px"
      :close-on-click-modal="false"
      destroy-on-close
      @closed="resetForm"
    >
      <el-form label-position="top" class="conn-form">
        <div class="form-row">
          <el-form-item label="连接名称" required class="form-item">
            <el-input v-model="form.name" placeholder="例如 master-primary" maxlength="60" />
          </el-form-item>
          <el-form-item label="角色" required class="form-item">
            <el-select v-model="form.role" :disabled="Boolean(editingId)" placeholder="请选择角色" style="width: 100%">
              <el-option label="主库" value="master" :disabled="!editingId && masterCount >= 1">
                <span>主库</span>
                <span v-if="!editingId && masterCount >= 1" class="option-hint">已有主库，每项目仅允许一个</span>
              </el-option>
              <el-option label="从库" value="slave" />
            </el-select>
            <div v-if="editingId" class="field-tip">角色不可修改；如需互换请删除后重建。</div>
            <div v-else-if="masterCount >= 1" class="field-tip warning">
              当前项目已有主库，新增主库将被拒绝；请添加从库。
            </div>
          </el-form-item>
        </div>

        <el-form-item label="连接信息" required>
          <ConnStringInput
            v-model="form.conn"
            :project-name="projectStore.currentProjectName"
            :disabled="saving"
            @change="handleConnChange"
          />
        </el-form-item>

        <div class="form-row">
          <el-form-item label="备注" class="form-item">
            <el-input v-model="form.note" placeholder="可选" maxlength="100" />
          </el-form-item>
          <el-form-item label="最大连接数" class="form-item">
            <el-input-number v-model="form.maxConnections" :min="1" :max="10000" style="width: 100%" />
          </el-form-item>
        </div>

        <div v-if="form.role !== 'master'" class="form-row">
          <el-form-item label="读权重（仅从库生效）" class="form-item">
            <el-input-number v-model="form.weight" :min="1" :max="1000" style="width: 100%" />
          </el-form-item>
          <el-form-item label="连接启用" class="form-item">
            <el-switch v-model="form.enabled" :disabled="form.pendingRejoin" />
            <span class="field-tip inline">
              {{ form.pendingRejoin ? '旧主库回归中，追平后自动启用' : '停用后不参与路由与复制' }}
            </span>
          </el-form-item>
        </div>

        <!-- 测试结果与测试票据：新建或改动连接串字段后，必须先测试成功才能保存 -->
        <div v-if="testResult" class="test-result" :class="testResult.ok ? 'success' : 'error'">
          <el-icon>
            <CircleCheckFilled v-if="testResult.ok" />
            <CircleCloseFilled v-else />
          </el-icon>
          <div v-if="testResult.ok">
            连接成功 · 延迟 {{ testResult.latencyMs }} ms · MySQL {{ testResult.serverVersion }}
            <span v-if="testResult.platform"> · {{ testResult.platform }}</span>
          </div>
          <div v-else>
            连接失败：{{ testResult.error }}
            <div class="test-hint">请检查网络、账号密码、库是否存在，或端口是否放通。</div>
          </div>
        </div>

        <div v-if="requireTest && !testPassed" class="test-required">
          <el-icon><InfoFilled /></el-icon>
          新建连接或修改了 Server / Port / Database / Uid / Pwd 后，需先测试连接成功才能保存。
        </div>
      </el-form>

      <template #footer>
        <div class="dialog-footer">
          <el-button :loading="testing" @click="testFormConnection">
            <el-icon><Link /></el-icon>
            测试连接
          </el-button>
          <div class="footer-spacer" />
          <el-button @click="dialogVisible = false">取消</el-button>
          <el-tooltip
            :disabled="!(requireTest && !testPassed)"
            content="请先测试连接成功"
            placement="top"
          >
            <span>
              <el-button
                type="primary"
                :loading="saving"
                :disabled="requireTest && !testPassed"
                @click="saveConnection"
              >
                {{ editingId ? '保存修改' : '保存连接' }}
              </el-button>
            </span>
          </el-tooltip>
        </div>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { computed, onMounted, onUnmounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  CircleCheckFilled,
  CircleCloseFilled,
  Connection,
  InfoFilled,
  Link,
  Plus,
  Refresh,
  Search,
  WarningFilled
} from '@element-plus/icons-vue'
import ConnStringInput from '@/components/ConnStringInput.vue'
import StatusTag from '@/components/StatusTag.vue'
import {
  createConnection,
  deleteConnection,
  listConnections,
  retireConnection,
  testConnection,
  testSavedConnection,
  updateConnection
} from '@/api/connection'
import { buildConnectionString, formatDateTime, maskConnectionString, parseConnectionString } from '@/utils/format'
import { useProjectStore } from '@/stores/project'

const projectStore = useProjectStore()

const loading = ref(false)
const connections = ref([])
const roleFilter = ref('all')
const keyword = ref('')
const testingId = ref(null)

// 后台连接探测周期与服务端一致；静默轮询只刷新数据，不显示 loading，也不打断正在编辑的弹窗
const HEALTH_POLL_INTERVAL = 15000
let healthTimer = null

const dialogVisible = ref(false)
const editingId = ref(null)
const saving = ref(false)
const testing = ref(false)
const testResult = ref(null)
const testPassed = ref(false)
const requireTest = ref(true)

// 新建时 Database 默认带出项目名（= 路由键），允许手动覆盖以支持跨库场景
const emptyConn = () => ({
  server: '',
  port: 3306,
  database: projectStore.currentProjectName || '',
  uid: '',
  password: '',
  charset: 'utf8mb4',
  extras: {}
})

const form = reactive({
  name: '',
  role: '',
  conn: emptyConn(),
  note: '',
  weight: 100,
  maxConnections: 100,
  enabled: true,
  pendingRejoin: false
})

// 主库最多 1 个：该统计同时驱动顶部统计条与「主库」选项的禁用条件
const masterCount = computed(() => connections.value.filter((item) => item.role === 'master').length)
const slaveCount = computed(() => connections.value.filter((item) => item.role === 'slave').length)
const connectedCount = computed(() => connections.value.filter((item) => item.status === 'connected').length)

// 项目内连接数量有限，角色筛选与关键字都在前端完成，无需再请求接口
const filteredConnections = computed(() => {
  const key = keyword.value.trim().toLowerCase()
  return connections.value.filter((row) => {
    if (roleFilter.value !== 'all' && row.role !== roleFilter.value) return false
    if (!key) return true
    return [row.name, row.server, row.database, row.uid, row.note]
      .filter(Boolean)
      .some((value) => String(value).toLowerCase().includes(key))
  })
})

async function loadData() {
  loading.value = true
  try {
    connections.value = await listConnections(projectStore.currentProjectId)
    if (projectStore.currentProjectName) {
      form.conn.database = form.conn.database || projectStore.currentProjectName
    }
  } catch {
    /* 拦截器已提示 */
  } finally {
    loading.value = false
  }
}

// 已有主库时默认角色给从库，避免默认值提交后必然被后端拒绝
function openCreate() {
  editingId.value = null
  dialogVisible.value = true
  form.name = ''
  form.role = masterCount.value >= 1 ? 'slave' : 'master'
  form.conn = emptyConn()
  form.note = ''
  form.weight = 100
  form.maxConnections = 100
  form.enabled = true
  form.pendingRejoin = false
  testResult.value = null
  testPassed.value = false
  requireTest.value = true
}

// 连接串解析回填（含密码），页面不单独展示密码；编辑时视为连接字段未改动，可直接保存
function openEdit(row) {
  editingId.value = row.id
  dialogVisible.value = true
  const parsed = parseConnectionString(row.connectionString)
  form.name = row.name
  form.role = row.role
  form.conn = {
    server: parsed.server,
    port: parsed.port,
    database: parsed.database,
    uid: parsed.uid,
    password: parsed.password,
    charset: parsed.charset || 'utf8mb4',
    extras: parsed.extras || {}
  }
  form.note = row.note || ''
  form.weight = row.weight || 100
  form.maxConnections = row.maxConnections || 100
  form.enabled = row.enabled !== false
  form.pendingRejoin = row.pendingRejoin === true
  testResult.value = null
  testPassed.value = true
  requireTest.value = false
}

function resetForm() {
  // 关闭弹窗即作废在途测试，避免下次打开弹窗时旧回包写入结果
  testSeq += 1
  testResult.value = null
  testPassed.value = false
  requireTest.value = true
  form.pendingRejoin = false
  editingId.value = null
}

// 连接串任一字段改动都会回调：作废已有测试票据，必须重新测试成功才能保存
function handleConnChange() {
  // 在途测试也一并作废：@change 只在失焦时触发，不能只依赖它拦下所有编辑
  testSeq += 1
  if (testPassed.value) {
    testPassed.value = false
    testResult.value = null
  }
  requireTest.value = true
}

// Database 留空时回落到项目名，保证连接串里的路由键与当前项目一致
function buildFormConnection() {
  const conn = {
    ...form.conn,
    database: form.conn.database || projectStore.currentProjectName
  }
  return buildConnectionString(conn)
}

function validateConnection(needName = true) {
  if (needName && !form.name.trim()) {
    ElMessage.warning('请填写连接名称')
    return false
  }
  if (!editingId.value && !form.role) {
    ElMessage.warning('请选择连接角色')
    return false
  }
  const conn = form.conn
  if (!conn.server) {
    ElMessage.warning('请填写 Server')
    return false
  }
  if (!conn.uid) {
    ElMessage.warning('请填写 Uid')
    return false
  }
  if (!conn.database && !projectStore.currentProjectName) {
    ElMessage.warning('请填写 Database')
    return false
  }
  return true
}

// 测试票据只对当前表单内容有效：仅当本次测试成功才置 testPassed。
// 回包时还要比对发起测试时的连接串，防止“测试 A 地址 → 改填 B 地址 → A 的回包到达”把 B 放行。
let testSeq = 0
async function testFormConnection() {
  if (testing.value) return
  if (!validateConnection(false)) return
  const target = buildFormConnection()
  const seq = ++testSeq
  testing.value = true
  try {
    const result = await testConnection(projectStore.currentProjectId, target)
    if (seq !== testSeq || target !== buildFormConnection()) return
    testResult.value = result
    testPassed.value = Boolean(result.ok)
    if (result.ok) {
      ElMessage.success(`连接成功，延迟 ${result.latencyMs} ms`)
    }
  } catch {
    if (seq === testSeq) testPassed.value = false
  } finally {
    testing.value = false
  }
}

// 双重校验：字段完整性 + 测试票据；保存后刷新 store，让顶栏与仪表盘同步
async function saveConnection() {
  if (!validateConnection(true)) return
  if (requireTest.value && !testPassed.value) {
    ElMessage.warning('请先测试连接成功再保存')
    return
  }
  saving.value = true
  try {
    const payload = {
      name: form.name.trim(),
      role: form.role,
      connectionString: buildFormConnection(),
      note: form.note.trim(),
      weight: form.weight,
      maxConnections: form.maxConnections,
      enabled: form.enabled
    }
    if (editingId.value) {
      await updateConnection(projectStore.currentProjectId, editingId.value, payload)
      ElMessage.success('连接已保存')
    } else {
      await createConnection(projectStore.currentProjectId, payload)
      ElMessage.success('连接已创建')
    }
    dialogVisible.value = false
    await loadData()
    projectStore.refreshCurrent().catch(() => {})
  } catch {
    /* 拦截器已提示 */
  } finally {
    saving.value = false
  }
}

// 就地更新该行状态与最近测试时间，不整表重载，保留筛选与滚动位置
async function testRow(row) {
  testingId.value = row.id
  try {
    const result = await testSavedConnection(projectStore.currentProjectId, row.id)
    row.status = result.ok ? 'connected' : 'error'
    row.serverVersion = result.serverVersion
    row.platform = result.platform || row.platform
    row.latencyMs = result.latencyMs
    row.lastTestedAt = new Date().toISOString()
    if (result.ok) {
      ElMessage.success(`连接成功 · 延迟 ${result.latencyMs} ms · MySQL ${result.serverVersion}`)
    } else {
      ElMessage.error(`连接失败：${result.error}`)
    }
  } catch {
    /* 拦截器已提示 */
  } finally {
    testingId.value = null
  }
}

// 只有被故障转移/切回降级、且仍挂着待回归/待切回标记的旧主库才提供“退役”
const isRetirable = (row) => row.role === 'slave' && (row.pendingRejoin || row.failbackPending)

// 退役不可逆（连接与链路直接删除），沿用提升时“输入连接名确认”的高危确认方式
async function retireOldMaster(row) {
  const state = row.pendingRejoin ? '待回归' : '待切回'
  try {
    await ElMessageBox.prompt(
      `即将退役旧主库 ${row.name}（当前${state}）：连接及其复制链路、读写权重、故障转移候选都会被删除，` +
        '后台不再对它做自动回归 / 自动切回。请仅在该机器不会再恢复上线时退役。' +
        `请输入连接名称「${row.name}」确认：`,
      '退役旧主库',
      {
        type: 'error',
        confirmButtonText: '退役并删除',
        cancelButtonText: '取消',
        inputPlaceholder: row.name,
        inputValidator: (value) => (String(value || '').trim() === row.name ? true : '连接名称不匹配')
      }
    )
  } catch {
    return
  }
  try {
    const result = await retireConnection(projectStore.currentProjectId, row.id)
    ElMessage.success(`旧主库 ${result?.retired || row.name} 已退役`)
    if (result?.warning) ElMessage.warning(result.warning)
    await loadData()
    projectStore.refreshCurrent().catch(() => {})
  } catch {
    /* 拦截器已提示 */
  }
}

// 删除主库会终止该项目所有从库复制，因此用 error 级确认并单独提示后果
async function removeConnection(row) {
  const isMaster = row.role === 'master'
  const message = isMaster
    ? `删除主库 ${row.name} 将终止该项目所有从库复制，并清理相关复制关系、读写权重与故障转移候选。确认删除？`
    : `确定删除从库连接 ${row.name} 吗？相关路由权重与复制链接会被清理。`
  try {
    await ElMessageBox.confirm(message, isMaster ? '删除主库' : '删除连接', {
      confirmButtonText: '删除',
      cancelButtonText: '取消',
      type: isMaster ? 'error' : 'warning'
    })
  } catch {
    return
  }
  try {
    await deleteConnection(projectStore.currentProjectId, row.id)
    ElMessage.success('连接已删除')
    await loadData()
    projectStore.refreshCurrent().catch(() => {})
  } catch {
    /* 拦截器已提示 */
  }
}

onMounted(() => {
  loadData()
  healthTimer = window.setInterval(refreshHealthSilently, HEALTH_POLL_INTERVAL)
})

onUnmounted(() => {
  if (healthTimer) window.clearInterval(healthTimer)
  healthTimer = null
})

// 后台探测结果由服务端写入，这里只重新拉取列表；失败保持旧数据，避免提示刷屏
async function refreshHealthSilently() {
  if (document.hidden || dialogVisible.value || loading.value) return
  try {
    connections.value = await listConnections(projectStore.currentProjectId)
  } catch {
    /* 拦截器已提示 */
  }
}
</script>

<style scoped>
.project-ref {
  color: var(--el-color-primary);
  font-family: 'JetBrains Mono', Consolas, monospace;
}
.header-actions {
  display: flex;
  gap: 10px;
}
.search-input {
  width: 280px;
}
.table-count {
  font-size: 12px;
}
.conn-name {
  display: flex;
  align-items: center;
  gap: 8px;
  font-weight: 600;
}
.conn-note {
  font-size: 11.5px;
  color: var(--app-text-secondary);
  margin-top: 2px;
}
.db-warning {
  color: #e6a23c;
  margin-left: 6px;
  vertical-align: -2px;
}
.empty-icon {
  color: var(--el-color-primary-light-3);
}
.conn-form :deep(.el-form-item__label) {
  font-weight: 500;
}
.form-row {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 0 16px;
}
.form-item {
  min-width: 0;
}
.field-tip {
  font-size: 11.5px;
  color: var(--app-text-secondary);
  margin-top: 5px;
  line-height: 1.5;
}
.field-tip.warning {
  color: #e6a23c;
}
.field-tip.inline {
  margin-left: 10px;
  margin-top: 0;
}
.option-hint {
  float: right;
  font-size: 11px;
  color: var(--app-text-secondary);
  margin-left: 14px;
}
.test-result {
  display: flex;
  gap: 9px;
  align-items: flex-start;
  padding: 11px 13px;
  border-radius: 9px;
  font-size: 13px;
  line-height: 1.6;
  margin-bottom: 12px;
}
.test-result.success {
  background: rgba(103, 194, 58, 0.08);
  border: 1px solid rgba(103, 194, 58, 0.28);
  color: #529b2e;
}
.test-result.error {
  background: rgba(245, 108, 108, 0.08);
  border: 1px solid rgba(245, 108, 108, 0.28);
  color: #c45656;
}
.test-result .el-icon {
  margin-top: 3px;
  flex: none;
}
.test-hint {
  font-size: 12px;
  color: var(--app-text-secondary);
  margin-top: 2px;
}
.test-required {
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 12px;
  color: #e6a23c;
  padding: 8px 10px;
  border-radius: 7px;
  background: rgba(230, 162, 60, 0.08);
}
.dialog-footer {
  display: flex;
  align-items: center;
  width: 100%;
}
.footer-spacer {
  flex: 1;
}
@media (max-width: 760px) {
  .form-row {
    grid-template-columns: 1fr;
  }
  .search-input {
    width: 100%;
  }
}
</style>
