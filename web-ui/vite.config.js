import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
// https://vite.dev/config/
export default defineConfig({
    plugins: [react()],
    server: {
        port: 5173,
        proxy: {
            // Management service (same-origin in production, proxied here for dev)
            '/api': { target: 'http://localhost:3200', changeOrigin: true },
            '/thumbs': { target: 'http://localhost:3200', changeOrigin: true },
        },
    },
});
