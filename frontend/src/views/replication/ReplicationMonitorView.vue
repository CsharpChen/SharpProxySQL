<!--
  ReplicationMonitorView · 复制监控 + 故障转移配置（/replication，按当前项目）
  职责：Tab 1 展示主库位点与健康、各从库线程 / 延迟 / GTID 对齐，并提供单从库检查、
        重启复制线程、跳过中继错误、延迟阈值设置；Tab 2 维护故障转移策略、候选优先级与手动提升；
        Tab 3 仅展示统一复制账号概览，管理操作迁移到「复制账号」页（/replication-accounts）。
  数据来源：
    GET  /projects/{id}/replication/status                 实时监控（后端 2s TTL 缓存）
    PUT  /projects/{id}/replication/threshold              延迟告警阈值
    POST /projects/{id}/replication/{cid}/check|restart|skip-error
    GET  /projects/{id}/replication/account                统一复制账号（不含密码）
    GET/PUT /projects/{id}/failover/config                 策略与候选（PUT 可返回 warning）
    POST /projects/{id}/failover/promote                   手动提升，返回 jobId
    GET  /projects/{id}/failover/jobs/{jobId}              提升任务进度
    GET  /projects/{id}/connections                        候选从库下拉
  状态机：监控 Tab 每 10 秒静默刷新，切到故障转移 Tab 时暂停；提升任务按 700ms 轮询到 done，
          再刷新状态与配置（成功 / 失败都要解除 loading）。
  危险操作二次确认：重启复制线程、跳过中继错误（红色警示会破坏快照一致性）、手动提升
          （要求精确输入连接名）；GTID 模式下「跳过中继错误」禁用。
