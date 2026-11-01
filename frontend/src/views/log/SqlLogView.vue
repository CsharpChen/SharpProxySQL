<!--
  SQL 审计（/logs）：当前项目的查询日志与慢查询，服务端分页。
  数据来源：GET /api/projects/{projectId}/logs/sql（listSqlLogs），筛选项取自 users / connections 列表。
  关键交互：筛选变更即回第 1 页、关键字 300ms 防抖、慢查询按后端 slow 标记标红、CSV 分批拉取（上限 5000 条，超出会提示）且沿用脱敏结果。
-->
<template>
  <div class="page-container">
    <div class="page-header">
      <div>
        <h2 class="page-title">SQL 审计</h2>
        <p class="page-desc">
          项目 <b class="project-ref">{{ projectStore.currentProjectName }}</b> 的查询日志与慢查询
          · 落库前已脱敏，前端不展示原始 SQL
        </p>
      </div>
      <div class="header-actions">
        <el-button :icon="Refresh" :loading="loading" @click="loadLogs()">刷新</el-button>
        <el-button type="primary" :icon="Download" :loading="exporting" :disabled="!total" @click="exportCsv">
          导出 CSV
        </el-button>
      </div>
    </div>

    <div class="panel filter-panel">
      <div class="panel-body">
        <el-form :inline="true" class="filter-form">
          <el-form-item label="时间范围">
            <el-date-picker
              v-model="dateRange"
              type="datetimerange"
              range-separator="至"
              start-placeholder="开始时间"
              end-placeholder="结束时间"
              value-format="YYYY-MM-DD HH:mm:ss"
              class="date-range"
              @change="loadLogs(1)"
            />
          </el-form-item>
          <el-form-item label="用户">
            <el-select v-model="filters.user" clearable placeholder="全部用户" class="filter-select" @change="loadLogs(1)">
              <el-option v-for="user in userOptions" :key="user" :label="user" :value="user" />
            </el-select>
          </el-form-item>
          <el-form-item label="节点">
            <el-select v-model="filters.target" clearable placeholder="全部节点" class="filter-select" @change="loadLogs(1)">
              <el-option v-for="node in nodeOptions" :key="node" :label="node" :value="node" />
            </el-select>
          </el-form-item>
          <el-form-item label="类型">
            <el-select v-model="filters.type" clearable placeholder="读/写" class="filter-select-sm" @change="loadLogs(1)">
              <el-option label="读请求" value="read" />
              <el-option label="写请求" value="write" />
            </el-select>
          </el-form-item>
          <el-form-item label="关键字">
            <el-input
              v-model="filters.keyword"
              placeholder="SQL 关键字"
              clearable
              class="keyword-input"
              @input="onKeywordInput"
              @clear="loadLogs(1)"
            />
          </el-form-item>
          <el-form-item>
            <el-checkbox v-model="filters.slowOnly" @change="loadLogs(1)">仅慢查询</el-checkbox>
          </el-form-item>
          <el-form-item>
            <el-button @click="resetFilters">重置</el-button>
          </el-form-item>
        </el-form>
      </div>
    </div>

    <div class="panel">
      <div class="panel-body">
        <el-table
          v-loading="loading"
          :data="logs"
          stripe
          :row-class-name="rowClass"
          @row-dblclick="openDetail"
        >
          <el-table-column label="时间" width="170">
            <template #default="{ row }">
              <span class="mono time-cell">{{ formatDateTime(row.time) }}</span>
            </template>
          </el-table-column>
          <el-table-column prop="user" label="用户" width="120" />
          <el-table-column prop="sourceIp" label="来源 IP" width="135">
            <template #default="{ row }">
              <span class="mono">{{ row.sourceIp }}</span>
            </template>
          </el-table-column>
          <el-table-column label="SQL 摘要" min-width="320">
            <template #default="{ row }">
              <div class="sql-summary" :title="row.sql" @click="openDetail(row)">
                {{ row.sql }}
              </div>
            </template>
          </el-table-column>
          <el-table-column label="路由节点" width="130">
            <template #default="{ row }">
              <span class="mono">{{ row.target }}</span>
            </template>
          </el-table-column>
          <el-table-column label="类型" width="80">
            <template #default="{ row }">
              <el-tag size="small" :type="row.type === 'read' ? 'success' : 'warning'" effect="plain">
                {{ row.type === 'read' ? '读' : '写' }}
              </el-tag>
            </template>
          </el-table-column>
          <el-table-column label="耗时" width="100">
            <template #default="{ row }">
              <span class="duration mono" :class="{ 'is-slow': row.slow }">{{ row.durationMs }} ms</span>
            </template>
          </el-table-column>
          <el-table-column label="结果" width="90">
            <template #default="{ row }">
              <StatusTag :status="row.success ? 'success' : 'failed'" :dot="false" />
            </template>
          </el-table-column>
          <el-table-column label="操作" width="80" fixed="right">
            <template #default="{ row }">
              <el-button text type="primary" size="small" @click="openDetail(row)">详情</el-button>
            </template>
          </el-table-column>
        </el-table>

        <div class="pager">
          <span class="total-text">共 {{ total }} 条 · 慢查询标红（按后端当前阈值判定）</span>
          <el-pagination
            v-model:current-page="page"
            v-model:page-size="size"
            :page-sizes="[10, 20, 50, 100]"
            :total="total"
            layout="sizes, prev, pager, next, jumper"
            background
            @current-change="loadLogs()"
            @size-change="loadLogs(1)"
          />
        </div>
      </div>
    </div>

    <el-drawer v-model="drawerVisible" title="SQL 详情" size="640px">
      <!-- 详情抽屉：只展示后端落库前的脱敏结果，掩码片段用 mark 高亮 -->
      <template v-if="currentLog">
        <div class="drawer-tags">
          <el-tag type="info" effect="plain" size="small">已脱敏展示</el-tag>
          <el-tag :type="currentLog.type === 'read' ? 'success' : 'warning'" effect="plain" size="small">
            {{ currentLog.type === 'read' ? '读请求' : '写请求' }}
          </el-tag>
          <el-tag :type="currentLog.success ? 'success' : 'danger'" effect="plain" size="small">
            {{ currentLog.success ? '执行成功' : '执行失败' }}
          </el-tag>
          <el-tag v-if="currentLog.slow" type="danger" effect="plain" size="small">慢查询</el-tag>
        </div>

        <el-descriptions :column="2" border class="detail-desc">
          <el-descriptions-item label="时间">{{ formatDateTime(currentLog.time) }}</el-descriptions-item>
          <el-descriptions-item label="用户">{{ currentLog.user }}</el-descriptions-item>
          <el-descriptions-item label="来源 IP">{{ currentLog.sourceIp }}</el-descriptions-item>
          <el-descriptions-item label="路由节点">{{ currentLog.target }}</el-descriptions-item>
          <el-descriptions-item label="耗时">{{ currentLog.durationMs }} ms</el-descriptions-item>
          <el-descriptions-item label="结果">
            {{ currentLog.success ? '成功' : '失败' }}
          </el-descriptions-item>
        </el-descriptions>

        <div class="sql-block-label">
          <span>SQL（已脱敏）</span>
          <el-button text size="small" :icon="CopyDocument" @click="copySql">复制</el-button>
        </div>
        <pre class="sql-highlight" v-html="highlightMasked(currentLog.sql)" />

        <div v-if="currentLog.error" class="error-block">
          <div class="error-title">错误信息</div>
          <div class="mono">{{ currentLog.error }}</div>
        </div>

        <p class="mask-note">
          敏感内容（如 <code>IDENTIFIED BY '******'</code>、超长字符串）已在后端落库前脱敏/截断，
          本页面与导出文件均不包含原始 SQL。
        </p>
      </template>
    </el-drawer>
  </div>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { CopyDocument, Download, Refresh } from '@element-plus/icons-vue'
