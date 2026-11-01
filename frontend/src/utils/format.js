/**
 * 通用格式化 / 连接串工具（无状态，可被任意页面与组件复用）。
 * 时间函数依赖浏览器本地时区：后端返回带 UTC 偏移的时间串，Date 解析后按本地时区输出；
 * 连接串工具为 ConnStringInput 与连接页提供解析、拼接与密码打星。
 */

/**
 * 格式化为 YYYY-MM-DD HH:mm:ss（浏览器本地时区）。
 * 空值返回 —；无法解析的值原样返回，避免页面显示 Invalid Date。
 * @param {string|number|Date|null|undefined} value 后端 UTC 时间串或 Date
 * @returns {string}
 */
export function formatDateTime(value) {
  if (!value) return '—'
  const date = value instanceof Date ? value : new Date(value)
  if (Number.isNaN(date.getTime())) return value
  const pad = (n) => String(n).padStart(2, '0')
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}`
}

/**
 * 仅输出时间部分 HH:mm:ss（本地时区），用于日志时间、最近检查时间等紧凑场景。
 * @param {string|number|Date|null|undefined} value
 * @returns {string}
 */
export function formatTime(value) {
  if (!value) return '—'
  const date = value instanceof Date ? value : new Date(value)
  if (Number.isNaN(date.getTime())) return value
  const pad = (n) => String(n).padStart(2, '0')
  return `${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}`
}

/**
 * 解析连接串为结构化字段（键名大小写不敏感，未知键收进 extras）。
 * 非法/空输入返回默认结构；Pwd 明文只在内存中使用，展示前需 maskConnectionString。
 * @param {string} raw 形如 Server=...;Port=3306;Database=...;Uid=...;Pwd=...;
 * @returns {{server: string, port: number, database: string, uid: string, password: string, charset: string, extras: Object}}
 */
export function parseConnectionString(raw) {
  const result = {
    server: '',
    port: 3306,
    database: '',
    uid: '',
    password: '',
    charset: 'utf8mb4',
    extras: {}
  }
  if (!raw || typeof raw !== 'string') return result

  const segments = raw.split(';')
  for (const segment of segments) {
    if (!segment.trim()) continue
    const index = segment.indexOf('=')
    if (index === -1) continue
    const key = segment.slice(0, index).trim().toLowerCase()
    const value = segment.slice(index + 1).trim()
    switch (key) {
      case 'server':
      case 'host':
      case 'data source':
      case 'datasource':
        result.server = value
        break
      case 'port':
        result.port = Number(value) || 3306
        break
      case 'database':
      case 'initial catalog':
        result.database = value
        break
      case 'uid':
      case 'user':
      case 'user id':
      case 'username':
        result.uid = value
        break
      case 'pwd':
      case 'password':
        result.password = value
        break
      case 'charset':
      case 'character set':
        result.charset = value
        break
      default:
        result.extras[segment.slice(0, index).trim()] = value
    }
  }
  return result
}

/**
 * 由结构化字段拼回连接串（固定 Server/Port/Database/Uid/Pwd/CharSet 顺序，末尾补分号）。
 * 会保留明文密码，仅用于提交或输入回填；预览/复制必须先打星。
 * @param {object} conn parseConnectionString 的结构或等价对象
 * @returns {string}
 */
export function buildConnectionString(conn) {
  const parts = []
  if (conn.server) parts.push(`Server=${conn.server}`)
  if (conn.port) parts.push(`Port=${conn.port}`)
  if (conn.database) parts.push(`Database=${conn.database}`)
  if (conn.uid) parts.push(`Uid=${conn.uid}`)
  if (conn.password !== undefined && conn.password !== null) parts.push(`Pwd=${conn.password}`)
  if (conn.charset) parts.push(`CharSet=${conn.charset}`)
  for (const [key, value] of Object.entries(conn.extras || {})) {
    if (value !== undefined && value !== null && value !== '') parts.push(`${key}=${value}`)
  }
  return parts.join(';') + (parts.length ? ';' : '')
}

/**
 * 将 Pwd / Password 的值替换为 ******，用于连接串预览与只读展示，避免明文外泄。
 * 仅做展示脱敏，不改变真实连接串。
 * @param {string} raw
 * @returns {string}
 */
export function maskConnectionString(raw) {
  return String(raw || '').replace(/(Pwd|Password)\s*=\s*[^;]*/gi, (_, key) => `${key}=******`)
}

/**
 * 复制文本到剪贴板：优先 Clipboard API（需安全上下文），否则降级 textarea + execCommand。
 * @param {string} text
 * @returns {Promise<void>} 失败时 reject，调用方负责提示
 */
export function copyToClipboard(text) {
  if (navigator.clipboard && window.isSecureContext) {
    return navigator.clipboard.writeText(String(text))
  }
  const textarea = document.createElement('textarea')
  textarea.value = String(text)
  textarea.style.position = 'fixed'
  textarea.style.opacity = '0'
  document.body.appendChild(textarea)
  textarea.select()
  const ok = document.execCommand('copy')
  document.body.removeChild(textarea)
  return ok ? Promise.resolve() : Promise.reject(new Error('复制失败'))
}
