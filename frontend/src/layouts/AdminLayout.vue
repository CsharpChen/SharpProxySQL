<!--
  后台主布局：左侧可折叠菜单（由 router 中 meta.menu 的子路由派生）+ 顶栏（面包屑、项目切换器、
  主题切换、账号下拉）+ 当前项目停用提示条；业务页通过 <router-view> 渲染。
  切换项目时用含 projectId 的 key 强制重建页面，确保按新作用域重新取数。
-->
<template>
  <el-container class="admin-shell">
    <el-aside :width="collapsed ? '64px' : '232px'" class="sidebar">
      <div class="brand" @click="router.push(projectStore.hasProject ? '/dashboard' : '/projects')">
        <div class="brand-logo">
          <span>S</span>
          <i />
        </div>
        <div v-if="!collapsed" class="brand-text">
          <strong>SharpProxySQL</strong>
          <span>MySQL Proxy Console</span>
        </div>
      </div>

      <el-scrollbar class="menu-scroll">
        <el-menu
          :default-active="route.path"
          :collapse="collapsed"
          :collapse-transition="false"
          router
          class="side-menu"
        >
          <el-menu-item v-for="item in menuRoutes" :key="item.path" :index="`/${item.path}`">
            <el-icon><component :is="item.meta.icon" /></el-icon>
            <template #title>{{ item.meta.title }}</template>
          </el-menu-item>
        </el-menu>
      </el-scrollbar>

      <div v-if="!collapsed" class="sidebar-footer">
        <span class="pulse" />
        <div>
          <span class="footer-title">代理服务</span>
          <span class="footer-sub">:{{ proxyPort }} · v{{ version }}</span>
        </div>
      </div>
    </el-aside>

    <el-container class="content-shell">
      <el-header class="topbar">
        <el-button text class="collapse-btn" @click="toggleCollapse">
          <el-icon :size="18">
            <Expand v-if="collapsed" />
            <Fold v-else />
          </el-icon>
        </el-button>

        <el-breadcrumb separator="/" class="breadcrumb">
          <el-breadcrumb-item v-if="projectStore.currentProjectName" :to="{ path: '/dashboard' }">
            <span class="crumb-project">{{ projectStore.currentProjectName }}</span>
          </el-breadcrumb-item>
          <el-breadcrumb-item>{{ route.meta.title }}</el-breadcrumb-item>
        </el-breadcrumb>

        <div class="topbar-spacer" />

        <ProjectSwitcher />
        <el-tooltip :content="themeStore.current === 'dark' ? '切换亮色' : '切换暗色'" placement="bottom">
          <el-button text circle class="icon-btn" @click="themeStore.toggle()">
            <el-icon :size="18">
              <Sunny v-if="themeStore.current === 'dark'" />
              <Moon v-else />
            </el-icon>
          </el-button>
        </el-tooltip>

        <el-dropdown trigger="click" @command="handleCommand">
          <button class="user-chip" type="button">
            <el-avatar :size="28" class="user-avatar">{{ initial }}</el-avatar>
            <span class="user-name">{{ authStore.username || 'admin' }}</span>
            <el-icon class="user-arrow"><ArrowDown /></el-icon>
          </button>
          <template #dropdown>
            <el-dropdown-menu>
              <el-dropdown-item disabled>
                <span class="text-muted">当前账号：{{ authStore.username || 'admin' }}</span>
              </el-dropdown-item>
              <el-dropdown-item divided command="logout">
                <el-icon><SwitchButton /></el-icon>
                退出登录
              </el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
      </el-header>

      <el-main class="main-area">
        <el-alert
          v-if="projectStore.hasProject && !projectStore.enabled"
          type="warning"
          :closable="false"
          show-icon
          class="page-scope-alert"
          title="当前项目已停用"
          description="新连接将返回 ERROR 1049，可前往项目管理重新启用。现有业务页面仅展示历史数据。"
        >
          <template #default>
            <span>新连接将返回 ERROR 1049，可前往</span>
            <el-link type="primary" underline="never" @click="router.push('/projects')">项目管理</el-link>
            <span>重新启用。现有业务页面仅展示历史数据。</span>
          </template>
        </el-alert>

        <router-view :key="viewKey" />
      </el-main>
    </el-container>
  </el-container>
