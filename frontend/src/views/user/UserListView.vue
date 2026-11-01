<!--
  用户管理（/users）：维护当前项目的代理连接账号（Users 表），客户端用这里的 Uid/Pwd 连接代理端口。
  数据来源：/api/projects/{projectId}/users 的 CRUD 及 /{id}/reset-password、/{id}/status（api/user）。
  关键交互：前端过滤 + 分页（搜索防抖 300ms）、密码只提交明文且接口不回显、编辑留空不改密码、允许 IP 支持 % 通配、停用与删除需二次确认。
-->
<template>
  <div class="page-container">
    <div class="page-header">
      <div>
        <h2 class="page-title">用户管理</h2>
        <p class="page-desc">
          项目 <b class="project-ref">{{ projectStore.currentProjectName }}</b> 的代理账号与允许来源 IP
        </p>
      </div>
      <div class="header-actions">
        <el-button :icon="Refresh" :loading="loading" @click="loadUsers">刷新</el-button>
        <el-button type="primary" :icon="Plus" @click="openDialog()">新增用户</el-button>
      </div>
    </div>

    <div class="panel">
      <div class="panel-head">
        <div>
          <div class="panel-title">代理账号</div>
          <div class="panel-sub">客户端使用这里的用户名/密码连接代理端口</div>
        </div>
        <el-input
          v-model="keyword"
          placeholder="搜索用户名或备注"
          :prefix-icon="Search"
          clearable
          class="search-input"
          @input="onSearchInput"
        />
      </div>
      <div class="panel-body">
        <el-table v-loading="loading" :data="pagedUsers" stripe>
          <el-table-column prop="username" label="用户名" min-width="140">
            <template #default="{ row }">
              <span class="mono username">{{ row.username }}</span>
            </template>
          </el-table-column>
          <el-table-column prop="note" label="备注" min-width="170" show-overflow-tooltip>
            <template #default="{ row }">{{ row.note || '—' }}</template>
          </el-table-column>
          <el-table-column label="允许 IP" min-width="240">
            <template #default="{ row }">
              <div class="ip-tags">
                <el-tag v-for="ip in row.allowedIps" :key="ip" size="small" effect="plain" class="ip-tag">
                  {{ ip }}
                </el-tag>
              </div>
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
          <el-table-column label="最近修改时间" width="170">
            <template #default="{ row }">{{ formatDateTime(row.updatedAt) }}</template>
          </el-table-column>
          <el-table-column label="操作" width="280" fixed="right">
            <template #default="{ row }">
              <el-button text type="primary" size="small" @click="openDialog(row)">编辑</el-button>
              <el-button text type="warning" size="small" @click="openReset(row)">重置密码</el-button>
              <el-button
                text
                :type="row.enabled ? 'info' : 'success'"
                size="small"
                :loading="statusLoadingId === row.id"
                @click="toggleStatus(row)"
              >
                {{ row.enabled ? '停用' : '启用' }}
              </el-button>
              <el-popconfirm title="确定删除该用户？" confirm-button-text="删除" width="240" @confirm="removeUser(row)">
                <template #reference>
                  <el-button text type="danger" size="small">删除</el-button>
                </template>
              </el-popconfirm>
            </template>
          </el-table-column>
        </el-table>

        <div class="pager">
          <span class="total-text">共 {{ filteredUsers.length }} 条</span>
          <el-pagination
            v-model:current-page="page"
            v-model:page-size="size"
            :page-sizes="[10, 20, 50, 100]"
            :total="filteredUsers.length"
            layout="sizes, prev, pager, next, jumper"
            background
          />
        </div>
      </div>
    </div>

    <el-dialog v-model="dialogVisible" :title="form.id ? '编辑用户' : '新增用户'" width="520px" destroy-on-close>
      <el-form ref="formRef" :model="form" :rules="formRules" label-width="90px">
        <el-form-item label="用户名" prop="username">
          <el-input v-model="form.username" placeholder="例如：app_reader" class="mono-input" />
        </el-form-item>
        <!-- 密码不回显：接口不返回 MysqlAuthString，编辑时留空即保持不变 -->
        <el-form-item label="密码" prop="password">
          <el-input
            v-model="form.password"
            type="password"
            show-password
            :placeholder="form.id ? '留空表示不修改密码' : '请输入密码'"
          />
          <div class="form-hint">
            前端仅提交明文密码，由后端按握手算法生成 MysqlAuthString 存储，接口不回显；切换握手算法需重置密码。
          </div>
        </el-form-item>
        <el-form-item label="允许 IP">
          <el-input
            v-model="form.allowedIpsText"
            type="textarea"
            :rows="3"
            placeholder="每行一个，支持 % 通配，例如：&#10;192.168.1.%&#10;10.0.0.5"
            class="mono-input"
          />
          <div class="form-hint">为空时默认允许所有来源（%）。</div>
        </el-form-item>
        <el-form-item label="备注">
          <el-input v-model="form.note" placeholder="可选" />
        </el-form-item>
        <el-form-item label="状态">
          <el-switch v-model="form.enabled" active-text="启用" inactive-text="停用" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="dialogVisible = false">取消</el-button>
        <el-button type="primary" :loading="saving" @click="submitForm">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="resetVisible" title="重置密码" width="440px" destroy-on-close>
      <p class="reset-tip">
        正在为用户 <b class="mono">{{ resetUser?.username }}</b> 重置密码，重置后旧密码立即失效。
      </p>
      <el-input v-model="resetPassword" type="password" show-password placeholder="请输入新密码" />
      <template #footer>
        <el-button @click="resetVisible = false">取消</el-button>
        <el-button type="primary" :loading="resetting" @click="submitReset">确认重置</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { ElMessage } from 'element-plus'
