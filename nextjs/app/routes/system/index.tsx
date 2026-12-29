import { redirect } from "react-router";

// The locale middleware normally handles this request before routing.
export function loader() {
  throw redirect("/en", 307);
}
export default function Index() {
  return null;
}
