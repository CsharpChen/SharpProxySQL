/**
 * 仪表盘接口（按 projectId）：概览、QPS、读写分布与代理启停。
 * 供 DashboardView 使用，QPS 由页面定时轮询。
 */
import request from './request'

const base = (projectId) => `/projects/${projectId}/dashboard`

/** 概览：运行状态/端口/连接数/版本/代理账号 TOP5 */
export const getOverview = (projectId) => request.get(`${base(projectId)}/overview`)
/** 近 30 分钟 QPS（total/write/read），页面按 10s 轮询 */
export const getQps = (projectId) => request.get(`${base(projectId)}/qps`)
/** 读写分布：写主库、读各从库的占比 */
export const getTraffic = (projectId) => request.get(`${base(projectId)}/traffic`)
/** 启动代理 */
export const startProxy = (projectId) => request.post(`${base(projectId)}/proxy/start`)
/** 停止代理：现有连接会收到 2013，需二次确认并提示业务影响 */
export const stopProxy = (projectId) => request.post(`${base(projectId)}/proxy/stop`)
