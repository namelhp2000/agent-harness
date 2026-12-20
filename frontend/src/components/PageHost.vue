<script setup lang="ts">
import { computed } from 'vue'
import { buildRoutes } from '../router'
import type { MenuNode } from '../types'
import type { TabItem } from '../tabs'
import ConfigCenter from './ConfigCenter.vue'
import DictAdmin from './DictAdmin.vue'
import HomeView from './HomeView.vue'
import LogCenterView from './LogCenterView.vue'
import MenuAdmin from './MenuAdmin.vue'
import NotificationAdmin from './NotificationAdmin.vue'
import ParamAdmin from './ParamAdmin.vue'
import ProfileView from './ProfileView.vue'
import RoleAdmin from './RoleAdmin.vue'
import SystemView from './SystemView.vue'
import TeamCenter from './TeamCenter.vue'
import UserAdmin from './UserAdmin.vue'

/**
 * 页面宿主：把菜单页按页签常驻挂载。
 * - 懒挂载：页签第一次被激活时才创建组件，未打开过的页面不会发请求；
 * - 切换用 v-show 隐藏，表单/筛选/分页/滚动位置保留，不做 DOM 重建；
 * - 关闭页签即从 `tabs` 移除，组件随之销毁（缓存不会跨关闭泄漏）；
 * - `epochs` 变化时重建组件，用于「刷新当前页签」。
 * 业务页面本身不改动，全部由这里按 component 名分发。
 */
const props = defineProps<{
  tabs: TabItem[]
  activeKey: string
  models: string[]
  epochs: Record<string, number>
}>()

const emit = defineEmits<{
  (event: 'navigate', path: string): void
  (event: 'continue-session', id: string): void
  (event: 'open-notifications'): void
  (event: 'changed'): void
  (event: 'users-changed'): void
}>()

const pageMap = computed(() => {
  const map = new Map<string, MenuNode>()
  for (const route of buildRoutes()) map.set(route.path, route.page)
  return map
})

function pageOf(tab: TabItem): MenuNode | null {
  return pageMap.value.get(tab.key) || null
}

/** 配置中心同一组件承载多个页签，需要把 /config/xxx 的末段作为内部 tab。 */
function configTabOf(tab: TabItem): string {
  return tab.key.split('/').filter(Boolean).pop() || ''
}
</script>

<template>
  <div class="page-host">
    <div
      v-for="tab in props.tabs" :key="`${tab.key}#${props.epochs[tab.key] || 0}`"
      v-show="tab.key === props.activeKey" class="page-slot" :data-tab-key="tab.key"
    >
      <HomeView
        v-if="pageOf(tab)?.component === 'home'"
        @navigate="emit('navigate', $event)"
        @continue-session="emit('continue-session', $event)"
        @open-notifications="emit('open-notifications')"
      />
      <DictAdmin
        v-else-if="pageOf(tab)?.code === 'config.dicts'" inline :model-value="true"
      />
      <ParamAdmin
        v-else-if="pageOf(tab)?.code === 'config.params'" inline :model-value="true"
      />
      <TeamCenter
        v-else-if="pageOf(tab)?.component === 'teams'" inline
      />
      <ConfigCenter
        v-else-if="pageOf(tab)?.component === 'config'" inline :model-value="true"
        :tab="configTabOf(tab)" :models="props.models" @changed="emit('changed')"
      />
      <UserAdmin
        v-else-if="pageOf(tab)?.component === 'users'" inline :model-value="true"
        @changed="emit('users-changed')"
      />
      <MenuAdmin v-else-if="pageOf(tab)?.component === 'menus'" />
      <RoleAdmin v-else-if="pageOf(tab)?.component === 'roles'" inline :model-value="true" />
      <ProfileView v-else-if="pageOf(tab)?.component === 'profile'" inline :model-value="true" />
      <SystemView v-else-if="pageOf(tab)?.component === 'maintenance'" inline :model-value="true" />
      <LogCenterView v-else-if="pageOf(tab)?.component === 'logs'" inline :model-value="true" />
      <NotificationAdmin v-else-if="pageOf(tab)?.component === 'notices'" inline :model-value="true" />
      <div v-else class="empty-page">
        <p>当前账号没有可访问的页面，请联系管理员分配角色。</p>
      </div>
    </div>
  </div>
</template>