-->
<template>
  <div class="page-container">
    <div class="page-header">
      <div>
        <h2 class="page-title">复制监控</h2>
        <p class="page-desc">
          项目 <b class="project-ref">{{ projectStore.currentProjectName }}</b>
          <template v-if="status?.master?.address"> · 主库 <span class="mono">{{ status.master.address }}</span></template>
          <span v-if="status" class="refresh-time"> · 最近刷新 {{ formatTime(status.updatedAt) }}</span>
        </p>
      </div>
      <div class="header-actions">
        <el-button :icon="Refresh" :loading="loading" @click="refreshAll">刷新</el-button>
      </div>
    </div>

    <el-tabs v-model="activeTab" class="monitor-tabs">
      <el-tab-pane label="实时监控" name="monitor">
        <div v-if="!status" v-loading="loading" class="empty-block panel">
          <el-empty description="该项目尚未建立复制关系">
            <el-button type="primary" @click="router.push('/replication-setup')">去复制引导向导</el-button>
          </el-empty>
        </div>

        <template v-else>
          <div class="master-panel panel">
            <div class="panel-head">
              <div>
                <div class="panel-title">主库</div>
                <div class="panel-sub">当前项目写入与 Binlog 位点</div>
              </div>
              <StatusTag v-if="status.masterHealthEnabled" :status="masterHealthTag" />
            </div>
            <div class="panel-body">
              <div class="master-grid">
                <div class="master-ident">
                  <div class="node-name">{{ status.master.name }}</div>
                  <div class="node-address mono">{{ status.master.address }}</div>
                  <el-tag size="small" effect="plain" class="mode-tag">
                    {{ status.mode === 'ON' ? 'GTID 模式' : 'FILE / POSITION 模式' }}
                  </el-tag>
                </div>
                <MetricCard
                  v-if="status.mode === 'ON'"
                  label="gtid_executed"
                  :value="status.master.gtidExecuted || '(空)'"
                  tone="primary"
                  small
                  copyable
                  class="gtid-metric"
                />
                <template v-else>
                  <MetricCard label="Binlog File" :value="status.master.binlogFile" tone="primary" copyable />
                  <MetricCard label="Binlog Position" :value="status.master.binlogPosition" tone="primary" copyable />
                </template>
                <MetricCard
                  v-if="status.masterHealthEnabled"
                  label="主库健康"
                  :value="masterHealthValue"
                  :tone="masterHealthTone"
                  :hint="masterHealthHint"
                />
              </div>

              <div v-if="status.masterHealthEnabled && status.master.healthy === false" class="danger-box">
                主库不可写（探活失败或 read_only 已开启），请立即排查磁盘与实例状态；按故障转移策略可提升从库。
              </div>
              <div v-else-if="!status.masterHealthEnabled" class="hint-box">
                未开启主库健康检查（FailoverConfigs.MasterHealthEnabled=0），此处仅展示 Binlog 位点。
              </div>
            </div>
          </div>

          <div class="panel slave-panel">
            <div class="panel-head">
              <div>
                <div class="panel-title">从库状态</div>
                <div class="panel-sub">
                  延迟告警阈值
                  <b class="mono">{{ threshold }}s</b> · 每 10 秒自动刷新 · 「正在追平」以实时接口为准
                </div>
              </div>
              <div class="threshold-editor">
                <!-- 用户改过阈值后，定时刷新不得覆盖输入框，否则未保存的编辑会在 10 秒内被回填 -->
                <el-input-number
                  v-model="thresholdInput"
                  :min="0"
                  :max="3600"
                  size="small"
                  controls-position="right"
                  @change="thresholdDirty = true"
                />
                <el-button size="small" :loading="thresholdSaving" @click="saveThreshold">保存阈值</el-button>
              </div>
            </div>
            <div class="panel-body">
              <div v-if="!status.slaves.length" class="empty-block">
                <el-empty description="当前项目没有从库连接" />
              </div>
              <div v-else class="slave-grid">
                <div v-for="slave in status.slaves" :key="slave.connectionId" class="slave-card">
                  <div class="slave-head">
                    <div>
                      <div class="node-name">{{ slave.name }}</div>
                      <div class="node-address mono">{{ slave.address }}</div>
                    </div>
                    <LagTag
                      :seconds="slave.secondsBehindMaster"
                      :threshold="threshold"
                      :mode="status.mode"
                      :aligned="slave.gtidAligned"
                      :running="slave.slaveIoRunning === 'Yes' && slave.slaveSqlRunning === 'Yes'"
                    />
                  </div>
                  <div v-if="slave.failbackPending" class="failback-hint">
                    <el-tag size="small" type="success" effect="plain">待切回</el-tag>
                    <span>旧主库已追平，稳定窗口结束后自动切回主库</span>
                  </div>

                  <div class="slave-metrics">
                    <MetricCard
                      label="IO 线程"
                      :value="slave.slaveIoRunning"
                      :tone="slave.slaveIoRunning === 'Yes' ? 'success' : 'danger'"
                      small
                    />
                    <MetricCard
                      label="SQL 线程"
                      :value="slave.slaveSqlRunning"
                      :tone="slave.slaveSqlRunning === 'Yes' ? 'success' : 'danger'"
                      small
                    />
                    <MetricCard
                      label="Seconds_Behind_Master"
                      :value="slave.secondsBehindMaster === null ? 'NULL' : `${slave.secondsBehindMaster}s`"
                      :tone="fileLagTone(slave)"
                      small
                    />
                  </div>

                  <div v-if="status.mode === 'ON'" class="gtid-block">
                    <div class="gtid-line">
                      <span class="gtid-label">Retrieved_Gtid_Set</span>
                      <span class="mono">{{ slave.retrievedGtidSet || '(空)' }}</span>
                    </div>
                    <div class="gtid-line">
                      <span class="gtid-label">Executed_Gtid_Set</span>
                      <span class="mono">{{ slave.executedGtidSet || '(空)' }}</span>
                    </div>
                    <div class="gtid-verdict" :class="slave.gtidAligned ? 'is-ok' : 'is-no'">
                      {{ slave.gtidAligned ? 'GTID set 已对齐' : 'GTID set 尚未对齐' }}
                    </div>
                  </div>

                  <div v-if="slave.lastIoErrno || slave.lastSqlErrno" class="slave-error">
                    <div v-if="slave.lastIoErrno">
                      Last_IO_Errno {{ slave.lastIoErrno }}：{{ slave.lastIoError }}
                    </div>
                    <div v-if="slave.lastSqlErrno">
                      Last_SQL_Errno {{ slave.lastSqlErrno }}：{{ slave.lastSqlError }}
                    </div>
                  </div>

                  <div class="slave-foot">
                    <span class="checked-at">检查于 {{ formatTime(slave.lastCheckedAt) }}</span>
                    <div class="slave-actions">
                      <el-button size="small" :loading="checkingId === slave.connectionId" @click="recheck(slave)">
                        重新检查
                      </el-button>
                      <el-button size="small" type="warning" plain @click="restartThreads(slave)">重启复制线程</el-button>
                      <!-- GTID 下 sql_slave_skip_counter 无效，按钮禁用并说明替代手段 -->
                      <el-tooltip
                        :disabled="status.mode !== 'ON'"
                        content="GTID 模式下 sql_slave_skip_counter 无效，请使用 SET GTID_NEXT 等专用手段"
                        placement="top"
                      >
                        <span>
                          <el-button size="small" type="danger" plain :disabled="status.mode === 'ON'" @click="skipError(slave)">
                            跳过中继错误
                          </el-button>
                        </span>
                      </el-tooltip>
                    </div>
                  </div>
                </div>
              </div>
            </div>
          </div>
        </template>
      </el-tab-pane>

      <el-tab-pane label="故障转移配置" name="failover">
        <div v-loading="failoverLoading" class="failover-wrap">
          <!-- 加载失败时禁止保存，避免把表单默认值写回覆盖已有配置 -->
          <el-alert
            v-if="failoverLoadError && !failoverLoading"
            type="error"
            show-icon
            :closable="false"
            title="故障转移配置加载失败"
            description="为避免覆盖已有配置，加载成功前无法保存；请稍后重新进入本页重试。"
            class="failover-load-error"
          />
          <div v-if="!failoverExists && !failoverLoading && !failoverLoadError" class="hint-box">
            当前项目尚未配置故障转移，填写下方策略并保存后生效（Mode 统一作为是否自动转移的依据）。
          </div>

          <div class="panel">
            <div class="panel-head">
              <div>
                <div class="panel-title">故障转移策略</div>
                <div class="panel-sub">统一以本配置的 Mode 为准，读写分离策略不再单独保存该开关</div>
              </div>
              <el-button
                type="primary"
                :loading="failoverSaving"
                :disabled="failoverLoadError"
                @click="saveFailover"
              >
                保存配置
              </el-button>
            </div>
            <div class="panel-body">
              <el-form label-width="180px" label-position="left" class="failover-form">
                <el-form-item label="转移模式">
                  <el-radio-group v-model="failoverForm.mode">
                    <el-radio value="manual">手动（推荐）</el-radio>
                    <el-radio value="auto">自动</el-radio>
                  </el-radio-group>
                </el-form-item>

                <template v-if="failoverForm.mode === 'auto'">
                  <el-form-item label="健康检测间隔">
                    <el-input-number v-model="failoverForm.checkIntervalSec" :min="1" :max="3600" controls-position="right" />
                    <span class="form-unit">秒</span>
                  </el-form-item>
                  <el-form-item label="连续失败次数阈值">
                    <el-input-number v-model="failoverForm.failureThreshold" :min="1" :max="20" controls-position="right" />
                    <span class="form-unit">次</span>
                  </el-form-item>
                </template>

                <el-form-item label="主库健康检查">
                  <el-switch v-model="failoverForm.masterHealthEnabled" />
                  <span class="form-hint">开启后按间隔检测 SELECT 1 与 read_only 状态</span>
                </el-form-item>
                <el-form-item v-if="failoverForm.masterHealthEnabled" label="健康检查间隔">
                  <el-input-number v-model="failoverForm.masterHealthIntervalSec" :min="1" :max="3600" controls-position="right" />
                  <span class="form-unit">秒</span>
                </el-form-item>
                <el-form-item label="提升后切换写路由">
                  <el-switch v-model="failoverForm.autoSwitchWriteRoute" />
                  <span class="form-hint">提升完成后自动把代理写路由切到新主库（默认开）</span>
                </el-form-item>
                <el-form-item label="允许的最大延迟">
                  <el-input-number
                    v-model="failoverForm.promoteMaxLagSec"
                    :min="0"
                    :max="86400"
                    controls-position="right"
                  />
                  <span class="form-unit">秒</span>
                  <span class="form-hint">FILE 模式提升前允许的 Seconds_Behind_Master；0 表示必须完全追平</span>
                </el-form-item>
                <el-form-item label="追平等待上限">
                  <el-input-number
                    v-model="failoverForm.promoteCatchUpTimeoutSec"
                    :min="1"
                    :max="600"
                    controls-position="right"
                  />
                  <span class="form-unit">秒</span>
                  <span class="form-hint">等待从库追平的最长时间，超时即取消提升</span>
                </el-form-item>
                <el-form-item label="自动转移冷却">
                  <el-input-number
                    v-model="failoverForm.autoFailoverCooldownSec"
                    :min="0"
                    :max="86400"
                    controls-position="right"
                  />
                  <span class="form-unit">秒</span>
                  <span class="form-hint">同一项目两次自动转移之间的最小间隔，避免故障抖动反复切换</span>
                </el-form-item>
                <el-form-item label="自动切回旧主库">
                  <el-switch v-model="failoverForm.autoFailback" />
                  <span class="form-hint">旧主库恢复追平后自动切回主库，原新主库降级为从库（仅 GTID 模式）</span>
                </el-form-item>
                <el-form-item v-if="failoverForm.autoFailback" label="切回等待时间">
                  <el-input-number v-model="failoverForm.failbackDelaySec" :min="0" :max="86400" controls-position="right" />
                  <span class="form-unit">秒</span>
                  <span class="form-hint">旧主库需持续健康并追平该时长后才切回，避免恢复抖动</span>
                </el-form-item>
              </el-form>
            </div>
          </div>

          <div class="panel">
            <div class="panel-head">
              <div>
                <div class="panel-title">候选从库优先级</div>
                <div class="panel-sub">拖拽调整顺序，列表落库到 FailoverCandidates；提升时按优先级选择</div>
              </div>
              <el-select
                v-model="candidateToAdd"
                placeholder="添加候选从库"
                size="small"
                class="candidate-add"
                @change="addCandidate"
              >
                <el-option
                  v-for="slave in addableSlaves"
                  :key="slave.connectionId"
                  :label="slave.name"
                  :value="slave.connectionId"
                />
              </el-select>
            </div>
            <div class="panel-body">
              <div v-if="!failoverForm.candidates.length" class="empty-block">
                <el-empty description="尚未添加候选从库" :image-size="70" />
              </div>
              <div v-else class="candidate-list">
                <!-- 拖拽只改本地顺序，priority 在保存时按数组下标重算 -->
                <div
                  v-for="(item, index) in failoverForm.candidates"
                  :key="item.connectionId"
                  class="candidate-item"
                  draggable="true"
                  @dragstart="dragIndex = index"
                  @dragover.prevent
                  @drop="dropCandidate(index)"
                >
                  <span class="drag-handle"><el-icon><Rank /></el-icon></span>
                  <span class="priority-badge">{{ index + 1 }}</span>
                  <div class="candidate-info">
                    <div class="node-name">{{ item.name }}</div>
                    <div class="node-address mono">{{ item.address }}</div>
                  </div>
                  <el-button text type="danger" size="small" @click="removeCandidate(index)">移除</el-button>
                </div>
              </div>
            </div>
          </div>

          <div class="panel">
            <div class="panel-head">
              <div>
                <div class="panel-title">手动提升从库</div>
                <div class="panel-sub">输入候选从库的连接名称进行二次确认，提升后按步骤展示进度</div>
              </div>
            </div>
            <div class="panel-body">
              <div class="promote-row">
                <el-select v-model="promoteTarget" placeholder="选择要提升的候选从库" class="promote-select">
                  <el-option
                    v-for="item in failoverForm.candidates"
                    :key="item.connectionId"
                    :label="`${item.name}（${item.address || '地址未知'}）`"
                    :value="item.connectionId"
                  />
                </el-select>
                <el-button type="danger" :disabled="!promoteTarget" :loading="promoting" @click="manualPromote">
                  手动提升为主库
                </el-button>
              </div>

              <!-- 步骤条由任务轮询结果驱动，不是前端计时动画 -->
              <el-steps v-if="promoteSteps.length" :active="promoteActive" finish-status="success" class="promote-steps">
                <el-step v-for="step in promoteSteps" :key="step.title" :title="step.title" :status="stepStatus(step.status)" />
              </el-steps>
              <div v-if="promoteMessage" class="promote-result">
                <!-- 任务结束也可能是失败：done=true 只表示轮询结束，必须结合 success 决定提示色调 -->
                <el-alert
                  :type="promoteDone ? (promoteSuccess ? 'success' : 'error') : 'info'"
                  :title="promoteMessage"
                  :closable="false"
                  show-icon
                />
              </div>
            </div>
          </div>
        </div>
      </el-tab-pane>

      <el-tab-pane label="复制账号" name="account">
        <div v-loading="accountLoading" class="account-wrap">
          <el-alert
            type="info"
            show-icon
            :closable="false"
            title="复制账号已独立管理"
          >
            <template #default>
              接入已有账号、新建账号、补授权与全部节点验证已迁移到「复制账号」页面；
              此处仅展示当前项目统一凭据概览。
            </template>
          </el-alert>

          <div class="panel">
            <div class="panel-head">
              <div>
                <div class="panel-title">账号概览</div>
                <div class="panel-sub">
                  主库 <b class="mono">{{ replAccount?.masterName || '—' }}</b>
                  · <span class="mono">{{ replAccount?.masterAddress || '—' }}</span>
                </div>
              </div>
              <div class="account-tags">
                <el-tag v-if="replAccount?.hasPassword" type="success" effect="plain" size="small">已保存密码</el-tag>
                <el-tag v-else type="warning" effect="plain" size="small">未保存密码</el-tag>
              </div>
            </div>
            <div class="panel-body">
              <div class="account-summary mono">
                {{ replAccount?.user || 'repl' }}@{{ replAccount?.host || '%' }}
              </div>
              <p class="account-note text-muted">
                密码以 AES-GCM 密文落库，复制向导、从库重指向与旧主自动回归共用这套凭据。
                <template v-if="replAccount?.updatedAt">最近更新 {{ formatTime(replAccount.updatedAt) }}。</template>
              </p>
              <div class="account-actions">
                <el-button type="primary" @click="router.push('/replication-accounts')">去复制账号管理</el-button>
              </div>
            </div>
          </div>
        </div>
      </el-tab-pane>
    </el-tabs>
  </div>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Rank, Refresh } from '@element-plus/icons-vue'
