import { index, route } from "@react-router/dev/routes";
export const marketing = [
  index("routes/marketing/home.tsx"),
  route("blog","routes/marketing/blog.tsx"),
  route("blog/:slug","routes/marketing/post.tsx"),
];
