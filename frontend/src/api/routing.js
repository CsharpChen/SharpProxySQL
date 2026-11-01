/**
 * 读写分离规则接口：全局内置规则只读接口 + 按 projectId 的策略/自定义规则/路由测试。
 * 每项目仅一份策略；是否自动故障转移不在此处，见 failover 配置。
 */
import request from './request'

const base = (projectId) => `/projects/${projectId}/routing`

/** 全局内置规则（不依赖项目，需登录）；未选项目时页面只读展示 */
export const listBuiltinRoutingRules = () => request.get('/routing/builtin-rules')

/** 当前项目唯一的读写分离策略 */
export const getRoutingConfig = (projectId) => request.get(`${base(projectId)}/config`)
/** 保存策略 */
export const saveRoutingConfig = (projectId, data) => request.put(`${base(projectId)}/config`, data)
/** 项目自定义规则列表 */
export const listRoutingRules = (projectId) => request.get(`${base(projectId)}/rules`)
/** 新增自定义规则（后添加优先，整体优先于内置规则） */
export const createRoutingRule = (projectId, data) => request.post(`${base(projectId)}/rules`, data)
/** 编辑单条自定义规则 */
export const updateRoutingRule = (projectId, id, data) =>
  request.put(`${base(projectId)}/rules/${id}`, data)
/** 按项目启用/停用内置规则，请求体仅允许 { enabled } */
export const updateBuiltinRoutingRule = (projectId, key, data) =>
  request.put(`${base(projectId)}/rules/builtin/${key}`, data)
/** 删除单条自定义规则（内置规则不可删） */
export const deleteRoutingRule = (projectId, id) => request.delete(`${base(projectId)}/rules/${id}`)
/** 路由测试：{ sql } → { target, rule } */
export const testRouting = (projectId, sql) => request.post(`${base(projectId)}/test`, { sql })