import StatusTag from '@/components/StatusTag.vue'
import LagTag from '@/components/LagTag.vue'
import MetricCard from '@/components/MetricCard.vue'
import { formatTime } from '@/utils/format'
import { useProjectStore } from '@/stores/project'
import {
  getReplicationStatus,
  updateLagThreshold,
  recheckSlave,
  restartSlave,
  skipRelayError,
  getFailoverConfig,
  saveFailoverConfig,
  promoteSlave,
  getFailoverJob,
  getReplAccount
} from '@/api/replication'
import { listConnections, retireConnection } from '@/api/connection'

const router = useRouter()
const projectStore = useProjectStore()

const activeTab = ref('monitor')
const loading = ref(false)
const status = ref(null)
const checkingId = ref(null)
const threshold = ref(5)
const thresholdInput = ref(5)
const thresholdSaving = ref(false)
// 输入框被用户修改后置脏：后台轮询只更新生效阈值，不再回填未保存的编辑
const thresholdDirty = ref(false)
// 连接列表同时供故障转移候选与复制账号主库定位使用
const connections = ref([])

let refreshTimer = null
let jobTimer = null
let jobId = null

// healthy 由后端汇总探活与只读状态；未开启主库健康检查时 healthy 为 null，不渲染标签
const masterHealthTag = computed(() => (status.value?.master?.healthy ? 'healthy' : 'error'))
const masterHealthValue = computed(() => (status.value?.master?.healthy ? '可写' : '不可写'))
const masterHealthTone = computed(() => (status.value?.master?.healthy ? 'success' : 'danger'))
// read_only 与 super_read_only 必须都关闭才算可写；任一开启即视为主库不可写
const masterHealthHint = computed(() => {
  const health = status.value?.master?.health
  if (!health) return '尚未获得探活结果'
  return `SELECT 1 ${health.selectOk ? '正常' : '失败'} · read_only ${health.readOnlyOff ? 'OFF' : 'ON'}`
})

