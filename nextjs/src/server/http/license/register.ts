import { mountRouteModule, type HttpApp } from "../mount";
import * as activate from "../api/license/activate/route";
import * as credits from "../api/license/credits/route";
import * as deactivate from "../api/license/deactivate/route";
import * as validate from "../api/license/validate/route";

export function register(app: HttpApp) {
  for (const prefix of ["/api/license", "/api/account"]) {
    mountRouteModule(app, prefix + "/activate", activate);
    mountRouteModule(app, prefix + "/credits", credits);
    mountRouteModule(app, prefix + "/deactivate", deactivate);
    mountRouteModule(app, prefix + "/validate", validate);
  }
}
