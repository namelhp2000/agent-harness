<script setup lang="ts">
import { computed, reactive, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { Lock, User } from '@element-plus/icons-vue'
import { auth, changePassword, login } from '../auth'
import { ApiError } from '../api'

const loading = ref(false)
const mode = computed(() => (auth.token && auth.mustChangePassword ? 'change' : 'login'))
const form = reactive({ username: '', password: '' })
const changeForm = reactive({ currentPassword: '', newPassword: '', confirmPassword: '' })

async function submitLogin() {
  if (!form.username.trim() || !form.password) {
    ElMessage.warning('请输入用户名与密码')
    return
  }
  loading.value = true
  try {
    await login(form.username.trim(), form.password)
    if (!auth.mustChangePassword) ElMessage.success('登录成功')
    else ElMessage.warning('首次登录请先修改密码')
  } catch (error) {
    fail(error)
  } finally {
    loading.value = false
  }
}

async function submitChange() {
  if (!changeForm.currentPassword || !changeForm.newPassword) {
    ElMessage.warning('请填写当前密码与新密码')
    return
  }
  if (changeForm.newPassword !== changeForm.confirmPassword) {
    ElMessage.warning('两次输入的新密码不一致')
    return
  }
  loading.value = true
  try {
    await changePassword(changeForm.currentPassword, changeForm.newPassword)
    ElMessage.success('密码已修改，正在进入控制台')
  } catch (error) {
    fail(error)
  } finally {
    loading.value = false
  }
}

function fail(error: unknown) {
  if (error instanceof ApiError) ElMessage.error(error.message)
  else if (error instanceof Error) ElMessage.error(error.message)
  else ElMessage.error(String(error))
}
</script>

<template>
  <div class="login-shell">
    <div class="login-card">
      <div class="login-brand">
        <div class="brand-mark">AH</div>
        <div>
          <h1>Agent Harness</h1>
          <p>{{ mode === 'change' ? '首次登录必须修改初始密码' : '登录以进入智能体控制台' }}</p>
        </div>
      </div>

      <form v-if="mode === 'login'" class="login-form" @submit.prevent="submitLogin">
        <label>
          <span>用户名</span>
          <el-input v-model="form.username" size="large" placeholder="用户名" :prefix-icon="User" autocomplete="username" />
        </label>
        <label>
          <span>密码</span>
          <el-input
            v-model="form.password" size="large" type="password" show-password
            placeholder="密码" :prefix-icon="Lock" autocomplete="current-password"
            @keydown.enter.prevent="submitLogin"
          />
        </label>
        <el-button type="primary" size="large" :loading="loading" native-type="submit" style="width: 100%">
          登录
        </el-button>
        <p class="login-hint">初始管理员为 admin；密码由 HARNESS_ADMIN_PASSWORD 指定或见 .harness/initial-admin-password.txt。</p>
      </form>

      <form v-else class="login-form" @submit.prevent="submitChange">
        <label>
          <span>当前密码</span>
          <el-input v-model="changeForm.currentPassword" size="large" type="password" show-password placeholder="初始密码" />
        </label>
        <label>
          <span>新密码</span>
          <el-input v-model="changeForm.newPassword" size="large" type="password" show-password placeholder="至少 8 位，含字母与数字" />
        </label>
        <label>
          <span>确认新密码</span>
          <el-input v-model="changeForm.confirmPassword" size="large" type="password" show-password placeholder="再次输入新密码" />
        </label>
        <el-button type="primary" size="large" :loading="loading" native-type="submit" style="width: 100%">
          修改密码并进入
        </el-button>
      </form>

      <div class="login-foot">JWT · RBAC · 权限码驱动菜单与按钮</div>
    </div>
  </div>
</template>

<style scoped>
.login-shell {
  min-height: 100vh;
  display: grid;
  place-items: center;
  background:
    radial-gradient(900px 500px at 15% 10%, rgba(109, 124, 255, 0.18), transparent 60%),
    radial-gradient(800px 500px at 90% 90%, rgba(34, 211, 238, 0.12), transparent 60%),
    var(--bg);
  padding: 24px;
}
.login-card {
  width: min(420px, 100%);
  background: var(--surface-solid);
  border: 1px solid rgba(148, 163, 184, 0.18);
  border-radius: 18px;
  padding: 28px;
  box-shadow: var(--shadow-lg);
}
.login-brand { display: flex; gap: 14px; align-items: center; margin-bottom: 22px; }
.login-brand h1 { margin: 0; font-size: 20px; color: var(--text); }
.login-brand p { margin: 4px 0 0; font-size: 12px; color: var(--muted); }
.login-form { display: grid; gap: 14px; }
.login-form label { display: grid; gap: 6px; font-size: 12px; color: var(--text-soft); }
.login-hint { margin: 2px 0 0; font-size: 11px; line-height: 1.6; color: var(--muted); }
.login-foot { margin-top: 20px; text-align: center; font-size: 11px; color: var(--muted-2); letter-spacing: 0.08em; }
</style>