// 两线程任一非 Yes 直接判红；GTID 下延迟 NULL 不代表落后，用中性色而非红色
function fileLagTone(slave) {
  if (slave.slaveIoRunning !== 'Yes' || slave.slaveSqlRunning !== 'Yes') return 'danger'
  if (slave.secondsBehindMaster === null) return status.value?.mode === 'ON' ? 'primary' : 'danger'
  return Number(slave.secondsBehindMaster) <= threshold.value ? 'success' : 'warning'
}

// 状态接口后端有 2s TTL 缓存，轮询不会直接打到 MySQL；silent 供定时刷新用，避免整块闪烁
async function loadStatus(silent = false) {
  if (!silent) loading.value = true
  try {
    status.value = await getReplicationStatus(projectStore.currentProjectId)
    if (status.value?.threshold !== undefined) {
      threshold.value = status.value.threshold
      if (!thresholdDirty.value) thresholdInput.value = status.value.threshold
    }
  } catch {
    status.value = null
  } finally {
    loading.value = false
  }
}

async function refreshAll() {
  await loadStatus()
  if (activeTab.value === 'failover') await loadFailover()
  if (activeTab.value === 'account') await loadAccount()
}

// 保存后以服务端返回值为准，再静默重拉让所有 LagTag 立即按新阈值判色
async function saveThreshold() {
  thresholdSaving.value = true
  try {
    const data = await updateLagThreshold(projectStore.currentProjectId, thresholdInput.value)
    threshold.value = data?.threshold ?? thresholdInput.value
    thresholdInput.value = threshold.value
    thresholdDirty.value = false
    ElMessage.success('告警阈值已更新')
    await loadStatus(true)
  } catch {
    /* 拦截器已提示 */
  } finally {
    thresholdSaving.value = false
  }
}

