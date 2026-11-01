<!--
  ReplicationSetupView · 主从复制引导向导（/replication-setup，按当前项目）
  职责：5 步完成「主库体检 → 修复配置与建复制账号 → 取主库坐标 → 配置从库 → 验证追平」。
  数据来源：
    GET  /projects/{id}/connections                      主库与从库下拉
    POST /projects/{id}/replication/check                Step 1 体检（SHOW VARIABLES）
    GET  /projects/{id}/replication/ini-snippet          Step 2 my.ini 片段（按 GTID/FILE 生成）
    GET  /projects/{id}/replication/account              Step 2 读取项目统一复制账号（不含密码）
    POST /projects/{id}/replication/account              Step 2 建号 / 补授权 / 重置密码（幂等 + 加密落库）
    POST /projects/{id}/replication/account/test         Step 2 实际登录验证密码与命中 Host
    GET  /projects/{id}/replication/master-status        Step 3 FILE 或 GTID 坐标
    POST /projects/{id}/replication/configure-slave       Step 4 STOP/CHANGE/START
    GET  /projects/{id}/replication/wizard/slave-status  Step 5 验证（轮询）
    POST /projects/{id}/replication/complete             写 Status=ok
    GET  /projects/{id}/replication/status               已有关系、延迟阈值
  状态机：wizard.step 1..5 叠加 gtidMode(GTID|FILE) 与 branch(empty|existing)；
          模式由 Step 1 体检结果决定，换主库或重查导致模式变化时会清空坐标与已配置标记。
  会话恢复：store 把 step/选择/坐标/幂等标记写入 localStorage，密码显式排除；
          completed=true 的会话不再恢复，按「新增或重配从库」从 Step 1 重开。
  轮询：Step 5 每 3 秒查一次、最多 10 次，追平或到上限即停。
  危险操作二次确认：建号（含 ALTER USER 重置密码）、执行 CHANGE MASTER、重置向导。
