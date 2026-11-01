/**
 * 复制引导向导会话 store（按项目一份）：步骤、主从连接、GTID/分支、坐标与各步幂等标记。
 * 持久化到 localStorage 'sps_wizard'，但 persist 快照显式排除 accountPassword；
 * completed=true 的会话不再恢复，再次进入向导从 Step 1 开始（用于新增/重配从库）。
 * 由 ReplicationSetupView 使用。
 */
import { defineStore } from 'pinia'
import { computed, ref, watch } from 'vue'

const STORAGE_KEY = 'sps_wizard'
/** 快照有效期：中途离开超过 1 天，主库坐标/GTID 很可能已过期，继续沿用会把从库指到错误位点 */
const SNAPSHOT_TTL_MS = 24 * 60 * 60 * 1000

/** 读取本地快照；损坏的 JSON 视为无快照，避免向导页整页报错 */
function readStorage() {
  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    return raw ? JSON.parse(raw) : null
  } catch {
    return null
  }
}

export const useWizardStore = defineStore('wizard', () => {
  // 会话标识与导航：projectId 隔离不同项目的进度，step 为 el-steps 当前步骤
  const projectId = ref(null)
  const step = ref(1)
  const masterConnectionId = ref(null)
  const slaveConnectionId = ref(null)
  // Step 1/3 分支：gtidMode 为 'GTID'|'FILE'，branch 为 'empty'|'existing'
  const gtidMode = ref('')
  const branch = ref('')
  const checkResult = ref(null)
  const coords = ref({ file: '', position: null, gtidExecuted: '', binlogDoDB: '', binlogIgnoreDB: '' })
  // 复制账号：密码仅存内存；两个布尔值为后端下发的幂等标记
  const accountUser = ref('repl')
  const accountHost = ref('%')
  const accountPassword = ref('')
  const replAccountExists = ref(false)
  const accountPasswordReset = ref(null)
  const slaveConfigured = ref(false)
  // 流程状态：存量同步确认、会话已完成、是否由刷新恢复
  const backupConfirmed = ref(false)
  const completed = ref(false)
  const restoredSession = ref(false)

  // 内存中是否仍有复制账号密码：刷新恢复后为空，Step 4 需重新输入
  const hasPassword = computed(() => Boolean(accountPassword.value))

  /**
   * 写入快照到 localStorage：只含非敏感字段，密码永不落盘（设计 4.4/6）。
   * savedAt 用于恢复时判断是否过期；无 projectId 时不写，避免污染其他项目。
   */
  function persist() {
    if (!projectId.value) return
    const snapshot = {
      projectId: projectId.value,
      savedAt: Date.now(),
      step: step.value,
      masterConnectionId: masterConnectionId.value,
      slaveConnectionId: slaveConnectionId.value,
      gtidMode: gtidMode.value,
      branch: branch.value,
      checkResult: checkResult.value,
      coords: coords.value,
      accountUser: accountUser.value,
      accountHost: accountHost.value,
      replAccountExists: replAccountExists.value,
      accountPasswordReset: accountPasswordReset.value,
      slaveConfigured: slaveConfigured.value,
      backupConfirmed: backupConfirmed.value,
      completed: completed.value
    }
    localStorage.setItem(STORAGE_KEY, JSON.stringify(snapshot))
  }

  /**
   * 从快照恢复进度；密码强制清空，由页面按 hasPassword 提示重新输入。
   * @param {object} snapshot readStorage() 读出的快照
   */
  function applySnapshot(snapshot) {
    projectId.value = snapshot.projectId ?? null
    step.value = snapshot.step ?? 1
    masterConnectionId.value = snapshot.masterConnectionId ?? null
    slaveConnectionId.value = snapshot.slaveConnectionId ?? null
    gtidMode.value = snapshot.gtidMode || ''
    branch.value = snapshot.branch || ''
    checkResult.value = snapshot.checkResult || null
    coords.value = { ...coords.value, ...(snapshot.coords || {}) }
    accountUser.value = snapshot.accountUser || 'repl'
    accountHost.value = snapshot.accountHost || '%'
    replAccountExists.value = Boolean(snapshot.replAccountExists)
    accountPasswordReset.value = snapshot.accountPasswordReset ?? null
    slaveConfigured.value = Boolean(snapshot.slaveConfigured)
    backupConfirmed.value = Boolean(snapshot.backupConfirmed)
    completed.value = Boolean(snapshot.completed)
    accountPassword.value = ''
  }

  /** 复位除 projectId 外的全部会话字段（密码一并清空） */
  function resetState() {
    step.value = 1
    masterConnectionId.value = null
    slaveConnectionId.value = null
    gtidMode.value = ''
    branch.value = ''
    checkResult.value = null
    coords.value = { file: '', position: null, gtidExecuted: '', binlogDoDB: '', binlogIgnoreDB: '' }
    accountUser.value = 'repl'
    accountHost.value = '%'
    accountPassword.value = ''
    replAccountExists.value = false
    accountPasswordReset.value = null
    slaveConfigured.value = false
    backupConfirmed.value = false
    completed.value = false
    restoredSession.value = false
  }

  /**
   * 按当前项目初始化：同项目且有未过期快照则恢复并标记 restoredSession，换项目则全新开始。
   * 同一 projectId 重复调用不重复恢复，保留当前内存态。
   * @param {number|null} pid 当前项目 id
   */
  function init(pid) {
    if (!pid) {
      resetState()
      projectId.value = null
      return
    }
    if (projectId.value === pid) return
    const stored = readStorage()
    // 快照缺少 savedAt（旧版本写入）或已过期时直接清掉：坐标/GTID 可能已失效，宁可重走向导
    const expired = !stored?.savedAt || Date.now() - stored.savedAt > SNAPSHOT_TTL_MS
    if (stored && stored.projectId === pid && !expired) {
      applySnapshot(stored)
      restoredSession.value = true
    } else {
      if (stored && stored.projectId === pid) localStorage.removeItem(STORAGE_KEY)
      resetState()
      projectId.value = pid
    }
  }

  /** 清空持久化快照并复位内存状态，用于“重置向导”或开始新一轮会话 */
  function resetAll() {
    localStorage.removeItem(STORAGE_KEY)
    resetState()
  }

  /**
   * 仅移动步骤游标，供上一步/回退使用，不清空后续步骤已填数据。
   * @param {number} targetStep
   */
  function resetFromStep(targetStep) {
    step.value = targetStep
  }

  /** 记录 Step 2 输入的复制账号密码（仅内存，不触发持久化） */
  function setPassword(value) {
    accountPassword.value = value
  }

  /** 主动清空内存密码（如更换主库后），Step 4 将要求重新输入 */
  function clearWizardPassword() {
    accountPassword.value = ''
  }

  // 监听的非密码字段变化即落盘；accountPassword 有意不在依赖数组中
  watch(
    [
      step,
      masterConnectionId,
      slaveConnectionId,
      gtidMode,
      branch,
      checkResult,
      coords,
      accountUser,
      accountHost,
      replAccountExists,
      accountPasswordReset,
      slaveConfigured,
      backupConfirmed,
      completed
    ],
    persist,
    { deep: true }
  )

  // 暴露给页面的 ref/computed 与操作函数（Pinia setup store 写法）
  return {
    projectId,
    step,
    masterConnectionId,
    slaveConnectionId,
    gtidMode,
    branch,
    checkResult,
    coords,
    accountUser,
    accountHost,
    accountPassword,
    replAccountExists,
    accountPasswordReset,
    slaveConfigured,
    backupConfirmed,
    completed,
    restoredSession,
    hasPassword,
    init,
    resetState,
    resetAll,
    resetFromStep,
    setPassword,
    clearWizardPassword
  }
})