import { Plus, Refresh, Search } from '@element-plus/icons-vue'
import StatusTag from '@/components/StatusTag.vue'
import { formatDateTime } from '@/utils/format'
import { useProjectStore } from '@/stores/project'
import {
  listUsers,
  createUser,
  updateUser,
  deleteUser,
  resetUserPassword,
  setUserStatus
} from '@/api/user'

const projectStore = useProjectStore()

const loading = ref(false)
const users = ref([])
const keyword = ref('')
const appliedKeyword = ref('')
const page = ref(1)
const size = ref(20)

let searchTimer = null

// 项目内账号量级有限，一次拉全量后在前端过滤/分页；用 appliedKeyword 而非 keyword 以配合防抖
const filteredUsers = computed(() => {
  const word = appliedKeyword.value.trim().toLowerCase()
  if (!word) return users.value
  return users.value.filter(
    (item) => item.username.toLowerCase().includes(word) || String(item.note || '').toLowerCase().includes(word)
  )
})

const pagedUsers = computed(() => {
  const start = (page.value - 1) * size.value
  return filteredUsers.value.slice(start, start + size.value)
})

// 过滤结果或每页条数变化后当前页可能越界，回退到最后一页，避免出现空表格
watch([filteredUsers, size], () => {
  const maxPage = Math.max(1, Math.ceil(filteredUsers.value.length / size.value))
  if (page.value > maxPage) page.value = maxPage
})

// 输入防抖 300ms：避免逐字符过滤，并在用户停止输入后才回到第一页
function onSearchInput() {
  if (searchTimer) window.clearTimeout(searchTimer)
  searchTimer = window.setTimeout(() => {
    appliedKeyword.value = keyword.value
    page.value = 1
  }, 300)
}

// 始终按当前项目重新拉取；失败时清空列表，避免残留上一个项目的账号
async function loadUsers() {
  loading.value = true
  try {
    users.value = await listUsers(projectStore.currentProjectId)
  } catch {
    users.value = []
  } finally {
    loading.value = false
  }
}

/* ------------------------------ 新增 / 编辑 ------------------------------ */

const dialogVisible = ref(false)
const formRef = ref(null)
const saving = ref(false)
const form = reactive({
  id: null,
  username: '',
  password: '',
  allowedIpsText: '',
  note: '',
  enabled: true
})

// 密码仅在新增时必填；编辑留空表示不修改，因此提交时也不能下发空密码
const formRules = {
  username: [{ required: true, message: '请填写用户名', trigger: 'blur' }],
  password: [
    {
      validator: (rule, value, callback) => {
        if (!form.id && !value) callback(new Error('请填写密码'))
        else callback()
      },
      trigger: 'blur'
    }
  ]
}

