# docs-visual

Turns the JSON descriptions in `docs/diagramas/fontes` into SVG (`docs/diagramas`) and PNG (`docs/imagens/diagramas`), in English (`name.svg`, `name.png`) and Portuguese (`name.pt.svg`, `name.pt.png`). Node 20 or newer, no npm dependencies. The PNG step needs Chrome or Chromium.

```
make docs-visual          # SVG + PNG for every source, lints the layout in Chrome
make docs-visual-check    # no Chrome: SVGs are current, PNGs match the SVG they came from, unit tests
node tools/docs-visual/build.mjs png transfer-saga   # one diagram, both languages
node tools/docs-visual/build.mjs untranslated        # `code` texts left in English, to review
```

Chrome is found through `CHROME_PATH`, the macOS app path, or `google-chrome`, `chromium` on the PATH. The tool starts its own headless process with a throwaway profile and kills only that process group.

## What is checked

The build opens each SVG in Chrome and fails when a label is wider than its box, an edge label sits on a box, two texts overlap or text leaves the canvas. `check` and the tests fail when a Portuguese version is missing or incomplete, an SVG is stale (not what the generator produces now), a PNG was rendered from another SVG (`docs/diagramas/hashes.json`), an icon is unknown, a long dash appears, or an SVG references an external resource. PNG bytes are not compared, only the SVG and its hash, because rasterising can differ by machine.

## Identity

Taken from the web console tokens in `clients/web/src/styles`, so diagrams and the product look alike.

| Token | Value | Use |
|---|---|---|
| ink | `#0e1317` | titles, icon strokes |
| text2 / text3 | `#47525c` / `#5f6b76` | body, secondary text |
| accent | `#0a6e94` | main flow, code snippets, icon details |
| fail | `#b42318` | failure and compensation |
| ok / warn | `#0b7a4b` / `#8a5100` | success, planned or unverified |
| zone / line | `#f5f6f7` / `#cdd1d4` | zone fill, box border |

Boxes have radius 12, zones 16, stroke 1.75. Font stack: Geist (bundled in `fonts/`, OFL), then system sans. The PNG embeds Geist, so it looks the same on macOS and Linux. Text colors are checked at 4.5:1 or better on white and on the zone fill by `test/contrast.test.mjs`.

Arrows: `main` accent solid, `response` accent dashed, `call` grey solid, `async` grey dotted, `fail` red solid. Planned things use a dashed warn border.

## Icons

`icones/*.svg` is the project's own set: 24 px grid, stroke 1.75, round caps, ink strokes with accent details, `opacity .5` for secondary strokes. No icon comes from another project. Add one by dropping a new SVG in the folder with the same rules and listing it in `docs/diagramas/fontes/icons.json`, which feeds the catalog `icons.png`.

## Source formats

Every source has `type`, `title`, `subtitle`, `description` (used as the SVG `desc`), `width`, `legend` and `sources` (files the diagram was derived from, printed in the footer).

`architecture`: `zones` (`id`, `label`, `x`, `y`, `w`, `h`, optional `labelDx`), `nodes` (`id`, `x`, `y`, `w`, `icon`, `title`, `code`, `detail`, `stack`, `tag`, `planned`), `notes`, `edges` (`from`, `to`, `kind`, `label`, `fromSide`, `toSide`, `fromAt`, `toAt`, `via`, `labelAt`). Positions are on an 8 px grid.

`sequence`: `participants` (`id`, `icon`, `title`, `detail`), `steps` (message with `from`, `to`, `kind`, `label`, `code`; `divider`; `note`; `group` with `alt` branches).

`catalog`: the icon list. See the existing files for complete examples.

`flow`: big-text beginner flowchart. `columns` (cards per row, rows run as a snake), `steps` (`icon`, `title`, `detail` as a string or lines that wrap by themselves, `tone` one of `accent`, `ok`, `fail`, `warn`, optional `tag`, optional `arrow` kind of the arrow into the card), optional `callout` (`tone`, `title`, `lines`). Keep it to about seven cards.

`matrix`: a question, a document, something to show and a test to run. `columns` (four `label`s) and `rows` (`icon`, `question`, `doc`, `see`, `run`). A cell is a list of strings (printed as names) or `{ "text", "tone": "warn" }` for a sentence.

## Portuguese labels

The text in the JSON is English. A top-level `pt` map holds the Portuguese: the key is the English text exactly as it appears, the value is the translation. `title`, `subtitle`, `description`, `label`, `detail`, `lines`, `tag`, `divider`, `text`, `question`, `legend` values and so on must have an entry or the build fails. An entry that matches nothing fails too. `code`, `doc`, `see` and `run` texts may stay as they are. Product names, numbers and CamelCase identifiers need no entry. The footer, the legend defaults and the planned marker are translated by the tool (`ui` in `lib/draw.mjs`). The catalog translates the icon names through the same map.
