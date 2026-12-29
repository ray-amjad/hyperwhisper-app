import { index, route } from "@react-router/dev/routes";
export const system = [
  index("routes/system/index.tsx"),
  route("*", "routes/system/not-found.tsx"),
];
