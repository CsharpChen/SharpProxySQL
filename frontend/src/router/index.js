/**
 * 路由表与全局守卫。
 * meta 约定：title（菜单/标题）、icon（Element Plus 图标名）、menu（是否进左侧菜单）、
 * requiresProject（是否要求已选项目）、public（免登录）。
 * 默认导出 router，供 main.js 注册、AdminLayout 派生菜单；守卫负责登录校验与项目作用域兜底。
 */
import { createRouter, createWebHistory } from 'vue-router'
import { ElMessage } from 'element-plus'
import { useAuthStore } from '@/stores/auth'
import { useProjectStore } from '@/stores/project'

const routes = [
  {
    path: '/login',
    name: 'login',
    component: () => import('@/views/login/LoginView.vue'),
    // 登录页不套 AdminLayout，public 让守卫跳过 token 校验
    meta: { title: '登录', public: true }
  },
  {
    path: '/',
    // 受保护区域的父路由：AdminLayout + 业务子页
    component: () => import('@/layouts/AdminLayout.vue'),
    redirect: '/dashboard',
    children: [
      {
        path: 'dashboard',
        name: 'dashboard',
        component: () => import('@/views/dashboard/DashboardView.vue'),
        // requiresProject=true：业务页未选项目时由守卫统一跳 /projects
        meta: { title: '仪表盘', icon: 'Odometer', menu: true, requiresProject: true }
      },
      {
        path: 'projects',
        name: 'projects',
        component: () => import('@/views/project/ProjectListView.vue'),
        // 项目管理是选择项目的入口，自身不要求项目
        meta: { title: '项目管理', icon: 'FolderOpened', menu: true, requiresProject: false }
      },
      {
        path: 'connections',
        name: 'connections',
        component: () => import('@/views/connection/ConnectionListView.vue'),
        meta: { title: '数据库连接', icon: 'Connection', menu: true, requiresProject: true }
      },
      {
        path: 'replication-setup',
        name: 'replication-setup',
        component: () => import('@/views/replication/ReplicationSetupView.vue'),
        meta: { title: '复制引导向导', icon: 'MagicStick', menu: true, requiresProject: true }
      },
      {
        path: 'replication-accounts',
        name: 'replication-accounts',
        component: () => import('@/views/replication/ReplicationAccountView.vue'),
        // 独立一级菜单：已有账号接入 / 新建账号，统一维护项目复制凭据
        meta: { title: '复制账号', icon: 'Key', menu: true, requiresProject: true }
      },
      {
        path: 'replication',
        name: 'replication',
        component: () => import('@/views/replication/ReplicationMonitorView.vue'),
        meta: { title: '复制监控', icon: 'Monitor', menu: true, requiresProject: true }
      },
      {
        path: 'routing',
        name: 'routing',
        component: () => import('@/views/routing/RoutingRulesView.vue'),
        // 例外：未选项目也可进入，只读展示全局内置规则（设计 4.7）
        meta: { title: '读写分离规则', icon: 'Share', menu: true, requiresProject: false }
      },
      {
        path: 'users',
        name: 'users',
        component: () => import('@/views/user/UserListView.vue'),
        meta: { title: '用户管理', icon: 'User', menu: true, requiresProject: true }
      },
      {
        path: 'logs',
        name: 'logs',
        component: () => import('@/views/log/SqlLogView.vue'),
        meta: { title: 'SQL 审计', icon: 'Document', menu: true, requiresProject: true }
      },
      {
        path: 'settings',
        name: 'settings',
        component: () => import('@/views/settings/SettingsView.vue'),
        // 系统设置是全局配置，不随项目切换
        meta: { title: '系统设置', icon: 'Setting', menu: true, requiresProject: false }
      }
    ]
  },
  {
    path: '/:pathMatch(.*)*',
    // 未知路径回落仪表盘；未登录时仍会被守卫拦到 /login
    redirect: '/dashboard'
  }
]

const router = createRouter({
  // history 模式：部署时需把非 /api 路径回退到 index.html
  history: createWebHistory(),
  routes,
  scrollBehavior: () => ({ top: 0 })
})

// 全局前置守卫：登录态 → 首次拉取项目列表 → 项目作用域校验
router.beforeEach(async (to) => {
  const auth = useAuthStore()
  const project = useProjectStore()

  if (!to.meta.public && !auth.isAuthenticated) {
    // 记录来源路径，登录成功后可回跳
    return { path: '/login', query: { redirect: to.fullPath } }
  }

  if (to.path === '/login' && auth.isAuthenticated) {
    // 已登录访问登录页直接回仪表盘
    return { path: '/dashboard' }
  }

  if (!to.meta.public && auth.isAuthenticated && !project.loaded) {
    // 刷新后 store 为空，补拉一次列表；失败不阻塞导航（拦截器已提示）
    try {
      await project.loadProjects()
    } catch {
      /* 拦截器已提示 */
    }
  }

  if (to.meta.requiresProject && !project.currentProjectId) {
    // 未选项目：提示并回项目管理（/routing 等已通过 meta 豁免）
    ElMessage.warning('请先选择或创建项目')
    return { path: '/projects' }
  }

  return true
})

router.afterEach((to) => {
  // 标题统一加产品后缀，便于多标签页区分
  document.title = to.meta.title ? `${to.meta.title} · SharpProxySQL` : 'SharpProxySQL · 管理控制台'
})

export default router
