/**
 * 复制引导向导 + 复制监控 + 故障转移接口（均按 projectId 作用域）。
 * 供 ReplicationSetupView 与 ReplicationMonitorView 使用；密码只在请求体中透传，前端不持久化。
 */
import request from './request'

const base = (projectId) => `/projects/${projectId}/replication`

// —— 向导 5 步 ——
/** Step 1：主库体检（log_bin / server_id / binlog_format / gtid_mode / 版本） */
export const checkMaster = (projectId, connectionId) =>
  request.post(`${base(projectId)}/wizard/check-master`, { connectionId })
/**
 * Step 2：按 role=master|slave、gtid 模式与平台取配置片段。
 * platform 为连接测试回写的 Windows/Linux/macOS；决定 my.ini / my.cnf 文件名与重启提示。
 */
export const getIniSnippet = (projectId, role, gtid = true, platform = '') =>
  request.get(`${base(projectId)}/wizard/ini-snippet`, { params: { role, gtid, platform } })
/** Step 2：探测复制账号是否已存在（只读，不需要密码），用于“使用已有账号”分支 */
export const checkReplAccount = (projectId, data) =>
  request.post(`${base(projectId)}/wizard/check-account`, data)
/** Step 2：建复制账号；已存在且 resetPassword=false 时只补授权、密码可空；resetPassword=true 时 ALTER USER */
export const createReplAccount = (projectId, data) =>
  request.post(`${base(projectId)}/wizard/create-account`, data)
/** Step 3：主库坐标（FILE 的 file/position 或 GTID 的 gtidExecuted） */
export const getMasterStatus = (projectId, connectionId) =>
  request.get(`${base(projectId)}/wizard/master-status`, { params: { connectionId } })
/** Step 4：CHANGE MASTER + START SLAVE；后端先校验主从 server_id 不同 */
export const configureSlave = (projectId, data) =>
  request.post(`${base(projectId)}/wizard/configure-slave`, data)
/** Step 5：SHOW SLAVE STATUS（IO/SQL 线程、延迟、GTID set） */
export const getWizardSlaveStatus = (projectId, connectionId) =>
  request.get(`${base(projectId)}/wizard/slave-status`, { params: { connectionId } })
/** Step 5 完成：写入复制关系 Status=ok（追平状态由监控接口实时表达） */
export const completeWizard = (projectId, data) =>
  request.post(`${base(projectId)}/wizard/complete`, data)

// —— 复制监控 ——
/** 主库位点/健康 + 各从库线程与延迟（GTID 模式含 set 对齐信息） */
export const getReplicationStatus = (projectId) => request.get(`${base(projectId)}/status`)
/** 设置该项目延迟告警阈值（秒） */
export const updateLagThreshold = (projectId, threshold) =>
  request.put(`${base(projectId)}/threshold`, { threshold })
/** 单个从库重新检查 */
export const recheckSlave = (projectId, connectionId) =>
  request.post(`${base(projectId)}/${connectionId}/check`)
/** 重启复制线程 STOP SLAVE; START SLAVE（danger 操作，需二次确认） */
export const restartSlave = (projectId, connectionId) =>
  request.post(`${base(projectId)}/${connectionId}/restart`)
/** 跳过中继错误：仅 FILE 模式可用，GTID 下 sql_slave_skip_counter 无效 */
export const skipRelayError = (projectId, connectionId) =>
  request.post(`${base(projectId)}/${connectionId}/skip-error`)

// —— 项目统一复制账号（向导 Step 2、监控页与账号管理页共用）——
/** 读取统一账号（不含密码），HasPassword 表示已保存可复用密文 */
export const getReplAccount = (projectId) => request.get(`${base(projectId)}/account`)
/** 只读探测账号是否已存在（不需要密码），返回 { checked, exists, hosts, error } */
export const checkReplAccountExists = (projectId, data) =>
  request.post(`${base(projectId)}/account/check`, data)
/** 已有账号接入：先验证登录，缺复制权限时自动补授权并复验，通过后才加密保存 */
export const attachReplAccount = (projectId, data) =>
  request.post(`${base(projectId)}/account/attach`, data)
/** 新建复制账号：创建 + 授权 + 登录验证 + 加密保存 */
export const createReplAccountForProject = (projectId, data) =>
  request.post(`${base(projectId)}/account/create`, data)
/** 用已保存密文或本次输入验证凭据，返回 MySQL 实际命中的 Host 与复制权限缺口。
 *  未保存账号时（Step 2）可传 { connectionId, user, host, password } 即时验证。 */
export const testReplAccount = (projectId, data = {}) =>
  request.post(`${base(projectId)}/account/test`, data)
/** 在项目全部节点上验证统一凭据，确认任一节点提升后都能被复制连接 */
export const verifyReplAccountNodes = (projectId) =>
  request.post(`${base(projectId)}/account/verify-nodes`)

// —— 故障转移 ——
/** 故障转移配置（模式、健康检查、候选从库优先级） */
export const getFailoverConfig = (projectId) => request.get(`/projects/${projectId}/failover/config`)
/** 保存故障转移配置；返回 warning 时页面需追加提示 */
export const saveFailoverConfig = (projectId, data) =>
  request.put(`/projects/${projectId}/failover/config`, data)
/** 手动提升：connectionName 需 trim 后精确匹配，返回 jobId */
export const promoteSlave = (projectId, connectionName) =>
  request.post(`/projects/${projectId}/failover/promote`, { connectionName })
/** 轮询提升进度步骤条 */
export const getFailoverJob = (projectId, jobId) =>
  request.get(`/projects/${projectId}/failover/jobs/${jobId}`)
