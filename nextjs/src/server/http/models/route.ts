// `GET /models` is a second URL for `GET /api/internal/models`. Re-export the
// handler so the two cannot drift.
export { GET } from "../api/internal/models/route";