-->
<template>
  <div class="page-container wizard-page">
    <div class="page-header">
      <div>
        <h2 class="page-title">主从复制引导向导</h2>
        <p class="page-desc">
          当前项目：<b class="project-ref">{{ projectStore.currentProjectName }}</b>
          <el-tag
            v-if="wizard.gtidMode"
            size="small"
            effect="plain"
            :type="wizard.gtidMode === 'GTID' ? 'success' : 'info'"
            class="mode-tag"
          >
            {{ wizard.gtidMode === 'GTID' ? 'GTID 模式' : 'FILE / POSITION 模式' }}
          </el-tag>
          · 分步完成体检、建账号、取坐标、配从库、验证追平
        </p>
      </div>
      <div class="header-actions">
        <el-button :icon="Monitor" @click="router.push('/replication')">复制监控</el-button>
        <el-button :icon="RefreshLeft" @click="resetWizard">重置向导</el-button>
      </div>
    </div>

    <el-alert
      v-if="showRestored"
      type="info"
      show-icon
      class="page-scope-alert"
      title="已从本地恢复向导进度"
      @close="showRestored = false"
    >
      <template #default>
        为安全起见，复制账号密码不写入 localStorage。若已刷新页面，Step 4 需重新输入一次密码；
        若会话未丢失，将自动复用 Step 2 的密码。
      </template>
    </el-alert>

    <el-alert
      v-if="relationStatus"
      type="info"
      show-icon
      :closable="false"
      class="page-scope-alert existing-relation-alert"
      title="当前项目已存在复制关系：本向导用于新增从库或重配从库"
    >
      <template #default>
        主库 <b class="mono">{{ relationStatus.master?.name }}</b>
        （<span class="mono">{{ relationStatus.master?.address }}</span>）· 已有
        <b>{{ relationStatus.slaves?.length || 0 }}</b> 个从库 ·
        {{ relationStatus.mode === 'ON' ? 'GTID 模式' : 'FILE / POSITION 模式' }}。
        向导只会修改 Step 1 选定、Step 4 确认的从库，不会影响已配置的从库。
      </template>
    </el-alert>

    <div class="panel wizard-shell">
      <div class="wizard-steps">
        <el-steps :active="wizard.step - 1" align-center finish-status="success">
          <el-step title="选择主从并体检" />
          <el-step title="修复配置与账号" />
          <el-step title="获取主库坐标" />
          <el-step title="配置从库" />
          <el-step title="验证追平" />
        </el-steps>
      </div>

      <div class="wizard-body">
        <!-- ================= Step 1 ================= -->
        <section v-if="wizard.step === 1" class="step-section">
          <div class="step-heading">
            <h3>Step 1 · 选择主从并体检</h3>
            <p>
              先选定本次要配置的主库与目标从库，再检查主库的 binlog、server_id、binlog_format 与 GTID 状态，
              决定后续走 GTID 还是 FILE 分支。主从配对在这一步确定，后续步骤只针对所选从库。
            </p>
          </div>

          <div v-if="!masters.length" class="empty-block compact">
            <el-icon :size="40" class="empty-icon"><Connection /></el-icon>
            <div class="empty-title">当前项目还没有主库连接</div>
            <div class="empty-desc">请先在数据库连接中添加主库，再回到本向导。</div>
            <el-button type="primary" @click="router.push('/connections')">去添加主库</el-button>
          </div>

          <template v-else>
            <div class="step-toolbar">
              <el-select
                v-model="wizard.masterConnectionId"
                placeholder="选择当前项目的主库连接"
                class="master-select"
                @change="handleMasterChange"
              >
                <el-option
                  v-for="item in masters"
                  :key="item.id"
                  :label="`${item.name} · ${item.server}:${item.port}`"
                  :value="item.id"
                />
              </el-select>
              <!-- 目标从库在 Step 1 就确定：避免一路走到 Step 4 才发现选错或选了被接管的原主库 -->
              <el-select
                v-model="wizard.slaveConnectionId"
                placeholder="选择目标从库连接"
                class="master-select"
                @change="handleSlaveChange"
              >
                <el-option
                  v-for="item in slaves"
                  :key="item.id"
                  :label="`${item.name} · ${item.server}:${item.port}${slaveStateSuffix(item)}`"
                  :value="item.id"
                  :disabled="isSlaveBlocked(item)"
                />
              </el-select>
              <el-button
                type="primary"
                :loading="checking"
                :disabled="!wizard.masterConnectionId"
                @click="runCheck"
              >
                {{ wizard.checkResult ? '重新检查' : '开始检查' }}
              </el-button>
            </div>

            <div v-if="masterConn" class="conn-summary">
              <el-icon><Connection /></el-icon>
              <span class="mono">{{ masterConn.server }}:{{ masterConn.port }}</span>
              <span class="text-muted">· Database</span>
              <span class="mono">{{ masterConn.database }}</span>
              <span class="text-muted">· MySQL {{ masterConn.serverVersion || '未知' }}</span>
            </div>

            <div v-if="masterConn && slaveConn" class="conn-summary">
              <el-icon><Connection /></el-icon>
              <span>本次配对：<b>{{ masterConn.name }}</b> → <b>{{ slaveConn.name }}</b></span>
              <span class="text-muted">
                · server_id {{ masterConn.serverId ?? '未知' }} → {{ slaveConn.serverId ?? '未知' }}
              </span>
            </div>

            <el-alert
              v-if="blockedSlaves.length"
              type="warning"
              show-icon
              :closable="false"
              class="issue-alert"
              title="原主库不能作为从库目标"
            >
              <template #default>
                <b>{{ blockedSlaves.map((item) => item.name).join('、') }}</b>
                是故障转移 / 切回降级的原主库，由后台自动回归与自动切回接管，因此不可选。
                请等待后台自动完成后，再为它之外的从库建立复制。
              </template>
            </el-alert>

            <el-alert
              v-if="!selectableSlaves.length"
              type="warning"
              show-icon
              :closable="false"
              class="issue-alert"
              :title="slaves.length ? '当前没有可用的从库连接' : '当前项目还没有从库连接'"
            >
              <template #default>
                {{
                  slaves.length
                    ? '现有从库都是待回归 / 待切回的原主库，暂时不能作为配置目标；请先在数据库连接中添加新的从库。'
                    : '向导后续步骤需要明确的目标从库，请先在数据库连接中添加。'
                }}
                <el-button link type="primary" @click="router.push('/connections')">去添加从库</el-button>
              </template>
            </el-alert>

            <el-alert
              v-if="serverIdConflict"
              type="error"
              show-icon
              :closable="false"
              class="issue-alert"
              title="主从 server_id 冲突，已阻止继续"
            >
              <template #default>
                主库 server_id = <b>{{ masterConn?.serverId }}</b>，从库
                <b>{{ slaveConn?.name }}</b> 的 server_id 也为 <b>{{ slaveConn?.serverId }}</b>。
                请修改从库 {{ slaveIniFile }} 的 <code>server_id</code>（建议从 2 递增，且与其他从库不同）后重启，
                再重新选择。
              </template>
            </el-alert>

            <div v-if="checking && !wizard.checkResult" class="checking-hint">
              <el-icon class="is-loading"><Loading /></el-icon>
              正在读取 SHOW VARIABLES ...
            </div>

            <div v-if="wizard.checkResult" class="check-grid">
              <MetricCard
                label="log_bin"
                :value="wizard.checkResult.logBin"
                :tone="wizard.checkResult.logBin === 'ON' ? 'success' : 'danger'"
                hint="强校验：必须开启"
              />
              <MetricCard
                label="server_id"
                :value="String(wizard.checkResult.serverId)"
                :tone="Number(wizard.checkResult.serverId) > 0 ? 'success' : 'danger'"
                hint="已设置且非 0（单机检查无法判断全局唯一）"
              />
              <MetricCard
                label="binlog_format"
                :value="wizard.checkResult.binlogFormat"
                :tone="wizard.checkResult.binlogFormat === 'ROW' ? 'success' : 'danger'"
                hint="强校验：必须为 ROW"
              />
              <MetricCard
                label="gtid_mode"
                :value="wizard.checkResult.gtidMode"
                tone="primary"
                :hint="wizard.checkResult.gtidMode === 'ON' ? '使用 GTID 自动定位' : '使用 FILE / POSITION'"
              />
              <MetricCard
                label="MySQL 版本"
                :value="wizard.checkResult.version"
                :tone="versionOk ? 'success' : 'danger'"
                hint="要求 ≥ 5.7"
              />
              <MetricCard
                label="平台"
                :value="wizard.checkResult.platform || '未知'"
                tone="primary"
                :hint="wizard.checkResult.platform === 'Windows' ? '配置片段使用 my.ini' : '配置片段使用 my.cnf'"
              />
              <MetricCard
                label="lower_case_table_names"
                :value="wizard.checkResult.lowerCaseTableNames ?? '—'"
                tone="primary"
                hint="所有节点必须一致"
              />
              <MetricCard label="连接可用" value="Yes" tone="success" hint="主库连接测试通过" />
            </div>

            <div v-if="wizard.checkResult" class="branch-hint">
              <el-icon>
                <InfoFilled />
              </el-icon>
              <span v-if="wizard.gtidMode === 'GTID'">
                检测到 <b>gtid_mode = ON</b>：向导将走 GTID 分支，Step 3 展示
                <code>@@GLOBAL.gtid_executed</code> 起点，Step 4 使用
                <code>MASTER_AUTO_POSITION=1</code>。
              </span>
              <span v-else>
                检测到 <b>gtid_mode = OFF</b>：向导将走 FILE 分支，使用
                <code>SHOW MASTER STATUS</code> 的 File / Position 定位。
              </span>
            </div>

            <el-alert
              v-if="wizard.checkResult?.issues?.length"
              type="warning"
              show-icon
              :closable="false"
              class="issue-alert"
              :title="`发现 ${wizard.checkResult.issues.length} 项需要处理，请进入 Step 2 修复`"
            >
              <ul class="issue-list">
                <li v-for="issue in wizard.checkResult.issues" :key="issue">{{ issue }}</li>
              </ul>
            </el-alert>
          </template>
        </section>

        <!-- ================= Step 2 ================= -->
        <section v-else-if="wizard.step === 2" class="step-section">
          <div class="step-heading">
            <h3>Step 2 · 修复主库配置 + 创建复制账号</h3>
            <p>按需追加 my.ini 配置并重启 MySQL；随后在主库创建复制账号。</p>
          </div>

          <el-alert
            v-if="!wizard.checkResult"
            type="warning"
            show-icon
            :closable="false"
            title="请先回到 Step 1 完成主库体检"
          >
            <template #default>
              体检结果缺失（可能刷新导致），请先重新检查主库配置。
              <el-button link type="primary" @click="wizard.step = 1">返回 Step 1</el-button>
            </template>
          </el-alert>

          <template v-else>
            <el-alert
              v-if="wizard.checkResult.binlogFormat !== 'ROW'"
              type="error"
              show-icon
              :closable="false"
              class="issue-alert"
              title="binlog_format 非 ROW 会导致复制数据不一致，请务必改为 ROW 后重启 MySQL。"
            />

            <div class="section-block">
              <div class="block-head">
                <div>
                  <h4>配置文件参考片段</h4>
                  <p>
                    主库与从库的 server_id 必须不同；从库建议从 2 开始递增，并与其他从库互不重复。
                    文件名与重启命令按连接的平台生成（Windows 为 my.ini，Linux/macOS 为 my.cnf）。
                    片段按复制模式分为 FILE 与 GTID 两套，可切换查看；GTID 是自动回归 / 自动切回的前提。
                  </p>
                </div>
                <el-button :loading="iniLoading" size="small" @click="loadIniSnippets">刷新片段</el-button>
              </div>
              <div class="snippet-mode-row">
                <el-radio-group v-model="iniVariant" size="small" @change="loadIniSnippets">
                  <el-radio-button value="file">FILE 模式</el-radio-button>
                  <el-radio-button value="gtid">GTID 模式（支持自动回归）</el-radio-button>
                </el-radio-group>
                <span class="snippet-mode-tip">
                  {{ iniVariant === 'gtid'
                    ? '故障转移后旧主库可自动回归，追平稳定后可自动切回'
                    : '仅按 file+position 复制，不支持自动回归 / 自动切回' }}
                </span>
              </div>
              <el-alert
                v-if="iniVariant === 'file'"
                type="warning"
                show-icon
                :closable="false"
                class="snippet-mode-alert"
                title="FILE 模式不支持故障转移后的自动回归 / 自动切回"
              >
                <template #default>
                  旧主库恢复后无法用 GTID 集合校验分歧，只能人工重建复制。如需自动化，请切换到
                  GTID 片段，开启 <code>gtid_mode=ON</code> 与
                  <code>enforce_gtid_consistency=ON</code> 后重启，并重新执行复制向导。
                </template>
              </el-alert>
              <el-alert
                v-else
                type="success"
                show-icon
                :closable="false"
                class="snippet-mode-alert"
                title="GTID 模式：自动回归 / 自动切回的前提"
              >
                <template #default>
                  旧主库恢复后控制面会自动 fencing、校验 GTID 分歧并重建复制；追平稳定后自动切回原主库
                  （需项目已保存统一复制凭据）。
                </template>
              </el-alert>
              <div class="code-grid">
                <div>
                  <div class="code-label">主库（{{ masterIniFile }}）</div>
                  <CodeBlock :code="iniMaster" language="ini" :title="`master ${masterIniFile}`" />
                </div>
                <div>
                  <div class="code-label">从库（{{ slaveIniFile }}）</div>
                  <CodeBlock :code="iniSlave" language="ini" :title="`slave ${slaveIniFile}`" />
                </div>
              </div>
              <div class="repair-hint">
                <el-icon><InfoFilled /></el-icon>
                修改后需重启 MySQL 服务，然后点「重新检查」。
                <el-button link type="primary" :loading="checking" @click="recheckFromStep2">重新检查</el-button>
              </div>
            </div>

            <div class="section-block account-block">
              <div class="block-head">
                <div>
                  <h4>复制账号</h4>
                  <p>
                    账号只用于复制。保存后作为项目统一凭据加密落库，向导、其他从库重指向与旧主自动回归都会复用。
                  </p>
                </div>
                <StatusTag v-if="wizard.replAccountExists" status="success" label="该步已完成" />
              </div>

              <el-alert
                v-if="!wizard.replAccountExists && accountCheck?.checked && accountCheck.exists"
                type="success"
                show-icon
                :closable="false"
                class="inline-alert"
                title="主库已存在该复制账号，无需重复创建"
              >
                <template #default>
                  可直接使用已有账号进入下一步；若不知道密码，Step 4 会要求输入。缺少复制权限时可点击「补齐授权」。
                </template>
              </el-alert>

              <el-alert
                v-else-if="!wizard.replAccountExists && accountCheck?.checked && !accountCheck.exists"
                type="info"
                show-icon
                :closable="false"
                class="inline-alert"
                title="主库未检测到该账号，创建时将新建并授权"
              />

              <el-alert
                v-else-if="!wizard.replAccountExists && accountCheck && !accountCheck.checked"
                type="warning"
                show-icon
                :closable="false"
                class="inline-alert"
                :title="`无法自动检测账号是否存在：${accountCheck.error || '请检查主库连接'}`"
              >
                <template #default>
                  可填写密码后直接创建或补齐授权：账号已存在时只补授权、不会修改原密码；不存在时按所填密码新建。
                </template>
              </el-alert>

              <el-alert
                v-if="wizard.replAccountExists"
                :type="wizard.accountPasswordReset === false ? 'warning' : 'success'"
                show-icon
                :closable="false"
                class="inline-alert"
                :title="accountAlertTitle"
              >
                <template #default>
                  <span v-if="wizard.accountPasswordReset === false">
                    主库已存在同名账号，本次只补齐 <code>REPLICATION SLAVE / REPLICATION CLIENT</code>
                    授权，密码未变更；如需改密请手动执行 <code>ALTER USER</code>。
                  </span>
                  <span v-else-if="wizard.accountPasswordReset === null">
                    已确认使用主库现有账号，无需创建；密码未保存，Step 4 需要时会要求输入。
                  </span>
                  <span v-else>可跳过此步进入下一步，或重新执行（幂等）。</span>
                </template>
              </el-alert>

              <div class="account-form">
                <div class="account-field">
                  <label>账号</label>
                  <el-input v-model="wizard.accountUser" placeholder="repl" @input="invalidateAccountStep" />
                </div>
                <div class="account-field">
                  <label>
                    密码
                    <span v-if="!needsPassword" class="text-muted small-text">（仅补授权可留空）</span>
                  </label>
                  <el-input
                    v-model="wizard.accountPassword"
                    type="password"
                    show-password
                    placeholder="仅保存在当前会话内存"
                    @input="accountVerifyResult = null"
                  />
                </div>
                <div class="account-field">
                  <label>允许来源 Host</label>
                  <el-input v-model="wizard.accountHost" placeholder="%" @input="invalidateAccountStep" />
                </div>
              </div>

              <div class="reset-password-row">
                <el-checkbox v-model="resetAccountPassword">重置该账号密码（ALTER USER）</el-checkbox>
                <span class="text-muted small-text">不知道已有账号密码时勾选；已有从库在重连后需同步更新密码</span>
              </div>
              <el-alert
                v-if="resetAccountPassword"
                type="warning"
                show-icon
                :closable="false"
                class="inline-alert"
                title="重置密码会立即影响所有使用该账号的从库"
              >
                <template #default>
                  已有从库在重连时会认证失败（1045），需在其上重新执行 <code>CHANGE MASTER</code> 更新密码；
                  如不希望影响已有从库，建议改用新的复制账号名。
                  <br />
                  <span v-if="accountCheckUnknown">
                    当前主库账号无法读取 mysql.user，重置只会作用于上方 Host；其他 Host 需手动执行 <code>ALTER USER</code>。
                  </span>
                </template>
              </el-alert>

              <CodeBlock :code="accountSqlPreview" language="sql" title="将在主库执行的 SQL（密码已打星）" />

              <!-- 勾选 + 弹窗双闸：建号/改密都会改主库账号体系，避免误触 -->
              <div class="account-actions">
                <el-checkbox v-model="accountConfirmed">我确认在主库执行</el-checkbox>
                <div class="spacer" />
                <!-- 账号已存在且尚未标记完成时，允许不执行任何 SQL 直接采用该账号 -->
                <el-button
                  v-if="accountCheck?.exists && !wizard.replAccountExists"
                  :disabled="accountSubmitting"
                  @click="useExistingAccount"
                >
                  使用已有账号，跳过创建
                </el-button>
                <el-button :loading="accountVerifying" :disabled="accountSubmitting" @click="testAccountPassword">
                  测试密码
                </el-button>
                <el-button
                  type="primary"
                  :loading="accountSubmitting"
                  :disabled="!accountConfirmed"
                  @click="createAccount"
                >
                  {{
                    resetAccountPassword
                      ? '重置密码并补齐授权'
                      : wizard.replAccountExists
                        ? '重新执行'
                        : accountCheck?.exists
                          ? '补齐授权'
                          : accountCheck?.checked
                            ? '创建复制账号'
                            : '创建或补齐授权'
                  }}
                </el-button>
              </div>

              <el-alert
                v-if="accountVerifyResult"
                :type="accountVerifyResult.ok ? 'success' : 'error'"
                show-icon
                :closable="false"
                class="inline-alert"
                :title="accountVerifyResult.ok ? '密码验证通过' : '密码验证失败'"
              >
                <template #default>
                  <span v-if="accountVerifyResult.ok">
                    已用该账号实际登录主库，命中 Host：<code>{{ accountVerifyResult.matchedHost || '%' }}</code>。
                  </span>
                  <span v-else>
                    {{ accountVerifyResult.error }}
                    <br />
                    <template v-if="accountCheckUnknown">
                      可勾选「重置该账号密码」后重新执行；当前主库账号无法读取 mysql.user，只会重置上方 Host。
                    </template>
                    <template v-else>
                      可勾选「重置该账号密码」后重新执行；后端会按用户名重置全部 Host（含 localhost），修复 Host 覆盖导致的 1045。
                    </template>
                  </span>
                </template>
              </el-alert>

              <div class="security-note">
                <el-icon><Lock /></el-icon>
                密码以 AES-GCM 密文落库供自动回归与其他从库复用，明文不写入 localStorage、日志与接口返回；
                SQL 预览一律打星。Step 4 可留空直接复用已保存凭据。
              </div>
            </div>
          </template>
        </section>

        <!-- ================= Step 3 ================= -->
        <section v-else-if="wizard.step === 3" class="step-section">
          <div class="step-heading">
            <h3>Step 3 · 获取主库坐标</h3>
            <p>先选择主库是否已有数据。存量数据场景下，本向导只提供引导，不自动迁移。</p>
          </div>

          <el-alert
            v-if="wizard.restoredSession && wizard.branch === 'existing'"
            type="warning"
            show-icon
            :closable="false"
            class="issue-alert"
            title="检测到您上次选择了存量数据迁移，请确认是否已完成全量同步。"
          />

          <div class="branch-cards">
            <button
              type="button"
              class="branch-card"
              :class="{ active: wizard.branch === 'empty' }"
              @click="selectBranch('empty')"
            >
              <span class="radio-dot" />
              <div>
                <b>主库为空库</b>
                <p>直接取当前坐标开始复制，适用于新建库。</p>
              </div>
            </button>
            <button
              type="button"
              class="branch-card"
              :class="{ active: wizard.branch === 'existing' }"
              @click="selectBranch('existing')"
            >
              <span class="radio-dot" />
              <div>
                <b>主库已有数据</b>
                <p>需先完成全量备份与恢复，再取坐标开始复制。</p>
              </div>
            </button>
          </div>

          <template v-if="wizard.branch">
            <!-- 存量数据只做引导不代执行，勾选确认后才能进入下一步 -->
            <div v-if="wizard.branch === 'existing'" class="existing-guide">
              <div class="danger-box hint-box">
                <el-icon><WarningFilled /></el-icon>
                <span>本向导不自动执行存量数据迁移，请先用上述备份工具完成全量同步，再回到本步骤取坐标。</span>
              </div>

              <div class="guide-steps">
                <div class="guide-step">
                  <span class="guide-index">1</span>
                  <div class="guide-content">
                    <b>逻辑备份（推荐，无需全局读锁）</b>
                    <p>使用 <code>--single-transaction</code> 获取一致性快照；主库可正常读写，无需停写。</p>
                    <CodeBlock :code="backupCommand" language="bash" title="在可访问主库的机器上执行" />
                  </div>
                </div>
                <div class="guide-step">
                  <span class="guide-index">2</span>
                  <div class="guide-content">
                    <b>记录主库坐标</b>
                    <p>
                      <template v-if="wizard.gtidMode === 'GTID'">
                        执行 <code>SELECT @@GLOBAL.gtid_executed;</code> 记录 GTID 集合，用于从库
                        <code>MASTER_AUTO_POSITION=1</code> 对齐。
                      </template>
                      <template v-else>
                        执行 <code>SHOW MASTER STATUS;</code> 记录 File / Position。
                      </template>
                    </p>
                  </div>
                </div>
                <div class="guide-step">
                  <span class="guide-index">3</span>
                  <div class="guide-content">
                    <b>在从库恢复备份</b>
                    <CodeBlock code="mysql -u root -p < backup.sql" language="bash" title="在从库执行" />
                    <p class="note-line">
                      逻辑备份使用 <code>--single-transaction</code> 即可，不要额外加
                      <code>FLUSH TABLES WITH READ LOCK</code>；仅 xtrabackup 物理备份才需要全局读锁。
                    </p>
                  </div>
                </div>
              </div>

              <el-checkbox v-model="wizard.backupConfirmed" class="backup-confirm">
                我已按上述步骤完成全量同步
              </el-checkbox>
            </div>

            <div class="coords-panel">
              <div class="coords-head">
                <div>
                  <h4>{{ wizard.gtidMode === 'GTID' ? 'GTID 复制起点' : 'File / Position 坐标' }}</h4>
                  <p>坐标必须从主库当前状态获取；获取后主库仍可正常读写。</p>
                </div>
                <el-button
                  type="primary"
                  plain
                  :loading="coordsLoading"
                  @click="fetchMasterCoords"
                >
                  {{ coordsFetched ? '重新获取坐标' : '获取主库坐标' }}
                </el-button>
              </div>

              <div v-if="coordsFetched" class="coords-grid">
                <template v-if="wizard.gtidMode === 'GTID'">
                  <MetricCard
                    label="@@GLOBAL.gtid_executed"
                    :value="wizard.coords.gtidExecuted || '（空）'"
                    tone="primary"
                    small
                    copyable
                    hint="复制起点可为空（空库场景），Step 4 将使用 MASTER_AUTO_POSITION=1"
                    class="gtid-card"
                  />
                </template>
                <template v-else>
                  <MetricCard label="Master_Log_File" :value="wizard.coords.file" tone="primary" copyable />
                  <MetricCard label="Read_Master_Log_Pos" :value="wizard.coords.position" tone="primary" copyable />
                </template>
              </div>

              <div v-if="coordsFetched" class="binlog-filter">
                <span class="text-muted">Binlog_Do_DB：</span>
                <span class="mono">{{ wizard.coords.binlogDoDB || '（空）' }}</span>
                <span class="text-muted">Binlog_Ignore_DB：</span>
                <span class="mono">{{ wizard.coords.binlogIgnoreDB || '（空）' }}</span>
              </div>

              <div v-if="coordsFetched && wizard.gtidMode === 'GTID' && !wizard.coords.gtidExecuted" class="hint-box">
                <el-icon><InfoFilled /></el-icon>
                <span>
                  gtid_executed 为空是正常的（全新空库）。若主库实际已有数据，请先完成全量同步并确认
                  GTID set 已对齐，否则从库可能缺少数据。
                </span>
              </div>
            </div>
          </template>
        </section>

        <!-- ================= Step 4 ================= -->
        <section v-else-if="wizard.step === 4" class="step-section">
          <div class="step-heading">
            <h3>Step 4 · 配置从库</h3>
            <p>
              目标从库已在 Step 1 选定，此处可更换；执行前会先校验主从 server_id 是否冲突。
            </p>
          </div>

          <!-- 故障转移降级的原主库由后台回归 / 切回巡检接管，人工重配会打断自动流程 -->
          <el-alert
            v-if="blockedSlaves.length"
            type="warning"
            show-icon
            :closable="false"
            class="issue-alert"
            title="原主库不能手动配置为从库"
          >
            <template #default>
              <b>{{ blockedSlaves.map((item) => item.name).join('、') }}</b>
              已由后台接管：待回归节点会在追平后自动启用读流量，待切回节点会在稳定窗口后自动回到主库。
              请勿在此步骤重配，否则会打断自动回归 / 自动切回。
            </template>
          </el-alert>

          <div v-if="!selectableSlaves.length" class="empty-block compact">
            <el-icon :size="40" class="empty-icon"><Connection /></el-icon>
            <div class="empty-title">{{ slaves.length ? '当前没有可配置的从库' : '当前项目还没有从库连接' }}</div>
            <div class="empty-desc">
              {{
                slaves.length
                  ? '现有从库都是待回归 / 待切回的原主库，请等待后台自动完成，或另行添加新的从库连接。'
                  : '请先在数据库连接中添加从库，再回到本步骤。'
              }}
            </div>
            <el-button type="primary" @click="router.push('/connections')">去添加从库</el-button>
          </div>

          <template v-else>
            <div class="step-toolbar">
              <el-select
                v-model="wizard.slaveConnectionId"
                placeholder="选择当前项目的从库连接"
                class="master-select"
                @change="handleSlaveChange"
              >
                <el-option
                  v-for="item in slaves"
                  :key="item.id"
                  :label="`${item.name} · ${item.server}:${item.port}${slaveStateSuffix(item)}`"
                  :value="item.id"
                  :disabled="isSlaveBlocked(item)"
                />
              </el-select>
              <span v-if="slaveConn" class="text-muted small-text">
                server_id = {{ slaveConn.serverId ?? '未知' }}
              </span>
            </div>

            <el-alert
              v-if="wizard.slaveConfigured"
              type="success"
              show-icon
              :closable="false"
              class="issue-alert"
              title="该从库已完成复制配置，可跳过此步，或重新执行（重入前会先 STOP SLAVE）"
            />

            <el-alert
              v-if="serverIdConflict"
              type="error"
              show-icon
              :closable="false"
              class="issue-alert"
              title="主从 server_id 冲突，已阻止继续"
            >
              <template #default>
                主库 server_id = <b>{{ masterConn?.serverId }}</b>，从库
                <b>{{ slaveConn?.name }}</b> 的 server_id 也为
                <b>{{ slaveConn?.serverId }}</b>。请修改从库 {{ slaveIniFile }} 的
                <code>server_id</code>（建议从 2 递增，且与其他从库不同）后重启，再重新选择。
              </template>
            </el-alert>

            <el-alert
              v-else-if="slaveIdConflictFromApi"
              type="error"
              show-icon
              :closable="false"
              class="issue-alert"
              :title="slaveIdConflictFromApi.message || '主从 server_id 必须不同'"
            >
              <template #default>
                主库 server_id = <b>{{ slaveIdConflictFromApi.masterServerId }}</b>，从库 server_id =
                <b>{{ slaveIdConflictFromApi.slaveServerId }}</b>。请先修复后重试。
              </template>
            </el-alert>

            <!-- 优先复用 Step 2 内存密码；刷新恢复后仍可复用项目已保存的统一凭据，留空即用后端密文 -->
            <div v-if="!wizard.hasPassword" class="password-block">
              <h4>复制账号密码</h4>
              <p class="text-muted">
                <template v-if="savedAccountHasPassword">
                  项目已保存统一复制凭据，可留空直接复用；如需覆盖本次配置，请在此输入新密码。
                </template>
                <template v-else>
                  未在本次会话中保留密码（刷新恢复或使用已有账号），请在这里输入一次。密码不会写入
                  localStorage。
                </template>
              </p>
              <el-input
                v-model="retryPassword"
                type="password"
                show-password
                :placeholder="savedAccountHasPassword ? '留空则复用已保存的统一凭据' : '输入复制账号密码（已有账号请用其原密码）'"
                class="password-input"
              />
            </div>
            <div v-else class="hint-box success-box password-hint">
              <el-icon><Lock /></el-icon>
              <span>将自动复用 Step 2 的复制账号密码（{{ wizard.accountUser }}），无需重复输入。</span>
            </div>

            <div class="section-block">
              <div class="block-head">
                <div>
                  <h4>执行脚本预览</h4>
                  <p>
                    <template v-if="wizard.gtidMode === 'GTID'">
                      GTID 模式使用 <code>MASTER_AUTO_POSITION=1</code>，不依赖 File / Position。
                    </template>
                    <template v-else>
                      FILE 模式使用 Step 3 获取的 File / Position 坐标。
                    </template>
                  </p>
                </div>
              </div>
              <CodeBlock :code="changeMasterSql" language="sql" title="从库执行（密码已打星）" />
              <div class="security-note">
                <el-icon><Lock /></el-icon>
                后端使用内存中的明文密码执行，不回显、不落库、不写日志；预览与审计日志中一律为 ******。
              </div>
            </div>

            <div class="execute-bar">
              <div class="execute-info">
                <span v-if="wizard.slaveConfigured" class="text-muted">该步已完成，再次执行会先 STOP SLAVE 清理旧复制。</span>
                <span v-else class="text-muted">执行前将先校验 server_id，并 STOP SLAVE 清理旧复制关系。</span>
              </div>
              <el-button
                type="primary"
                :loading="configuring"
                :disabled="!canExecute"
                @click="executeConfigure"
              >
                {{ wizard.slaveConfigured ? '重新执行配置' : '执行配置' }}
              </el-button>
            </div>

            <!-- 进度为前端动画：后端配置是一次原子调用，不代表真实分步耗时 -->
            <div v-if="configStepList.length" class="config-progress">
              <div class="progress-title">
                <el-icon v-if="configAnimating" class="is-loading"><Loading /></el-icon>
                <el-icon v-else><CircleCheckFilled /></el-icon>
                配置进度
              </div>
              <div class="progress-steps">
                <div
                  v-for="(item, index) in configStepList"
                  :key="item.title"
                  class="progress-step"
                  :class="item.status"
                >
                  <span class="progress-icon">
                    <el-icon v-if="item.status === 'success'"><Check /></el-icon>
                    <el-icon v-else-if="item.status === 'running'" class="is-loading"><Loading /></el-icon>
                    <span v-else>{{ index + 1 }}</span>
                  </span>
                  {{ item.title }}
                  <span v-if="index < configStepList.length - 1" class="progress-line" />
                </div>
              </div>
            </div>

            <el-alert
              v-if="configSuccess"
              type="success"
              show-icon
              :closable="false"
              class="issue-alert"
              title="从库复制线程已启动，点击下一步进行验证"
            />

            <!-- 非阻断提示（lower_case_table_names 不一致、未开 log_bin 等）：配置成功但存在可切换性风险 -->
            <el-alert
              v-if="configWarnings.length"
              type="warning"
              show-icon
              :closable="false"
              class="issue-alert"
              title="配置已生效，但存在以下风险"
            >
              <template #default>
                <ul class="issue-list">
                  <li v-for="warning in configWarnings" :key="warning">{{ warning }}</li>
                </ul>
              </template>
            </el-alert>
          </template>
        </section>

        <!-- ================= Step 5 ================= -->
        <section v-else class="step-section">
          <div class="step-heading">
            <h3>Step 5 · 验证（SHOW SLAVE STATUS 高亮）</h3>
            <p>
              进入本步自动每 3 秒查询一次，最多 10 次，可手动刷新。
              <template v-if="wizard.gtidMode === 'GTID'">GTID 模式以 GTID set 比对判定是否追平。</template>
              <template v-else>FILE 模式以 Seconds_Behind_Master 判定是否追平。</template>
            </p>
          </div>

          <div v-if="!wizard.slaveConnectionId" class="empty-block compact">
            <div class="empty-title">尚未选择从库</div>
            <el-button type="primary" @click="wizard.step = 4">回到 Step 4</el-button>
          </div>

          <template v-else>
            <div class="validation-toolbar">
              <div class="slave-summary">
                <el-icon><Monitor /></el-icon>
                <span>{{ slaveConn?.name }}</span>
                <span class="text-muted mono">{{ slaveConn?.server }}:{{ slaveConn?.port }}</span>
              </div>
              <div class="spacer" />
              <span class="poll-status">
                <el-icon v-if="validating" class="is-loading"><Loading /></el-icon>
                <el-icon v-else><Refresh /></el-icon>
                {{ pollText }}
              </span>
              <el-button size="small" :loading="validating" @click="manualRefresh">手动刷新</el-button>
            </div>

            <div v-loading="validating && !validation" class="metric-row" :class="{ 'is-gtid': wizard.gtidMode === 'GTID' }">
              <MetricCard
                label="Slave_IO_Running"
                :value="validation?.slaveIoRunning || '—'"
                :tone="validation?.slaveIoRunning === 'Yes' ? 'success' : 'danger'"
                hint="Yes 绿 / No 红"
              />
              <MetricCard
                label="Slave_SQL_Running"
                :value="validation?.slaveSqlRunning || '—'"
                :tone="validation?.slaveSqlRunning === 'Yes' ? 'success' : 'danger'"
                hint="Yes 绿 / No 红"
              />
              <MetricCard
                label="Seconds_Behind_Master"
                :value="validation ? (validation.secondsBehindMaster === null ? 'NULL' : validation.secondsBehindMaster) : '—'"
                :tone="lagTone"
                :hint="wizard.gtidMode === 'GTID' ? 'GTID 模式仅辅助展示，判定以 set 比对为准' : `阈值 ${threshold}s · 超阈值黄色`"
              />
              <template v-if="wizard.gtidMode === 'GTID'">
                <MetricCard
                  label="Retrieved_Gtid_Set"
                  :value="validation?.retrievedGtidSet || '（空）'"
                  tone="primary"
                  small
                  copyable
                />
                <MetricCard
                  label="Executed_Gtid_Set"
                  :value="validation?.executedGtidSet || '（空）'"
                  tone="primary"
                  small
                  copyable
                />
              </template>
            </div>

            <!-- 两线程 Yes 只说明已启动；再按 GTID set / 延迟判追平，分成功、追平中、失败三态 -->
            <div v-if="validation && bothThreadsRunning && caughtUp" class="validation-result">
              <el-alert
                type="success"
                show-icon
                :closable="false"
                title="✓ 配置成功！主从已启动且追平"
              >
                <template #default>
                  <div class="result-line">
                    <span v-if="wizard.gtidMode === 'GTID'">GTID set 已对齐，从库追平主库。</span>
                    <span v-else>Seconds_Behind_Master = {{ validation.secondsBehindMaster }}s，已追平。</span>
                    <el-button type="success" size="small" :loading="completing" @click="finishWizard">
                      完成并查看监控
                    </el-button>
                  </div>
                </template>
              </el-alert>
            </div>

            <div v-else-if="validation && bothThreadsRunning && !caughtUp" class="validation-result">
              <el-alert
                type="warning"
                show-icon
                :closable="false"
                :title="`复制已启动，正在追平数据（${wizard.gtidMode === 'GTID' ? 'GTID set 尚未对齐' : `FILE 延迟 ${validation.secondsBehindMaster ?? '未知'} s`}）`"
              >
                <template #default>
                  <div class="result-line">
                    <span>可继续自动检查等待追平，或先完成配置，监控页会以黄色 LagTag 持续展示「正在追平」。</span>
                    <el-button type="warning" size="small" :loading="completing" @click="finishWizard">
                      完成（写 Status=ok）
                    </el-button>
                  </div>
                </template>
              </el-alert>
            </div>

            <div v-else-if="validation" class="validation-result">
              <div class="error-panel">
                <div class="error-title">
                  <el-icon><CircleCloseFilled /></el-icon>
                  复制线程未全部运行，请根据错误信息修复
                </div>
                <div class="error-grid">
                  <div class="error-item">
                    <span class="error-label">Last_IO_Errno / Last_IO_Error</span>
                    <div class="error-value mono">
                      {{ validation.lastIoErrno || 0 }} · {{ validation.lastIoError || '（空）' }}
                    </div>
                  </div>
                  <div class="error-item">
                    <span class="error-label">Last_SQL_Errno / Last_SQL_Error</span>
                    <div class="error-value mono">
                      {{ validation.lastSqlErrno || 0 }} · {{ validation.lastSqlError || '（空）' }}
                    </div>
                  </div>
                </div>
              </div>

              <div class="fix-table">
                <div class="fix-title">常见修复建议</div>
                <el-table :data="fixSuggestions" size="small">
                  <el-table-column prop="symptom" label="错误特征" width="230" />
                  <el-table-column prop="fix" label="修复建议" />
                </el-table>
              </div>

              <div class="result-actions">
                <el-button @click="wizard.step = 3">回到上一步（坐标）</el-button>
                <el-button type="primary" @click="manualRefresh">重新验证</el-button>
              </div>
            </div>

            <div v-if="!validation && !validating" class="mini-empty">
              暂无验证结果，点击「手动刷新」重新查询。
            </div>
          </template>
        </section>
      </div>

      <div class="wizard-footer">
        <div class="footer-left">
          <el-button :disabled="wizard.step === 1 || busy" @click="prevStep">上一步</el-button>
        </div>
        <div class="footer-right">
          <span class="step-indicator">第 {{ wizard.step }} / 5 步</span>
          <el-button
            v-if="wizard.step < 5"
            type="primary"
            :disabled="!canNext || busy"
            @click="nextStep"
          >
            下一步
            <el-icon class="el-icon--right"><ArrowRight /></el-icon>
          </el-button>
          <el-button
            v-else-if="validation && bothThreadsRunning"
            type="success"
            :loading="completing"
            @click="finishWizard"
          >
            完成配置
          </el-button>
        </div>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  ArrowRight,
  Check,
  CircleCheckFilled,
  CircleCloseFilled,
  Connection,
  InfoFilled,
  Loading,
  Lock,
  Monitor,
  Refresh,
  RefreshLeft,
  WarningFilled
} from '@element-plus/icons-vue'
import CodeBlock from '@/components/CodeBlock.vue'
import MetricCard from '@/components/MetricCard.vue'
import StatusTag from '@/components/StatusTag.vue'
import { useProjectStore } from '@/stores/project'
import { useWizardStore } from '@/stores/wizard'
import { listConnections } from '@/api/connection'
import {
  checkMaster,
  checkReplAccount,
  completeWizard,
  configureSlave,
  createReplAccount,
  getIniSnippet,
  getMasterStatus,
  getReplAccount,
  getReplicationStatus,
  getWizardSlaveStatus,
  testReplAccount
} from '@/api/replication'

