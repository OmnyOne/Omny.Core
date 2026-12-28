export function mount(target, profile) {
    target.textContent = profile.timeZone ? `Seasonal tennis · ${profile.timeZone}` : "Seasonal tennis";
}
