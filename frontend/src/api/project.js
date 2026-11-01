/**
 * 项目管理接口（全局，非项目作用域）：列表/新增/查重/详情/编辑/启停/删除。
 * 供 project store 与项目管理页使用；删除的项目会成为其他业务数据的作用域根。
 */
import request from './request'

/** 项目列表（含主从数量、复制状态摘要） */
export const listProjects = () => request.get('/projects')
/** 新增项目；name 即数据库名，大小写不敏感冲突由后端唯一约束兜底 */
export const createProject = (data) => request.post('/projects', data)
/** 项目名实时查重（仅供参考，最终以保存时唯一约束为准） */
export const checkProjectName = (name) => request.post('/projects/check-name', { name })
/** 项目详情（复制关系、读写分离策略、故障转移配置） */
export const getProject = (projectId) => request.get(`/projects/${projectId}`)
/** 编辑显示名/备注；项目名不可修改 */
export const updateProject = (projectId, data) => request.put(`/projects/${projectId}`, data)
/** 启用/停用项目：停用后新连接返回 1049 */
export const setProjectStatus = (projectId, enabled) =>
  request.patch(`/projects/${projectId}/status`, { enabled })
/** 删除项目；存在连接、复制关系或代理账号时后端拒绝 */
export const deleteProject = (projectId) => request.delete(`/projects/${projectId}`)
