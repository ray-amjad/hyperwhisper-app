import { mountRouteModule, type HttpApp } from "../mount";
import * as config from "../api/config/route";
import * as models from "../models/route";

export function register(app: HttpApp) {
  mountRouteModule(app, "/api/config", config);
  mountRouteModule(app, "/api/internal/models", models);
  mountRouteModule(app, "/models", models);
}
