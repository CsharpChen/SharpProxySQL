/**
 * 登录态 store：token + 用户名，双写 localStorage 以支持刷新后免登录。
 * 键名 sps_token / sps_username 与 api/request.js 共用，单方面改名会导致请求不带 token。
 * 401 不在此处理：由 request.js 响应拦截清 token 并跳登录（设计 6 节）。
 * 由路由守卫、登录页、AdminLayout 使用。
 */
import { defineStore } from 'pinia'
import { login as loginApi } from '@/api/auth'
import { useProjectStore } from '@/stores/project'
import { useWizardStore } from '@/stores/wizard'

const TOKEN_KEY = 'sps_token'
const USER_KEY = 'sps_username'

export const useAuthStore = defineStore('auth', {
  // state：初始值从 localStorage 恢复；isAuthenticated 只判断 token 是否为空
  state: () => ({
    token: localStorage.getItem(TOKEN_KEY) || '',
    username: localStorage.getItem(USER_KEY) || ''
  }),
  getters: {
    isAuthenticated: (state) => Boolean(state.token)
  },
  actions: {
    /**
     * 登录：调用 /auth/login，成功后写入内存并持久化 token/用户名。
     * 失败由 request.js 统一提示并抛出，页面无需重复弹窗。
     * @param {{ username: string, password: string }} payload
     * @returns {Promise<{ token: string, username: string }>}
     */
    async login(payload) {
      const data = await loginApi(payload)
      this.token = data.token
      this.username = data.username
      localStorage.setItem(TOKEN_KEY, data.token)
      localStorage.setItem(USER_KEY, data.username)
      return data
    },
    /** 退出：同步清空内存与本地登录态；JWT 无服务端会话，故不调用后端 */
    logout() {
      this.token = ''
      this.username = ''
      localStorage.removeItem(TOKEN_KEY)
      localStorage.removeItem(USER_KEY)
      // 会话级业务状态一并清掉：当前项目与向导进度是上一个账号留下的，换人登录不应继承
      try {
        useProjectStore().clear()
        useWizardStore().resetAll()
      } catch {
        /* Pinia 未激活时（如单元测试直接调用）忽略 */
      }
    }
  }
})
