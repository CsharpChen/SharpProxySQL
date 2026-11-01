<!--
  登录页（/login）：管理员账号登录控制台的唯一入口。
  数据来源：POST /api/auth/login（auth store 保存 JWT），账号为 AdminUsers 体系，与代理连接账号（Users）无关。
  关键交互：必填校验、loading 防重复提交、redirect 登录后回跳、失败统一提示不区分账号/密码（防枚举）、明暗主题切换。
-->
<template>
  <div class="login-page">
    <div class="bg-grid" />
    <div class="blob blob-1" />
    <div class="blob blob-2" />
    <div class="blob blob-3" />

    <div class="theme-toggle">
      <el-button text circle @click="themeStore.toggle()">
        <el-icon :size="18">
          <Sunny v-if="themeStore.current === 'dark'" />
          <Moon v-else />
        </el-icon>
      </el-button>
    </div>

    <div class="login-card">
      <div class="brand-row">
        <div class="logo">
          <span>S</span>
          <i />
        </div>
        <div class="brand-copy">
          <h1>SharpProxySQL</h1>
          <p>MySQL 主从复制 · 读写分离管理控制台</p>
        </div>
      </div>

      <div class="login-title">登录控制台</div>
      <div class="login-sub">管理项目、连接、复制关系与读写分离策略</div>

      <el-form ref="formRef" :model="form" :rules="rules" class="login-form" @submit.prevent>
        <el-form-item prop="username">
          <el-input
            v-model="form.username"
            size="large"
            placeholder="用户名"
            :prefix-icon="User"
            autocomplete="username"
            @keyup.enter="handleLogin"
          />
        </el-form-item>
        <el-form-item prop="password">
          <el-input
            v-model="form.password"
            size="large"
            type="password"
            show-password
            placeholder="密码"
            :prefix-icon="Lock"
            autocomplete="current-password"
            @keyup.enter="handleLogin"
          />
        </el-form-item>

        <el-button type="primary" size="large" class="submit-btn" :loading="loading" @click="handleLogin">
          登 录
        </el-button>
      </el-form>

      <!-- 开发环境提示：生产构建下管理员密码为随机生成并写入 secrets/initial-admin.txt -->
      <div v-if="isDev" class="demo-tip">
        <el-icon><InfoFilled /></el-icon>
        <span>开发环境默认管理员：<b class="mono">admin</b> / <b class="mono">admin123</b></span>
      </div>

      <div class="login-meta">
        <span>SharpProxySQL Console</span>
        <span>v1.0.0</span>
      </div>
    </div>

    <div class="login-footer">
      <span class="dot" />
      基于 MySQL 协议代理 · 配置存储于本地 SQLite
    </div>
  </div>
</template>

