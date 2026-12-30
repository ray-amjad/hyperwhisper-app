import { mountRouteModule, type HttpApp } from "../mount";
import * as activate from "../api/license/activate/route";
import * as credits from "../api/license/credits/route";
import * as deactivate from "../api/license/deactivate/route";
import * as validate from "../api/license/validate/route";
import * as accountActivate from "../api/account/activate/route";
import * as accountCredits from "../api/account/credits/route";
import * as accountDeactivate from "../api/account/deactivate/route";
import * as accountValidate from "../api/account/validate/route";

export function register(app: HttpApp) {
  mountRouteModule(app, "/api/license/activate", activate);
  mountRouteModule(app, "/api/license/credits", credits);
  mountRouteModule(app, "/api/license/deactivate", deactivate);
  mountRouteModule(app, "/api/license/validate", validate);
  mountRouteModule(app, "/api/account/activate", accountActivate);
  mountRouteModule(app, "/api/account/credits", accountCredits);
  mountRouteModule(app, "/api/account/deactivate", accountDeactivate);
  mountRouteModule(app, "/api/account/validate", accountValidate);
}
