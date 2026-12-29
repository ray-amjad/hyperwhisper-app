import { route } from "@react-router/dev/routes";

export const docs = [
  route("docs", "routes/docs/page.tsx", { id: "docs/index" }),
  route("docs/*", "routes/docs/page.tsx"),
];
