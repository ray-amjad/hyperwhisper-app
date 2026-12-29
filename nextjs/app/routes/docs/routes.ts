import { route } from "@react-router/dev/routes";

export const docs = [
  route("docs", "routes/docs/page.tsx", { id: "docs/index" }),
  // Rank single-segment articles (e.g. /docs/support) above /:locale/support.
  route("docs/:slug", "routes/docs/page.tsx", { id: "docs/article" }),
  route("docs/*", "routes/docs/page.tsx"),
];
