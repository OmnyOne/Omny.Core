import { spawnSync } from "node:child_process";
import { mkdir, readdir, writeFile, rm } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { delimiter } from "node:path";

const root = fileURLToPath(new URL("../../../", import.meta.url));
const projectPath = "src/Omny.Core.Samples.WebAssembly/Omny.Core.Samples.WebAssembly.csproj";
const publishPath = "src/Omny.Core.Samples.CloudflareWorker/dist/publish";
const publish = fileURLToPath(new URL("../dist/publish/", import.meta.url));
const cache = fileURLToPath(new URL("../.build-cache/", import.meta.url));
await mkdir(cache, { recursive: true });
await mkdir(publish, { recursive: true });
function run(command, args, options = {}) {
  const result = spawnSync(command, args, { stdio: "inherit", ...options });
  if (result.error) throw result.error;
  if (result.status !== 0) process.exit(result.status ?? 1);
}

const buildArgs = ["build", projectPath, "-c", "Release",
  "--disable-build-servers", "-p:UseSharedCompilation=false"];
// The pinned NativeAOT-LLVM package provides Linux x64 / Windows x64 compilers.
const nativeHost = process.arch === "x64" && ["linux", "win32"].includes(process.platform);
const useDocker = process.env.OMNY_WASM_BUILD === "docker" || (!nativeHost && process.env.OMNY_WASM_BUILD !== "native");
if (useDocker) {
  const args = ["run", "--rm", "--platform", "linux/amd64"];
  if (process.getuid) args.push("--user", `${process.getuid()}:${process.getgid()}`);
  args.push("-e", "HOME=/cache", "-e", "DOTNET_CLI_HOME=/cache/cli", "-e", "NUGET_PACKAGES=/cache/nuget",
    "--mount", `type=bind,source=${root},target=/work`,
    "--mount", `type=bind,source=${cache},target=/cache`, "-w", "/work",
    "mcr.microsoft.com/dotnet/sdk:10.0.400@sha256:4beef5b8919dcaa2dc924233bd069257e883cc7a061e09088a97d152d6a48510",
    "dotnet", ...buildArgs, `-p:PublishDir=/work/${publishPath}/`, "--artifacts-path", "/cache/artifacts");
  run(process.env.DOCKER ?? "docker", args);
} else {
  // Keep npm's Binaryen executable out of the native component linker's PATH.
  const env = { ...process.env, PATH: process.env.PATH.split(delimiter).filter(p => !p.endsWith("node_modules/.bin")).join(delimiter) };
  run(process.env.DOTNET ?? "dotnet", [...buildArgs, `-p:PublishDir=${publish}/`, "--artifacts-path", `${cache}/artifacts`], { cwd: root, env });
}

const component = fileURLToPath(new URL("../dist/component/", import.meta.url));
// Remove old modules so changes in the component's import graph cannot retain stale artifacts.
await rm(component, { recursive: true, force: true });
const jco = fileURLToPath(new URL("../node_modules/@bytecodealliance/jco/dist/jco.js", import.meta.url));
run(process.execPath, [jco, "transpile", `${publish}/Omny.Core.Samples.WebAssembly.wasm`,
  "-o", component, "--name", "api", "--instantiation", "sync", "--no-wasi-shim", "--base64-cutoff", "0"]);
const modules = (await readdir(component)).filter(name => name.endsWith(".wasm")).sort();
await writeFile(new URL("../dist/core-modules.ts", import.meta.url),
  modules.map((name, i) => `import module${i} from "./component/${name}";`).join("\n") +
  "\nconst modules: Record<string, WebAssembly.Module> = {\n" +
  modules.map((name, i) => `  "${name}": module${i},`).join("\n") +
  "\n};\nexport function getCoreModule(path: string): WebAssembly.Module {\n" +
  "  const module = modules[path];\n  if (!module) throw new Error(`Unknown WASM module: ${path}`);\n  return module;\n}\n");