<script setup>
import { reactive, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { InfoFilled, Lock, Moon, Sunny, User } from '@element-plus/icons-vue'
import { useAuthStore } from '@/stores/auth'
import { useThemeStore } from '@/stores/theme'

const router = useRouter()
const route = useRoute()
const authStore = useAuthStore()
const themeStore = useThemeStore()

const formRef = ref(null)
const loading = ref(false)
// 仅开发环境预填固定弱口令（后端 Development 分支才会创建 admin/admin123）；
// 生产构建不预填、不提示，避免把默认凭据暴露给所有访问者。
const isDev = import.meta.env.DEV
const form = reactive({
  username: isDev ? 'admin' : '',
  password: isDev ? 'admin123' : ''
})

// 仅做必填占位校验：账号不存在、已停用、密码错误都由后端统一返回 401，前端不区分
const rules = {
  username: [{ required: true, message: '请输入用户名', trigger: 'blur' }],
  password: [{ required: true, message: '请输入密码', trigger: 'blur' }]
}

// validate() 失败会 reject，这里直接 return 交由表单标红；登录中锁定按钮防止重复提交
// redirect 只接受字符串路径并排除 /login，避免登录后回跳自身
async function handleLogin() {
  if (loading.value) return
  try {
    await formRef.value.validate()
  } catch {
    return
  }
  loading.value = true
  try {
    await authStore.login({ username: form.username, password: form.password })
    ElMessage.success('登录成功')
    const redirect = typeof route.query.redirect === 'string' ? route.query.redirect : ''
    await router.replace(redirect && redirect !== '/login' ? redirect : '/dashboard')
  } catch {
    /* 拦截器已提示 */
  } finally {
    loading.value = false
  }
}
</script>

<style scoped>
.login-page {
  min-height: 100vh;
  display: flex;
  align-items: center;
  justify-content: center;
  position: relative;
  overflow: hidden;
  background:
    radial-gradient(circle at 15% 20%, rgba(56, 189, 248, 0.2), transparent 45%),
    radial-gradient(circle at 85% 80%, rgba(99, 102, 241, 0.22), transparent 45%),
    linear-gradient(160deg, #07111f 0%, #0b1a2e 48%, #0a1526 100%);
  padding: 24px;
}
.bg-grid {
  position: absolute;
  inset: 0;
  background-image:
    linear-gradient(rgba(148, 163, 184, 0.07) 1px, transparent 1px),
    linear-gradient(90deg, rgba(148, 163, 184, 0.07) 1px, transparent 1px);
  background-size: 42px 42px;
  mask-image: radial-gradient(circle at center, #000 20%, transparent 75%);
}
.blob {
  position: absolute;
  border-radius: 50%;
  filter: blur(70px);
  opacity: 0.55;
}
.blob-1 {
  width: 380px;
  height: 380px;
  background: rgba(64, 158, 255, 0.3);
  top: -100px;
  left: -80px;
}
.blob-2 {
  width: 320px;
  height: 320px;
  background: rgba(99, 102, 241, 0.28);
  bottom: -90px;
  right: -60px;
}
.blob-3 {
  width: 240px;
  height: 240px;
  background: rgba(103, 194, 58, 0.14);
  bottom: 40%;
  left: 60%;
}
.theme-toggle {
  position: absolute;
  top: 20px;
  right: 24px;
  z-index: 3;
  color: #cbd5e1;
}
.theme-toggle :deep(.el-button) {
  color: #cbd5e1;
}
.login-card {
  position: relative;
  z-index: 2;
  width: 430px;
  max-width: 100%;
  padding: 32px 34px 22px;
  border-radius: 18px;
  background: rgba(15, 28, 46, 0.82);
  border: 1px solid rgba(148, 163, 184, 0.2);
  box-shadow: 0 30px 80px rgba(2, 8, 20, 0.6), inset 0 1px 0 rgba(255, 255, 255, 0.06);
  backdrop-filter: blur(22px);
  color: #e5edf7;
}
.brand-row {
  display: flex;
  align-items: center;
  gap: 12px;
}
.logo {
  width: 46px;
  height: 46px;
  border-radius: 13px;
  background: linear-gradient(135deg, #409eff, #337ecc);
  display: flex;
  align-items: center;
  justify-content: center;
  font-size: 24px;
  font-weight: 800;
  color: #fff;
  position: relative;
  box-shadow: 0 8px 24px rgba(64, 158, 255, 0.35);
  flex: none;
}
.logo i {
  position: absolute;
  right: -2px;
  bottom: -2px;
  width: 12px;
  height: 12px;
  border-radius: 50%;
  background: #67c23a;
  border: 2px solid #0f1c2e;
}
.brand-copy h1 {
  margin: 0;
  font-size: 20px;
  letter-spacing: 0.3px;
}
.brand-copy p {
  margin: 4px 0 0;
  font-size: 11.5px;
  color: #8fa3bd;
  letter-spacing: 0.2px;
}
.login-title {
  margin-top: 28px;
  font-size: 17px;
  font-weight: 600;
}
.login-sub {
  margin-top: 6px;
  font-size: 12.5px;
  color: #8fa3bd;
}
.login-form {
  margin-top: 22px;
}
.login-form :deep(.el-input__wrapper) {
  background: rgba(9, 20, 35, 0.7);
  box-shadow: 0 0 0 1px rgba(148, 163, 184, 0.2) inset;
}
.login-form :deep(.el-input__wrapper.is-focus) {
  box-shadow: 0 0 0 1px #409eff inset;
}
.login-form :deep(.el-input__inner) {
  color: #e5edf7;
}
.login-form :deep(.el-input__inner::placeholder) {
  color: #64748b;
}
.login-form :deep(.el-form-item) {
  margin-bottom: 16px;
}
.submit-btn {
  width: 100%;
  margin-top: 6px;
  height: 44px;
  font-weight: 600;
  letter-spacing: 2px;
  background: linear-gradient(135deg, #409eff, #2f7fd1);
  border: none;
  box-shadow: 0 10px 24px rgba(64, 158, 255, 0.3);
}
.demo-tip {
  margin-top: 18px;
  display: flex;
  align-items: center;
  gap: 7px;
  padding: 9px 11px;
  border-radius: 8px;
  background: rgba(64, 158, 255, 0.1);
  border: 1px solid rgba(64, 158, 255, 0.2);
  font-size: 12px;
  color: #b7c8dd;
}
.demo-tip b {
  color: #7cc0ff;
  font-weight: 600;
}
.login-meta {
  display: flex;
  justify-content: space-between;
  margin-top: 20px;
  padding-top: 14px;
  border-top: 1px solid rgba(148, 163, 184, 0.14);
  font-size: 11px;
  color: #64748b;
  letter-spacing: 0.3px;
}
.login-footer {
  position: absolute;
  bottom: 22px;
  z-index: 2;
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 11.5px;
  color: #64748b;
}
.login-footer .dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: #67c23a;
  box-shadow: 0 0 0 3px rgba(103, 194, 58, 0.16);
}
@media (max-width: 520px) {
  .login-card {
    padding: 26px 22px 18px;
  }
}
</style>