</template>

<script setup>
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  ArrowDown,
  Expand,
  Fold,
  Moon,
  Sunny,
  SwitchButton
} from '@element-plus/icons-vue'
import ProjectSwitcher from '@/components/ProjectSwitcher.vue'
import { getSettings } from '@/api/settings'
import { useAuthStore } from '@/stores/auth'
import { useProjectStore } from '@/stores/project'
import { useThemeStore } from '@/stores/theme'
import routerConfig from '@/router'

const route = useRoute()
const router = useRouter()
const authStore = useAuthStore()
const projectStore = useProjectStore()
const themeStore = useThemeStore()

// 侧栏折叠状态持久化在 sps_sidebar_collapsed，刷新后保持
const collapsed = ref(localStorage.getItem('sps_sidebar_collapsed') === '1')
// 底栏展示的代理端口/版本来自全局设置，读取失败时保留默认值
const proxyPort = ref(33060)
const version = ref('1.0.0')

// 菜单直接从路由表派生，避免路由与菜单两处维护（顺序即路由声明顺序）
const menuRoutes = routerConfig.options.routes
  .find((item) => item.path === '/')
  .children.filter((item) => item.meta?.menu)

const initial = computed(() => (authStore.username || 'A').slice(0, 1).toUpperCase())
// key 含 projectId：切换项目时卸载重建当前页，触发新项目作用域的数据加载
const viewKey = computed(() => `${route.path}-${projectStore.currentProjectId || 'none'}`)

// 折叠动画结束后通知 ECharts 等 resize 监听者重新布局
function toggleCollapse() {
  collapsed.value = !collapsed.value
  localStorage.setItem('sps_sidebar_collapsed', collapsed.value ? '1' : '0')
  window.setTimeout(() => window.dispatchEvent(new Event('resize')), 260)
}

// 后端删除项目后返回的业务错误文案含“不存在/已删除”，据此决定是否回退
function isProjectNotFound(error) {
  const message = error?.message || ''
  return message.includes('不存在') || message.includes('已删除')
}

// 进入需项目的页面时刷新详情：项目已删除则清空并回项目管理；停用只提示，不强制跳转
async function refreshProject() {
  if (!projectStore.hasProject || !route.meta.requiresProject) return
  try {
    await projectStore.refreshCurrent()
  } catch (error) {
    if (isProjectNotFound(error)) {
      projectStore.clear()
      ElMessage.warning('当前项目已不存在，请重新选择项目')
      router.replace('/projects')
    }
  }
}

// 退出登录需二次确认，确认后清 token 再整页跳登录
async function handleCommand(command) {
  if (command !== 'logout') return
  try {
    await ElMessageBox.confirm('确定退出登录吗？', '退出登录', {
      confirmButtonText: '退出',
      cancelButtonText: '取消',
      type: 'warning'
    })
  } catch {
    return
  }
  authStore.logout()
  router.replace('/login')
}

onMounted(async () => {
  // 全局设置失败不阻塞布局：拦截器已提示，沿用默认端口/版本
  getSettings()
    .then((data) => {
      if (data?.proxy) proxyPort.value = data.proxy.port ?? proxyPort.value
      if (data?.about?.version) version.value = data.about.version
    })
    .catch(() => {
      /* 拦截器已提示 */
    })
  // 先保证项目列表可用，供切换器与当前项目校验
  try {
    await projectStore.loadProjects()
  } catch {
    /* 拦截器已提示 */
  }
  refreshProject()
})

// 路由或当前项目变化都重新校验，兜住项目被删除/停用的场景
watch(
  () => [route.path, projectStore.currentProjectId],
  () => refreshProject()
)
</script>

