<!--
  项目管理（/projects）：项目是连接、复制、读写分离与审计数据的根；项目名即客户端连接串的 Database 与代理路由键。
  数据来源：GET/POST/PUT/PATCH/DELETE /api/projects、/check-name、/{id}/status（api/project），列表经 project store 统一维护。
  关键交互：项目名创建后不可改、格式本地校验通过后才 300ms 防抖查重、删除二次确认（有残留数据会被后端拒绝）、启用开关即时生效。
-->
<template>
  <div class="page-container">
    <div class="page-header">
      <div>
        <h2 class="page-title">项目管理</h2>
        <p class="page-desc">
          一个项目对应一套主从复制与一份读写分离策略；项目名即客户端连接串中的 Database，也是代理路由键。
        </p>
      </div>
      <div class="header-actions">
        <el-button :icon="Refresh" @click="loadData">刷新</el-button>
        <el-button type="primary" :icon="Plus" @click="openCreate">新建项目</el-button>
      </div>
    </div>

    <div class="stat-strip">
      <span><strong>{{ projects.length }}</strong>项目总数</span>
      <span class="stat-divider" />
      <span><strong>{{ enabledCount }}</strong>已启用</span>
      <span class="stat-divider" />
      <span><strong :class="{ danger: errorCount > 0 }">{{ healthyCount }}</strong>复制正常</span>
      <span class="stat-divider" />
      <span><strong>{{ slaveCount }}</strong>从库总数</span>
    </div>

    <div v-loading="loading" class="panel">
      <template v-if="projects.length">
        <el-table :data="projects" row-key="id" class="project-table">
          <el-table-column label="项目名 / 显示名" min-width="230">
            <template #default="{ row }">
              <div class="project-name-cell">
                <div class="name-line">
                  <span class="mono project-name">{{ row.name }}</span>
                  <el-tag v-if="row.gtidMode === 'ON'" size="small" type="info" effect="plain">GTID</el-tag>
                </div>
                <div class="display-name">{{ row.displayName || '未设置显示名' }}</div>
              </div>
            </template>
          </el-table-column>
          <el-table-column label="主库地址" min-width="160">
            <template #default="{ row }">
              <span v-if="row.masterAddress" class="mono">{{ row.masterAddress }}</span>
              <span v-else class="text-muted">未添加主库</span>
            </template>
          </el-table-column>
          <el-table-column label="从库数量" width="100" align="center">
            <template #default="{ row }">
              <span class="slave-count">{{ row.slaveCount }}</span>
            </template>
          </el-table-column>
          <el-table-column label="复制状态" width="120">
            <template #default="{ row }">
              <StatusTag :status="row.replicationStatus" />
            </template>
          </el-table-column>
          <el-table-column label="读写分离" width="120">
            <template #default="{ row }">
              <StatusTag :status="row.routingConfigured ? 'configured' : 'none'" />
            </template>
          </el-table-column>
          <el-table-column label="启用" width="88" align="center">
            <template #default="{ row }">
              <el-switch
                :model-value="row.enabled"
                :loading="switchingId === row.id"
                @change="(value) => toggleEnabled(row, value)"
              />
            </template>
          </el-table-column>
          <el-table-column label="操作" width="210" fixed="right">
            <template #default="{ row }">
              <el-button link type="primary" @click="enterProject(row)">
                进入
                <el-icon class="el-icon--right"><ArrowRight /></el-icon>
              </el-button>
              <el-button link @click="openEdit(row)">编辑</el-button>
              <el-button link type="danger" @click="removeProject(row)">删除</el-button>
            </template>
          </el-table-column>
          <template #empty>
            <div class="empty-block">
              <el-icon :size="44" class="empty-icon"><FolderOpened /></el-icon>
              <div class="empty-title">还没有项目</div>
              <div class="empty-desc">新建第一个项目 → 添加主从连接 → 运行复制向导</div>
              <el-button type="primary" :icon="Plus" @click="openCreate">新建第一个项目</el-button>
            </div>
          </template>
        </el-table>
      </template>

      <div v-else-if="!loading" class="empty-block">
        <el-icon :size="48" class="empty-icon"><FolderOpened /></el-icon>
        <div class="empty-title">还没有项目</div>
        <div class="empty-desc">一个项目 = 一套主从复制。按顺序完成下面三步即可开始：</div>
        <div class="empty-steps">
          <div class="empty-step"><span>1</span>新建项目</div>
          <el-icon><ArrowRight /></el-icon>
          <div class="empty-step"><span>2</span>添加主从连接</div>
          <el-icon><ArrowRight /></el-icon>
          <div class="empty-step"><span>3</span>运行复制向导</div>
        </div>
        <el-button type="primary" :icon="Plus" @click="openCreate">新建第一个项目</el-button>
      </div>
    </div>

    <el-dialog
      v-model="dialog.visible"
      :title="dialog.mode === 'create' ? '新建项目' : '编辑项目'"
      width="560px"
      :close-on-click-modal="false"
      destroy-on-close
      @closed="resetForm"
    >
      <el-form :model="form" label-position="top" class="project-form">
        <el-form-item label="项目名（= 客户端连接串 Database）" required>
          <el-input
            v-model="form.name"
            :disabled="dialog.mode === 'edit' || dialog.submitting"
            placeholder="例如 Aproject"
            maxlength="64"
            class="mono"
            @input="handleNameInput"
          >
            <template v-if="nameCheck.state === 'checking'" #suffix>
              <el-icon class="is-loading"><Loading /></el-icon>
            </template>
          </el-input>
          <!-- 实时查重反馈：idle 展示静态规则说明，checking/available/taken/invalid 展示请求结果 -->
          <div class="name-feedback" :class="nameCheck.state">
            <template v-if="nameCheck.state === 'available'">
              <el-icon><CircleCheckFilled /></el-icon>{{ nameCheck.message }}
            </template>
            <template v-else-if="nameCheck.state === 'taken' || nameCheck.state === 'invalid'">
              <el-icon><WarningFilled /></el-icon>{{ nameCheck.message }}
            </template>
            <template v-else>
              项目名唯一且大小写不敏感（Aproject 与 aproject 视为重复）；创建后不可修改。
            </template>
          </div>
          <div v-if="dialog.mode === 'edit'" class="name-feedback">
            改名请新建项目并调整客户端连接串。
          </div>
        </el-form-item>
        <el-form-item label="显示名">
          <el-input v-model="form.displayName" placeholder="便于识别的名称，例如 订单主从集群" maxlength="60" />
        </el-form-item>
        <el-form-item label="备注">
          <el-input v-model="form.note" type="textarea" :rows="2" placeholder="可选" maxlength="200" show-word-limit />
        </el-form-item>
        <el-form-item v-if="dialog.mode === 'create'" label="启用">
          <el-switch v-model="form.enabled" />
          <span class="enabled-tip">停用后新连接将返回 ERROR 1049</span>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="dialog.visible = false">取消</el-button>
        <el-button
          type="primary"
          :loading="dialog.submitting"
          :disabled="dialog.mode === 'create' && nameCheck.state === 'checking'"
          @click="submitProject"
        >
          {{ dialog.mode === 'create' ? '创建项目' : '保存修改' }}
        </el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  ArrowRight,
  CircleCheckFilled,
  FolderOpened,
  Loading,
  Plus,
  Refresh,
  WarningFilled
} from '@element-plus/icons-vue'
import StatusTag from '@/components/StatusTag.vue'
import { useProjectStore } from '@/stores/project'
import {
  checkProjectName,
  createProject,
  deleteProject,
  setProjectStatus,
  updateProject
} from '@/api/project'

