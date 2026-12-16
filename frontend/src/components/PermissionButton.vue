<script setup lang="ts">
import { computed } from 'vue'
import { can } from '../auth'

defineOptions({ inheritAttrs: false })

const props = defineProps<{ code?: string; hint?: string; disabled?: boolean }>()

const allowed = computed(() => can(props.code))
const reason = computed(() => `当前账号无权限：${props.code}${props.hint ? `（${props.hint}）` : ''}`)
</script>

<template>
  <el-tooltip :disabled="allowed" :content="reason" placement="top" :show-after="120">
    <span class="perm-btn">
      <el-button v-bind="$attrs" :disabled="props.disabled || !allowed">
        <slot />
      </el-button>
    </span>
  </el-tooltip>
</template>

<style scoped>
.perm-btn { display: inline-flex; }
</style>
