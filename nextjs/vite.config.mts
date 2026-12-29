import { resolve } from "node:path";
import { cloudflare } from "@cloudflare/vite-plugin";
import { reactRouter } from "@react-router/dev/vite";
import { defineConfig, loadEnv } from "vite";
import mdx from "@mdx-js/rollup";
import frontmatter from "remark-frontmatter";
import gfm from "remark-gfm";
import slug from "rehype-slug";
import shiki from "@shikijs/rehype";

const docs = mdx({
  remarkPlugins: [frontmatter, gfm],
  rehypePlugins: [
    slug,
    [
      shiki,
      {
        theme: "github-dark-default",
        defaultLanguage: "text",
        fallbackLanguage: "text",
      },
    ],
  ],
});

const buildId = Date.now().toString(36);
export default defineConfig(({ mode }) => {
  const values = loadEnv(mode, process.cwd(), "");
  const keys = [
    "NEXT_PUBLIC_SITE_URL",
    "NEXT_PUBLIC_ENVIRONMENT",
    "NEXT_PUBLIC_POSTHOG_HOST",
    "NEXT_PUBLIC_POSTHOG_KEY",
    "SENTRY_RELEASE",
  ];
  const define = Object.fromEntries(
    keys.map((key) => [
      `process.env.${key}`,
      JSON.stringify(values[key]) ?? "undefined",
    ]),
  );
  return {
    plugins: [
      {
        ...docs,
        enforce: "pre",
        async transform(code, id) {
          // MDX strips the query before testing its own include/exclude.
          if (/[?&]raw(?:&|$)/.test(id)) return;
          const compiled = await docs.transform(code, id);
          if (compiled) return { code: compiled.code, map: compiled.map };
        },
      },
      cloudflare({ viteEnvironment: { name: "ssr" } }),
      reactRouter(),
      {
        name: "recover-client-imports",
        apply: "build",
        applyToEnvironment: (environment) => environment.name === "client",
        // Only router modules and lazy docs articles are required to render.
        // Optional imports (such as analytics) have their own error handlers.
        renderDynamicImport({ moduleId, targetModuleId }) {
          if (
            moduleId.endsWith(
              "/react-router/dist/production/lib/dom/ssr/routeModules.js",
            )
          )
            return { left: "import(", right: ").catch(window.recoverChunk)" };
          if (targetModuleId?.endsWith(".mdx"))
            return {
              left: "import(",
              right: ").catch(error => window.recoverChunk(error, true))",
            };
        },
      },
      {
        name: "omit-preview-bindings",
        enforce: "post",
        generateBundle(_, bundle) {
          // Wrangler reads the original at dev time. No preview copy in deploy output.
          delete bundle[".dev.vars"];
        },
      },
    ],
    resolve: {
      alias: {
        "@": resolve("."),
        "~": resolve("app"),
        "@env": resolve("src/env"),
        "@shared-types": resolve("../shared-types"),
      },
    },
    environments: {
      client: { define: { ...define, "process.env": "{}" } },
      ssr: {
        define: { ...define, __BUILD_ID__: JSON.stringify(buildId) },
        build: {
          rollupOptions: {
            output: {
              // Evaluate NODE_ENV before dependencies with module-level configuration.
              manualChunks: (id: string) =>
                id.endsWith("/workers/node-env.ts") ? "node-env" : undefined,
            },
          },
        },
      },
    },
  };
});