const router = useRouter()
const projectStore = useProjectStore()

const loading = ref(false)
const projects = ref([])
const switchingId = ref(null)

const dialog = reactive({ visible: false, mode: 'create', id: null, submitting: false })
const form = reactive({ name: '', displayName: '', note: '', enabled: true })
const nameCheck = reactive({ state: 'idle', message: '' })
let checkTimer = null
let checkSeq = 0

// 顶部统计条全部由列表派生，不额外请求接口
const enabledCount = computed(() => projects.value.filter((item) => item.enabled).length)
const errorCount = computed(() => projects.value.filter((item) => item.replicationStatus === 'error').length)
const healthyCount = computed(() => projects.value.filter((item) => item.replicationStatus === 'ok').length)
const slaveCount = computed(() => projects.value.reduce((sum, item) => sum + (item.slaveCount || 0), 0))

// 走 store 统一刷新，保证本页列表与顶栏项目切换器使用同一份数据
async function loadData() {
  loading.value = true
  try {
    await projectStore.loadProjects()
    projects.value = projectStore.projects
  } catch {
    /* 拦截器已提示 */
  } finally {
    loading.value = false
  }
}

function openCreate() {
  dialog.mode = 'create'
  dialog.id = null
  dialog.visible = true
  resetForm()
}