const router = useRouter()
const projectStore = useProjectStore()
const wizard = useWizardStore()

const connections = ref([])
const loadingConnections = ref(false)
const checking = ref(false)
const iniLoading = ref(false)
const iniMaster = ref('')
const iniSlave = ref('')
// 配置片段分 FILE / GTID 两套：GTID 是故障转移后自动回归、自动切回的前提
const iniVariant = ref('gtid')

const coordsLoading = ref(false)
const coordsFetched = ref(false)

const accountConfirmed = ref(false)
const accountSubmitting = ref(false)
const resetAccountPassword = ref(false)
// 账号存在性探测：{ checked, exists, error }；只读查询，失败时降级为手动创建
const accountCheck = ref(null)
const accountChecking = ref(false)
let accountCheckTimer = null
// 项目统一凭据：已保存密文时 Step 4 可留空复用；测试结果只展示本次验证，不持久化
const savedAccountHasPassword = ref(false)
const accountVerifying = ref(false)
const accountVerifyResult = ref(null)

const relationStatus = ref(null)

// 仅内存补输：store 刷新恢复时会清空密码，向导全程不把密码写进 localStorage
const retryPassword = ref('')
const configuring = ref(false)
const configStepList = ref([])
const configAnimating = ref(false)
const configSuccess = ref(false)
// 配置成功但存在风险时的非阻断提示（如 lower_case_table_names 不一致）
const configWarnings = ref([])
const slaveIdConflictFromApi = ref(null)

