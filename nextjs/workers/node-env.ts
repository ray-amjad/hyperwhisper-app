// Some dependencies read through a proxy, beyond Vite's static replacements.
const runtimeEnv: Record<string, string | undefined> = process.env;
runtimeEnv.NODE_ENV = import.meta.env.MODE;
