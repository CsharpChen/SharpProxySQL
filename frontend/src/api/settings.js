/**
 * 全局系统设置接口（非项目级，不随项目切换）：读取/保存设置、重启代理。
 * 供系统设置页与 AdminLayout（端口/版本展示）使用。
 */
import request from './request'

/** 读取全局设置；AdminLayout 用它展示代理端口与版本 */
export const getSettings = () => request.get('/settings')
/** 保存设置；监听端口/最大连接数等需重启代理才生效 */
export const saveSettings = (data) => request.put('/settings', data)
/** 重启代理：现有客户端会收到 2013 断连，调用前需二次确认 */
export const restartProxy = () => request.post('/settings/restart')