// 单从库检查跳过项目缓存，故直接用返回 DTO 原地替换该卡片，避免整列表刷新
async function recheck(slave) {
  checkingId.value = slave.connectionId
  try {
    const data = await recheckSlave(projectStore.currentProjectId, slave.connectionId)
    const index = status.value.slaves.findIndex((item) => item.connectionId === slave.connectionId)
    if (index !== -1) status.value.slaves[index] = data
    ElMessage.success(`${slave.name} 已重新检查`)
  } catch {
    /* 拦截器已提示 */
  } finally {
    checkingId.value = null
  }
}

// 只重启线程不修复数据错误，且会短暂中断该从库复制，必须二次确认
async function restartThreads(slave) {
  try {
    await ElMessageBox.confirm(
      `将对 ${slave.name} 执行 STOP SLAVE; START SLAVE;，期间该从库暂停复制。是否继续？`,
      '重启复制线程',
      { type: 'warning', confirmButtonText: '重启', cancelButtonText: '取消' }
    )
  } catch {
    return
  }
  try {
    await restartSlave(projectStore.currentProjectId, slave.connectionId)
    ElMessage.success('复制线程已重启')
    await loadStatus(true)
  } catch {
    /* 拦截器已提示 */
  }
}

// 跳过事件会破坏快照一致性，属最后手段；GTID 模式按钮已禁用，后端也会拒绝
async function skipError(slave) {
  try {
    await ElMessageBox.confirm(
      'SET GLOBAL sql_slave_skip_counter=1; START SLAVE; 会跳过快照一致性，仅临时绕过。是否继续？',
      '跳过中继错误',
      { type: 'error', confirmButtonText: '跳过', cancelButtonText: '取消' }
    )
  } catch {
    return
  }
  try {
    await skipRelayError(projectStore.currentProjectId, slave.connectionId)
    ElMessage.success('已跳过 1 个中继错误')
    await loadStatus(true)
  } catch {
    /* 拦截器已提示 */
  }
}

/* ------------------------------ 复制账号 ------------------------------ */

const accountLoading = ref(false)
const replAccount = ref(null)

// 概览只回显账号与是否已保存密码；管理操作统一在“复制账号”页完成
async function loadAccount() {
  accountLoading.value = true
  try {
    const data = await getReplAccount(projectStore.currentProjectId)
    replAccount.value = data || null
  } catch {
    replAccount.value = null
  } finally {
    accountLoading.value = false
  }
}

/* ------------------------------ 故障转移 ------------------------------ */

const failoverLoading = ref(false)
const failoverSaving = ref(false)
const failoverExists = ref(true)
// 加载失败与“尚未配置”必须区分：前者保存会覆盖服务端已有配置
const failoverLoadError = ref(false)
const candidateToAdd = ref(null)
const dragIndex = ref(-1)

