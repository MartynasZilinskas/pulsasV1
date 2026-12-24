import { createContext, use, useState } from "react";
import type { PacketPathCandidate, PacketPathHop } from "./packet-path-chain";

export type Coordinates = readonly [longitude: number, latitude: number];
export type PathEndpoint = { name: string; coordinates?: Coordinates };
type Path = { hops: readonly PacketPathHop[]; source?: PathEndpoint; observer?: PathEndpoint };
type Mode = "horizontal" | "vertical";
const modeKey = "pulsas.pathMode";

export function pathCandidateName({
    name,
    publicKey,
}: Pick<PacketPathCandidate, "name" | "publicKey">) {
    const label = name.trim();
    return label && label.toLowerCase() !== publicKey.toLowerCase() ? label : "Unnamed node";
}

function readMode(): Mode {
    try {
        return localStorage.getItem(modeKey) === "vertical" ? "vertical" : "horizontal";
    } catch {
        return "horizontal";
    }
}

function distanceKm([lon1, lat1]: Coordinates, [lon2, lat2]: Coordinates) {
    const radians = Math.PI / 180;
    const haversine =
        Math.sin(((lat2 - lat1) * radians) / 2) ** 2 +
        Math.cos(lat1 * radians) *
            Math.cos(lat2 * radians) *
            Math.sin(((lon2 - lon1) * radians) / 2) ** 2;
    return 2 * 6371.0088 * Math.asin(Math.min(1, Math.sqrt(haversine)));
}

export function interpretPath(
    { hops, source, observer }: Path,
    choices: ReadonlyMap<string, string>,
) {
    let lastKnown = source?.coordinates;
    let gap = !lastKnown;
    let minimum = gap;
    let totalKm: number | undefined;

    function advance(point?: Coordinates) {
        if (!point) {
            minimum = true;
            gap = true;
            return undefined;
        }
        // A straight line across missing hops contributes only to the lower bound, never a leg.
        const distance = lastKnown && distanceKm(lastKnown, point);
        if (distance !== undefined) totalKm = (totalKm ?? 0) + distance;
        const legKm = gap ? undefined : distance;
        gap = false;
        lastKnown = point;
        return legKm;
    }

    const steps = hops.map((hop) => {
        const choice = choices.get(hop.id);
        const active =
            (choice && hop.candidates.find((item) => item.publicKey === choice)) ||
            hop.candidates.find((item) => item.publicKey === hop.preferredPublicKey);
        const manual = active !== undefined && active.publicKey !== hop.preferredPublicKey;
        return { hop, active, manual, legKm: advance(active?.coordinates) };
    });
    const observerLegKm = advance(observer?.coordinates);
    return { steps, observerLegKm, totalKm, minimum };
}

export function usePathSession(reception?: string) {
    const [session, setSession] = useState(() => ({
        reception,
        choices: new Map<string, string>(),
        target: undefined as readonly Coordinates[] | undefined,
    }));
    if (session.reception !== reception)
        setSession({ reception, choices: new Map(), target: undefined });
    return {
        ...session,
        setChoices: (update: (choices: Map<string, string>) => Map<string, string>) =>
            setSession((current) => ({ ...current, choices: update(current.choices) })),
        setTarget: (target?: readonly Coordinates[]) =>
            setSession((current) => ({ ...current, target })),
    };
}

export const PathSession = createContext<ReturnType<typeof usePathSession> | null>(null);

export function usePathInvestigation(path: Path) {
    const [mode, setPreference] = useState(readMode);
    const [local, setLocal] = useState(() => new Map<string, string>());
    const session = use(PathSession);
    const choices = session?.choices ?? local;
    const setChoices = session?.setChoices ?? setLocal;

    function setMode(next: Mode) {
        setPreference(next);
        try {
            localStorage.setItem(modeKey, next);
        } catch {
            // Switching layouts still works when storage is disabled.
        }
    }

    function choose(hop: PacketPathHop, candidate: PacketPathCandidate | undefined) {
        setChoices((current) => {
            const next = new Map(current);
            if (!candidate || candidate.publicKey === hop.preferredPublicKey) next.delete(hop.id);
            else next.set(hop.id, candidate.publicKey);
            return next;
        });
    }

    return { mode, setMode, choose, ...interpretPath(path, choices) };
}

export type PathInvestigation = ReturnType<typeof usePathInvestigation>;
