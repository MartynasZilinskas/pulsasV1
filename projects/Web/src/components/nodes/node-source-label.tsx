export function nodeSourceLabel(source: string): string {
    const words = source
        .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
        .replace(/[_\s-]+/g, " ")
        .trim()
        .toLowerCase();
    if (words === "mesh core map") return "MeshCore Map";
    if (words === "mqtt broker") return "MQTT broker";
    return words ? words[0].toUpperCase() + words.slice(1) : "Unknown";
}

export function NodeSourceLabel({ source }: { source: string }) {
    const label = nodeSourceLabel(source);
    return <span title={label}>{label}</span>;
}
