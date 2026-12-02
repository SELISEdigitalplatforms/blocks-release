import tailwindcss from "@tailwindcss/vite";
import react from "@vitejs/plugin-react";
import fs from "fs";
import https from "node:https";
// import { get } from "http";
import path from "path";
import { defineConfig, loadEnv, type ProxyOptions } from "vite";

// HTTPS is driven solely by the machine env vars RELEASE_SSL_CERT / RELEASE_SSL_KEY.
// If either is unset/empty, or the file it points to is missing, fall back to HTTP (no throw).
function getHttpsConfig(): false | { key: Buffer; cert: Buffer } {
  const certPath = process.env.RELEASE_SSL_CERT;
  const keyPath = process.env.RELEASE_SSL_KEY;

  if (!certPath || !keyPath) {
    console.error("[vite] RELEASE_SSL_CERT / RELEASE_SSL_KEY not set - serving over HTTP.");
    return false;
  }

  const resolvedCertPath = path.resolve(__dirname, certPath);
  const resolvedKeyPath = path.resolve(__dirname, keyPath);

  if (!fs.existsSync(resolvedCertPath) || !fs.existsSync(resolvedKeyPath)) {
    console.error(
      `[vite] SSL cert files not found (cert: ${resolvedCertPath}, key: ${resolvedKeyPath}) - serving over HTTP.`,
    );
    return false;
  }

  return {
    key: fs.readFileSync(resolvedKeyPath),
    cert: fs.readFileSync(resolvedCertPath),
  };
}

// Keep TLS and Host headers pointed at the remote API when /etc/hosts maps
// the frontend hostname to this machine.
function pinProxyTargetIp(proxy: Record<string, ProxyOptions>, targetUrl: string, ip: string) {
  if (!ip) return proxy;
  const agent = new https.Agent({
    lookup: (_host, options, callback) =>
      options.all ? callback(null, [{ address: ip, family: 4 }]) : callback(null, ip, 4),
  });
  for (const entry of Object.values(proxy)) {
    if (entry.target === targetUrl) Object.assign(entry, { agent });
  }
  return proxy;
}

export default defineConfig(({ mode }) => {
  const env = loadEnv(mode, __dirname, "BLOCKS_");
  const proxyTarget = env.BLOCKS_API_BASE_URL;
  const idpProxyTarget = env.BLOCKS_IDP_BASE_URL;
  const osProxyTarget = env.BLOCKS_OS_BASE_URL;
  const devHost = env.BLOCKS_DEV_HOST || true;
  const httpsConfig = getHttpsConfig();
  getHttpsConfig();
  return {
    envPrefix: ["BLOCKS_"],
    plugins: [react(), tailwindcss()],
    resolve: {
      // Linked shared UI builds must use the host's React and state contexts.
      dedupe: [
        "react",
        "react-dom",
        "react-router",
        "@tanstack/react-query",
        "@tanstack/query-core",
        "nuqs",
        "zustand",
      ],
      alias: {
        "@": path.resolve(__dirname, "./app"),
        "@blocks-idp": path.resolve(__dirname, "./app/cross-modules/idp"),
        "@blocks-lmt": path.resolve(__dirname, "./app/cross-modules/lmt"),
        "@blocks-storage": path.resolve(__dirname, "./app/cross-modules/storage"),
        "@blocks-communication": path.resolve(__dirname, "./app/cross-modules/communication"),
        "@blocks-identifier": path.resolve(__dirname, "./app/cross-modules/identifier"),
        "@blocks-localization": path.resolve(__dirname, "./app/cross-modules/localization"),
        "@blocks-utilities": path.resolve(__dirname, "./app/cross-modules/utilities"),
        "@blocks-ai": path.resolve(__dirname, "./app/cross-modules/ai"),
        "@blocks-deployment": path.resolve(__dirname, "./app/cross-modules/deployment"),
      },
    },
    build: {
      outDir: "../server/Api/wwwroot",
      emptyOutDir: true,
    },
    server: {
      host: devHost, // Listen on all addresses or configured host
      port: 4000,
      strictPort: true,
      https: httpsConfig || undefined,
      allowedHosts: [
        "dev-cloud.seliseblocks.com",
        "dev-release.blocksdevelopers.com",
        "localhost",
        ".seliseblocks.com",
        ".blocksdevelopers.com",
      ],
      proxy: pinProxyTargetIp(
        pinProxyTargetIp(
          {
            ...(osProxyTarget && env.BLOCKS_OS_PROXY_IP
              ? {
                  "/dev-os-proxy": {
                    target: osProxyTarget,
                    changeOrigin: true,
                    secure: true,
                    rewrite: (path: string) => path.replace(/^\/dev-os-proxy/, ""),
                  },
                }
              : {}),
            ...(idpProxyTarget
              ? {
                  "/dev-iam-proxy": {
                    target: idpProxyTarget,
                    changeOrigin: true,
                    secure: true,
                    rewrite: (path) => path.replace(/^\/dev-iam-proxy/, ""),
                  },
                }
              : {}),
            ...(proxyTarget
              ? {
                  "/api": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/cloudbuild": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/idp": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/identifier": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/communication": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/cloudconfiguration": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/uilm": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/utilities": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/lmt": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/mfa": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/alert": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/blocksai-api": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/studio": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  "/uds": {
                    target: proxyTarget,
                    changeOrigin: true,
                    secure: false,
                  },
                  // DeploymentHub WebSocket proxy paused while build-log notifications
                  // are received via the central blocks-logic NotificationHub. Restore
                  // by uncommenting this block.
                  // "/deploymentHub": {
                  //   target: proxyTarget,
                  //   changeOrigin: true,
                  //   secure: false,
                  //   ws: true,
                  // },
                }
              : {}),
          },
          proxyTarget,
          env.BLOCKS_RELEASE_PROXY_IP,
        ),
        osProxyTarget,
        env.BLOCKS_OS_PROXY_IP,
      ),
    },
  };
});