const validation = ref(null)
const validating = ref(false)
const pollCount = ref(0)
const threshold = ref(5)
const completing = ref(false)
const showRestored = ref(false)

let pollTimer = null
let configTimer = null
const masters = computed(() => connections.value.filter((item) => item.role === 'master'))
const slaves = computed(() => connections.value.filter((item) => item.role === 'slave'))
// 待回归 / 待切回的旧主库由后台巡检接管，不允许在向导里作为从库目标（设计 14.9 / 14.10）
const isSlaveBlocked = (item) => Boolean(item.pendingRejoin || item.failbackPending)
const blockedSlaves = computed(() => slaves.value.filter(isSlaveBlocked))
const selectableSlaves = computed(() => slaves.value.filter((item) => !isSlaveBlocked(item)))
// 下拉选项后缀：状态优先于“已配置”，让用户一眼看出为什么不可选
function slaveStateSuffix(item) {
  if (item.pendingRejoin) return ' · 待回归'
  if (item.failbackPending) return ' · 待切回'
  return linkedSlaveIds.value.has(item.id) ? ' · 已配置' : ''
}
const masterConn = computed(() => connections.value.find((item) => item.id === wizard.masterConnectionId) || null)
const slaveConn = computed(() => connections.value.find((item) => item.id === wizard.slaveConnectionId) || null)

