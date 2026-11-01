/**
 * 控制台登录接口（AdminUsers，全局账号，与代理连接账号无关）。
 * 仅 login；失败统一 401，由 request.js 提示并清理登录态。
 */
import request from './request'

/**
 * 登录。
 * @param {{ username: string, password: string }} data
 * @returns {Promise<{ token: string, username: string }>} 持久化由 auth store 负责
 */
export const login = (data) => request.post('/auth/login', data)