// 默认值与后端「无配置行」时返回的默认值保持一致，避免首屏参数闪变
const failoverForm = reactive({
  mode: 'manual',
  checkIntervalSec: 10,
  failureThreshold: 2,
  masterHealthEnabled: false,
  masterHealthIntervalSec: 3,
  autoSwitchWriteRoute: true,
  // 追平/冷却参数此前只能改库，补到表单后与后端 DTO 一一对应（设计 14.3 / 14.7）
  promoteMaxLagSec: 0,
  promoteCatchUpTimeoutSec: 10,
  autoFailoverCooldownSec: 60,
  autoFailback: true,
  failbackDelaySec: 120,
  candidates: []
})

const candidateIds = computed(() => new Set(failoverForm.candidates.map((item) => item.connectionId)))
// 已在候选中的从库不再出现在下拉，服务端同样要求候选去重
// 待回归旧主与已停用从库不能作为候选，后端也会拒绝；前端提前过滤避免无效配置
const addableSlaves = computed(() =>
  connections.value
    .filter(
      (item) =>
        item.role === 'slave' &&
        !item.pendingRejoin &&
        item.enabled !== false &&
        !candidateIds.value.has(item.id)
    )
    .map((item) => ({ connectionId: item.id, name: item.name }))
)

async function loadConnections() {
  try {
    connections.value = await listConnections(projectStore.currentProjectId)
  } catch {
    connections.value = []
  }
}

// configured=false 表示尚无配置行，用于展示引导提示；候选 name/address 由后端补齐
async function loadFailover() {
  failoverLoading.value = true
  try {
    const data = await getFailoverConfig(projectStore.currentProjectId)
    failoverLoadError.value = false
    failoverExists.value = data.configured !== false
    failoverForm.mode = data.mode || 'manual'
    failoverForm.checkIntervalSec = data.checkIntervalSec ?? 10
    failoverForm.failureThreshold = data.failureThreshold ?? 2
    failoverForm.masterHealthEnabled = Boolean(data.masterHealthEnabled)
    failoverForm.masterHealthIntervalSec = data.masterHealthIntervalSec ?? 3
    failoverForm.autoSwitchWriteRoute = data.autoSwitchWriteRoute !== false
    failoverForm.promoteMaxLagSec = data.promoteMaxLagSec ?? 0
    failoverForm.promoteCatchUpTimeoutSec = data.promoteCatchUpTimeoutSec ?? 10
    failoverForm.autoFailoverCooldownSec = data.autoFailoverCooldownSec ?? 60
    failoverForm.autoFailback = data.autoFailback !== false
    failoverForm.failbackDelaySec = data.failbackDelaySec ?? 120
    failoverForm.candidates = (data.candidates || []).map((item) => ({
      connectionId: item.connectionId,
      name: item.name,
      address: item.address,
      priority: item.priority
    }))
    if (promoteTarget.value && !candidateIds.value.has(promoteTarget.value)) promoteTarget.value = null
  } catch {
    // 保留现有表单内容并标记加载失败，避免误把默认值当成服务端配置保存
    failoverLoadError.value = true
  } finally {
    failoverLoading.value = false
  }
}

function addCandidate(id) {
  const slave = connections.value.find((item) => item.id === id)
  if (!slave) return
  failoverForm.candidates.push({
    connectionId: slave.id,
    name: slave.name,
    address: `${slave.server}:${slave.port}`,
    priority: failoverForm.candidates.length + 1
  })
  candidateToAdd.value = null
}

function removeCandidate(index) {
  const removed = failoverForm.candidates[index]
  failoverForm.candidates.splice(index, 1)
  if (promoteTarget.value === removed?.connectionId) promoteTarget.value = null
}

// 仅调整本地顺序，保存时按数组下标重算 priority 为 1..N
function dropCandidate(targetIndex) {
  if (dragIndex.value === -1 || dragIndex.value === targetIndex) return
  const [moved] = failoverForm.candidates.splice(dragIndex.value, 1)
  failoverForm.candidates.splice(targetIndex, 0, moved)
  dragIndex.value = -1
}

async function saveFailover() {
  failoverSaving.value = true
  try {
    const saved = await saveFailoverConfig(projectStore.currentProjectId, {
      mode: failoverForm.mode,
      checkIntervalSec: failoverForm.checkIntervalSec,
      failureThreshold: failoverForm.failureThreshold,
      masterHealthEnabled: failoverForm.masterHealthEnabled,
      masterHealthIntervalSec: failoverForm.masterHealthIntervalSec,
      autoSwitchWriteRoute: failoverForm.autoSwitchWriteRoute,
      promoteMaxLagSec: failoverForm.promoteMaxLagSec,
      promoteCatchUpTimeoutSec: failoverForm.promoteCatchUpTimeoutSec,
      autoFailoverCooldownSec: failoverForm.autoFailoverCooldownSec,
      autoFailback: failoverForm.autoFailback,
      failbackDelaySec: failoverForm.failbackDelaySec,
      candidates: failoverForm.candidates.map((item, index) => ({
        connectionId: item.connectionId,
        priority: index + 1
      }))
    })
    ElMessage.success('故障转移配置已保存')
    // warning 是后端的有效提醒（如自动模式却无候选从库），保存成功也必须展示
    if (saved?.warning) ElMessage.warning(saved.warning)
    await loadFailover()
    await loadStatus(true)
  } catch {
    /* 拦截器已提示 */
  } finally {
    failoverSaving.value = false
  }
}

