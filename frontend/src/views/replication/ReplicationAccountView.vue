<!--
  ReplicationAccountView · 项目统一复制账号管理（/replication-accounts，按当前项目）
  职责：维护一个项目一套复制凭据，区分“已有账号接入”和“新建账号”两种添加方式；
        已有账号必须先验证登录与复制权限，缺权限自动补授权后复验，全部通过才加密保存。
  数据来源：
    GET  /projects/{id}/replication/account                 当前统一账号（不含密码）
    POST /projects/{id}/replication/account/check           只读探测账号是否存在
    POST /projects/{id}/replication/account/attach          已有账号：验证 → 补授权 → 复验 → 保存
    POST /projects/{id}/replication/account/create          新建账号：创建 → 授权 → 验证 → 保存
    POST /projects/{id}/replication/account/test            测试已保存密码
    POST /projects/{id}/replication/account/verify-nodes    全部节点验证
    GET  /projects/{id}/connections                         主库下拉与平台展示
  安全：密码只在请求体内透传，成功后立即清空输入；页面不写 localStorage，不展示密文。
-->
<template>
  <div class="page-container">
    <div class="page-header">
      <div>
        <h2 class="page-title">复制账号</h2>
        <p class="page-desc">
          项目 <b class="project-ref">{{ projectStore.currentProjectName }}</b>
          的统一复制凭据。复制向导、从库重指向与旧主自动回归都复用这套账号，
          密码以 AES-GCM 密文落库。
        </p>
      </div>
      <div class="header-actions">
        <el-button @click="router.push('/replication-setup')">复制引导向导</el-button>
        <el-button :icon="Refresh" :loading="loading" @click="refreshAll">刷新</el-button>
      </div>
    </div>

    <div class="panel">
      <div class="panel-head">
        <div>
          <div class="panel-title">当前统一账号</div>
          <div class="panel-sub">
            主库 <b class="mono">{{ account?.masterName || '—' }}</b>
            · <span class="mono">{{ account?.masterAddress || '—' }}</span>
            <span v-if="masterPlatform"> · {{ masterPlatform }}</span>
          </div>
        </div>
        <div class="account-tags">
          <el-tag v-if="account?.hasPassword" type="success" effect="plain" size="small">已保存密码</el-tag>
          <el-tag v-else type="warning" effect="plain" size="small">未保存密码</el-tag>
          <span v-if="account?.updatedAt" class="text-muted small-text">
            更新于 {{ formatTime(account.updatedAt) }}
          </span>
        </div>
      </div>
      <div class="panel-body">
        <div class="account-summary mono">{{ account?.user || 'repl' }}@{{ account?.host || '%' }}</div>
        <div class="summary-actions">
          <el-button :loading="testing" :disabled="!account?.hasPassword" @click="testSavedPassword">
            测试已保存密码
          </el-button>
          <el-button :loading="verifying" :disabled="!account?.hasPassword" @click="verifyNodes">
            验证全部节点
          </el-button>
        </div>

        <el-alert
          v-if="testResult"
          :type="testResult.ok ? 'success' : 'error'"
          show-icon
          :closable="false"
          class="inline-alert"
          :title="testResult.ok ? '已保存密码验证通过' : '已保存密码验证失败'"
        >
          <template #default>
            <span v-if="testResult.ok">
              命中 Host：<code>{{ testResult.matchedHost || '%' }}</code>
              <template v-if="testResult.canReplicate === false">
                · 缺少权限：
                <code>{{ (testResult.missingPrivileges || []).join('、') }}</code>
                （可在下方重新接入以自动补授权）
              </template>
              <template v-else> · 复制权限齐备</template>
            </span>
            <span v-else>{{ testResult.error }}</span>
          </template>
        </el-alert>

        <div v-if="nodes.length" class="verify-table">
          <div class="verify-title">全部节点验证结果</div>
          <el-table :data="nodes" size="small" border>
            <el-table-column prop="name" label="连接" min-width="150" />
            <el-table-column prop="address" label="地址" min-width="150" />
            <el-table-column label="角色" width="90">
              <template #default="{ row }">
                <el-tag size="small" :type="row.role === 'master' ? 'danger' : 'info'" effect="plain">
                  {{ row.role === 'master' ? '主库' : '从库' }}
                </el-tag>
              </template>
            </el-table-column>
            <el-table-column label="状态" width="110">
              <template #default="{ row }">
                <el-tag v-if="row.pendingRejoin" size="small" type="warning" effect="plain">待自动回归</el-tag>
                <el-tag v-else-if="!row.enabled" size="small" type="info" effect="plain">已停用</el-tag>
                <el-tag v-else size="small" type="success" effect="plain">启用</el-tag>
              </template>
            </el-table-column>
            <el-table-column label="登录验证" width="100">
              <template #default="{ row }">
                <el-tag size="small" :type="row.ok ? 'success' : 'danger'" effect="dark">
                  {{ row.ok ? '通过' : '失败' }}
                </el-tag>
              </template>
            </el-table-column>
            <el-table-column label="复制权限" width="120">
              <template #default="{ row }">
                <el-tag v-if="row.canReplicate === true" size="small" type="success" effect="plain">齐备</el-tag>
                <el-tag v-else-if="row.canReplicate === false" size="small" type="warning" effect="plain">
                  缺少 {{ (row.missingPrivileges || []).join('/') }}
                </el-tag>
                <span v-else class="text-muted">—</span>
              </template>
            </el-table-column>
            <el-table-column prop="matchedHost" label="命中 Host" width="130" />
            <el-table-column prop="error" label="错误" min-width="200" show-overflow-tooltip />
          </el-table>
        </div>
      </div>
    </div>

    <div class="panel">
      <div class="panel-head">
        <div>
          <div class="panel-title">添加 / 更换复制账号</div>
          <div class="panel-sub">一个项目只保留一套统一凭据；保存成功后覆盖当前账号</div>
        </div>
        <el-radio-group v-model="mode" @change="onModeChange">
          <el-radio-button value="existing">已有复制账号</el-radio-button>
          <el-radio-button value="new">新建复制账号</el-radio-button>
        </el-radio-group>
      </div>
      <div class="panel-body">
        <el-alert
          v-if="mode === 'existing'"
          type="info"
          show-icon
          :closable="false"
          class="mode-alert"
          title="已有账号：先验证登录，再检查复制权限"
        >
          <template #default>
            使用主库管理连接验证该账号密码；若缺少
            <code>REPLICATION SLAVE / REPLICATION CLIENT</code>，会自动补授权并复验，通过后才加密保存。
            密码错误时不会修改主库权限，也不会覆盖已保存凭据。
          </template>
        </el-alert>
        <el-alert
          v-else
          type="info"
          show-icon
          :closable="false"
          class="mode-alert"
          title="新建账号：创建、授权、验证后保存"
        >
          <template #default>
            若同名账号已存在，则只补齐复制权限、不重置密码；需要重置密码请使用复制监控页的原密码重置能力。
            新建账号会立即获得复制所需权限，并通过一次真实登录验证。
          </template>
        </el-alert>

        <div v-if="!masters.length" class="empty-block compact">
          <div class="empty-title">当前项目还没有主库连接</div>
          <div class="empty-desc">复制账号必须创建在主库上，请先到数据库连接页添加主库。</div>
          <el-button type="primary" @click="router.push('/connections')">去添加主库</el-button>
        </div>

        <template v-else>
          <el-form label-width="140px" label-position="left" class="account-form">
            <el-form-item label="主库连接">
              <el-select v-model="form.connectionId" placeholder="选择当前项目的主库" class="grow">
                <el-option
                  v-for="item in masters"
                  :key="item.id"
                  :label="`${item.name} · ${item.server}:${item.port}${item.platform ? ' · ' + item.platform : ''}`"
                  :value="item.id"
                />
              </el-select>
            </el-form-item>
            <el-form-item label="复制账号">
              <el-input v-model="form.user" placeholder="repl" maxlength="32" class="grow" />
              <span class="form-hint">1-32 位字母、数字、点、下划线或短横线</span>
            </el-form-item>
            <el-form-item label="允许来源 Host">
              <el-input v-model="form.host" placeholder="%" class="grow" />
              <span class="form-hint">
                {{ mode === 'existing'
                  ? '仅用于探测提示；实际命中 Host 以验证结果为准，补授权也作用于命中 Host'
                  : '默认 %；若服务器存在同名 localhost 账号，建议改用 localhost 或具体网段' }}
              </span>
            </el-form-item>
            <el-form-item label="账号密码">
              <el-input
                v-model="form.password"
                type="password"
                show-password
                autocomplete="new-password"
                :placeholder="mode === 'existing' ? '输入该已有账号的密码' : '输入新账号密码'"
                class="grow"
              />
              <span class="form-hint">只在本次请求中使用，保存成功后立即清空</span>
            </el-form-item>
          </el-form>

          <el-alert
            v-if="checkResult"
            :type="checkResultError ? 'warning' : checkResult.exists ? 'success' : 'info'"
            show-icon
            :closable="false"
            class="inline-alert"
            :title="checkResultError
              ? '账号存在性探测失败'
              : checkResult.exists
                ? '主库已存在该用户名'
                : '主库未检测到该用户名'"
          >
            <template #default>
              <span v-if="checkResultError">{{ checkResult.error || '无读取 mysql.user 权限或网络异常' }}</span>
              <span v-else-if="checkResult.exists">
                已有 Host：<code>{{ (checkResult.hosts || []).join('、') || '未知' }}</code>
                {{ mode === 'existing' ? '，可直接验证接入' : '，新建模式将只补齐授权、不重置密码' }}
              </span>
              <span v-else>
                {{ mode === 'existing' ? '请确认账号名是否正确，或切到“新建复制账号”' : '将以该账号名创建并授权' }}
              </span>
            </template>
          </el-alert>

          <el-alert
            v-if="saveResult"
            :type="saveResult.ok ? 'success' : 'error'"
            show-icon
            :closable="false"
            class="inline-alert"
            :title="saveResult.ok ? '复制账号已保存' : '保存失败'"
          >
            <template #default>
              <span v-if="saveResult.ok">
                账号 <code>{{ saveResult.user }}</code> · 命中 Host
                <code>{{ saveResult.matchedHost || '%' }}</code>
                <template v-if="(saveResult.grantedPrivileges || []).length">
                  · 已自动补授权：<code>{{ saveResult.grantedPrivileges.join('、') }}</code>
                </template>
                · 验证通过，密码已加密保存
              </span>
              <span v-else>{{ saveResult.error || '验证未通过，未保存密码' }}</span>
            </template>
          </el-alert>

          <div class="account-actions">
            <el-button :loading="checking" @click="checkExistence">检测账号</el-button>
            <el-button
              type="primary"
              :loading="saving"
              :disabled="!form.password"
              @click="saveAccount"
            >
              {{ mode === 'existing' ? '验证并保存' : '创建并保存' }}
            </el-button>
            <div class="spacer" />
            <span class="text-muted small-text">
              保存后可从上方“测试已保存密码 / 验证全部节点”复核
            </span>
          </div>
        </template>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, onMounted, reactive, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { Refresh } from '@element-plus/icons-vue'
