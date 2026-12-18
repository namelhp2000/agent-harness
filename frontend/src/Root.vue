<script setup lang="ts">
import { onMounted } from 'vue'
import { auth, bootstrap } from './auth'
import LoginView from './components/LoginView.vue'
import App from './App.vue'

onMounted(bootstrap)
</script>

<template>
  <div v-if="!auth.ready" class="boot-screen">
    <div class="boot-spinner" />
    <span>正在校验登录状态…</span>
  </div>
  <LoginView v-else-if="!auth.token || auth.mustChangePassword" />
  <App v-else />
</template>

<style scoped>
.boot-screen {
  min-height: 100vh;
  display: grid;
  place-items: center;
  gap: 12px;
  background: var(--bg);
  color: var(--muted);
  font-size: 13px;
}
.boot-spinner {
  width: 26px;
  height: 26px;
  border-radius: 50%;
  border: 2px solid rgba(148, 163, 184, 0.25);
  border-top-color: var(--accent);
  animation: spin 0.8s linear infinite;
}
@keyframes spin { to { transform: rotate(360deg); } }
</style>
