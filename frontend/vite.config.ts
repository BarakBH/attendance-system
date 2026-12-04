import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// The SPA and the API share one origin: in development Vite proxies /api to the ASP.NET Core API,
// so cookies stay first-party (SameSite=Strict) and no CORS policy is required.
const apiTarget = process.env.API_URL ?? 'http://localhost:5080'

export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': { target: apiTarget, changeOrigin: false },
      '/health': { target: apiTarget, changeOrigin: false },
    },
  },
})
