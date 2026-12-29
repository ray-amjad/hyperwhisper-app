import { index, layout, route } from "@react-router/dev/routes";
export const marketing = [
  index("routes/marketing/home.tsx"),
  route("checkout", "routes/marketing/checkout.tsx"),
  route("credits", "routes/marketing/credits.tsx"),
  route("download", "routes/marketing/download.tsx"),
  route("older-versions", "routes/marketing/older-versions.tsx"),
  route("support", "routes/marketing/support.tsx"),
  route("purchase-success", "routes/marketing/purchase-success.tsx"),
  route("linux", "routes/marketing/linux.tsx"),
  route("open-source", "routes/marketing/open-source.tsx"),
  layout("routes/marketing/legal/layout.tsx", [
    route("legal/privacy-policy", "routes/marketing/legal/privacy-policy.tsx"),
    route(
      "legal/terms-of-service",
      "routes/marketing/legal/terms-of-service.tsx",
    ),
    route("legal/refund-policy", "routes/marketing/legal/refund-policy.tsx"),
  ]),
  ...["latency", "choosing-a-model"].map((path) =>
    route(path, "routes/marketing/english-only.tsx", {
      id: "marketing/" + path,
    }),
  ),
  route("blog", "routes/marketing/blog.tsx"),
  route("blog/:slug", "routes/marketing/post.tsx"),
];