import StatusTag from '@/components/StatusTag.vue'
import { formatDateTime, copyToClipboard } from '@/utils/format'
import { useProjectStore } from '@/stores/project'
import { listSqlLogs } from '@/api/log'
import { listUsers } from '@/api/user'
import { listConnections } from '@/api/connection'

const projectStore = useProjectStore()

const loading = ref(false)
const exporting = ref(false)
const logs = ref([])
const total = ref(0)
const page = ref(1)
const size = ref(20)
const dateRange = ref([])
const filters = reactive({
  user: '',
  target: '',
  type: '',
  keyword: '',
  slowOnly: false
})

const userOptions = ref([])
const nodeOptions = ref([])
let keywordTimer = null

// 只拼接非空筛选项，避免把空串当作过滤条件传给后端
function buildParams() {
  const params = { page: page.value, size: size.value }
  if (filters.user) params.user = filters.user
  if (filters.target) params.target = filters.target
  if (filters.type) params.type = filters.type
  if (filters.keyword.trim()) params.keyword = filters.keyword.trim()
  if (filters.slowOnly) params.slowOnly = true
  if (dateRange.value?.length === 2) {
    params.timeFrom = dateRange.value[0]
    params.timeTo = dateRange.value[1]
  }
  return params
}

// targetPage 用于「筛选变化回第 1 页」，翻页时保留当前页；页码最终以服务端返回为准。
// 序号用于丢弃过期响应：快速切换筛选时，先发的请求可能后到，不能覆盖新条件的结果。
let loadSeq = 0
async function loadLogs(targetPage) {
  if (targetPage) page.value = targetPage
  const seq = ++loadSeq
  loading.value = true
  try {
    const data = await listSqlLogs(projectStore.currentProjectId, buildParams())
    if (seq !== loadSeq) return
    logs.value = data.list || []
    total.value = data.total || 0
    page.value = data.page || page.value
  } catch {
    if (seq !== loadSeq) return
    logs.value = []
    total.value = 0
  } finally {
    if (seq === loadSeq) loading.value = false
  }
}

