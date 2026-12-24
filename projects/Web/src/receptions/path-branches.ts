const branchColors = [
    { light: "#007d9b", dark: "#29d9ff" },
    { light: "#7142ce", dark: "#b794ff" },
    { light: "#a95b00", dark: "#ffbb38" },
    { light: "#bd167d", dark: "#ff66cd" },
    { light: "#00814a", dark: "#43e690" },
    { light: "#245acf", dark: "#649dff" },
    { light: "#ca3b32", dark: "#ff776a" },
    { light: "#617900", dark: "#c2e54d" },
];

export function branchColor(index: number): { light: string; dark: string } {
    if (index < branchColors.length) return branchColors[index];

    // Step by the golden angle and vary the tone so nearby hues stay distinct.
    const offset = index - branchColors.length;
    const hue = ((343 + offset * 180 * (3 - Math.sqrt(5))) % 360) / 60;
    const tone = offset % 4;
    const rgb = [0, 4, 2].map((phase) =>
        Math.max(0, Math.min(1, Math.abs(((hue + phase) % 6) - 3) - 1)),
    );
    const hex = (low: number, high: number) => {
        const channels = rgb.map((channel) => Math.round(low + channel * (high - low)));
        return "#" + channels.map((value) => value.toString(16).padStart(2, "0")).join("");
    };

    // Green contributes most to luminance. Darken green-rich hues on light maps
    // and tint green-poor hues on dark maps to keep contrast against the line casing.
    const green = rgb[1];
    return {
        light: hex(0, 204 - 84 * green - 14 * tone),
        dark: hex(36 + 94 * (1 - green) + 18 * tone, 255),
    };
}

// Receptions and path summaries paginate separately. Never renumber an existing path.
export function pathBranches(
    keys: readonly string[],
    previous: ReadonlyMap<string, number> = new Map(),
) {
    if (keys.every((key) => previous.has(key))) return previous;
    const branches = new Map(previous);
    for (const key of keys) if (!branches.has(key)) branches.set(key, branches.size);
    return branches;
}
