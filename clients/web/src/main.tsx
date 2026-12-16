import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import "@fontsource-variable/geist/wght.css";
import "@fontsource-variable/geist-mono/wght.css";
import { App, parseRoute } from "./App";
import { applyTheme } from "./lib/theme";
import { screenOf } from "./screens";
import "./styles/tokens.css";
import "./styles/base.css";
import "./styles/layout.css";
import "./ui/ui.css";
import "./ui/chart.css";
import "./ui/cashflow.css";
import "./styles/screens.css";

applyTheme();
void screenOf(parseRoute(window.location.hash)).preload();

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
