# Lakona Docs

Hugo site for Lakona.

## Structure

- **Posts** (`content/posts/`) — tutorials, design notes, deployment guides, and architecture articles.

Canonical pages that package READMEs and root docs should link to instead
of duplicating long explanations:

- [Getting Started](content/posts/getting-started.md)
- [Use Lakona Observability](content/posts/observability.md)

## Local Usage

```bash
cd blog
npm install
npm run dev
```

The development script uses the pinned `hugo-bin` package, watches the
JavaScript sources, and accepts the standard preview host and port arguments,
for example `npm run dev -- --host 127.0.0.1 --port 7100`.

Browser JavaScript sources live in `assets/js/`. Esbuild bundles the shared
site script and separate Three.js scenes into `static/js/`. The homepage loads
its scene after the first paint; each guide loads only its own diagram when it
approaches the viewport. Reduced-motion and WebGL-failure modes retain the
static diagrams and working text controls.

Run `npm test` in this directory to check controls during lazy imports and
animation interruptions. The tests use Node 22 and control completion order.
For browser verification, start a reload and enable reduced motion while it
is running. Both reload buttons should become usable again. On a guide page,
switch stages while its diagram loads and compare the text and diagram.
The copy tests simulate both clipboard APIs, including declined requests
and out-of-order responses. They do not modify the system clipboard.

## Build

```bash
cd blog
npm run build
```

The build bundles JavaScript before running Hugo. Use `npm run build:js` when
only the browser scripts need rebuilding. Running `hugo server` or `hugo`
directly requires an existing JavaScript bundle.

## GitHub Pages

The site is deployed from the repository `blog/` directory through GitHub Pages:

- `https://bruce48x.github.io/Lakona/`

If the deployment target changes, update `baseURL` in `blog/hugo.toml`.