function openDialog(row) {
  form.id = row?.id || null
  form.username = row?.username || ''
  form.password = ''
  form.allowedIpsText = (row?.allowedIps || []).join('\n')
  form.note = row?.note || ''
  form.enabled = row ? Boolean(row.enabled) : true
  dialogVisible.value = true
}

// 允许 IP 为空时回落为 %（允许所有来源），与后端通配语义保持一致
function parseIps(text) {
  const list = String(text || '')
    .split(/\r?\n/)
    .map((item) => item.trim())
    .filter(Boolean)
  return list.length ? list : ['%']
}

// 校验通过才提交；仅当填写了密码才携带 password，避免用空值覆盖原密码
async function submitForm() {
  if (!formRef.value) return
  try {
    await formRef.value.validate()
  } catch {
    return
  }
  saving.value = true
  const payload = {
    username: form.username.trim(),
    allowedIps: parseIps(form.allowedIpsText),
    note: form.note,
    enabled: form.enabled
  }
  if (form.password) payload.password = form.password
  try {
    if (form.id) {
      await updateUser(projectStore.currentProjectId, form.id, payload)
      ElMessage.success('用户已更新')
    } else {
      await createUser(projectStore.currentProjectId, payload)
      ElMessage.success('用户已创建')
    }
    dialogVisible.value = false
    await loadUsers()
  } catch {
    /* 拦截器已提示 */
  } finally {
    saving.value = false
  }
}

/* ------------------------------ 状态 / 密码 / 删除 ------------------------------ */

const statusLoadingId = ref(null)
// 成功后只翻转当前行，不整表重载；按 id 记录 loading，避免多行同时转圈
async function toggleStatus(row) {
  statusLoadingId.value = row.id
  try {
    await setUserStatus(projectStore.currentProjectId, row.id, !row.enabled)
    row.enabled = !row.enabled
    ElMessage.success(row.enabled ? '用户已启用' : '用户已停用')
  } catch {
    /* 拦截器已提示 */
  } finally {
    statusLoadingId.value = null
  }
}

const resetVisible = ref(false)
const resetUser = ref(null)
const resetPassword = ref('')
const resetting = ref(false)

function openReset(row) {
  resetUser.value = row
  resetPassword.value = ''
  resetVisible.value = true
}

// 重置后由后端按握手算法重算 MysqlAuthString，旧密码立即失效
async function submitReset() {
  if (!resetPassword.value) {
    ElMessage.warning('请输入新密码')
    return
  }
  resetting.value = true
  try {
    await resetUserPassword(projectStore.currentProjectId, resetUser.value.id, resetPassword.value)
    ElMessage.success('密码已重置')
    resetVisible.value = false
  } catch {
    /* 拦截器已提示 */
  } finally {
    resetting.value = false
  }
}

async function removeUser(row) {
  try {
    await deleteUser(projectStore.currentProjectId, row.id)
    ElMessage.success('用户已删除')
    await loadUsers()
  } catch {
    /* 拦截器已提示 */
  }
}

onMounted(loadUsers)

// 卸载时清理防抖定时器，避免页面销毁后仍触发过滤状态更新
onBeforeUnmount(() => {
  if (searchTimer) window.clearTimeout(searchTimer)
})
</script>

<style scoped>
.search-input {
  width: 240px;
}
.username {
  font-weight: 600;
}
.ip-tags {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
}
.ip-tag {
  font-family: 'JetBrains Mono', Consolas, monospace;
}
.pager {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  margin-top: 16px;
  flex-wrap: wrap;
}
.total-text {
  font-size: 13px;
  color: var(--app-text-secondary);
}
.form-hint {
  font-size: 12px;
  color: var(--app-text-secondary);
  line-height: 1.6;
}
.mono-input :deep(input),
.mono-input :deep(textarea) {
  font-family: 'JetBrains Mono', Consolas, monospace;
}
.reset-tip {
  margin: 0 0 12px;
  font-size: 13px;
  color: var(--app-text-secondary);
  line-height: 1.7;
}
</style>
