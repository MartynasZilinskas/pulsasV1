export const statusLabels = {
    ONLINE: "Online",
    OFFLINE: "Offline",
    STALE: "Stale",
    UNKNOWN: "Unknown",
};

export function observerName(name: string | null | undefined, publicKey: string) {
    return name?.trim() || `${publicKey.slice(0, 6)}…${publicKey.slice(-6)}`;
}

const count = new Intl.NumberFormat();

export function packetCount(value: number | null | undefined) {
    return value == null ? "—" : count.format(value);
}

function uptime(seconds: number | null | undefined) {
    if (seconds == null) return "—";
    const minutes = Math.floor(seconds / 60);
    const hours = Math.floor(minutes / 60);
    if (hours >= 24) return `${Math.floor(hours / 24)}d ${hours % 24}h`;
    if (hours) return `${hours}h ${minutes % 60}m`;
    if (minutes) return `${minutes}m ${seconds % 60}s`;
    return `${seconds}s`;
}

export function DeviceUptime({ seconds }: { seconds: number | null | undefined }) {
    return <span title="Device uptime from the last report">{uptime(seconds)}</span>;
}
