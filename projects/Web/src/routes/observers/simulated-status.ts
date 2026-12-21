export type SimulatedObserver = {
    publicKey: string;
    name: string;
    region: string;
    model: string;
    firmwareVersion: string;
    timestamp: string;
    state: "online" | "offline" | "stale";
};

function isObserver(value: unknown): value is SimulatedObserver {
    if (!value || typeof value !== "object") return false;
    const row = value as Partial<SimulatedObserver>;
    return (
        typeof row.publicKey === "string" &&
        row.publicKey.length > 0 &&
        typeof row.name === "string" &&
        typeof row.region === "string" &&
        typeof row.model === "string" &&
        typeof row.firmwareVersion === "string" &&
        typeof row.timestamp === "string" &&
        Number.isFinite(Date.parse(row.timestamp)) &&
        (row.state === "online" || row.state === "offline" || row.state === "stale")
    );
}

export async function readSimulatedObservers(signal: AbortSignal): Promise<SimulatedObserver[]> {
    const response = await fetch("/traffic/observers", { signal, cache: "no-store" });
    if (!response.ok) throw new Error(`Generator request failed (${response.status})`);
    const data: unknown = await response.json();
    if (!Array.isArray(data) || !data.every(isObserver))
        throw new Error("Invalid simulated observer status");
    return data;
}
