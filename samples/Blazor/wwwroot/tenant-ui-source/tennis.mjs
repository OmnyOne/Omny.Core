export function mount(target, profile) {
    target.textContent = profile.timeZone ? `Tennis courts · ${profile.timeZone}` : "Tennis courts";
}
