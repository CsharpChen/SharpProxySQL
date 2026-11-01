<!--
  顶栏项目切换器（全局作用域）：选中即写入 project store 并持久化；AdminLayout 的路由 key 含
  projectId，当前页会随之重建并按新作用域重新取数。无项目时提供“选择项目”入口。emits: change。
-->
<template>
  <div class="project-switcher">
    <el-select
      v-if="projects.length"
      v-model="selectedId"
      class="switcher-select"
      placeholder="选择项目"
      filterable
      :loading="projectStore.loadingProjects"
    >
      <template #prefix>
        <el-icon><FolderOpened /></el-icon>
      </template>
      <el-option
        v-for="item in projects"
        :key="item.id"
        :label="item.name"
        :value="item.id"
      >
        <div class="switcher-option">
          <span class="option-name mono">{{ item.name }}</span>
          <span class="option-display">{{ item.displayName || '未命名项目' }}</span>
          <el-tag v-if="!item.enabled" size="small" type="info" effect="plain">停用</el-tag>
        </div>
      </el-option>
    </el-select>
    <el-button v-else size="small" type="primary" plain @click="goProjects">
      <el-icon><Plus /></el-icon>
      选择项目
    </el-button>
  </div>
</template>

<script setup>
import { computed, onMounted } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { FolderOpened, Plus } from '@element-plus/icons-vue'
import { useProjectStore } from '@/stores/project'

const emit = defineEmits(['change'])
const projectStore = useProjectStore()
const router = useRouter()

const projects = computed(() => projectStore.projects)

// 选中值直接读写 store，保证切换器与各业务页看到同一个 currentProjectId
const selectedId = computed({
  get: () => projectStore.currentProjectId,
  set: (id) => {
    const target = projectStore.projects.find((item) => item.id === id)
    if (!target) return
    if (target.id === projectStore.currentProjectId) return
    projectStore.select(target)
    ElMessage.success(`已切换到项目 ${target.name}`)
    emit('change', target)
  }
})

function goProjects() {
  router.push('/projects')
}

// 兜底加载：单独使用本组件时项目列表可能尚未拉取（正常由 AdminLayout 加载）
onMounted(async () => {
  if (!projectStore.projects.length) {
    try {
      await projectStore.loadProjects()
    } catch {
      /* 拦截器已提示 */
    }
  }
})
</script>

<style scoped>
.project-switcher {
  display: flex;
  align-items: center;
}
.switcher-select {
  width: 210px;
}
.switcher-option {
  display: flex;
  align-items: center;
  gap: 8px;
}
.option-name {
  font-weight: 600;
  font-size: 13px;
}
.option-display {
  color: var(--app-text-secondary);
  font-size: 12px;
  flex: 1;
  overflow: hidden;
  text-overflow: ellipsis;
}
</style>