// 平台决定配置文件名：Windows 用 my.ini，Linux/macOS 用 my.cnf；未测试过连接时展示两者
function optionFileName(platform) {
  if (!platform) return 'my.ini / my.cnf'
  return platform === 'Windows' ? 'my.ini' : 'my.cnf'
}
const masterIniFile = computed(() =>
  optionFileName(masterConn.value?.platform || wizard.checkResult?.platform)
)
const slaveIniFile = computed(() => optionFileName(slaveConn.value?.platform))
const linkedSlaveIds = computed(
  () => new Set((relationStatus.value?.slaves || []).map((item) => item.connectionId))
)

// 版本按 major.minor 数值比较，避免字符串字典序把 10.x 判成低于 5.7
const versionOk = computed(() => {
  const version = wizard.checkResult?.version || ''
  const major = Number(String(version).split('.')[0])
  const minor = Number(String(version).split('.')[1])
  if (!major) return false
  return major > 5 || (major === 5 && minor >= 7)
})

// 主库已确认存在该账号：无论本次会话是否执行过，都不再展示 CREATE USER
const existingAccount = computed(
  () => Boolean(accountCheck.value?.checked && accountCheck.value.exists) || wizard.replAccountExists
)

// 探测失败（无 mysql.user 读取权限/网络异常）时无法判断账号是否已存在，执行文案按“创建或补授权”表述
const accountCheckUnknown = computed(() => !accountCheck.value?.checked)

// 新建账号、显式重置密码或存在性未知时必填密码；只有探测确认已存在且仅补授权时可留空
const needsPassword = computed(
  () => resetAccountPassword.value || accountCheckUnknown.value || !accountCheck.value?.exists
)

// 认证插件与后端 BuildCreate 逻辑保持一致：8.0+ 用 caching_sha2_password，5.7 用 mysql_native_password。
// 版本未知时按 8.0 展示；这里只是预览，实际以主库实时版本为准。
const accountAuthPlugin = computed(() => {
  const major = Number(String(wizard.checkResult?.version || '').split('.')[0])
  return major && major < 8 ? 'mysql_native_password' : 'caching_sha2_password'
})

// 预览 SQL 恒以 ****** 代替密码：密码只留在内存，任何展示面都不回显
const accountSqlPreview = computed(() => {
  const account = `'${wizard.accountUser || 'repl'}'@'${wizard.accountHost || '%'}'`
  const grant = `GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO ${account};`
  if (resetAccountPassword.value && existingAccount.value) {
    return `ALTER USER ${account} IDENTIFIED WITH ${accountAuthPlugin.value} BY '******';\n${grant}`
  }
  if (existingAccount.value) return grant
  // 探测失败时后端使用 IF NOT EXISTS：已存在则忽略建号并保持原密码
  if (accountCheckUnknown.value) {
    return `-- 账号是否已存在未知：已存在时忽略建号并保持原密码\nCREATE USER IF NOT EXISTS ${account} IDENTIFIED WITH ${accountAuthPlugin.value} BY '******';\n${grant}`
  }
  return `CREATE USER ${account} IDENTIFIED WITH ${accountAuthPlugin.value} BY '******';\n${grant}`
})

const accountAlertTitle = computed(() => {
  if (wizard.accountPasswordReset === null) return '已使用主库现有复制账号，无需创建'
  return wizard.accountPasswordReset === false
    ? '复制账号已存在，密码未变更（仅补齐授权）'
    : '复制账号已创建，可跳过此步，或重新执行（幂等）'
})

const backupCommand = computed(() => {
  if (wizard.gtidMode === 'GTID') {
    return 'mysqldump -u root -p --single-transaction --set-gtid-purged=ON --all-databases > backup.sql'
  }
  return 'mysqldump -u root -p --single-transaction --master-data=2 --all-databases > backup.sql'
})

// 仅用于展示：GTID 分支只给 MASTER_AUTO_POSITION=1，FILE 分支才带 Step 3 的 File/Position
const changeMasterSql = computed(() => {
  const host = masterConn.value?.server || '192.168.1.10'
  const port = masterConn.value?.port || 3306
  const user = wizard.accountUser || 'repl'
  const lines = [
    'STOP SLAVE;',
    'CHANGE MASTER TO',
    `  MASTER_HOST='${host}',`,
    `  MASTER_PORT=${port},`,
    `  MASTER_USER='${user}',`,
    "  MASTER_PASSWORD='******',"
  ]
  if (wizard.gtidMode === 'GTID') {
    lines.push('  MASTER_AUTO_POSITION=1;')
  } else {
    lines.push(`  MASTER_LOG_FILE='${wizard.coords.file || 'mysql-bin.000003'}',`)
    lines.push(`  MASTER_LOG_POS=${wizard.coords.position || 0};`)
  }
  lines.push('START SLAVE;')
  return lines.join('\n')
})

// 本地预检：两边 server_id 都能取到才比较，取不到时放行交由后端兜底校验
const serverIdConflict = computed(() => {
  if (!masterConn.value || !slaveConn.value) return false
  const masterId = Number(masterConn.value.serverId)
  const slaveId = Number(slaveConn.value.serverId)
  if (!masterId || !slaveId) return false
  return masterId === slaveId
})

// GTID 分支不依赖坐标；FILE 分支缺 File/Position 就不能执行。密码可来自内存、重输或已保存密文
const canExecute = computed(() => {
  if (!slaveConn.value || serverIdConflict.value || configuring.value || configAnimating.value) return false
  if (!wizard.hasPassword && !retryPassword.value && !savedAccountHasPassword.value) return false
  if (wizard.gtidMode !== 'GTID' && (!wizard.coords.file || !wizard.coords.position)) return false
  return true
})

const busy = computed(
  () =>
    checking.value ||
    accountSubmitting.value ||
    configuring.value ||
    configAnimating.value ||
    completing.value
)

// 每步放行条件即上一步动作的幂等标记；Step 3 存量分支还必须确认已完成全量同步
// Step 1 起就要求主从配对齐全：没有目标从库或 server_id 冲突时不放行，避免走到 Step 4 才发现
const canNext = computed(() => {
  if (wizard.step === 1) {
    return Boolean(
      wizard.checkResult &&
        wizard.masterConnectionId &&
        wizard.slaveConnectionId &&
        !serverIdConflict.value
    )
  }
  if (wizard.step === 2) return wizard.replAccountExists
  if (wizard.step === 3) {
    if (!wizard.branch || !coordsFetched.value) return false
    return wizard.branch === 'existing' ? wizard.backupConfirmed : true
  }
  if (wizard.step === 4) return wizard.slaveConfigured && !configAnimating.value
  return false
})

const bothThreadsRunning = computed(
  () => validation.value?.slaveIoRunning === 'Yes' && validation.value?.slaveSqlRunning === 'Yes'
)

// 与故障转移共用后端 GtidSet.IsCaughtUp：Retrieved 为空且 Executed 非空视为已追平，
// 两边都空保守判为未追平；不再在前端另做字符串比对
const resolvedAligned = computed(() => {
  const value = validation.value
  if (!value || wizard.gtidMode !== 'GTID') return null
  return value.gtidAligned === true
})

// 线程 Yes 只代表已启动，不等于追平：GTID 看 set 对齐，FILE 看延迟是否在阈值内
const caughtUp = computed(() => {
  if (!validation.value) return false
  if (!bothThreadsRunning.value) return false
  if (wizard.gtidMode === 'GTID') return resolvedAligned.value === true
  const lag = validation.value.secondsBehindMaster
  if (lag === null || lag === undefined || lag === '') return false
  return Number(lag) <= threshold.value
})

// GTID 下 Seconds_Behind_Master 可能为 NULL 或不准确，这里只做中性展示，不参与追平判定
const lagTone = computed(() => {
  if (!validation.value) return 'neutral'
  if (wizard.gtidMode === 'GTID') return 'primary'
  const lag = validation.value.secondsBehindMaster
  if (lag === null || lag === undefined) return 'danger'
  return Number(lag) <= threshold.value ? 'success' : 'warning'
})

// 10 次上限约 30 秒，避免无限轮询给主从增加查询压力
const pollText = computed(() => {
  if (validating.value && !validation.value) return '正在查询 SHOW SLAVE STATUS...'
  if (caughtUp.value) return `已追平，自动检查已停止（第 ${pollCount.value}/10 次）`
  if (pollCount.value >= 10) return '已达 10 次自动检查上限，可手动刷新'
  return `自动检查 ${pollCount.value}/10 次 · 每 3 秒刷新`
})

const fixSuggestions = [
  { symptom: 'server_id 冲突', fix: '修改从库 my.ini 的 server-id（与主库及其他从库不同，建议从 2 递增），重启 MySQL 后重新执行 Step 4。' },
  { symptom: '2003 / 10061 / 连接超时', fix: '检查防火墙是否放通 3306，确认主库地址与端口从从库可达，并检查主库是否在线。' },
  { symptom: '1045 Access denied', fix: '复制账号或密码不正确，回到 Step 2 重新创建复制账号，并在 Step 4 使用正确的密码。' },
  { symptom: '1236 / 坐标失效', fix: '主库 binlog 坐标已失效（binlog 被清理或切换），回到 Step 3 重新获取坐标后再执行。' }
]

async function loadConnections() {
  loadingConnections.value = true
  try {
    connections.value = await listConnections(projectStore.currentProjectId)
    normalizeSelections()
  } catch {
    /* 拦截器已提示 */
  } finally {
    loadingConnections.value = false
  }
}

// 连接可能在向导进行中被删除，清掉失效选择及其下游状态，避免带着旧 id 继续下一步
function normalizeSelections() {
  const masterIds = new Set(masters.value.map((item) => item.id))
  if (wizard.masterConnectionId && !masterIds.has(wizard.masterConnectionId)) {
    wizard.masterConnectionId = null
    wizard.checkResult = null
    wizard.gtidMode = ''
    wizard.coords = { file: '', position: null, gtidExecuted: '', binlogDoDB: '', binlogIgnoreDB: '' }
    coordsFetched.value = false
  }
  // 恢复的选择若已进入待回归 / 待切回，同样视为失效，避免带着被接管的连接进入 Step 4
  const slaveIds = new Set(selectableSlaves.value.map((item) => item.id))
  if (wizard.slaveConnectionId && !slaveIds.has(wizard.slaveConnectionId)) {
    wizard.slaveConnectionId = null
    wizard.slaveConfigured = false
  }
}

