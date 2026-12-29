// Some dependencies read through a proxy, beyond Vite's static replacements.
const runtimeEnv = process.env;
runtimeEnv.NODE_ENV = import.meta.env.MODE;
