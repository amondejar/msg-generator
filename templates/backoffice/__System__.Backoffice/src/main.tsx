// The backoffice of {{System}}. This file is yours: Stratum created it once and never touches it again.
// What Stratum keeps up to date is in src/stratum (*.g.*); your changes go in src/custom.
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { Backoffice } from "./stratum/Backoffice.g";
import { model } from "./stratum/model.g";
import { custom } from "./custom";
import "./stratum/backoffice.g.css";
import "./custom/styles.css";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <Backoffice model={model} custom={custom} />
  </StrictMode>,
);
