export async function loadTenantUi(target) {
    const [profileResponse, manifestResponse] = await Promise.all([
        fetch("/api/tenant", { cache: "no-store" }),
        fetch("/tenant-ui.json", { cache: "no-cache" })
    ]);
    if (!profileResponse.ok || !manifestResponse.ok) return;

    const profile = await profileResponse.json();
    const { modules } = await manifestResponse.json();
    if (typeof profile.frontendModule !== "string" || !Object.hasOwn(modules, profile.frontendModule)) return;

    const path = modules[profile.frontendModule];
    if (typeof path !== "string" || !/^\/tenant-ui(?:-source)?\/[a-z0-9/-]+\.mjs$/.test(path)) return;
    const feature = await import(/* @vite-ignore */ path);
    feature.mount(target, profile);
}

export async function registerPwa() {
    if (!("serviceWorker" in navigator)) return;
    const response = await fetch("/pwa-release.json", { cache: "no-cache" });
    if (!response.ok || !response.headers.get("content-type")?.includes("application/json")) return;
    if (navigator.serviceWorker.controller)
        navigator.serviceWorker.addEventListener("controllerchange", () => location.reload(), { once: true });
    await navigator.serviceWorker.register("/service-worker.js", { updateViaCache: "none" });
}

loadTenantUi(document.getElementById("tenant-feature")).catch(console.error);
registerPwa().catch(console.error);
