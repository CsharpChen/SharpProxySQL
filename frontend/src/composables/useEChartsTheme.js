import { computed, onBeforeUnmount, onMounted, watch } from 'vue'
import echarts from '@/utils/echarts'
import { useThemeStore } from '@/stores/theme'

/**
 * ECharts 主题联动：主题切换时优先 setOption 重绘，避免销毁重建。
 */
export function useEChartsTheme(chartEl) {
  const themeStore = useThemeStore()
  let chart = null
  let lastFactory = null

  const themeVars = computed(() => {
    const dark = themeStore.current === 'dark'
    return {
      dark,
      textColor: dark ? '#cbd5e1' : '#475569',
      mutedColor: dark ? '#7b8ca3' : '#94a3b8',
      splitColor: dark ? 'rgba(148, 163, 184, 0.16)' : 'rgba(148, 163, 184, 0.26)',
      tooltipBg: dark ? 'rgba(17, 27, 43, 0.96)' : 'rgba(255, 255, 255, 0.98)',
      tooltipBorder: dark ? '#2b3d57' : '#e5e9f2',
      tooltipText: dark ? '#e5edf7' : '#1f2d3d'
    }
  })

  function ensureChart() {
    if (!chart && chartEl.value) {
      chart = echarts.init(chartEl.value)
    }
    return chart
  }

  function render(factory) {
    if (factory) lastFactory = factory
    const instance = ensureChart()
    if (!instance || !lastFactory) return
    instance.setOption(lastFactory(themeVars.value), true)
  }

  function resize() {
    chart?.resize()
  }

  watch(
    () => themeStore.current,
    () => render()
  )

  onMounted(() => {
    window.addEventListener('resize', resize)
  })

  onBeforeUnmount(() => {
    window.removeEventListener('resize', resize)
    chart?.dispose()
    chart = null
  })

  return { render, resize, themeVars }
}
