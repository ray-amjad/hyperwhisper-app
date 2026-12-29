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
        name: "server-only",
        enforce: "pre",
        resolveId(id) {
          if (id !== "server-only") return;
          if (this.environment.name === "client")
            this.error("Server-only module imported by the browser");
          return "\0server-only";
        },
        load(id) {
          if (id === "\0server-only") return "export {}";
        },
      },
      {
        ...docs,
        enforce: "pre",
        transform(code, id) {
          // MDX strips the query before testing its own include/exclude.
          if (!/[?&]raw(?:&|$)/.test(id)) return docs.transform(code, id);
        },
      },
      cloudflare({ viteEnvironment: { name: "ssr" } }),
      reactRouter(),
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
