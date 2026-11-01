<!--
  DashboardView · 仪表盘（/dashboard，按当前项目）
  职责：代理运行状态与启停、监听端口 / 连接数 / 版本概览、近 30 分钟 QPS 趋势、
        读写请求分布、代理账号 TOP5、主从延迟一览。
  数据来源：
    GET  /projects/{id}/dashboard/overview        运行状态、端口、连接数、TOP5
    GET  /projects/{id}/dashboard/qps             QPS 时间序列
    GET  /projects/{id}/dashboard/traffic         写 / 读请求分布
    GET  /projects/{id}/replication/status        从库 IO/SQL/延迟
    POST /projects/{id}/dashboard/proxy/start|stop
  刷新策略：挂载后每 10 秒静默刷新 overview / qps / replication；流量分布变化慢，仅手动刷新。
  危险操作：停止代理会断开全部客户端连接（ERROR 2013），必须二次确认；启动不阻断。
  图表：经 useEChartsTheme 统一明暗主题与配色，数据更新后重绘配置而非重建实例。
-->
<template>
  <div class="page-container">
    <div class="page-header">
      <div>
        <h2 class="page-title">仪表盘</h2>
        <p class="page-desc">
          项目 <b class="project-ref">{{ projectStore.currentProjectName }}</b> 的实时概览
          <span class="refresh-time">· 最近刷新 {{ formatTime(lastRefreshed) }}</span>
        </p>
      </div>
      <div class="header-actions">
        <el-button :icon="Refresh" :loading="refreshing" @click="refreshAll">刷新</el-button>
        <el-button
          v-if="overview.running"
          type="danger"
          plain
          :icon="VideoPause"
          :loading="proxyActionLoading"
          @click="handleStop"
        >
          停止代理
        </el-button>
        <el-button
          v-else
          type="primary"
          :icon="VideoPlay"
          :loading="proxyActionLoading"
          @click="handleStart"
        >
          启动代理
        </el-button>
      </div>
    </div>

    <div class="overview-grid">
      <div class="ov-card panel status-card">
        <div class="ov-top">
          <div class="ov-icon" :class="overview.running ? 'tone-green' : 'tone-gray'">
            <el-icon :size="20"><Monitor /></el-icon>
          </div>
          <StatusTag :status="overview.running ? 'running' : 'stopped'" />
        </div>
        <div class="ov-label">代理运行状态</div>
        <div class="ov-value">{{ overview.running ? '运行中' : '已停止' }}</div>
        <div class="ov-foot">
          {{ overview.running ? `已运行 ${uptimeText}` : '停止期间客户端连接将断开' }}
        </div>
      </div>

      <div class="ov-card panel">
        <div class="ov-top">
          <div class="ov-icon tone-blue"><el-icon :size="20"><Link /></el-icon></div>
          <span class="ov-chip mono">:{{ overview.port }}</span>
        </div>
        <div class="ov-label">监听端口</div>
        <div class="ov-value mono">{{ overview.port }}</div>
        <div class="ov-foot">客户端连接串中的 Port</div>
      </div>

      <div class="ov-card panel">
        <div class="ov-top">
          <div class="ov-icon tone-purple"><el-icon :size="20"><Connection /></el-icon></div>
          <span class="ov-chip">客户端</span>
        </div>
        <div class="ov-label">当前连接数</div>
        <div class="ov-value mono">
          {{ overview.connections }}<span class="ov-unit">/ {{ overview.maxConnections }}</span>
        </div>
        <div class="ov-foot">{{ overview.slaveCount }} 个从库参与只读路由</div>
      </div>

      <div class="ov-card panel">
        <div class="ov-top">
          <div class="ov-icon tone-amber"><el-icon :size="20"><Cpu /></el-icon></div>
          <span class="ov-chip">Console</span>
        </div>
        <div class="ov-label">版本信息</div>
        <div class="ov-value mono">v{{ overview.version }}</div>
        <div class="ov-foot">SharpProxySQL · .NET 后端</div>
      </div>
    </div>

    <div class="dashboard-grid">
      <div class="panel">
        <div class="panel-head">
          <div>
            <div class="panel-title">QPS 趋势</div>
            <div class="panel-sub">近 30 分钟 · Total / Write / Read · 每 10 秒刷新</div>
          </div>
          <div class="chart-legend">
            <span class="legend-item"><i class="dot total" />总请求</span>
            <span class="legend-item"><i class="dot write" />写请求</span>
            <span class="legend-item"><i class="dot read" />读请求</span>
          </div>
        </div>
        <div class="panel-body">
          <div ref="qpsChartRef" class="chart chart-lg" />
        </div>
      </div>

      <div class="panel">
        <div class="panel-head">
          <div>
            <div class="panel-title">读写请求分布</div>
            <div class="panel-sub">写 → 主库，读 → 各从库</div>
          </div>
          <span class="panel-sub">总 {{ trafficStats.total.toLocaleString() }}</span>
        </div>
        <div class="panel-body traffic-body">
          <!-- 百分比按写/读总量算，饼图按主库 + 各从库节点占比展开 -->
          <div ref="trafficChartRef" class="chart chart-pie" />
          <div class="traffic-summary">
            <div class="traffic-item">
              <span class="dot write" />
              <span>写请求</span>
              <b class="mono">{{ trafficStats.writeCount.toLocaleString() }}</b>
              <span class="text-muted">{{ trafficStats.writePercent }}%</span>
            </div>
            <div class="traffic-item">
              <span class="dot read" />
              <span>读请求</span>
              <b class="mono">{{ trafficStats.readCount.toLocaleString() }}</b>
              <span class="text-muted">{{ trafficStats.readPercent }}%</span>
            </div>
          </div>
        </div>
      </div>
    </div>

    <div class="dashboard-grid bottom-grid">
      <div class="panel">
        <div class="panel-head">
          <div class="panel-title">
            <el-icon><User /></el-icon>
            代理连接账号 TOP5
          </div>
          <span class="panel-sub">按当前项目账号请求量排序</span>
        </div>
        <el-table v-if="overview.topUsers.length" :data="overview.topUsers" size="small" class="top-user-table">
          <!-- 进度条以榜首请求量为 100% 归一，便于横向比较而不是贴底 -->
          <el-table-column type="index" label="#" width="46" />
          <el-table-column label="账号" min-width="120">
            <template #default="{ row }">
              <span class="mono">{{ row.username }}</span>
            </template>
          </el-table-column>
          <el-table-column label="请求量" width="100" align="right">
            <template #default="{ row }">
              <span class="mono">{{ row.count }}</span>
            </template>
          </el-table-column>
          <el-table-column label="占比" min-width="140">
            <template #default="{ row }">
              <el-progress
                :percentage="userPercent(row.count)"
                :show-text="false"
                :stroke-width="6"
                color="#409eff"
              />
            </template>
          </el-table-column>
        </el-table>
        <div v-else class="mini-empty">暂无代理连接账号</div>
      </div>

      <div class="panel">
        <div class="panel-head">
          <div>
            <div class="panel-title">
              <el-icon><DataLine /></el-icon>
              主从延迟一览
            </div>
            <div class="panel-sub">{{ replication.mode ? `${replication.mode} 模式 · 阈值 ${replication.threshold}s` : '未建立复制关系' }}</div>
          </div>
          <el-button link type="primary" @click="router.push('/replication')">
            进入复制监控
            <el-icon class="el-icon--right"><ArrowRight /></el-icon>
          </el-button>
        </div>
        <el-table v-if="replication.slaves?.length" :data="replication.slaves" size="small">
          <el-table-column label="从库" min-width="140">
            <template #default="{ row }">
              <div class="slave-cell">
                <span class="mono">{{ row.name }}</span>
                <span class="text-muted">{{ row.address }}</span>
              </div>
            </template>
          </el-table-column>
          <el-table-column label="IO" width="70" align="center">
            <template #default="{ row }">
              <StatusTag :status="row.slaveIoRunning === 'Yes' ? 'yes' : 'no'" :label="row.slaveIoRunning" />
            </template>
          </el-table-column>
          <el-table-column label="SQL" width="70" align="center">
            <template #default="{ row }">
              <StatusTag :status="row.slaveSqlRunning === 'Yes' ? 'yes' : 'no'" :label="row.slaveSqlRunning" />
            </template>
          </el-table-column>
          <el-table-column label="延迟" width="130">
            <template #default="{ row }">
              <LagTag
                :seconds="row.secondsBehindMaster"
                :threshold="replication.threshold || 5"
                :mode="replication.mode"
                :aligned="row.gtidAligned"
                :running="row.slaveIoRunning === 'Yes' && row.slaveSqlRunning === 'Yes'"
              />
            </template>
          </el-table-column>
        </el-table>
        <div v-else class="mini-empty">
          该项目尚无复制关系
          <el-button link type="primary" @click="router.push('/replication-setup')">去配置向导</el-button>
        </div>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  ArrowRight,
  Connection,
  Cpu,
  DataLine,
  Link,
  Monitor,
  Refresh,
  User,
  VideoPause,
  VideoPlay
} from '@element-plus/icons-vue'
import StatusTag from '@/components/StatusTag.vue'
import LagTag from '@/components/LagTag.vue'
import { useEChartsTheme } from '@/composables/useEChartsTheme'
import { useProjectStore } from '@/stores/project'
import { getOverview, getQps, getTraffic, startProxy, stopProxy } from '@/api/dashboard'
import { getReplicationStatus } from '@/api/replication'
import { formatTime } from '@/utils/format'

