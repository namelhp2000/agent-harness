import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'

// 开发态：Vite 提供页面，/api 代理到 dotnet Web（默认 5170）。
// 生产态：构建到 Web 项目的 wwwroot，由 ASP.NET Core 静态托管。
export default defineConfig({
  plugins: [vue()],
  server: {
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': {
        target: process.env.HARNESS_API_TARGET || 'http://localhost:5170',
        changeOrigin: true,
      },
    },
  },
  build: {
    outDir: '../src/AgentHarness.Web/wwwroot',
    emptyOutDir: true,
    // 拆出第三方依赖，避免单个入口包过大触发 rollup 体积告警，并让浏览器缓存更稳定。
    // element-plus 全量组件约 960KB（gzip 310KB），已单独成块；阈值按实际体积显式设定，
    // 避免默认 500KB 提示掩盖真正的入口包膨胀。
    chunkSizeWarningLimit: 1024,
    rollupOptions: {
      output: {
        manualChunks: {
          vue: ['vue'],
          'element-plus': ['element-plus', '@element-plus/icons-vue'],
          markdown: ['markdown-it', 'highlight.js'],
        },
      },
    },
  },
})