import { listConnections } from '@/api/connection'
import {
  attachReplAccount,
  checkReplAccountExists,
  createReplAccountForProject,
  getReplAccount,
  testReplAccount,
  verifyReplAccountNodes
} from '@/api/replication'
import { useProjectStore } from '@/stores/project'

const router = useRouter()
const projectStore = useProjectStore()

const loading = ref(false)
const checking = ref(false)
const saving = ref(false)
const testing = ref(false)
const verifying = ref(false)

const connections = ref([])
const account = ref(null)
const testResult = ref(null)
const nodes = ref([])
const checkResult = ref(null)
// 存在性探测失败（无 mysql.user 读取权限等）与“确认不存在”区分展示
const checkResultError = ref(false)
const saveResult = ref(null)

// existing：接入已有账号（验证 → 补授权 → 复验 → 保存）；new：新建账号并授权
const mode = ref('existing')
const form = reactive({ connectionId: null, user: 'repl', host: '%', password: '' })

const masters = computed(() => connections.value.filter((item) => item.role === 'master'))
const selectedMaster = computed(
  () => masters.value.find((item) => item.id === form.connectionId) || null
)
// 平台来自连接测试回写的 @@version_compile_os，仅用于展示
const masterPlatform = computed(() => {
  const id = account.value?.masterConnectionId
  const conn = connections.value.find((item) => item.id === id) || selectedMaster.value
  return conn?.platform || ''
})

