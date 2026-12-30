import { startTransition } from "react";
import { hydrateRoot } from "react-dom/client";
import { HydratedRouter } from "react-router/dom";

import { recoverChunk } from "./lib/chunk-recovery";

window.recoverChunk = recoverChunk;

startTransition(() => {
  hydrateRoot(document, <HydratedRouter />);
});
