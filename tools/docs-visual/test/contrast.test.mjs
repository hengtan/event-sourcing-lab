import test from "node:test";
import assert from "node:assert/strict";
import { color } from "../lib/draw.mjs";

const lum = (hex) => {
  const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255).map((c) => (c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
};
const ratio = (a, b) => {
  const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p);
  return (x + 0.05) / (y + 0.05);
};

const text = ["ink", "text2", "text3", "accent", "fail", "ok", "warn"];
const grounds = ["#ffffff", color.zone];

test("every text color reaches 4.5:1 on white and on the zone fill", () => {
  for (const name of text) {
    if (!color[name]) continue;
    for (const bg of grounds) {
      const r = ratio(color[name], bg);
      assert.ok(r >= 4.5, `${name} ${color[name]} on ${bg} is ${r.toFixed(2)}:1`);
    }
  }
});