const router = useRouter()
const projectStore = useProjectStore()

// 先给占位值，首个 overview 返回后整体覆盖，避免首屏卡片高度跳动
const overview = reactive({
  running: false,
  version: '1.0.0',
  port: 33060,
  connections: 0,
  maxConnections: 500,
  uptimeSec: 0,
  slaveCount: 0,
  topUsers: []
})
const qpsPoints = ref([])
const traffic = reactive({
  writeToMaster: 0,
  readToSlaves: []
})
const replication = reactive({ mode: '', threshold: 5, slaves: [], master: null })

const refreshing = ref(false)
const proxyActionLoading = ref(false)
const lastRefreshed = ref(new Date())

const qpsChartRef = ref(null)
const trafficChartRef = ref(null)
const qpsChart = useEChartsTheme(qpsChartRef)
const trafficChart = useEChartsTheme(trafficChartRef)

let timer = null

// 只保留两级单位，避免「0 天 0 小时 3 分」这类噪音
const uptimeText = computed(() => {
  const seconds = overview.uptimeSec || 0
  if (!seconds) return '0 分钟'
  const days = Math.floor(seconds / 86400)
  const hours = Math.floor((seconds % 86400) / 3600)
  const minutes = Math.floor((seconds % 3600) / 60)
  if (days) return `${days} 天 ${hours} 小时`
  if (hours) return `${hours} 小时 ${minutes} 分`
  return `${minutes} 分钟`
})

