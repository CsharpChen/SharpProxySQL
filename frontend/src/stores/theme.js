/**
 * 主题 store：切换 <html> 的 dark class（驱动 Element Plus 暗色 CSS 变量与自定义 --app-* 变量）。
 * 选择持久化在 sps_theme，默认亮色；由 main.js 启动时 apply、AdminLayout 顶栏与 useEChartsTheme 使用。
 */
import { defineStore } from 'pinia'

const THEME_KEY = 'sps_theme'

export const useThemeStore = defineStore('theme', {
  state: () => ({
    current: localStorage.getItem(THEME_KEY) || 'light'
  }),
  actions: {
    /** 按当前值切换 html.dark；只改 class，不写 localStorage */
    apply() {
      document.documentElement.classList.toggle('dark', this.current === 'dark')
    },
    /**
     * 设置主题并持久化，随后立即生效；ECharts 通过监听 current 重绘。
     * @param {'light'|'dark'} theme
     */
    set(theme) {
      this.current = theme
      localStorage.setItem(THEME_KEY, theme)
      this.apply()
    },
    /** 在亮/暗之间切换，供顶栏按钮使用 */
    toggle() {
      this.set(this.current === 'dark' ? 'light' : 'dark')
    }
  }
})