onMounted(() => refreshAll())

async function refreshAll() {
  loading.value = true
  try {
    const [conns, acc] = await Promise.all([
      listConnections(projectStore.currentProjectId),
      getReplAccount(projectStore.currentProjectId)
    ])
    connections.value = conns || []
    account.value = acc || null
    form.user = acc?.user || 'repl'
    form.host = acc?.host || '%'
    if (!form.connectionId) {
      form.connectionId = acc?.masterConnectionId || masters.value[0]?.id || null
    }
  } catch {
    /* 拦截器已提示 */
  } finally {
    loading.value = false
  }
}

function onModeChange() {
  // 切换模式时清空上一次的探测/保存结果与密码，避免把已有账号凭据误用于新建
  checkResult.value = null
  checkResultError.value = false
  saveResult.value = null
  form.password = ''
}

function validateForm(requirePassword) {
  if (!form.connectionId) {
    ElMessage.warning('请选择当前项目的主库连接')
    return false
  }
  if (!form.user?.trim()) {
    ElMessage.warning('请填写复制账号')
    return false
  }
  if (requirePassword && !form.password) {
    ElMessage.warning(mode.value === 'existing' ? '请输入已有账号密码用于验证' : '请填写新账号密码')
    return false
  }
  return true
}

// 只读探测：不执行 SQL 变更，失败时降级为“未知”，仍允许手动验证或新建
async function checkExistence() {
  if (!validateForm(false)) return
  checking.value = true
  checkResult.value = null
  checkResultError.value = false
  try {
    const result = await checkReplAccountExists(projectStore.currentProjectId, {
      connectionId: form.connectionId,
      user: form.user.trim(),
      host: form.host?.trim() || '%'
    })
    if (!result?.checked) {
      checkResultError.value = true
      checkResult.value = result || { error: '' }
      return
    }
    checkResult.value = result
  } catch {
    /* 拦截器已提示 */
  } finally {
    checking.value = false
  }
}