// 写请求只有主库一个数值，读请求按从库分项返回，需先汇总再算占比
const trafficStats = computed(() => {
  const writeCount = traffic.writeToMaster || 0
  const readCount = (traffic.readToSlaves || []).reduce((sum, item) => sum + (item.count || 0), 0)
  const total = writeCount + readCount
  return {
    total,
    writeCount,
    readCount,
    writePercent: total ? Math.round((writeCount / total) * 100) : 0,
    readPercent: total ? Math.round((readCount / total) * 100) : 0,
    nodes: [
      { name: '主库（写）', count: writeCount, role: 'master' },
      ...(traffic.readToSlaves || []).map((item) => ({ name: item.name, count: item.count, role: 'slave' }))
    ]
  }
})

// 以榜首为 100% 归一：请求量普遍偏低时进度条也能拉开差距（分母至少为 1 防除零）
function userPercent(count) {
  const max = Math.max(...overview.topUsers.map((item) => item.count), 1)
  return Math.round((count / max) * 100)
}

// 颜色全部取自主题 token，明暗切换时由 useEChartsTheme 触发重绘即可保持一致
function axisTheme(theme) {
  return {
    textStyle: { color: theme.textColor, fontFamily: 'Inter, PingFang SC, sans-serif' },
    tooltip: {
      backgroundColor: theme.tooltipBg,
      borderColor: theme.tooltipBorder,
      textStyle: { color: theme.tooltipText, fontSize: 12 },
      extraCssText: 'box-shadow: 0 8px 22px rgba(15,27,45,.18); border-radius: 8px;'
    }
  }
}

function renderQpsChart() {
  qpsChart.render((theme) => {
    // 横轴约 180 个 10 秒一个的点，每 29 个显示一次刻度，避免标签重叠
    const xs = qpsPoints.value.map((item) => item.time)
    return {
      ...axisTheme(theme),
      grid: { left: 42, right: 18, top: 18, bottom: 30 },
      legend: { show: false },
      tooltip: { ...axisTheme(theme).tooltip, trigger: 'axis' },
      xAxis: {
        type: 'category',
        boundaryGap: false,
        data: xs,
        axisLine: { lineStyle: { color: theme.splitColor } },
        axisTick: { show: false },
        axisLabel: { color: theme.mutedColor, fontSize: 11, interval: 29 }
      },
      yAxis: {
        type: 'value',
        splitLine: { lineStyle: { color: theme.splitColor, type: 'dashed' } },
        axisLabel: { color: theme.mutedColor, fontSize: 11 }
      },
      series: [
        {
          name: 'Total',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: qpsPoints.value.map((item) => item.total),
          lineStyle: { width: 2.4, color: '#409eff' },
          itemStyle: { color: '#409eff' },
          areaStyle: {
            color: {
              type: 'linear',
              x: 0,
              y: 0,
              x2: 0,
              y2: 1,
              colorStops: [
                { offset: 0, color: 'rgba(64,158,255,0.26)' },
                { offset: 1, color: 'rgba(64,158,255,0.02)' }
              ]
            }
          }
        },
        {
          name: 'Write',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: qpsPoints.value.map((item) => item.write),
          lineStyle: { width: 1.6, color: '#e6a23c' },
          itemStyle: { color: '#e6a23c' }
        },
        {
          name: 'Read',
          type: 'line',
          smooth: true,
          showSymbol: false,
          data: qpsPoints.value.map((item) => item.read),
          lineStyle: { width: 1.6, color: '#67c23a' },
          itemStyle: { color: '#67c23a' }
        }
      ]
    }
  })
}

