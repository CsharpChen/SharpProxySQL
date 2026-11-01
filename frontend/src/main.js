/**
 * 应用入口：创建 Vue 实例并装配 Pinia、Vue Router、Element Plus（中文语言包 + 全量图标）与全局样式。
 * 无对外导出；由 index.html 加载执行，也是挂载前初始化主题的唯一位置。
 */
import { createApp } from 'vue'
import { createPinia } from 'pinia'
import ElementPlus from 'element-plus'
import zhCn from 'element-plus/es/locale/lang/zh-cn'
import * as ElementPlusIconsVue from '@element-plus/icons-vue'
import 'element-plus/dist/index.css'
import 'element-plus/theme-chalk/dark/css-vars.css'
import '@/styles/index.scss'

import App from './App.vue'
import router from './router'
import { useThemeStore } from '@/stores/theme'

const app = createApp(App)
const pinia = createPinia()

app.use(pinia)
// 全量注册图标，模板可直接用 <Odometer /> 等名称，省去逐页 import
for (const [key, component] of Object.entries(ElementPlusIconsVue)) {
  app.component(key, component)
}
app.use(ElementPlus, { locale: zhCn, size: 'default' })

// 挂载前先套用暗色 class，避免刷新时先亮后暗闪烁（主题值来自 localStorage）
useThemeStore().apply()

app.use(router)
app.mount('#app')