// 关键字防抖 300ms，避免每次键入都发起一次分页查询
function onKeywordInput() {
  if (keywordTimer) window.clearTimeout(keywordTimer)
  keywordTimer = window.setTimeout(() => loadLogs(1), 300)
}

function resetFilters() {
  filters.user = ''
  filters.target = ''
  filters.type = ''
  filters.keyword = ''
  filters.slowOnly = false
  dateRange.value = []
  loadLogs(1)
}

// 慢查询行整行标红：以服务端 slow 标记为准（阈值可在后端调整），前端不再写死毫秒数
function rowClass({ row }) {
  return row.slow ? 'slow-row' : ''
}

/* ------------------------------ 详情 ------------------------------ */

const drawerVisible = ref(false)
const currentLog = ref(null)

function openDetail(row) {
  currentLog.value = row
  drawerVisible.value = true
}

// 先转义再插入高亮标记：v-html 的内容来自日志，必须防止注入 DOM
function escapeHtml(value) {
  return String(value || '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
}

function highlightMasked(sql) {
  return escapeHtml(sql).replace(/\*{6,}/g, '<mark class="mask-mark">$&</mark>')
}

function copySql() {
  copyToClipboard(currentLog.value?.sql || '')
    .then(() => ElMessage.success('已复制（脱敏内容）'))
    .catch(() => ElMessage.error('复制失败'))
}

/* ------------------------------ CSV 导出 ------------------------------ */

function csvCell(value) {
  const text = String(value ?? '')
  return `"${text.replace(/"/g, '""')}"`
}

// 按 100 条/页顺序拉取（最多 50 页 = 5000 条）再拼 CSV，避免单次请求导出过大；首行注释 + BOM 兼容 Excel 中文。
// 超过上限时明确告知“只导出前 N 条”，不静默截断。
const EXPORT_PAGE_SIZE = 100
const EXPORT_MAX_PAGES = 50
async function exportCsv() {
  exporting.value = true
  try {
    const baseParams = { ...buildParams() }
    delete baseParams.page
    delete baseParams.size
    baseParams.size = EXPORT_PAGE_SIZE
    let collected = []
    let exportTotal = 0
    let current = 1
    while (current <= EXPORT_MAX_PAGES) {
      const data = await listSqlLogs(projectStore.currentProjectId, { ...baseParams, page: current })
      const rows = data.list || []
      collected = collected.concat(rows)
      exportTotal = data.total || 0
      if (collected.length >= exportTotal || rows.length < EXPORT_PAGE_SIZE) break
      current += 1
    }
    if (!collected.length) {
      ElMessage.warning('当前筛选条件没有可导出的日志')
      return
    }
    const header = ['时间', '用户', '来源IP', 'SQL（已脱敏）', '路由节点', '类型', '耗时(ms)', '结果', '错误']
    const lines = ['# 本文件为已脱敏导出，不含原始 SQL']
    lines.push(header.map(csvCell).join(','))
    collected.forEach((row) => {
      lines.push(
        [
          row.time,
          row.user,
          row.sourceIp,
          row.sql,
          row.target,
          row.type === 'read' ? '读' : '写',
          row.durationMs,
          row.success ? '成功' : '失败',
          row.error || ''
        ]
          .map(csvCell)
          .join(',')
      )
    })
    const blob = new Blob([`\ufeff${lines.join('\r\n')}`], { type: 'text/csv;charset=utf-8;' })
    const url = URL.createObjectURL(blob)
    const link = document.createElement('a')
    const stamp = new Date().toISOString().slice(0, 19).replace(/[-:T]/g, '').slice(0, 14)
    link.href = url
    link.download = `SQL审计-已脱敏-${stamp}.csv`
    document.body.appendChild(link)
    link.click()
    document.body.removeChild(link)
    URL.revokeObjectURL(url)
    if (collected.length < exportTotal) {
      ElMessage.warning(
        `导出上限 ${EXPORT_MAX_PAGES * EXPORT_PAGE_SIZE} 条，已导出前 ${collected.length} 条（共 ${exportTotal} 条），请缩小时间范围后分批导出`
      )
    } else {
      ElMessage.success(`已导出 ${collected.length} 条（脱敏内容）`)
    }
  } catch {
    /* 拦截器已提示 */
  } finally {
    exporting.value = false
  }
}

// 用户/节点下拉独立容错：任一接口失败只少选项，不阻断日志列表加载
async function loadFilterOptions() {
  const [users, connections] = await Promise.all([
    listUsers(projectStore.currentProjectId).catch(() => []),
    listConnections(projectStore.currentProjectId).catch(() => [])
  ])
  userOptions.value = users.map((item) => item.username)
  nodeOptions.value = connections.map((item) => item.name)
}

onMounted(() => {
  loadFilterOptions()
  loadLogs()
})

onBeforeUnmount(() => {
  if (keywordTimer) window.clearTimeout(keywordTimer)
})
</script>

<style scoped>
.filter-panel {
  margin-bottom: 16px;
}
.filter-form {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
}
.filter-form :deep(.el-form-item) {
  margin-bottom: 6px;
}
.date-range {
  width: 360px;
}
.filter-select {
  width: 150px;
}
.filter-select-sm {
  width: 110px;
}
.keyword-input {
  width: 190px;
}
.time-cell {
  font-size: 12px;
}
.sql-summary {
  font-family: 'JetBrains Mono', Consolas, monospace;
  font-size: 12px;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  cursor: pointer;
  color: var(--app-text);
}
.sql-summary:hover {
  color: var(--el-color-primary);
  text-decoration: underline;
}
.duration.is-slow {
  color: #f56c6c;
  font-weight: 600;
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
.drawer-tags {
  display: flex;
  gap: 8px;
  flex-wrap: wrap;
  margin-bottom: 14px;
}
.detail-desc {
  margin-bottom: 18px;
}
.sql-block-label {
  display: flex;
  align-items: center;
  justify-content: space-between;
  font-size: 13px;
  font-weight: 600;
  margin-bottom: 8px;
}
.sql-highlight {
  margin: 0;
  padding: 14px 16px;
  border-radius: 10px;
  background: #1e1e2e;
  color: #cdd6f4;
  font-family: 'JetBrains Mono', Consolas, monospace;
  font-size: 13px;
  line-height: 1.7;
  white-space: pre-wrap;
  word-break: break-all;
  max-height: 46vh;
  overflow: auto;
}
.sql-highlight :deep(.mask-mark) {
  background: rgba(245, 108, 108, 0.35);
  color: #fff;
  border-radius: 3px;
  padding: 0 2px;
}
.error-block {
  margin-top: 16px;
  padding: 12px 14px;
  border-radius: 8px;
  background: rgba(245, 108, 108, 0.1);
  border: 1px solid rgba(245, 108, 108, 0.35);
  color: #f56c6c;
  font-size: 12px;
  word-break: break-all;
}
.error-title {
  font-weight: 600;
  margin-bottom: 6px;
}
.mask-note {
  margin-top: 18px;
  font-size: 12px;
  line-height: 1.8;
  color: var(--app-text-secondary);
}
.mask-note code {
  background: var(--app-bg-soft, rgba(128, 128, 128, 0.12));
  padding: 1px 5px;
  border-radius: 4px;
}
</style>