// 接口失败时退回设计文档里的最小可用片段，保证 Step 2 始终有参考配置可看
async function loadIniSnippets() {
  iniLoading.value = true
  // 切换 FILE / GTID 时即时重取；GTID 片段额外包含自动回归 / 自动切回所需变量
  const gtid = iniVariant.value === 'gtid'
  // 平台来自连接测试回写的 @@version_compile_os；未知时后端返回通用片段
  const masterPlatform = masterConn.value?.platform || wizard.checkResult?.platform || ''
  const slavePlatform = slaveConn.value?.platform || ''
  try {
    const [masterRes, slaveRes] = await Promise.all([
      getIniSnippet(projectStore.currentProjectId, 'master', gtid, masterPlatform),
      getIniSnippet(projectStore.currentProjectId, 'slave', gtid, slavePlatform)
    ])
    iniMaster.value = masterRes.content
    iniSlave.value = slaveRes.content
  } catch {
    // 下划线写法在 Windows/Linux 选项文件中均有效，也与 SQL 变量名一致
    const common = [
      'log_bin=mysql-bin',
      'binlog_format=ROW',
      'binlog_row_image=FULL',
      'log_replica_updates=ON',
      'relay_log=mysql-relay-bin',
      'relay_log_recovery=ON'
    ]
    const gtidLines = gtid ? ['gtid_mode=ON', 'enforce_gtid_consistency=ON'] : []
    iniMaster.value = ['[mysqld]', 'server_id=101', ...common, ...gtidLines, 'read_only=OFF'].join('\n')
    iniSlave.value = ['[mysqld]', 'server_id=102', ...common, ...gtidLines, 'read_only=ON'].join('\n')
  } finally {
    iniLoading.value = false
  }
}

// 体检结果是整条分支的入口：决定 gtidMode，Step 2/3/4 的文案与脚本随之切换
async function runCheck() {
  if (!wizard.masterConnectionId) return
  checking.value = true
  try {
    const result = await checkMaster(projectStore.currentProjectId, wizard.masterConnectionId)
    const nextMode = result.gtidMode === 'ON' ? 'GTID' : 'FILE'
    const modeChanged = wizard.gtidMode && wizard.gtidMode !== nextMode
    wizard.checkResult = result
    wizard.gtidMode = nextMode
    // Step 2 默认展示与体检一致的片段；另一套仍可手动切换查看
    iniVariant.value = nextMode === 'GTID' ? 'gtid' : 'file'
    // 模式变了，旧坐标与「从库已配置」都不再成立，必须清空重来
    if (modeChanged) {
      wizard.coords = { file: '', position: null, gtidExecuted: '', binlogDoDB: '', binlogIgnoreDB: '' }
      coordsFetched.value = false
      wizard.slaveConfigured = false
    }
    ElMessage.success(
      result.issues?.length ? `检查完成，发现 ${result.issues.length} 项问题` : '检查通过，主库配置符合复制要求'
    )
  } catch {
    /* 拦截器已提示 */
  } finally {
    checking.value = false
  }
}

async function recheckFromStep2() {
  await runCheck()
  // 体检可能改变 gtid_mode，片段需按新默认模式重新生成
  if (wizard.step === 2) await loadIniSnippets()
}

// 换主库等于换整条链路：体检、坐标、账号、从库配置与内存密码全部作废
function handleMasterChange() {
  wizard.checkResult = null
  wizard.gtidMode = ''
  wizard.coords = { file: '', position: null, gtidExecuted: '', binlogDoDB: '', binlogIgnoreDB: '' }
  wizard.replAccountExists = false
  wizard.slaveConfigured = false
  wizard.backupConfirmed = false
  wizard.clearWizardPassword()
  wizard.accountPasswordReset = null
  accountCheck.value = null
  accountConfirmed.value = false
  resetAccountPassword.value = false
  accountVerifyResult.value = null
  coordsFetched.value = false
  configStepList.value = []
  configSuccess.value = false
  validation.value = null
}

// 只读探测账号：存在时前端可直接“使用已有账号”，无需执行 CREATE USER
// 序号用于丢弃过期回包：账号/Host/主库改过之后，旧请求的结果不能覆盖新状态
let accountCheckSeq = 0
async function checkExistingAccount() {
  if (!wizard.masterConnectionId || !wizard.accountUser) {
    accountCheck.value = null
    return
  }
  const seq = ++accountCheckSeq
  accountChecking.value = true
  try {
    const result = await checkReplAccount(projectStore.currentProjectId, {
      connectionId: wizard.masterConnectionId,
      user: wizard.accountUser,
      host: wizard.accountHost || '%'
    })
    if (seq === accountCheckSeq) accountCheck.value = result
  } catch {
    // 探测失败（权限/网络）不阻断：降级为手动创建，由后端幂等处理
    if (seq === accountCheckSeq) accountCheck.value = null
  } finally {
    if (seq === accountCheckSeq) accountChecking.value = false
  }
}

// 进入 Step 2 与账号/Host 编辑后延迟探测，避免每次按键都打主库
function scheduleAccountCheck() {
  if (accountCheckTimer) window.clearTimeout(accountCheckTimer)
  accountCheckTimer = window.setTimeout(checkExistingAccount, 300)
}

// 账号或 Host 改动即目标变化：旧的“已完成/已授权”标记作废，重新探测
function invalidateAccountStep() {
  wizard.replAccountExists = false
  wizard.accountPasswordReset = null
  resetAccountPassword.value = false
  accountVerifyResult.value = null
  scheduleAccountCheck()
}

// 读取项目统一凭据状态；Step 4 据此允许留空复用已保存密码
async function loadSavedAccount() {
  try {
    const account = await getReplAccount(projectStore.currentProjectId)
    savedAccountHasPassword.value = Boolean(account?.hasPassword)
  } catch {
    savedAccountHasPassword.value = false
  }
}

// 页面直接验证密码：先用输入值，留空则验证已保存密文；结果用于提前暴露 Host 覆盖导致的 1045
async function testAccountPassword() {
  if (!wizard.accountUser) {
    ElMessage.warning('请填写复制账号')
    return
  }
  accountVerifying.value = true
  try {
    // 首次建号前尚未落库：显式带上主库连接、账号与 Host，后端用输入密码直接登录主库
    const result = await testReplAccount(projectStore.currentProjectId, {
      connectionId: wizard.masterConnectionId || undefined,
      user: wizard.accountUser,
      host: wizard.accountHost || '%',
      password: wizard.accountPassword || undefined
    })
    accountVerifyResult.value = {
      ok: Boolean(result?.ok),
      matchedHost: result?.matchedHost || '',
      error: result?.error || ''
    }
    if (result?.ok) {
      ElMessage.success(`密码验证通过，命中 Host：${result.matchedHost || '%'}`)
    } else {
      ElMessage.error(result?.error || '密码验证失败')
    }
  } catch {
    accountVerifyResult.value = null
  } finally {
    accountVerifying.value = false
  }
}

// 已有账号且无需补授权：不执行任何 SQL，只标记该步完成，密码在 Step 4 输入或复用
function useExistingAccount() {
  wizard.replAccountExists = true
  wizard.accountPasswordReset = null
  accountConfirmed.value = false
  ElMessage.success('已使用主库现有复制账号，无需创建')
}

async function createAccount() {
  if (!wizard.accountUser) {
    ElMessage.warning('请填写复制账号')
    return
  }
  if (needsPassword.value && !wizard.accountPassword) {
    ElMessage.warning('请填写复制账号密码')
    return
  }
  if (!accountConfirmed.value) {
    ElMessage.warning('请勾选「我确认在主库执行」')
    return
  }
  const existing = Boolean(accountCheck.value?.checked && accountCheck.value.exists)
  const existenceUnknown = !accountCheck.value?.checked
  try {
    // 勾选只是前置闸门，真正执行前再确认一次；重置密码会波及所有使用该账号的从库
    await ElMessageBox.confirm(
      resetAccountPassword.value
        ? `将在主库对复制账号 '${wizard.accountUser}'@'${wizard.accountHost}' 执行 ALTER USER 重置密码并补齐授权；使用该账号的已有从库重连后会认证失败。确定执行吗？`
        : existing
          ? `主库已存在复制账号 '${wizard.accountUser}'@'${wizard.accountHost}'，本次仅补齐 REPLICATION SLAVE / REPLICATION CLIENT 授权，密码保持不变。确定执行吗？`
          : existenceUnknown
            ? `无法自动确认主库是否已存在复制账号 '${wizard.accountUser}'@'${wizard.accountHost}'：若已存在仅补齐授权且不改密码，若不存在则使用所填密码创建。确定执行吗？`
            : `将在主库创建复制账号 '${wizard.accountUser}'@'${wizard.accountHost}' 并授予 REPLICATION SLAVE / REPLICATION CLIENT 权限。确定执行吗？`,
      resetAccountPassword.value
        ? '重置复制账号密码'
        : existing
          ? '补齐复制授权'
          : existenceUnknown
            ? '创建或补齐复制授权'
            : '创建复制账号',
      { confirmButtonText: '执行', cancelButtonText: '取消', type: 'warning' }
    )
  } catch {
    return
  }
  accountSubmitting.value = true
  const typedPassword = wizard.accountPassword
  try {
    const result = await createReplAccount(projectStore.currentProjectId, {
      connectionId: wizard.masterConnectionId,
      user: wizard.accountUser,
      password: typedPassword,
      host: wizard.accountHost,
      resetPassword: resetAccountPassword.value
    })
    // 后端只在「显式重置」或「用该密码登录主库验证通过」时才加密保存统一凭据。
    // 仅补授权且密码未验证时，输入值只是猜测，不能当作已保存，否则 Step 4 会拿错误密码去 CHANGE MASTER。
    const passwordSaved =
      Boolean(typedPassword) && (Boolean(result?.passwordReset) || result?.credentialsVerified === true)
    if (passwordSaved) {
      wizard.setPassword(typedPassword)
      wizard.accountPasswordReset = true
    } else {
      wizard.clearWizardPassword()
      wizard.accountPasswordReset = result?.passwordReset === false ? false : null
    }
    wizard.replAccountExists = true
    accountConfirmed.value = false
    // 执行成功后账号必然存在，但保留原探测状态：探测失败时不能冒充“已确认存在”，
    // 否则后续重置提示会错误声称覆盖全部 Host。
    accountCheck.value = {
      checked: Boolean(accountCheck.value?.checked),
      exists: true,
      error: accountCheck.value?.error || null
    }
    if (result?.credentialsVerified !== undefined && result?.credentialsVerified !== null) {
      accountVerifyResult.value = {
        ok: Boolean(result.credentialsVerified),
        matchedHost: result.matchedHost || '',
        error: result.credentialsVerified ? '' : '密码验证失败：请检查密码或来源 Host 是否被 localhost 账号覆盖'
      }
    }
    await loadSavedAccount()
    if (result?.credentialsVerified === false) {
      ElMessage.error('复制账号已授权，但用该密码登录主库失败，未保存统一凭据')
    } else if (result?.passwordReset) {
      ElMessage.success(
        result.replAccountExists === false
          ? '复制账号已创建并设置密码，统一凭据已加密保存'
          : existenceUnknown
            ? '复制账号密码已重置（当前主库账号无法读取 mysql.user，仅重置上方 Host），统一凭据已加密保存'
            : '复制账号密码已重置（含全部 Host），统一凭据已加密保存'
      )
    } else if (result?.replAccountExists) {
      ElMessage.warning(
        passwordSaved
          ? '复制账号已存在，密码未变更，已补齐授权；本次输入的密码已验证并加密保存'
          : '复制账号已存在，密码未变更，已补齐授权'
      )
    } else {
      ElMessage.success('复制账号已创建，统一凭据已加密保存')
    }
  } catch {
    /* 拦截器已提示 */
  } finally {
    accountSubmitting.value = false
  }
}

function selectBranch(branch) {
  wizard.branch = branch
}

