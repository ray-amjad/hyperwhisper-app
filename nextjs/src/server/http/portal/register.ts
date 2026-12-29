import { mountRouteModule, type HttpApp } from "../mount";
import * as signOut from "./sign-out/route";

export function register(app: HttpApp) {
  mountRouteModule(app, "/:locale/user/auth/sign-out", signOut);
}