async function saveAccount() {
  if (!validateForm(true)) return
  const password = form.password
  saving.value = true
  saveResult.value = null
  try {
    let result
    if (mode.value === 'existing') {
      result = await attachReplAccount(projectStore.currentProjectId, {
        connectionId: form.connectionId,
        user: form.user.trim(),
        host: form.host?.trim() || '%',
        password
      })
    } else {
      result = await createReplAccountForProject(projectStore.currentProjectId, {
        connectionId: form.connectionId,
        user: form.user.trim(),
        host: form.host?.trim() || '%',
        password
      })
      // 新建接口返回 ReplAccountResult：以真实登录验证结果作为成功判据（后端也只在验证通过时保存密文）
      result = {
        ok: result?.credentialsVerified === true,
        saved: result?.credentialsVerified === true,
        user: form.user.trim(),
        matchedHost: result?.matchedHost || '',
        grantedPrivileges: [],
        error: result?.credentialsVerified === true
          ? ''
          : '账号已创建但登录验证未通过；请检查密码策略或 Host 匹配后重试'
      }
    }

    saveResult.value = result
    if (!result?.ok) return

    // 成功后清空密码输入，并刷新当前账号与平台展示
    form.password = ''
    ElMessage.success('复制账号已保存，密码已加密落库')
    await refreshAll()
    testResult.value = null
    nodes.value = []
  } catch {
    /* 拦截器已提示 */
  } finally {
    saving.value = false
  }
}

async function testSavedPassword() {
  testing.value = true
  try {
    const result = await testReplAccount(projectStore.currentProjectId)
    testResult.value = result || null
    if (result?.ok) ElMessage.success('已保存密码验证通过')
    else ElMessage.error(result?.error || '已保存密码验证失败')
  } catch {
    testResult.value = null
  } finally {
    testing.value = false
  }
}

async function verifyNodes() {
  verifying.value = true
  try {
    nodes.value = await verifyReplAccountNodes(projectStore.currentProjectId)
    const failed = nodes.value.filter((item) => !item.ok).length
    if (failed) ElMessage.warning(`${failed} 个节点验证失败，请查看结果表`)
    else ElMessage.success('全部节点验证通过')
  } catch {
    nodes.value = []
  } finally {
    verifying.value = false
  }
}

function formatTime(value) {
  if (!value) return '—'
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return '—'
  return date.toLocaleString('zh-CN', { hour12: false })
}
</script>

<style scoped>
.project-ref {
  color: var(--el-color-primary);
}
.account-tags {
  display: flex;
  align-items: center;
  gap: 8px;
}
.small-text {
  font-size: 12px;
}
.account-summary {
  font-size: 16px;
  font-weight: 600;
  margin-bottom: 12px;
}
.summary-actions {
  display: flex;
  gap: 10px;
  margin-bottom: 14px;
}
.account-form {
  max-width: 720px;
  margin-top: 8px;
}
.account-form :deep(.el-form-item__content) {
  flex-direction: column;
  align-items: flex-start;
  gap: 4px;
}
.account-form .grow {
  width: 100%;
}
.form-hint {
  font-size: 12px;
  color: var(--app-text-secondary);
  line-height: 1.5;
}
.mode-alert {
  margin-bottom: 14px;
}
.inline-alert {
  margin-top: 12px;
}
.account-actions {
  display: flex;
  align-items: center;
  gap: 10px;
  margin-top: 16px;
}
.account-actions .spacer {
  flex: 1;
}
.verify-table {
  margin-top: 16px;
}
.verify-title {
  font-size: 13px;
  font-weight: 600;
  margin-bottom: 8px;
}
.empty-block.compact {
  padding: 28px 12px;
}
</style>
