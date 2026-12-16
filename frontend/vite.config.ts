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
  },
})
