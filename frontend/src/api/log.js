/**
 * SQL 审计日志接口（按 projectId）：分页查询，慢查询由后端标记。
 * 导出 CSV 基于后端已脱敏的数据，不提供原始 SQL 拉取。
 */
import request from './request'

/** 分页查询：page/size（默认 20，上限 100）/时间范围/用户/节点/类型/关键字/slowOnly */
export const listSqlLogs = (projectId, params) =>
  request.get(`/projects/${projectId}/logs/sql`, { params })