const promoteTarget = ref(null)
const promoting = ref(false)
const promoteSteps = ref([])
const promoteMessage = ref('')
const promoteDone = ref(false)
const promoteSuccess = ref(false)

// active 取已完成步骤数；el-steps 的 process/wait 与后端的 running/pending 语义一一映射
const promoteActive = computed(() => promoteSteps.value.filter((item) => item.status === 'success').length)

function stepStatus(status) {
  if (status === 'running') return 'process'
  if (status === 'pending') return 'wait'
  return status || 'wait'
}

// 要求输入连接名做二次确认（trim 后精确匹配）：名称比 IP 更易输入且唯一，后端会独立再校验
async function manualPromote() {
  const candidate = failoverForm.candidates.find((item) => item.connectionId === promoteTarget.value)
  if (!candidate) return
  let input
  try {
    const result = await ElMessageBox.prompt(
      `即将把 ${candidate.name} 提升为新主库，代理写路由将切换。请输入该从库的连接名称「${candidate.name}」确认：`,
      '手动提升从库',
      {
        type: 'warning',
        confirmButtonText: '确认提升',
        cancelButtonText: '取消',
        inputPlaceholder: candidate.name,
        inputValidator: (value) => (String(value || '').trim() === candidate.name ? true : '连接名称不匹配')
      }
    )
    input = String(result.value || '').trim()
  } catch {
    return
  }
  if (input !== candidate.name) {
    ElMessage.error('连接名称不匹配，已阻止提升')
    return
  }

  promoting.value = true
  promoteDone.value = false
  promoteSuccess.value = false
  promoteMessage.value = '正在提交故障转移任务...'
  promoteSteps.value = []
  // 提交前清掉上一轮任务定时器，避免旧任务继续写入本次进度
  stopJobPolling()
  try {
    const data = await promoteSlave(projectStore.currentProjectId, candidate.name)
    jobId = data.jobId
    await pollJob()
  } catch {
    promoting.value = false
    promoteMessage.value = ''
  }
}

function stopJobPolling() {
  if (jobTimer) {
    window.clearTimeout(jobTimer)
    jobTimer = null
  }
}

// 提升完成后引导退役旧主库：仅当只存在一个待回归/待切回节点时弹窗，多个时提示去连接管理逐个处理
async function offerRetireOldMaster() {
  const pending = connections.value.filter(
    (item) => item.role === 'slave' && (item.pendingRejoin || item.failbackPending)
  )
  if (!pending.length) return
  if (pending.length > 1) {
    ElMessage.info(`发现 ${pending.length} 个待回归 / 待切回节点，可在连接管理中逐个退役`)
    return
  }
  const target = pending[0]
  try {
    await ElMessageBox.confirm(
      `旧主库 ${target.name} 已降级并停用（待回归）。若该机器不会再恢复上线（如服务器到期、换机迁移），` +
        '建议现在退役：退役会删除该连接及其复制链路、读写权重与故障转移候选，后台不再尝试回归或切回。',
      '是否退役旧主库',
      { type: 'warning', confirmButtonText: '退役旧主库', cancelButtonText: '保留并等待回归' }
    )
  } catch {
    return
  }
  try {
    const result = await retireConnection(projectStore.currentProjectId, target.id)
    ElMessage.success(`旧主库 ${result?.retired || target.name} 已退役`)
    if (result?.warning) ElMessage.warning(result.warning)
    await loadConnections()
    await loadStatus(true)
    await loadFailover()
  } catch {
    /* 拦截器已提示 */
  }
}

// 提升由后端异步执行，按 700ms 轮询任务进度；任一失败都要解除 loading 并停止轮询
async function pollJob() {
  if (!jobId) return
  try {
    const data = await getFailoverJob(projectStore.currentProjectId, jobId)
    promoteSteps.value = data.steps || []
    promoteMessage.value = data.message || ''
    promoteDone.value = Boolean(data.done)
    promoteSuccess.value = Boolean(data.success)
    if (data.done) {
      promoting.value = false
      jobId = null
      if (data.success) {
        ElMessage.success('故障转移已完成')
      } else {
        // 任务失败也必须刷新状态；失败时不能引导退役旧主库（拓扑并未切换）
        ElMessage.error(data.message || '故障转移失败')
      }
      await loadStatus(true)
      await loadFailover()
      await loadConnections()
      // 只有提升成功才会产生待回归旧主：机器不再回接时必须退役，否则巡检会长期悬挂（设计 14.11）
      if (data.success) await offerRetireOldMaster()
      return
    }
    jobTimer = window.setTimeout(pollJob, 700)
  } catch {
    promoting.value = false
    jobId = null
  }
}

onMounted(async () => {
  await loadStatus()
  await loadConnections()
  if (activeTab.value === 'failover') await loadFailover()
  if (activeTab.value === 'account') await loadAccount()
  // 定时刷新只在监控 Tab 生效，故障转移 Tab 的数据在切换时按需加载，减少无谓请求
  refreshTimer = window.setInterval(() => {
    if (activeTab.value === 'monitor') loadStatus(true)
  }, 10000)
})

