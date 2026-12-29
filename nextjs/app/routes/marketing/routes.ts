import { index, route } from "@react-router/dev/routes";
export const marketing = [
  index("routes/marketing/home.tsx"),
  ...["latency", "choosing-a-model"].map((path) =>
    route(path, "routes/marketing/english-only.tsx", {
      id: "marketing/" + path,
    }),
  ),
  route("blog", "routes/marketing/blog.tsx"),
  route("blog/:slug", "routes/marketing/post.tsx"),
];