function openEdit(row) {
  dialog.mode = 'edit'
  dialog.id = row.id
  dialog.visible = true
  form.name = row.name
  form.displayName = row.displayName || ''
  form.note = row.note || ''
  form.enabled = row.enabled
  nameCheck.state = 'idle'
  nameCheck.message = ''
}

function resetForm() {
  if (dialog.mode === 'create') {
    form.name = ''
    form.displayName = ''
    form.note = ''
    form.enabled = true
  }
  nameCheck.state = 'idle'
  nameCheck.message = ''
  clearTimeout(checkTimer)
  checkSeq += 1
}

// 「不以数字开头」是产品约束（MySQL 本身允许），目的是让项目名可直接作为客户端 Database 使用
function validateNameFormat(name) {
  if (!name) return '请输入项目名'
  if (name.length > 64) return '项目名不能超过 64 个字符'
  if (/^\d/.test(name)) return '项目名不能以数字开头（产品约束，便于直接作为 Database 使用）'
  if (!/^[A-Za-z_][A-Za-z0-9_]*$/.test(name)) return '仅允许字母、数字、下划线，且以字母或下划线开头'
  return ''
}

// 先做本地格式校验，不合法不发查重请求；checkSeq 递增用于丢弃晚到的旧响应，避免竞态覆盖
function handleNameInput() {
  clearTimeout(checkTimer)
  nameCheck.message = ''
  const name = form.name.trim()
  if (!name) {
    nameCheck.state = 'idle'
    return
  }
  const formatError = validateNameFormat(name)
  if (formatError) {
    nameCheck.state = 'invalid'
    nameCheck.message = formatError
    return
  }
  nameCheck.state = 'checking'
  nameCheck.message = '正在检查项目名...'
  const seq = ++checkSeq
  checkTimer = setTimeout(async () => {
    try {
      const result = await checkProjectName(name)
      if (seq !== checkSeq) return
      if (result.available) {
        nameCheck.state = 'available'
        nameCheck.message = '项目名可用'
      } else {
        nameCheck.state = 'taken'
        nameCheck.message = '项目名已存在（大小写不敏感）'
      }
    } catch {
      if (seq === checkSeq) {
        nameCheck.state = 'idle'
        nameCheck.message = '查重请求失败，保存时将再次校验'
      }
    }
  }, 300)
}

// 提交前再校验一次：查重可能失败或仍在进行中，最终唯一性以保存时后端唯一约束为准
async function submitProject() {
  if (dialog.submitting) return
  if (!dialog.id) {
    const formatError = validateNameFormat(form.name.trim())
    if (formatError) {
      nameCheck.state = 'invalid'
      nameCheck.message = formatError
      return
    }
    if (nameCheck.state === 'taken') {
      ElMessage.warning('项目名已存在（大小写不敏感）')
      return
    }
  }
  dialog.submitting = true
  try {
    if (dialog.mode === 'create') {
      const created = await createProject({
        name: form.name.trim(),
        displayName: form.displayName.trim(),
        note: form.note.trim(),
        enabled: form.enabled
      })
      ElMessage.success('项目创建成功')
      dialog.visible = false
      await loadData()
      if (created) projectStore.select(created)
    } else {
      await updateProject(dialog.id, {
        displayName: form.displayName.trim(),
        note: form.note.trim()
      })
      ElMessage.success('项目已更新')
      dialog.visible = false
      await loadData()
      if (projectStore.currentProjectId === dialog.id) {
        await projectStore.refreshCurrent().catch(() => {})
      }
    }
  } catch {
    /* 拦截器已提示 */
  } finally {
    dialog.submitting = false
  }
}

