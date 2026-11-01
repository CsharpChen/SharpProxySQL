/**
 * 代理连接账号接口（Users 表，按 projectId 隔离）：客户端连代理时使用的 Uid/Pwd。
 * 与管理员账号（/admin-users）完全独立；密码只提交不回显，同名账号可在不同项目并存。
 */
import request from './request'

const base = (projectId) => `/projects/${projectId}/users`

/** 当前项目的代理账号列表 */
export const listUsers = (projectId, params) => request.get(base(projectId), { params })
/** 新增账号；明文密码仅提交，后端转 MysqlAuthString 存储 */
export const createUser = (projectId, data) => request.post(base(projectId), data)
/** 编辑账号（用户名/备注/允许 IP/状态），密码走 resetUserPassword */
export const updateUser = (projectId, id, data) => request.put(`${base(projectId)}/${id}`, data)
/** 删除账号（二次确认） */
export const deleteUser = (projectId, id) => request.delete(`${base(projectId)}/${id}`)
/** 重置密码；切换握手算法后也需重置 */
export const resetUserPassword = (projectId, id, password) =>
  request.post(`${base(projectId)}/${id}/reset-password`, { password })
/** 启用/停用账号 */
export const setUserStatus = (projectId, id, enabled) =>
  request.patch(`${base(projectId)}/${id}/status`, { enabled })
