/**
 * 数据库连接接口（按 projectId 作用域）：每项目 1 主 N 从的增删改查与连接测试。
 * 供数据库连接页与复制向导复用；连接串含真实 MySQL 凭据，密码展示需打星。
 */
import request from './request'

/** 连接列表；params 支持角色/关键字等筛选 */
export const listConnections = (projectId, params) =>
  request.get(`/projects/${projectId}/connections`, { params })
/** 新增连接；role=master 且已有主库时后端拒绝 */
export const createConnection = (projectId, data) =>
  request.post(`/projects/${projectId}/connections`, data)
/** 编辑连接；role 不可改（改角色需删除后重建） */
export const updateConnection = (projectId, id, data) =>
  request.put(`/projects/${projectId}/connections/${id}`, data)
/** 删除连接；后端按依赖顺序在事务中清理权重/复制关系 */
export const deleteConnection = (projectId, id) =>
  request.delete(`/projects/${projectId}/connections/${id}`)
/** 退役旧主库：仅限被故障转移/切回降级且不再回接的连接，后端校验后删除并清理悬挂标记 */
export const retireConnection = (projectId, id) =>
  request.post(`/projects/${projectId}/connections/${id}/retire`)
/** 测试未保存的连接串 → { ok, serverVersion, latencyMs, error } */
export const testConnection = (projectId, connectionString) =>
  request.post(`/projects/${projectId}/connections/test`, { connectionString })
/** 测试已保存连接（id），用于列表内连接状态刷新 */
export const testSavedConnection = (projectId, id) =>
  request.post(`/projects/${projectId}/connections/${id}/test`)