// 同步 projectStore.enabled，避免顶栏项目状态与列表开关显示不一致
async function toggleEnabled(row, enabled) {
  switchingId.value = row.id
  try {
    await setProjectStatus(row.id, enabled)
    row.enabled = enabled
    ElMessage.success(enabled ? `项目 ${row.name} 已启用` : `项目 ${row.name} 已停用`)
    if (projectStore.currentProjectId === row.id) {
      projectStore.enabled = enabled
    }
  } catch {
    /* 拦截器已提示 */
  } finally {
    switchingId.value = null
  }
}

function enterProject(row) {
  projectStore.select(row)
  router.push('/dashboard')
}

// 删除不可恢复；项目下仍有连接、复制关系或代理账号时后端会拒绝，需先清理
async function removeProject(row) {
  try {
    await ElMessageBox.confirm(
      `删除项目 ${row.name} 后，该项目下的配置与审计数据将不可恢复。项目下存在连接、复制关系或代理账号时会被拒绝删除；代理账号可前往「用户管理」页面清理后重试。`,
      '删除项目',
      { confirmButtonText: '删除', cancelButtonText: '取消', type: 'warning' }
    )
  } catch {
    return
  }
  try {
    await deleteProject(row.id)
    ElMessage.success('项目已删除')
    if (projectStore.currentProjectId === row.id) projectStore.clear()
    await loadData()
  } catch {
    /* 拦截器已提示 */
  }
}

onMounted(loadData)
onBeforeUnmount(() => clearTimeout(checkTimer))
</script>

<style scoped>
.header-actions {
  display: flex;
  gap: 10px;
  flex-wrap: wrap;
}
.stat-strip strong.danger {
  color: #f56c6c;
}
.project-table {
  width: 100%;
}
.project-name-cell {
  display: flex;
  flex-direction: column;
  gap: 3px;
}
.name-line {
  display: flex;
  align-items: center;
  gap: 8px;
}
.project-name {
  font-size: 13.5px;
  font-weight: 650;
  color: var(--app-text);
}
.display-name {
  font-size: 12px;
  color: var(--app-text-secondary);
}
.slave-count {
  font-weight: 600;
  font-size: 14px;
}
.empty-icon {
  color: var(--el-color-primary-light-3);
}
.empty-steps {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 12px;
  margin: 10px 0 22px;
  flex-wrap: wrap;
  color: var(--app-text-secondary);
  font-size: 12.5px;
}
.empty-step {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 6px 12px;
  border-radius: 8px;
  border: 1px dashed var(--app-border);
  background: var(--app-panel-soft);
}
.empty-step span {
  width: 18px;
  height: 18px;
  border-radius: 50%;
  background: rgba(64, 158, 255, 0.14);
  color: var(--el-color-primary);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  font-size: 11px;
  font-weight: 700;
}
.project-form {
  padding-right: 4px;
}
.name-feedback {
  margin-top: 6px;
  font-size: 12px;
  line-height: 1.6;
  color: var(--app-text-secondary);
  display: flex;
  align-items: center;
  gap: 5px;
}
.name-feedback.available {
  color: #67c23a;
}
.name-feedback.taken,
.name-feedback.invalid {
  color: #f56c6c;
}
.name-feedback.checking {
  color: var(--el-color-primary);
}
.enabled-tip {
  margin-left: 10px;
  font-size: 12px;
  color: var(--app-text-secondary);
}
</style>
