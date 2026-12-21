import type { IncomingMessage, ServerResponse } from 'node:http'
import type { Socket } from 'node:net'
import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'

// 开发态：Vite 提供页面，/api 代理到 dotnet Web（默认 5170）。
// 生产态：构建到 Web 项目的 wwwroot，由 ASP.NET Core 静态托管。
//
// 目标固定用 127.0.0.1 而不是 localhost：Windows 上 localhost 会先解析成 ::1，
// 而 Kestrel 默认只监听 IPv4 的 0.0.0.0:5170，Node 的双栈重试会报
// AggregateError [ECONNREFUSED]（internalConnectMultiple），开发服务器随之中断。
const apiTarget = process.env.HARNESS_API_TARGET || 'http://127.0.0.1:5170'
/** 代理失败提示节流：一次页面加载会并发多个 /api 请求，只提示一次。 */
let lastProxyHintAt = 0

/**
 * 后端未启动时的兜底：返回可读的 502 JSON，并给出一次性启动提示。
 * 不做静默吞错——错误原因、目标地址与恢复方式都会打印到终端。
 */
function onProxyError(error: Error, _request: IncomingMessage, response: ServerResponse | Socket) {
  const now = Date.now()
  if (now - lastProxyHintAt > 5000) {
    lastProxyHintAt = now
    console.error(
      `\n[vite] /api 代理失败：${apiTarget} 不可达（${(error as NodeJS.ErrnoException).code || error.message}）\n` +
      '       请先启动后端：dotnet run --project src/AgentHarness.Web\n' +
      '       后端不在该地址时，用进程环境变量 HARNESS_API_TARGET 覆盖。\n',
    )
  }
  if ('writeHead' in response && !response.headersSent && !response.writableEnded) {
    const body = JSON.stringify({
      error: `后端未启动或不可达（${apiTarget}）：请先启动 dotnet Web，或用 HARNESS_API_TARGET 指定地址。`,
      code: 'BACKEND_UNREACHABLE',
    })
    response.writeHead(502, {
      'Content-Type': 'application/json; charset=utf-8',
      'Content-Length': Buffer.byteLength(body),
    })
    response.end(body)
  }
}

export default defineConfig({
  plugins: [vue()],
  server: {
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': {
        target: apiTarget,
        changeOrigin: true,
        configure: (proxy) => {
          proxy.on('error', onProxyError)
        },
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
