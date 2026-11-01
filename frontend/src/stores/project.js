/**
 * 当前项目 store：维护 currentProjectId / currentProjectName 与项目列表，是所有业务页 projectId 的唯一来源。
 * localStorage 键 currentProjectId / currentProjectName 与设计文档一致，业务页与守卫据此还原项目作用域。
 * 由路由守卫、AdminLayout、ProjectSwitcher 及各业务页使用。
 */
import { defineStore } from 'pinia'
import { getProject, listProjects } from '@/api/project'

const PROJECT_ID_KEY = 'currentProjectId'
const PROJECT_NAME_KEY = 'currentProjectName'

export const useProjectStore = defineStore('project', {
  // state：当前项目持久化；detail/列表/加载标记属于内存态，不落盘
  state: () => ({
    currentProjectId: Number(localStorage.getItem(PROJECT_ID_KEY)) || null,
    currentProjectName: localStorage.getItem(PROJECT_NAME_KEY) || '',
    // 停用只提示，不强制跳转（设计 6 节）
    enabled: true,
    detail: null,
    projects: [],
    loadingProjects: false,
    // 是否已拉取过列表：守卫据此避免每次导航重复请求
    loaded: false
  }),
  getters: {
    hasProject: (state) => Boolean(state.currentProjectId)
  },
  actions: {
    /**
     * 拉取项目列表并校准当前项目；当前项目已被删除时自动 clear()，
     * 避免残留 projectId 让业务页持续 404。失败原样抛出，由调用方/拦截器提示。
     * @returns {Promise<Array>} 项目列表
     */
    async loadProjects() {
      this.loadingProjects = true
      try {
        const list = await listProjects()
        this.projects = Array.isArray(list) ? list : []
        if (this.currentProjectId) {
          const current = this.projects.find((item) => item.id === this.currentProjectId)
          if (current) {
            this.currentProjectName = current.name
            this.enabled = current.enabled
          } else {
            this.clear()
          }
        }
        this.loaded = true
        return this.projects
      } finally {
        this.loadingProjects = false
      }
    },
    /**
     * 切换当前项目：写入内存并持久化 id/名称，detail 置空等待下次刷新。
     * 传空值等同于取消选择（clear）。
     * @param {{ id: number, name: string, enabled?: boolean }|null} project
     */
    select(project) {
      if (!project) {
        this.clear()
        return
      }
      this.currentProjectId = project.id
      this.currentProjectName = project.name
      this.enabled = project.enabled !== false
      this.detail = null
      localStorage.setItem(PROJECT_ID_KEY, String(project.id))
      localStorage.setItem(PROJECT_NAME_KEY, project.name)
    },
    /**
     * 刷新当前项目详情，同步名称与启用状态；未选项目时返回 null。
     * @returns {Promise<object|null>} 项目详情
     */
    async refreshCurrent() {
      if (!this.currentProjectId) return null
      const data = await getProject(this.currentProjectId)
      this.detail = data
      this.currentProjectName = data.name
      this.enabled = data.enabled !== false
      localStorage.setItem(PROJECT_NAME_KEY, data.name)
      return data
    },
    /** 清空当前项目及本地持久化，用于项目删除或用户取消选择 */
    clear() {
      this.currentProjectId = null
      this.currentProjectName = ''
      this.enabled = true
      this.detail = null
      localStorage.removeItem(PROJECT_ID_KEY)
      localStorage.removeItem(PROJECT_NAME_KEY)
    }
  }
})