function renderTrafficChart() {
  trafficChart.render((theme) => {
    // 主库固定琥珀色呼应「写」；从库从调色板错位取色，避免与主库撞色
    const colors = ['#409eff', '#67c23a', '#36cfc9', '#b37feb', '#e6a23c']
    const data = trafficStats.value.nodes.map((node, index) => ({
      name: node.name,
      value: node.count,
      itemStyle: { color: node.role === 'master' ? '#e6a23c' : colors[(index + 1) % colors.length] }
    }))
    return {
      ...axisTheme(theme),
      tooltip: { ...axisTheme(theme).tooltip, trigger: 'item', formatter: '{b}<br/>{c} 次 ({d}%)' },
      legend: {
        bottom: 0,
        icon: 'circle',
        itemWidth: 8,
        itemHeight: 8,
        textStyle: { color: theme.textColor, fontSize: 11 }
      },
      series: [
        {
          type: 'pie',
          radius: ['46%', '68%'],
          center: ['50%', '44%'],
          avoidLabelOverlap: true,
          itemStyle: { borderColor: theme.dark ? '#111b2b' : '#fff', borderWidth: 2 },
          label: { show: false },
          emphasis: {
            label: { show: true, fontSize: 13, fontWeight: 600, color: theme.textColor }
          },
          data
        }
      ]
    }
  })
}

async function loadOverview() {
  const data = await getOverview(projectStore.currentProjectId)
  Object.assign(overview, data)
  overview.topUsers = data.topUsers || []
}

async function loadQps() {
  const data = await getQps(projectStore.currentProjectId)
  qpsPoints.value = data.points || []
  renderQpsChart()
}

async function loadTraffic() {
  const data = await getTraffic(projectStore.currentProjectId)
  traffic.writeToMaster = data.writeToMaster || 0
  traffic.readToSlaves = data.readToSlaves || []
  renderTrafficChart()
}

async function loadReplication() {
  const data = await getReplicationStatus(projectStore.currentProjectId)
  if (data) {
    replication.mode = data.mode
    replication.threshold = data.threshold
    replication.master = data.master
    replication.slaves = data.slaves || []
  } else {
    replication.mode = ''
    replication.slaves = []
    replication.master = null
  }
}

async function refreshAll() {
  refreshing.value = true
  try {
    await Promise.all([loadOverview(), loadQps(), loadTraffic(), loadReplication()])
    lastRefreshed.value = new Date()
  } catch {
    /* 拦截器已提示 */
  } finally {
    refreshing.value = false
  }
}

// 静默刷新不拉 traffic：分布类数据变化慢，少一次请求也避免饼图无谓重绘
async function silentRefresh() {
  try {
    await Promise.all([loadOverview(), loadQps(), loadReplication()])
    lastRefreshed.value = new Date()
  } catch {
    /* 静默失败 */
  }
}

async function handleStop() {
  try {
    await ElMessageBox.confirm(
      '停止代理后，现有客户端连接会收到 ERROR 2013 (HY000): Lost connection to MySQL server during query。建议在业务低峰期操作。确定停止代理吗？',
      '停止代理',
      { confirmButtonText: '停止代理', cancelButtonText: '取消', type: 'warning' }
    )
  } catch {
    return
  }
  proxyActionLoading.value = true
  try {
    await stopProxy(projectStore.currentProjectId)
    ElMessage.success('代理已停止，现有客户端连接已断开')
    await loadOverview()
  } catch {
    /* 拦截器已提示 */
  } finally {
    proxyActionLoading.value = false
  }
}