// 切到故障转移 / 复制账号 Tab 才按需拉取；切回监控不必重复请求
watch(activeTab, (tab) => {
  if (tab === 'failover') loadFailover()
  if (tab === 'account') loadAccount()
})

onBeforeUnmount(() => {
  if (refreshTimer) window.clearInterval(refreshTimer)
  stopJobPolling()
})
</script>

<style scoped>
.monitor-tabs {
  margin-top: -4px;
}
.master-panel {
  margin-bottom: 16px;
}
.master-grid {
  display: grid;
  grid-template-columns: minmax(200px, 1.2fr) repeat(3, minmax(150px, 1fr));
  gap: 14px;
  align-items: stretch;
}
.gtid-metric {
  grid-column: span 3;
}
.master-ident {
  display: flex;
  flex-direction: column;
  justify-content: center;
  gap: 4px;
  padding: 12px 14px;
  border: 1px dashed var(--app-border);
  border-radius: 10px;
}
.mode-tag {
  align-self: flex-start;
  margin-top: 6px;
}
.node-name {
  font-size: 14px;
  font-weight: 600;
  color: var(--app-text);
}
.node-address {
  font-size: 12px;
  color: var(--app-text-secondary);
}
.slave-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(380px, 1fr));
  gap: 16px;
}
.slave-card {
  border: 1px solid var(--app-border);
  border-radius: 12px;
  padding: 16px;
  background: var(--app-panel);
  box-shadow: var(--app-shadow);
  display: flex;
  flex-direction: column;
  gap: 12px;
}
.slave-head {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  gap: 12px;
}
.failback-hint {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 8px;
  font-size: 12px;
  color: var(--app-text-secondary);
}
.slave-metrics {
  display: grid;
  grid-template-columns: repeat(3, 1fr);
  gap: 10px;
}
.gtid-block {
  background: var(--app-bg-soft, rgba(128, 128, 128, 0.06));
  border-radius: 8px;
  padding: 10px 12px;
  display: flex;
  flex-direction: column;
  gap: 6px;
}
.gtid-line {
  display: flex;
  gap: 8px;
  font-size: 12px;
  word-break: break-all;
}
.gtid-label {
  flex: none;
  color: var(--app-text-secondary);
}
.gtid-verdict {
  font-size: 12px;
  font-weight: 600;
}
.gtid-verdict.is-ok {
  color: #67c23a;
}
.gtid-verdict.is-no {
  color: #e6a23c;
}
.slave-error {
  background: rgba(245, 108, 108, 0.1);
  border: 1px solid rgba(245, 108, 108, 0.35);
  border-radius: 8px;
  padding: 8px 10px;
  font-size: 12px;
  color: #f56c6c;
  display: flex;
  flex-direction: column;
  gap: 4px;
  word-break: break-all;
}
.slave-foot {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 10px;
  flex-wrap: wrap;
  border-top: 1px dashed var(--app-border);
  padding-top: 10px;
}
.checked-at {
  font-size: 12px;
  color: var(--app-text-secondary);
}
.slave-actions {
  display: flex;
  gap: 6px;
  flex-wrap: wrap;
}
.threshold-editor {
  display: flex;
  align-items: center;
  gap: 8px;
}
.failover-wrap {
  display: flex;
  flex-direction: column;
  gap: 16px;
}
.failover-form {
  max-width: 720px;
}
.form-unit {
  margin-left: 8px;
  color: var(--app-text-secondary);
  font-size: 13px;
}
.form-hint {
  margin-left: 12px;
  font-size: 12px;
  color: var(--app-text-secondary);
}
.candidate-add {
  width: 180px;
}
.candidate-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
  max-width: 680px;
}
.candidate-item {
  display: flex;
  align-items: center;
  gap: 12px;
  border: 1px solid var(--app-border);
  border-radius: 8px;
  padding: 10px 14px;
  background: var(--app-panel);
  cursor: grab;
}
.candidate-item:active {
  cursor: grabbing;
}
.drag-handle {
  color: var(--app-text-secondary);
  display: flex;
}
.priority-badge {
  width: 24px;
  height: 24px;
  border-radius: 50%;
  background: var(--el-color-primary);
  color: #fff;
  font-size: 12px;
  font-weight: 600;
  display: flex;
  align-items: center;
  justify-content: center;
  flex: none;
}
.candidate-info {
  flex: 1;
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.promote-row {
  display: flex;
  gap: 12px;
  flex-wrap: wrap;
  align-items: center;
}
.promote-select {
  width: 320px;
}
.promote-steps {
  margin-top: 24px;
  max-width: 900px;
}
.promote-result {
  margin-top: 18px;
  max-width: 900px;
}
.account-wrap {
  display: flex;
  flex-direction: column;
  gap: 16px;
}
.account-tags {
  display: flex;
  align-items: center;
  gap: 10px;
}
.account-summary {
  font-size: 18px;
  font-weight: 600;
  color: var(--el-color-primary);
  margin-bottom: 16px;
}
.account-note {
  margin: 0 0 14px;
  font-size: 13px;
  line-height: 1.7;
}
.account-actions {
  display: flex;
  align-items: center;
  gap: 10px;
  flex-wrap: wrap;
}
.small-text {
  font-size: 12px;
}
</style>
