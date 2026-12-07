import { build } from "esbuild";
import { pathToFileURL } from "node:url";

export const javascriptBuildOptions = {
  entryPoints: ["assets/js/site.js", "assets/js/home-scene.js", "assets/js/guide-scene.js"],
  bundle: true,
  format: "esm",
  splitting: true,
  outdir: "static/js",
  entryNames: "[name]",
  chunkNames: "chunks/[name]-[hash]",
  target: ["es2020"],
  minify: true,
  sourcemap: false,
  logLevel: "info",
};

export async function buildJavascript() {
  await build(javascriptBuildOptions);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  await buildJavascript();
}
