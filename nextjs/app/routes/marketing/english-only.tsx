import { data } from "react-router";

// The locale-specific not-found boundary for English-only pages.
export function loader() {
  throw data(null, { status: 404 });
}
export default function EnglishOnly() {
  return null;
}
