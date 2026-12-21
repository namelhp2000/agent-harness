import type { ClientRequest, IncomingMessage, ServerResponse } from 'node:http'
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

/** 已建立的上游请求，按浏览器请求索引：客户端断开时用来主动销毁，避免继续写已关闭的 socket。 */
const upstreamOf = new WeakMap<IncomingMessage, ClientRequest>()

/** SSE 链路错误只打印一行（带地址与恢复方式），不隐藏失败。 */
function logStreamFailure(label: string, error: Error) {
  const now = Date.now()
  if (now - lastProxyHintAt <= 5000) return
  lastProxyHintAt = now
  console.error(`\n[vite] ${label}：${(error as NodeJS.ErrnoException).code || error.message}（${apiTarget}）\n`)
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
          proxy.on('proxyReq', (proxyReq, req) => {
            upstreamOf.set(req, proxyReq)
            // 对话是长连接：不设超时，关掉 Nagle，避免把长流当成“空闲请求”或攒包。
            proxyReq.setTimeout(0)
            proxyReq.socket?.setNoDelay(true)
            proxyReq.socket?.setKeepAlive(true, 30000)
          })
          proxy.on('proxyRes', (proxyRes, req, res) => {
            const contentType = String(proxyRes.headers['content-type'] || '')
            if (!contentType.startsWith('text/event-stream')) return
            // SSE：立刻把响应头交给浏览器，并关闭代理侧读写超时。
            if (!res.headersSent) res.flushHeaders()
            res.setTimeout(0)
            res.socket?.setNoDelay(true)
            res.socket?.setKeepAlive(true, 30000)
            const dropUpstream = () => {
              if (!proxyRes.complete) proxyRes.destroy()
              upstreamOf.get(req)?.destroy()
            }
            // 浏览器刷新/切走/点停止 → 立即断开上游，后端才能收到 RequestAborted 取消本轮 Agent。
            res.on('close', dropUpstream)
            // 两端的 error 必须有监听器：否则写已关闭 socket 会变成未捕获错误，直接把 Node 进程带崩。
            res.on('error', (error) => { dropUpstream(); logStreamFailure('SSE 响应写入失败', error) })
            proxyRes.on('error', (error) => {
              dropUpstream()
              if (!res.writableEnded) res.destroy()
              logStreamFailure('SSE 上游中断', error)
            })
          })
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
