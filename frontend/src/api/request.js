/**
 * axios 实例与统一拦截：baseURL=/api、注入 Bearer token、解包 { code, message, data }。
 * 仅 code===0 时 resolve data；其余 code 统一 ElMessage.error 后 reject（设计 6 节）。
 * HTTP 401 或业务 code 401 → 清 token 并带 redirect 整页跳登录。
 * 所有 api/*.js 均经由此实例，页面无需重复做错误提示。
 */
import axios from 'axios'
import { ElMessage } from 'element-plus'

// 与 stores/auth.js 共用同一组 localStorage 键，改名会导致取不到登录态
const TOKEN_KEY = 'sps_token'
const USER_KEY = 'sps_username'

const service = axios.create({
  baseURL: '/api',
  timeout: 20000
})

/**
 * 清理登录态并整页跳登录（replace 丢弃内存状态）；已在登录页则不重复跳转。
 * 不经由 auth store，避免拦截器与 store 循环依赖。
 */
function redirectToLogin() {
  localStorage.removeItem(TOKEN_KEY)
  localStorage.removeItem(USER_KEY)
  if (!window.location.pathname.startsWith('/login')) {
    const redirect = encodeURIComponent(window.location.pathname + window.location.search)
    window.location.replace(`/login?redirect=${redirect}`)
  }
}

service.interceptors.request.use((config) => {
  // 每次请求实时读取 token，避免 store 初始化时序影响首个请求
  const token = localStorage.getItem(TOKEN_KEY)
  if (token) config.headers.Authorization = `Bearer ${token}`
  return config
})

service.interceptors.response.use(
  (response) => {
    const payload = response.data
    if (payload && typeof payload === 'object' && Object.prototype.hasOwnProperty.call(payload, 'code')) {
      // 统一响应包装：code===0 才把 data 交给业务代码
      if (payload.code === 0) return payload.data
      if (payload.code === 401) {
        ElMessage.error(payload.message || '登录已过期，请重新登录')
        redirectToLogin()
        return Promise.reject(new Error(payload.message || '未授权'))
      }
      // 其余业务错误：统一提示后端 message，页面 catch 时不必再弹窗
      ElMessage.error(payload.message || '请求失败')
      return Promise.reject(new Error(payload.message || '请求失败'))
    }
    return payload
  },
  (error) => {
    if (error.response?.status === 401) {
      ElMessage.error('登录已过期，请重新登录')
      redirectToLogin()
      return Promise.reject(error)
    }
    // HTTP 层错误：后端 message → 超时提示 → 原始 message 依次兜底
    const message =
      error.response?.data?.message ||
      (error.code === 'ECONNABORTED' ? '请求超时，请稍后重试' : '') ||
      error.message ||
      '网络异常'
    ElMessage.error(message)
    return Promise.reject(error)
  }
)

export default service