// 坐标取自主库当前状态；FILE 与 GTID 一次都取回，展示时按 gtidMode 二选一
async function fetchMasterCoords() {
  if (!wizard.masterConnectionId) {
    ElMessage.warning('请先在 Step 1 选择主库')
    return
  }
  coordsLoading.value = true
  try {
    const data = await getMasterStatus(projectStore.currentProjectId, wizard.masterConnectionId)
    wizard.coords = {
      file: data.file || '',
      position: data.position ?? null,
      gtidExecuted: data.gtidExecuted || '',
      binlogDoDB: data.binlogDoDB || '',
      binlogIgnoreDB: data.binlogIgnoreDB || ''
    }
    if (data.gtidMode) wizard.gtidMode = data.gtidMode === 'ON' ? 'GTID' : 'FILE'
    coordsFetched.value = true
    ElMessage.success('主库坐标已获取')
  } catch {
    /* 拦截器已提示 */
  } finally {
    coordsLoading.value = false
  }
}

function handleSlaveChange() {
  wizard.slaveConfigured = false
  slaveIdConflictFromApi.value = null
  configStepList.value = []
  configSuccess.value = false
  validation.value = null
  pollCount.value = 0
  stopPolling()
}

async function executeConfigure() {
  if (!canExecute.value) return
  try {
    await ElMessageBox.confirm(
      '将先执行 STOP SLAVE 清理旧复制关系，再执行 CHANGE MASTER 并 START SLAVE。确定执行吗？',
      '配置从库',
      { confirmButtonText: '执行', cancelButtonText: '取消', type: 'warning' }
    )
  } catch {
    return
  }
  // 密码留空时后端解密项目统一凭据；仅在既无内存密码也无已保存密文时拦截
  const password = wizard.hasPassword ? wizard.accountPassword : retryPassword.value
  if (!password && !savedAccountHasPassword.value) {
    ElMessage.warning('请输入复制账号密码，或先在 Step 2 保存统一凭据')
    return
  }
  configuring.value = true
  slaveIdConflictFromApi.value = null
  configWarnings.value = []
  try {
    const payload = {
      slaveConnectionId: wizard.slaveConnectionId,
      masterUser: wizard.accountUser
    }
    // 留空表示复用后端密文，避免把空字符串当作“覆盖密码”
    if (password) payload.masterPassword = password
    if (wizard.gtidMode === 'GTID') {
      payload.autoPosition = true
    } else {
      payload.file = wizard.coords.file
      payload.position = wizard.coords.position
    }
    const result = await configureSlave(projectStore.currentProjectId, payload)
    // 后端建连后仍会比对 server_id，ok:false 时把冲突信息落到 Step 4 的红色告警
    if (result && result.ok === false) {
      slaveIdConflictFromApi.value = result
      ElMessage.error(result.message || '配置失败')
      return
    }
    wizard.slaveConfigured = true
    configSuccess.value = false
    await animateProgress()
    configSuccess.value = true
    ElMessage.success('从库配置完成')
    // 可切换性缺口（lower_case_table_names 不一致、log_bin/log_replica_updates 未开等）只提示，不阻断本次配置
    if (result?.warnings?.length) {
      configWarnings.value = result.warnings
      ElMessage.warning(result.warnings.join('；'))
    }
  } catch {
    /* 拦截器已提示 */
  } finally {
    configuring.value = false
  }
}

// 纯前端动画：后端是一次原子调用，这里按固定节奏逐条点亮以说明内部执行了哪些语句
function animateProgress() {
  const titles = ['STOP SLAVE（清除旧复制）', 'CHANGE MASTER TO', 'START SLAVE', '完成']
  configStepList.value = titles.map((title) => ({ title, status: 'pending' }))
  configAnimating.value = true
  return new Promise((resolve) => {
    let index = 0
    const run = () => {
      if (index >= titles.length) {
        configAnimating.value = false
        resolve()
        return
      }
      configStepList.value[index].status = 'running'
      configTimer = window.setTimeout(() => {
        configStepList.value[index].status = 'success'
        index += 1
        run()
      }, 420)
    }
    run()
  })
}

function stopPolling() {
  if (pollTimer) {
    window.clearInterval(pollTimer)
    pollTimer = null
  }
}

async function fetchSlaveStatus(manual = false) {
  if (!wizard.slaveConnectionId) return
  if (!manual) validating.value = true
  // 计数按“尝试次数”累加：从库持续不可达时请求全部失败，若只在成功时累加会无限轮询
  pollCount.value += 1
  try {
    const data = await getWizardSlaveStatus(projectStore.currentProjectId, wizard.slaveConnectionId)
    validation.value = data
  } catch {
    /* 拦截器已提示 */
  } finally {
    validating.value = false
    if (shouldStopPolling()) stopPolling()
  }
}

// 每次查询都累加计数；追平或达到 10 次上限即停止，手动刷新会重置计数重新开始
function shouldStopPolling() {
  return caughtUp.value || pollCount.value >= 10
}

// preserve=true 供手动刷新使用：保留上一轮结果避免整块变空，只重置计数
function startPolling(preserve = false) {
  stopPolling()
  if (!preserve) {
    validation.value = null
    pollCount.value = 0
  }
  fetchSlaveStatus()
  pollTimer = window.setInterval(() => {
    if (pollCount.value >= 10) {
      stopPolling()
      return
    }
    fetchSlaveStatus()
  }, 3000)
}

function manualRefresh() {
  pollCount.value = 0
  startPolling(true)
}

// 已有复制关系时自动带出关系中的主库；阈值沿用后端存储值，无关系时保持默认 5s
async function loadRelationStatus() {
  try {
    const data = await getReplicationStatus(projectStore.currentProjectId)
    relationStatus.value = data || null
    if (data?.threshold !== undefined) threshold.value = data.threshold
    const masterId = data?.master?.connectionId
    if (masterId && !wizard.masterConnectionId && masters.value.some((item) => item.id === masterId)) {
      wizard.masterConnectionId = masterId
    }
  } catch {
    /* 使用默认阈值 */
  }
}

// Status=ok 只表示「关系已建立」；是否追平由监控页实时接口呈现，不写入关系状态
async function finishWizard() {
  completing.value = true
  try {
    await completeWizard(projectStore.currentProjectId, { status: 'ok' })
    wizard.completed = true
    ElMessage.success('复制关系已完成并写入 Status=ok')
    router.push('/replication')
  } catch {
    /* 拦截器已提示 */
  } finally {
    completing.value = false
  }
  stopPolling()
}

// 仅首次进入 Step 5 才启动轮询；从后续步骤回退时立即停，避免后台空转
function nextStep() {
  if (!canNext.value) return
  if (wizard.step < 5) {
    wizard.step += 1
    if (wizard.step === 5) {
      loadRelationStatus()
      startPolling()
    }
  }
}

function prevStep() {
  if (wizard.step > 1) {
    wizard.step -= 1
    if (wizard.step < 5) stopPolling()
  }
}

async function resetWizard() {
  try {
    await ElMessageBox.confirm(
      '重置会清空向导当前进度（包括复制账号密码与会话标记），但不会修改主库/从库的实际配置。确定重置吗？',
      '重置向导',
      { confirmButtonText: '重置', cancelButtonText: '取消', type: 'warning' }
    )
  } catch {
    return
  }
  stopPolling()
  if (configTimer) window.clearTimeout(configTimer)
  wizard.resetAll()
  showRestored.value = false
  coordsFetched.value = false
  validation.value = null
  pollCount.value = 0
  configStepList.value = []
  configSuccess.value = false
  retryPassword.value = ''
  accountConfirmed.value = false
  resetAccountPassword.value = false
  accountCheck.value = null
  accountVerifyResult.value = null
  if (accountCheckTimer) window.clearTimeout(accountCheckTimer)
  await loadConnections()
  ElMessage.success('向导已重置')
}

// 进入 Step 2 才拉 ini 片段并探测账号；离开 Step 5 立刻停止轮询
watch(
  () => wizard.step,
  (step) => {
    if (step === 2) {
      loadIniSnippets()
      scheduleAccountCheck()
    }
    if (step !== 5) stopPolling()
  }
)

onMounted(async () => {
  wizard.init(projectStore.currentProjectId)
  // 已完成的会话没有可恢复进度；再次进入向导按“新增从库/重配从库”从 Step 1 开始。
  if (wizard.completed) wizard.resetAll()
  showRestored.value = wizard.restoredSession
  // 恢复的会话若已有坐标，视为已取过坐标，否则 Step 3 的「下一步」会被误锁
  if (wizard.coords.file || wizard.coords.position || wizard.coords.gtidExecuted) {
    coordsFetched.value = true
  }
  await loadConnections()
  loadRelationStatus()
  // 统一凭据状态决定 Step 4 能否留空复用，进入页面即读取一次
  loadSavedAccount()
  // 恢复会话时片段默认跟随已检测到的复制模式
  if (wizard.gtidMode) iniVariant.value = wizard.gtidMode === 'GTID' ? 'gtid' : 'file'
  if (wizard.step >= 2) loadIniSnippets()
  // 刷新正好停在 Step 2 时补一次账号探测，避免步骤被“创建”锁死
  if (wizard.step === 2) scheduleAccountCheck()
  // 刷新正好落在 Step 5 且有从库时继续自动轮询，用户不必手动点刷新
  if (wizard.step === 5 && wizard.slaveConnectionId) startPolling()
})

onBeforeUnmount(() => {
  stopPolling()
  if (configTimer) window.clearTimeout(configTimer)
  if (accountCheckTimer) window.clearTimeout(accountCheckTimer)
})
</script>

