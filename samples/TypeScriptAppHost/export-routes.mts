import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { writeFileSync } from "node:fs";
import { deploymentManifest, routeDeclarations } from "./routes.mts";

const output = process.env.OMNY_ROUTE_MANIFEST;
if (!output)
    throw new Error("Set OMNY_ROUTE_MANIFEST to the route manifest output path.");
const sampling = Number(process.env.OMNY_TRACE_SAMPLING_RATE ?? "0.1");
const path = resolve(dirname(fileURLToPath(import.meta.url)), output);
writeFileSync(path, JSON.stringify(deploymentManifest(routeDeclarations, sampling)));