<style scoped>
.admin-shell {
  height: 100vh;
  overflow: hidden;
}
.sidebar {
  display: flex;
  flex-direction: column;
  background: var(--app-sidebar-bg);
  border-right: 1px solid rgba(148, 163, 184, 0.08);
  transition: width 0.24s ease;
  overflow: hidden;
}
.brand {
  height: 64px;
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 0 16px;
  cursor: pointer;
  flex: none;
}
.brand-logo {
  width: 34px;
  height: 34px;
  border-radius: 9px;
  background: linear-gradient(135deg, #409eff, #337ecc);
  color: #fff;
  font-weight: 800;
  font-size: 18px;
  display: flex;
  align-items: center;
  justify-content: center;
  position: relative;
  flex: none;
  box-shadow: 0 4px 12px rgba(64, 158, 255, 0.35);
}
.brand-logo i {
  position: absolute;
  right: -2px;
  bottom: -2px;
  width: 10px;
  height: 10px;
  border-radius: 50%;
  background: #67c23a;
  border: 2px solid var(--app-sidebar-bg);
}
.brand-text {
  display: flex;
  flex-direction: column;
  line-height: 1.25;
  overflow: hidden;
  white-space: nowrap;
}
.brand-text strong {
  color: #fff;
  font-size: 14.5px;
  letter-spacing: 0.2px;
}
.brand-text span {
  color: #7f93ab;
  font-size: 10.5px;
  letter-spacing: 0.3px;
  text-transform: uppercase;
}
.menu-scroll {
  flex: 1;
  padding: 8px 10px;
}
.side-menu {
  border-right: none;
  background: transparent;
}
.side-menu :deep(.el-menu-item) {
  height: 42px;
  line-height: 42px;
  margin-bottom: 4px;
  border-radius: 8px;
  color: var(--app-sidebar-text);
  font-size: 13.5px;
}
.side-menu :deep(.el-menu-item:hover) {
  background: rgba(148, 163, 184, 0.1);
  color: #fff;
}
.side-menu :deep(.el-menu-item.is-active) {
  background: linear-gradient(90deg, rgba(64, 158, 255, 0.26), rgba(64, 158, 255, 0.08));
  color: #fff;
  font-weight: 600;
  box-shadow: inset 3px 0 0 #409eff;
}
.side-menu :deep(.el-menu-item .el-icon) {
  color: inherit;
}
.sidebar-footer {
  flex: none;
  margin: 0 12px 14px;
  padding: 10px 12px;
  border-radius: 9px;
  background: var(--app-sidebar-bg-soft);
  display: flex;
  align-items: center;
  gap: 9px;
}
.sidebar-footer .pulse {
  width: 8px;
  height: 8px;
  border-radius: 50%;
  background: #67c23a;
  box-shadow: 0 0 0 3px rgba(103, 194, 58, 0.18);
  flex: none;
}
.sidebar-footer div {
  display: flex;
  flex-direction: column;
  line-height: 1.35;
}
.footer-title {
  color: #cfe0f5;
  font-size: 12px;
}
.footer-sub {
  color: #7f93ab;
  font-size: 11px;
}
.content-shell {
  background: var(--app-bg);
  min-width: 0;
}
.topbar {
  height: 60px;
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 0 18px;
  background: var(--app-header-bg);
  backdrop-filter: blur(12px);
  border-bottom: 1px solid var(--app-border);
  z-index: 10;
}
.collapse-btn {
  color: var(--app-text-secondary);
}
.breadcrumb {
  margin-left: 4px;
  white-space: nowrap;
}
.crumb-project {
  font-weight: 600;
  color: var(--app-text);
}
.topbar-spacer {
  flex: 1;
}
.icon-btn {
  color: var(--app-text-secondary);
}
.user-chip {
  display: flex;
  align-items: center;
  gap: 7px;
  border: 1px solid var(--app-border);
  background: var(--app-panel);
  border-radius: 999px;
  padding: 4px 10px 4px 4px;
  cursor: pointer;
  margin-left: 4px;
  color: var(--app-text);
}
.user-chip:hover {
  border-color: var(--el-color-primary-light-5);
}
.user-avatar {
  background: linear-gradient(135deg, #409eff, #337ecc);
  color: #fff;
  font-size: 12px;
  font-weight: 600;
}
.user-name {
  font-size: 13px;
  max-width: 100px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.user-arrow {
  color: var(--app-text-secondary);
  font-size: 12px;
}
.main-area {
  padding: 0;
  overflow-y: auto;
}
@media (max-width: 900px) {
  .breadcrumb {
    display: none;
  }
  .main-area {
    padding: 0;
  }
}
</style>
