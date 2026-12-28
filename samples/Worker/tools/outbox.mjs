import { spawnSync } from "node:child_process";
import { dirname, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

export const listSql = `SELECT id, source_id, created_at, sent_at, attempts, last_attempt_at, last_error, dead_lettered_at
FROM omny_outbox WHERE sent_at IS NULL ORDER BY created_at, id LIMIT 100`;

export function replaySql(id) {
    if (!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(id))
        throw new Error("Replay requires a valid outbox event UUID.");
    return `UPDATE omny_outbox SET attempts = 0, last_attempt_at = NULL, last_error = NULL, dead_lettered_at = NULL
WHERE id = '${id.toLowerCase()}' AND sent_at IS NULL AND dead_lettered_at IS NOT NULL`;
}

export function purgeSql(days) {
    if (!Number.isSafeInteger(days) || days < 1 || days > 3650)
        throw new Error("Retention days must be an integer between 1 and 3650.");
    return `DELETE FROM omny_outbox WHERE created_at < datetime('now', '-${days} days')
AND (sent_at IS NOT NULL OR dead_lettered_at IS NOT NULL)`;
}

export function execute(args) {
    const { positionals, options } = parseArgs(args);
    const [action, value] = positionals;
    let sql;
    if (action === "list" && value === undefined) sql = listSql;
    else if (action === "replay" && value !== undefined) sql = replaySql(value);
    else if (action === "purge" && value !== undefined && /^\d+$/.test(value)) sql = purgeSql(Number(value));
    else throw new Error("Usage: outbox.mjs list [--remote] | replay <uuid> [--remote] | purge <days> [--remote]");

    if (options.remote && options.persistTo)
        throw new Error("--persist-to is only valid for a local D1 database.");
    const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
    const wrangler = resolve(root, "node_modules", ".bin", process.platform === "win32" ? "wrangler.cmd" : "wrangler");
    const wranglerArgs = ["d1", "execute", "DB", options.remote ? "--remote" : "--local"];
    if (options.persistTo) wranglerArgs.push("--persist-to", options.persistTo);
    wranglerArgs.push("--command", sql, "--json");
    if (options.config) wranglerArgs.push("--config", options.config);

    const result = spawnSync(wrangler, wranglerArgs, { cwd: root, stdio: "inherit", env: { ...process.env, CI: "1" } });
    if (result.error) throw result.error;
    return result.status ?? 1;
}

function parseArgs(args) {
    const options = { remote: false, persistTo: undefined, config: process.env.OMNY_WRANGLER_CONFIG };
    const positionals = [];
    for (let index = 0; index < args.length; index++) {
        const flag = args[index];
        if (flag === "--remote") options.remote = true;
        else if (flag === "--persist-to" && args[index + 1]) options.persistTo = args[++index];
        else if (flag === "--config" && args[index + 1]) options.config = args[++index];
        else if (flag.startsWith("--")) throw new Error(`Unknown or incomplete option '${flag}'.`);
        else positionals.push(flag);
    }
    return { positionals, options };
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
    try {
        process.exitCode = execute(process.argv.slice(2));
    } catch (error) {
        console.error(error instanceof Error ? error.message : "D1 outbox command failed.");
        process.exitCode = 2;
    }
}
