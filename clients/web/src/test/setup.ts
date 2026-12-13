process.env.TZ = "UTC";
import "@testing-library/jest-dom/vitest";
import { cleanup } from "@testing-library/react";
import { afterEach } from "vitest";

afterEach(() => cleanup());

import { beforeEach } from "vitest";
import { setLocale } from "../lib/i18n";

beforeEach(() => setLocale("pt-BR"));
