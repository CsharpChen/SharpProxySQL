<!--
  读写分离规则（/routing）：每个项目一份全局策略 + 全局共享的内置规则（仅能按项目停用）+ 项目自定义规则 + 路由测试。
  数据来源：/api/projects/{projectId}/routing 下的 config、rules、test，及全局 /api/routing/builtin-rules（api/routing）。
  关键交互：未选项目时只读展示内置规则；内置规则不可编辑删除；是否自动故障转移不在此页，由故障转移配置的 Mode 决定。
-->
<template>
  <div class="page-container">
    <div class="page-header">
      <div>
        <h2 class="page-title">读写分离规则</h2>
        <p v-if="hasProject" class="page-desc">
          项目 <b class="project-ref">{{ projectStore.currentProjectName }}</b> 的全项目共享策略
          · 是否自动故障转移统一由「故障转移配置」的 Mode 决定
        </p>
        <p v-else class="page-desc">
          未选择项目 · 通用内置规则全局共享；选择项目后可配置策略、自定义规则与路由测试
        </p>
      </div>
      <div class="header-actions">
        <el-button :icon="Refresh" :loading="loading" @click="loadAll">刷新</el-button>
      </div>
    </div>

    <div v-if="!hasProject" class="hint-box">
      当前未选择项目：下方「通用内置规则」为只读展示；策略、自定义规则与路由测试需要先选择项目。
      <el-button link type="primary" @click="goProjects">前往项目管理</el-button>
    </div>

    <div v-if="hasProject && !config && !loading" class="hint-box">
      当前项目尚未配置读写分离策略，调整下方选项后点击「保存策略」即可创建。
    </div>

    <div class="panel strategy-panel">
      <div class="panel-head">
        <div>
          <div class="panel-title">全局策略</div>
          <div class="panel-sub">对本项目所有连接与客户端生效</div>
        </div>
        <el-button v-if="hasProject" type="primary" :loading="savingConfig" @click="saveConfig">保存策略</el-button>
      </div>
      <div v-loading="loading" class="panel-body">
        <el-form v-if="hasProject" label-width="210px" label-position="left" class="strategy-form">
          <el-form-item label="负载均衡策略">
            <el-radio-group v-model="form.strategy">
              <el-radio value="roundRobin">轮询</el-radio>
              <el-radio value="weighted">权重随机</el-radio>
            </el-radio-group>
          </el-form-item>

          <template v-if="form.strategy === 'weighted'">
            <el-form-item label="从库权重">
              <div v-if="!weights.length" class="form-hint">当前项目没有从库连接，暂无可分配权重。</div>
              <div v-else class="weight-list">
                <div v-for="item in weights" :key="item.connectionId" class="weight-row">
                  <span class="weight-name">{{ item.name }}</span>
                  <el-input-number v-model="item.weight" :min="1" :max="1000" size="small" controls-position="right" />
                </div>
              </div>
            </el-form-item>
          </template>

          <el-form-item label="从库故障自动剔除">
            <el-switch v-model="form.removeFailedSlave" />
            <span class="form-hint">不可用从库自动摘除，恢复后自动加回</span>
          </el-form-item>
          <el-form-item v-if="form.removeFailedSlave" label="故障探测间隔">
            <el-input-number v-model="form.probeIntervalSec" :min="1" :max="3600" controls-position="right" />
            <span class="form-unit">秒</span>
          </el-form-item>
          <el-form-item label="事务内全部走主库">
            <el-switch v-model="form.transactionForceMaster" />
          </el-form-item>
          <el-form-item label="SELECT ... FOR UPDATE 走主库">
            <el-switch v-model="form.forUpdateForceMaster" />
          </el-form-item>
        </el-form>
        <div v-else class="panel-empty">选择项目后可配置负载均衡策略、从库权重与故障剔除。</div>
      </div>
    </div>

    <div class="panel rules-panel">
      <div class="panel-head">
        <div>
          <div class="panel-title">SQL 路由规则</div>
          <div class="panel-sub">
            {{ hasProject
              ? '内置规则全局共享、只能停用；自定义规则仅对当前项目生效，且优先于内置规则'
              : '内置规则全局共享；选择项目后可停用或添加项目自定义规则' }}
          </div>
        </div>
        <el-button v-if="hasProject" type="primary" :icon="Plus" @click="openRuleDialog()">添加规则</el-button>
      </div>
      <div class="panel-body">
        <div class="rules-section-head">
          <span class="rules-section-title">通用内置规则</span>
          <span class="rules-section-hint">
            {{ hasProject
              ? '所有项目共用同一份定义，可按项目停用，不可编辑或删除'
              : '所有项目共用同一份定义，选择项目后可停用' }}
          </span>
        </div>
        <el-table v-loading="rulesLoading" :data="builtinRules" stripe>
          <el-table-column prop="name" label="规则名称" min-width="150">
            <template #default="{ row }">
              <span>{{ row.name }}</span>
              <el-tag size="small" effect="plain" class="builtin-tag">通用</el-tag>
            </template>
          </el-table-column>
          <el-table-column label="匹配方式" width="110">
            <template #default="{ row }">
              <el-tag size="small" :type="row.matchType === 'prefix' ? 'info' : 'warning'" effect="plain">
                {{ row.matchType === 'prefix' ? '前缀' : '正则' }}
              </el-tag>
            </template>
          </el-table-column>
          <el-table-column prop="pattern" label="匹配内容" min-width="220">
            <template #default="{ row }">
              <code class="pattern-code">{{ row.pattern }}</code>
            </template>
          </el-table-column>
          <el-table-column label="目标库" width="100">
            <template #default="{ row }">
              <StatusTag :status="row.target === 'master' ? 'master' : 'slave'" :dot="false" />
            </template>
          </el-table-column>
          <el-table-column label="SQL 类型" width="100">
            <template #default="{ row }">
              {{ row.sqlMode === 'read' ? '读' : '写' }}
            </template>
          </el-table-column>
          <el-table-column prop="description" label="说明" min-width="180" show-overflow-tooltip />
          <el-table-column v-if="hasProject" label="当前项目启用" width="120">
            <template #default="{ row }">
              <el-switch
                :model-value="row.enabled"
                :loading="togglingKey === row.key"
                @change="(value) => toggleRule(row, value)"
              />
            </template>
          </el-table-column>
          <el-table-column v-if="hasProject" label="操作" width="90" fixed="right">
            <template #default>
              <span class="builtin-hint">仅可停用</span>
            </template>
          </el-table-column>
        </el-table>

        <div class="rules-section-head custom-head">
          <span class="rules-section-title">项目自定义规则</span>
          <span class="rules-section-hint">仅对当前项目生效，后添加的规则优先匹配</span>
        </div>
        <el-table
          v-if="hasProject"
          v-loading="rulesLoading"
          :data="customRules"
          stripe
          empty-text="当前项目还没有自定义规则"
        >
          <el-table-column prop="name" label="规则名称" min-width="150" />
          <el-table-column label="匹配方式" width="110">
            <template #default="{ row }">
              <el-tag size="small" :type="row.matchType === 'prefix' ? 'info' : 'warning'" effect="plain">
                {{ row.matchType === 'prefix' ? '前缀' : '正则' }}
              </el-tag>
            </template>
          </el-table-column>
          <el-table-column prop="pattern" label="匹配内容" min-width="220">
            <template #default="{ row }">
              <code class="pattern-code">{{ row.pattern }}</code>
            </template>
          </el-table-column>
          <el-table-column label="目标库" width="100">
            <template #default="{ row }">
              <StatusTag :status="row.target === 'master' ? 'master' : 'slave'" :dot="false" />
            </template>
          </el-table-column>
          <el-table-column label="SQL 类型" width="100">
            <template #default="{ row }">
              {{ row.sqlMode === 'read' ? '读' : '写' }}
            </template>
          </el-table-column>
          <el-table-column prop="description" label="说明" min-width="180" show-overflow-tooltip />
          <el-table-column label="启用" width="80">
            <template #default="{ row }">
              <el-switch
                :model-value="row.enabled"
                :loading="togglingKey === row.id"
                @change="(value) => toggleRule(row, value)"
              />
            </template>
          </el-table-column>
          <el-table-column label="操作" width="130" fixed="right">
            <template #default="{ row }">
              <el-button text type="primary" size="small" @click="openRuleDialog(row)">编辑</el-button>
              <ConfirmButton
                title="确定删除该规则？"
                confirm-button-text="删除"
                type="danger"
                button-type="danger"
                link
                size="small"
                @confirm="removeRule(row)"
              >
                删除
              </ConfirmButton>
            </template>
          </el-table-column>
        </el-table>
        <div v-else class="panel-empty">选择项目后可查看、添加项目自定义规则。</div>
      </div>
    </div>

    <div class="panel test-panel">
      <div class="panel-head">
        <div>
          <div class="panel-title">路由测试</div>
          <div class="panel-sub">输入 SQL 查看将路由到哪个节点、命中哪条规则</div>
        </div>
        <el-button
          v-if="hasProject"
          type="primary"
          :loading="testing"
          :disabled="!testSql.trim()"
          @click="runTest"
        >
          测试路由
        </el-button>
      </div>
      <div class="panel-body">
        <template v-if="hasProject">
          <el-input
            v-model="testSql"
            type="textarea"
            :rows="4"
            placeholder="例如：SELECT * FROM orders WHERE id = 1"
            class="test-input"
          />
          <!-- 结果由后端实际规则匹配得出，含目标节点与命中的规则名 -->
          <div v-if="testResult" class="test-result">
            <MetricCard label="路由目标" :value="testResult.target === 'master' ? '主库' : '从库'" :tone="testResult.target === 'master' ? 'warning' : 'success'" small />
            <MetricCard label="目标节点" :value="testResult.node" tone="primary" small />
            <MetricCard label="命中规则" :value="testResult.rule" small />
            <MetricCard label="SQL 类型" :value="testResult.sqlType === 'read' ? '读请求' : '写请求'" small />
          </div>
        </template>
        <div v-else class="panel-empty">选择项目后可输入 SQL 进行路由测试。</div>
      </div>
    </div>

    <el-dialog v-model="ruleDialogVisible" :title="ruleForm.id ? '编辑规则' : '添加规则'" width="560px" destroy-on-close>
      <el-form ref="ruleFormRef" :model="ruleForm" :rules="ruleRules" label-width="100px">
        <el-form-item label="规则名称" prop="name">
          <el-input v-model="ruleForm.name" placeholder="例如：审计表强制主库" />
        </el-form-item>
        <el-form-item label="匹配方式" prop="matchType">
          <el-radio-group v-model="ruleForm.matchType">
            <el-radio value="prefix">前缀</el-radio>
            <el-radio value="regex">正则</el-radio>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="匹配内容" prop="pattern">
          <el-input
            v-model="ruleForm.pattern"
            :placeholder="ruleForm.matchType === 'prefix' ? '例如：SELECT' : '例如：^SELECT\\s+.*\\s+FROM\\s+audit_log'"
            class="mono-input"
          />
        </el-form-item>
        <el-form-item label="目标库" prop="target">
          <el-radio-group v-model="ruleForm.target">
            <el-radio value="master">主库</el-radio>
            <el-radio value="slave">从库</el-radio>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="SQL 类型">
          <el-radio-group v-model="ruleForm.sqlMode">
            <el-radio value="read">读</el-radio>
            <el-radio value="write">写</el-radio>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="说明">
          <el-input v-model="ruleForm.description" type="textarea" :rows="2" placeholder="可选" />
        </el-form-item>
        <el-form-item label="启用">
          <el-switch v-model="ruleForm.enabled" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="ruleDialogVisible = false">取消</el-button>
        <el-button type="primary" :loading="ruleSaving" @click="submitRule">保存</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { computed, onMounted, reactive, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { Plus, Refresh } from '@element-plus/icons-vue'
import StatusTag from '@/components/StatusTag.vue'
import MetricCard from '@/components/MetricCard.vue'
import ConfirmButton from '@/components/ConfirmButton.vue'
import { useProjectStore } from '@/stores/project'
import {
  getRoutingConfig,
  saveRoutingConfig,
  listRoutingRules,
  listBuiltinRoutingRules,
  createRoutingRule,
  updateRoutingRule,
  updateBuiltinRoutingRule,
  deleteRoutingRule,
  testRouting
} from '@/api/routing'

const projectStore = useProjectStore()
const router = useRouter()

// 未选项目时隐藏所有写操作，只保留全局内置规则的只读表格
const hasProject = computed(() => Boolean(projectStore.currentProjectId))

const loading = ref(false)
const savingConfig = ref(false)
const rulesLoading = ref(false)
const config = ref(null)
const rules = ref([])
const builtinRules = computed(() => rules.value.filter((rule) => rule.builtin))
const customRules = computed(() => rules.value.filter((rule) => !rule.builtin))
const weights = ref([])

const form = reactive({
  strategy: 'roundRobin',
  removeFailedSlave: true,
  probeIntervalSec: 10,
  transactionForceMaster: true,
  forUpdateForceMaster: true
})

// 项目尚未配置策略时接口会报错：置 null 触发「尚未配置」提示，表单保留默认值供直接创建
async function loadConfig() {
  loading.value = true
  try {
    const data = await getRoutingConfig(projectStore.currentProjectId)
    config.value = data
    form.strategy = data.strategy || 'roundRobin'
    form.removeFailedSlave = Boolean(data.removeFailedSlave)
    form.probeIntervalSec = data.probeIntervalSec ?? 10
    form.transactionForceMaster = Boolean(data.transactionForceMaster)
    form.forUpdateForceMaster = Boolean(data.forUpdateForceMaster)
    // 拷贝一份权重，避免直接修改接口返回的对象
    weights.value = (data.weights || []).map((item) => ({ ...item }))
  } catch {
    config.value = null
  } finally {
    loading.value = false
  }
}

async function loadRules() {
  rulesLoading.value = true
  try {
    rules.value = await listRoutingRules(projectStore.currentProjectId)
  } catch {
    rules.value = []
  } finally {
    rulesLoading.value = false
  }
}

async function loadBuiltinRules() {
  rulesLoading.value = true
  try {
    rules.value = await listBuiltinRoutingRules()
  } catch {
    rules.value = []
  } finally {
    rulesLoading.value = false
  }
}

// 未选项目时不调用项目级接口（无 projectId），只拉全局内置规则；已选项目则配置与规则并行加载
async function loadAll() {
  if (!hasProject.value) {
    config.value = null
    weights.value = []
    testResult.value = null
    await loadBuiltinRules()
    return
  }
  await Promise.all([loadConfig(), loadRules()])
}

function goProjects() {
  router.push('/projects')
}

// 仅权重随机策略才提交 weights，避免切回轮询后残留旧权重参与计算
async function saveConfig() {
  savingConfig.value = true
  try {
    const data = await saveRoutingConfig(projectStore.currentProjectId, {
      strategy: form.strategy,
      removeFailedSlave: form.removeFailedSlave,
      probeIntervalSec: form.probeIntervalSec,
      transactionForceMaster: form.transactionForceMaster,
      forUpdateForceMaster: form.forUpdateForceMaster,
      weights: form.strategy === 'weighted' ? weights.value : undefined
    })
    config.value = data
    if (data?.weights) weights.value = data.weights.map((item) => ({ ...item }))
    ElMessage.success('读写分离策略已保存')
  } catch {
    /* 拦截器已提示 */
  } finally {
    savingConfig.value = false
  }
}

const togglingKey = ref(null)
// 内置规则无 id 且只能停用，走按 key 的专用接口；loading 只锁当前行
async function toggleRule(rule, enabled) {
  togglingKey.value = rule.builtin ? rule.key : rule.id
  try {
    if (rule.builtin) {
      await updateBuiltinRoutingRule(projectStore.currentProjectId, rule.key, { enabled })
    } else {
      await updateRoutingRule(projectStore.currentProjectId, rule.id, { enabled })
    }
    rule.enabled = enabled
    ElMessage.success(enabled ? '规则已启用' : '规则已停用')
  } catch {
    /* 拦截器已提示 */
  } finally {
    togglingKey.value = null
  }
}

async function removeRule(rule) {
  try {
    await deleteRoutingRule(projectStore.currentProjectId, rule.id)
    ElMessage.success('规则已删除')
    await loadRules()
  } catch {
    /* 拦截器已提示 */
  }
}

/* ------------------------------ 规则弹窗 ------------------------------ */

const ruleDialogVisible = ref(false)
const ruleFormRef = ref(null)
const ruleSaving = ref(false)
const ruleForm = reactive({
  id: null,
  name: '',
  matchType: 'prefix',
  pattern: '',
  target: 'master',
  sqlMode: 'read',
  description: '',
  enabled: true
})

const ruleRules = {
  name: [{ required: true, message: '请填写规则名称', trigger: 'blur' }],
  matchType: [{ required: true, message: '请选择匹配方式', trigger: 'change' }],
  pattern: [{ required: true, message: '请填写匹配内容', trigger: 'blur' }],
  target: [{ required: true, message: '请选择目标库', trigger: 'change' }]
}

function openRuleDialog(row) {
  ruleForm.id = row?.id || null
  ruleForm.name = row?.name || ''
  ruleForm.matchType = row?.matchType || 'prefix'
  ruleForm.pattern = row?.pattern || ''
  ruleForm.target = row?.target || 'master'
  ruleForm.sqlMode = row?.sqlMode || 'read'
  ruleForm.description = row?.description || ''
  ruleForm.enabled = row ? Boolean(row.enabled) : true
  ruleDialogVisible.value = true
}

// 校验通过后按 id 区分新增/编辑；保存后重拉规则，保持内置与自定义规则合并视图一致
async function submitRule() {
  if (!ruleFormRef.value) return
  try {
    await ruleFormRef.value.validate()
  } catch {
    return
  }
  ruleSaving.value = true
  const payload = {
    name: ruleForm.name,
    matchType: ruleForm.matchType,
    pattern: ruleForm.pattern,
    target: ruleForm.target,
    sqlMode: ruleForm.sqlMode,
    description: ruleForm.description,
    enabled: ruleForm.enabled
  }
  try {
    if (ruleForm.id) {
      await updateRoutingRule(projectStore.currentProjectId, ruleForm.id, payload)
      ElMessage.success('规则已更新')
    } else {
      await createRoutingRule(projectStore.currentProjectId, payload)
      ElMessage.success('规则已添加')
    }
    ruleDialogVisible.value = false
    await loadRules()
  } catch {
    /* 拦截器已提示 */
  } finally {
    ruleSaving.value = false
  }
}

/* ------------------------------ 路由测试 ------------------------------ */

const testSql = ref('SELECT * FROM orders WHERE id = 1')
const testing = ref(false)
const testResult = ref(null)

// 由后端按真实规则链计算路由；失败时清空结果，避免继续展示上一次的结论
async function runTest() {
  testing.value = true
  try {
    testResult.value = await testRouting(projectStore.currentProjectId, testSql.value)
  } catch {
    testResult.value = null
  } finally {
    testing.value = false
  }
}

onMounted(loadAll)
</script>

<style scoped>
.strategy-panel,
.rules-panel,
.test-panel {
  margin-bottom: 16px;
}
.strategy-form {
  max-width: 720px;
}
.form-hint {
  font-size: 12px;
  color: var(--app-text-secondary);
}
.panel-empty {
  padding: 24px 4px;
  font-size: 13px;
  color: var(--app-text-secondary);
}
.form-unit {
  margin-left: 8px;
  color: var(--app-text-secondary);
  font-size: 13px;
}
.weight-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.weight-row {
  display: flex;
  align-items: center;
  gap: 12px;
}
.weight-name {
  min-width: 160px;
  font-weight: 500;
}
.builtin-tag {
  margin-left: 8px;
}
.rules-section-head {
  display: flex;
  align-items: baseline;
  gap: 12px;
  margin: 4px 0 10px;
}
.custom-head {
  margin-top: 20px;
}
.rules-section-title {
  font-weight: 600;
}
.rules-section-hint {
  font-size: 12px;
  color: var(--app-text-secondary);
}
.pattern-code {
  font-family: 'JetBrains Mono', Consolas, monospace;
  font-size: 12px;
  padding: 2px 6px;
  border-radius: 4px;
  background: var(--app-bg-soft, rgba(128, 128, 128, 0.1));
  word-break: break-all;
}
.builtin-hint {
  font-size: 12px;
  color: var(--app-text-secondary);
}
.test-input {
  max-width: 900px;
}
.mono-input :deep(input) {
  font-family: 'JetBrains Mono', Consolas, monospace;
}
.test-result {
  display: grid;
  grid-template-columns: repeat(4, minmax(140px, 1fr));
  gap: 12px;
  margin-top: 16px;
}
</style>
