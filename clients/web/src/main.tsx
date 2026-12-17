import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import "@fontsource-variable/geist/wght.css";
import "@fontsource-variable/geist-mono/wght.css";
import { App, screenAtBoot } from "./App";
import { warmBeforeSignedIn } from "./lib/session";
import { applyTheme } from "./lib/theme";
import "./styles/tokens.css";
import "./styles/base.css";
import "./styles/layout.css";
import "./ui/ui.css";
import "./ui/chart.css";
import "./ui/cashflow.css";
import "./styles/screens.css";
import "./styles/print.css";

applyTheme();
const landing = screenAtBoot(window.location.hash);
warmBeforeSignedIn(async () => landing?.preload());

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
