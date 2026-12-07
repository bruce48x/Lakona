import { spawn } from "node:child_process";
import { context } from "esbuild";
import hugo from "hugo-bin";
import { javascriptBuildOptions } from "./build-js.mjs";

const forwarded = process.argv.slice(2).map((argument) => {
  if (argument === "--host") return "--bind";
  if (argument.startsWith("--host=")) return `--bind=${argument.slice(7)}`;
  return argument;
});

const javascript = await context(javascriptBuildOptions);
await javascript.rebuild();
await javascript.watch();

const child = spawn(
  hugo,
  ["server", "--buildDrafts", "--disableFastRender", ...forwarded],
  { stdio: "inherit" },
);

let closing = false;
const close = () => {
  if (closing) return;
  closing = true;
  javascript.dispose();
};

for (const signal of ["SIGINT", "SIGTERM"]) {
  process.on(signal, () => {
    close();
    child.kill(signal);
  });
}

child.on("error", (error) => {
  console.error(error);
  close();
  process.exitCode = 1;
});

child.on("exit", (code, signal) => {
  close();
  if (signal) {
    process.kill(process.pid, signal);
  } else {
    process.exitCode = code ?? 1;
  }
});