<style scoped>
.project-ref {
  font-family: 'JetBrains Mono', Consolas, monospace;
  color: var(--el-color-primary);
}
.mode-tag {
  margin-left: 8px;
  vertical-align: 1px;
}
.header-actions {
  display: flex;
  gap: 10px;
  flex-wrap: wrap;
}
.wizard-shell {
  overflow: hidden;
}
.wizard-steps {
  padding: 26px 34px 20px;
  border-bottom: 1px solid var(--app-border);
  background: linear-gradient(180deg, var(--app-panel-soft), transparent);
}
.wizard-steps :deep(.el-step__title) {
  font-size: 13px;
  font-weight: 600;
}
.wizard-steps :deep(.el-step__head.is-success) {
  color: #67c23a;
  border-color: #67c23a;
}
.wizard-body {
  padding: 24px 30px 8px;
  min-height: 520px;
}
.step-section {
  max-width: 1120px;
  margin: 0 auto;
}
.step-heading {
  margin-bottom: 20px;
}
.step-heading h3 {
  margin: 0 0 6px;
  font-size: 17px;
  font-weight: 650;
}
.step-heading p {
  margin: 0;
  color: var(--app-text-secondary);
  font-size: 13px;
  line-height: 1.7;
}
.step-toolbar {
  display: flex;
  align-items: center;
  gap: 12px;
  flex-wrap: wrap;
  margin-bottom: 16px;
}
.master-select {
  width: 360px;
  max-width: 100%;
}
.conn-summary {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 10px 14px;
  font-size: 12.5px;
  border-radius: 8px;
  background: var(--app-panel-soft);
  border: 1px solid var(--app-border);
  margin-bottom: 18px;
}
.conn-summary .el-icon {
  color: var(--el-color-primary);
}
.checking-hint {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 18px;
  font-size: 13px;
  color: var(--app-text-secondary);
}
.check-grid {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 12px;
  margin-bottom: 16px;
}
.branch-hint {
  display: flex;
  gap: 9px;
  align-items: flex-start;
  padding: 11px 14px;
  border-radius: 9px;
  background: rgba(64, 158, 255, 0.07);
  border: 1px solid rgba(64, 158, 255, 0.18);
  font-size: 12.5px;
  line-height: 1.7;
  margin-bottom: 14px;
}
.branch-hint .el-icon {
  color: #409eff;
  margin-top: 3px;
}
.branch-hint code,
.existing-guide code,
.guide-content code {
  font-family: 'JetBrains Mono', Consolas, monospace;
  font-size: 11.5px;
  background: var(--app-panel-soft);
  border: 1px solid var(--app-border);
  border-radius: 4px;
  padding: 1px 5px;
}
.issue-alert {
  margin-top: 12px;
}
.issue-list {
  margin: 6px 0 0;
  padding-left: 18px;
  font-size: 12.5px;
  line-height: 1.8;
}
.section-block {
  border: 1px solid var(--app-border);
  border-radius: 12px;
  padding: 18px 20px;
  margin-bottom: 18px;
  background: var(--app-panel);
}
.block-head {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  gap: 14px;
  margin-bottom: 14px;
}
.block-head h4 {
  margin: 0 0 4px;
  font-size: 14px;
  font-weight: 600;
}
.block-head p {
  margin: 0;
  font-size: 12px;
  color: var(--app-text-secondary);
  line-height: 1.6;
}
.code-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 14px;
  margin-bottom: 12px;
}
.code-label {
  font-size: 12px;
  color: var(--app-text-secondary);
  margin-bottom: 6px;
}
.snippet-mode-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 10px;
  margin-bottom: 10px;
}
.snippet-mode-tip {
  font-size: 12px;
  color: var(--app-text-secondary);
}
.snippet-mode-alert {
  margin-bottom: 12px;
}
.repair-hint {
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 12.5px;
  color: var(--app-text-secondary);
  flex-wrap: wrap;
}
.repair-hint .el-icon {
  color: #e6a23c;
}
.account-block {
  margin-top: 4px;
}
.inline-alert {
  margin-bottom: 14px;
}
.account-form {
  display: grid;
  grid-template-columns: 1fr 1fr 1fr;
  gap: 0 16px;
  margin-bottom: 14px;
}
.account-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}
.account-field label {
  font-size: 12.5px;
  font-weight: 500;
}
.reset-password-row {
  display: flex;
  align-items: center;
  gap: 10px;
  flex-wrap: wrap;
  margin-bottom: 12px;
}
.account-actions {
  display: flex;
  align-items: center;
  gap: 12px;
  margin-top: 14px;
}
.account-actions .spacer {
  flex: 1;
}
.security-note {
  display: flex;
  align-items: flex-start;
  gap: 7px;
  margin-top: 12px;
  font-size: 11.5px;
  color: var(--app-text-secondary);
  line-height: 1.7;
}
.security-note .el-icon {
  margin-top: 3px;
  color: #e6a23c;
}
.branch-cards {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 14px;
  margin-bottom: 18px;
}
.branch-card {
  display: flex;
  align-items: flex-start;
  gap: 12px;
  text-align: left;
  padding: 16px 18px;
  border-radius: 11px;
  border: 1px solid var(--app-border);
  background: var(--app-panel);
  cursor: pointer;
  transition: all 0.15s ease;
  color: var(--app-text);
}
.branch-card:hover {
  border-color: var(--el-color-primary-light-5);
}
.branch-card.active {
  border-color: var(--el-color-primary);
  background: rgba(64, 158, 255, 0.05);
  box-shadow: 0 0 0 1px var(--el-color-primary) inset;
}
.radio-dot {
  width: 16px;
  height: 16px;
  border-radius: 50%;
  border: 1.5px solid var(--app-border);
  flex: none;
  margin-top: 3px;
  position: relative;
}
.branch-card.active .radio-dot {
  border-color: var(--el-color-primary);
}
.branch-card.active .radio-dot::after {
  content: '';
  position: absolute;
  inset: 3px;
  border-radius: 50%;
  background: var(--el-color-primary);
}
.branch-card b {
  font-size: 14px;
}
.branch-card p {
  margin: 4px 0 0;
  font-size: 12px;
  color: var(--app-text-secondary);
  line-height: 1.6;
}
.existing-guide {
  margin-bottom: 18px;
}
.danger-box {
  margin-bottom: 14px;
}
.hint-box {
  margin-bottom: 14px;
}
.guide-steps {
  display: flex;
  flex-direction: column;
  gap: 16px;
  margin-bottom: 16px;
  padding-left: 4px;
}
.guide-step {
  display: flex;
  gap: 12px;
}
.guide-index {
  width: 24px;
  height: 24px;
  border-radius: 50%;
  background: rgba(64, 158, 255, 0.12);
  color: var(--el-color-primary);
  font-size: 12px;
  font-weight: 700;
  display: flex;
  align-items: center;
  justify-content: center;
  flex: none;
  margin-top: 1px;
}
.guide-content {
  flex: 1;
  min-width: 0;
}
.guide-content b {
  font-size: 13px;
}
.guide-content p {
  margin: 4px 0 10px;
  font-size: 12.5px;
  color: var(--app-text-secondary);
  line-height: 1.7;
}
.guide-content .note-line {
  margin-top: 8px;
}
.backup-confirm {
  margin-top: 4px;
  font-weight: 500;
}
.coords-panel {
  border: 1px solid var(--app-border);
  border-radius: 12px;
  padding: 18px 20px;
  background: var(--app-panel-soft);
}
.coords-head {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  gap: 14px;
  margin-bottom: 14px;
}
.coords-head h4 {
  margin: 0 0 4px;
  font-size: 14px;
}
.coords-head p {
  margin: 0;
  font-size: 12px;
  color: var(--app-text-secondary);
}
.coords-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 12px;
}
.coords-grid .gtid-card {
  grid-column: 1 / -1;
}
.binlog-filter {
  display: flex;
  flex-wrap: wrap;
  gap: 6px 8px;
  margin-top: 12px;
  font-size: 12px;
}
.hint-box .el-icon {
  color: #409eff;
  margin-top: 3px;
  flex: none;
}
.password-block {
  border: 1px solid rgba(230, 162, 60, 0.3);
  background: rgba(230, 162, 60, 0.07);
  border-radius: 10px;
  padding: 14px 16px;
  margin-bottom: 16px;
}
.password-block h4 {
  margin: 0 0 4px;
  font-size: 13.5px;
}
.password-block p {
  margin: 0 0 10px;
  font-size: 12px;
}
.password-input {
  max-width: 380px;
}
.password-hint {
  align-items: center;
}
.small-text {
  font-size: 12px;
}
.execute-bar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  padding: 14px 18px;
  border-radius: 10px;
  border: 1px solid var(--app-border);
  background: var(--app-panel-soft);
  margin-bottom: 16px;
}
.execute-info {
  font-size: 12.5px;
}
.config-progress {
  padding: 16px 18px;
  border: 1px solid var(--app-border);
  border-radius: 10px;
  margin-bottom: 16px;
}
.progress-title {
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 13px;
  font-weight: 600;
  margin-bottom: 14px;
}
.progress-steps {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px 0;
}
.progress-step {
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 12.5px;
  color: var(--app-text-secondary);
  position: relative;
  padding-right: 26px;
}
.progress-icon {
  width: 21px;
  height: 21px;
  border-radius: 50%;
  border: 1px solid var(--app-border);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  font-size: 11px;
  flex: none;
}
.progress-step.success {
  color: #67c23a;
}
.progress-step.success .progress-icon {
  background: #67c23a;
  border-color: #67c23a;
  color: #fff;
}
.progress-step.running {
  color: var(--el-color-primary);
}
.progress-step.running .progress-icon {
  border-color: var(--el-color-primary);
  color: var(--el-color-primary);
}
.progress-line {
  width: 14px;
  height: 1px;
  background: var(--app-border);
  margin-left: 8px;
}
.validation-toolbar {
  display: flex;
  align-items: center;
  gap: 14px;
  flex-wrap: wrap;
  padding: 12px 16px;
  border-radius: 10px;
  background: var(--app-panel-soft);
  border: 1px solid var(--app-border);
  margin-bottom: 16px;
}
.slave-summary {
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 13px;
  font-weight: 600;
}
.slave-summary .el-icon {
  color: var(--el-color-primary);
}
.slave-summary .text-muted {
  font-weight: 400;
  font-size: 12px;
}
.validation-toolbar .spacer {
  flex: 1;
}
.poll-status {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: var(--app-text-secondary);
}
.metric-row {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 12px;
  margin-bottom: 16px;
}
.metric-row.is-gtid {
  grid-template-columns: repeat(3, minmax(0, 1fr));
}
.metric-row.is-gtid > :nth-child(4),
.metric-row.is-gtid > :nth-child(5) {
  grid-column: span 3;
}
.validation-result {
  margin-top: 4px;
}
.result-line {
  display: flex;
  align-items: center;
  gap: 14px;
  flex-wrap: wrap;
  margin-top: 6px;
  font-size: 12.5px;
}
.error-panel {
  border: 1px solid rgba(245, 108, 108, 0.35);
  background: rgba(245, 108, 108, 0.06);
  border-radius: 10px;
  padding: 16px 18px;
  margin-bottom: 16px;
}
.error-title {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 13.5px;
  font-weight: 600;
  color: #f56c6c;
  margin-bottom: 12px;
}
.error-grid {
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.error-item {
  display: flex;
  gap: 10px;
  flex-wrap: wrap;
  font-size: 12px;
}
.error-label {
  color: var(--app-text-secondary);
  min-width: 200px;
}
.error-value {
  color: var(--app-text);
  word-break: break-all;
}
.fix-table {
  margin-bottom: 18px;
}
.fix-title {
  font-size: 13px;
  font-weight: 600;
  margin-bottom: 8px;
}
.result-actions {
  display: flex;
  gap: 10px;
  justify-content: flex-end;
}
.mini-empty {
  padding: 30px;
  text-align: center;
  color: var(--app-text-secondary);
  font-size: 13px;
}
.wizard-footer {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 14px;
  padding: 16px 30px;
  border-top: 1px solid var(--app-border);
  background: var(--app-panel-soft);
}
.footer-right {
  display: flex;
  align-items: center;
  gap: 14px;
}
.step-indicator {
  font-size: 12px;
  color: var(--app-text-secondary);
}
.empty-block.compact {
  padding: 36px 16px;
}
@media (max-width: 1000px) {
  .check-grid,
  .code-grid,
  .account-form {
    grid-template-columns: 1fr;
  }
  .branch-cards {
    grid-template-columns: 1fr;
  }
  .metric-row,
  .metric-row.is-gtid {
    grid-template-columns: 1fr;
  }
  .metric-row.is-gtid > :nth-child(4),
  .metric-row.is-gtid > :nth-child(5) {
    grid-column: auto;
  }
  .coords-grid {
    grid-template-columns: 1fr;
  }
  .coords-grid .gtid-card {
    grid-column: auto;
  }
}
@media (max-width: 720px) {
  .wizard-body {
    padding: 18px 14px 6px;
  }
  .wizard-footer {
    padding: 14px;
  }
  .wizard-steps {
    padding: 18px 8px 14px;
  }
  .master-select {
    width: 100%;
  }
}
</style>