// 停止会断开在途查询，已二次确认；启动是幂等操作，无需再确认
async function handleStart() {
  proxyActionLoading.value = true
  try {
    await startProxy(projectStore.currentProjectId)
    ElMessage.success('代理已启动')
    await Promise.all([loadOverview(), loadQps()])
  } catch {
    /* 拦截器已提示 */
  } finally {
    proxyActionLoading.value = false
  }
}

onMounted(async () => {
  await refreshAll()
  // 定时器在卸载时清理，避免切页后仍在后台轮询
  timer = window.setInterval(silentRefresh, 10000)
})

onBeforeUnmount(() => {
  if (timer) window.clearInterval(timer)
})
</script>

<style scoped>
.project-ref {
  font-family: 'JetBrains Mono', Consolas, monospace;
  color: var(--el-color-primary);
}
.refresh-time {
  color: var(--app-text-secondary);
  font-size: 12px;
}
.header-actions {
  display: flex;
  gap: 10px;
}
.overview-grid {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  gap: 16px;
  margin-bottom: 18px;
}
.ov-card {
  padding: 16px 18px 14px;
  display: flex;
  flex-direction: column;
  gap: 4px;
  position: relative;
  overflow: hidden;
}
.ov-card::after {
  content: '';
  position: absolute;
  right: -32px;
  top: -32px;
  width: 96px;
  height: 96px;
  border-radius: 50%;
  background: radial-gradient(circle, rgba(64, 158, 255, 0.08), transparent 70%);
}
.ov-top {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 6px;
}
.ov-icon {
  width: 36px;
  height: 36px;
  border-radius: 10px;
  display: flex;
  align-items: center;
  justify-content: center;
}
.tone-blue { background: rgba(64, 158, 255, 0.12); color: #409eff; }
.tone-green { background: rgba(103, 194, 58, 0.12); color: #67c23a; }
.tone-gray { background: rgba(148, 163, 184, 0.14); color: #94a3b8; }
.tone-purple { background: rgba(179, 127, 235, 0.14); color: #b37feb; }
.tone-amber { background: rgba(230, 162, 60, 0.14); color: #e6a23c; }
.ov-chip {
  font-size: 11px;
  color: var(--app-text-secondary);
  padding: 2px 7px;
  border-radius: 5px;
  background: var(--app-panel-soft);
  border: 1px solid var(--app-border);
}
.ov-label {
  font-size: 12px;
  color: var(--app-text-secondary);
  margin-top: 4px;
}
.ov-value {
  font-size: 23px;
  font-weight: 650;
  line-height: 1.25;
}
.ov-unit {
  font-size: 13px;
  font-weight: 400;
  color: var(--app-text-secondary);
  margin-left: 4px;
}
.ov-foot {
  font-size: 11.5px;
  color: var(--app-text-secondary);
  margin-top: 2px;
}
.dashboard-grid {
  display: grid;
  grid-template-columns: minmax(0, 1.9fr) minmax(0, 1fr);
  gap: 18px;
  margin-bottom: 18px;
}
.bottom-grid {
  grid-template-columns: minmax(0, 1fr) minmax(0, 1.35fr);
  margin-bottom: 0;
}
.chart {
  width: 100%;
}
.chart-lg {
  height: 300px;
}
.chart-pie {
  height: 220px;
}
.traffic-body {
  padding-top: 8px;
}
.traffic-summary {
  display: flex;
  gap: 20px;
  padding: 8px 14px 14px;
}
.traffic-item {
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 12px;
  color: var(--app-text-secondary);
}
.traffic-item b {
  font-size: 14px;
  color: var(--app-text);
  margin-left: 2px;
}
.dot {
  width: 8px;
  height: 8px;
  border-radius: 50%;
  display: inline-block;
}
.dot.total { background: #409eff; }
.dot.write { background: #e6a23c; }
.dot.read { background: #67c23a; }
.chart-legend {
  display: flex;
  gap: 14px;
  font-size: 12px;
  color: var(--app-text-secondary);
  flex-wrap: wrap;
}
.legend-item {
  display: inline-flex;
  align-items: center;
  gap: 6px;
}
.slave-cell {
  display: flex;
  flex-direction: column;
  line-height: 1.4;
}
.slave-cell .text-muted {
  font-size: 11px;
}
.mini-empty {
  padding: 34px 16px;
  text-align: center;
  color: var(--app-text-secondary);
  font-size: 13px;
}
.top-user-table :deep(.el-progress) {
  margin-top: 2px;
}
@media (max-width: 1200px) {
  .overview-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
  .dashboard-grid,
  .bottom-grid {
    grid-template-columns: 1fr;
  }
}
@media (max-width: 640px) {
  .overview-grid {
    grid-template-columns: 1fr;
  }
}
</style>
