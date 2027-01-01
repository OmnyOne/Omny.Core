/** Only a file whose name contains its content hash may be cached without checking for a newer version. */
export function uiCacheControl(key: string) {
    const file = key.slice(key.lastIndexOf("/") + 1);
    const hashed = /\.[a-z0-9]{10}\.[a-z0-9.]+$/.test(file) // .NET static web assets: name.<hash>.ext
        || (key.startsWith("assets/") && /-[A-Za-z0-9_-]{8}\.[a-z0-9.]+$/.test(file)); // Vite: assets/name-<hash>.ext
    return hashed ? "public,max-age=31536000,immutable" : "no-cache";
}
