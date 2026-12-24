import { nodeRoles, type NodeRole } from "../../components/nodes/node-role";
import type { MeshNodeRecord } from "../../nodes/node-registry";
import { pathPrefixBytes } from "../../receptions/path-prefix";
import { searchNodes } from "./node-search";

export type NodeSort = {
    column: "prefix" | "name" | "role" | "publicKey" | "regionCode" | "location";
    direction: "ascending" | "descending";
};

const byText = new Intl.Collator("en", { numeric: true, sensitivity: "base" });

export function nodeRole({ role }: MeshNodeRecord): NodeRole {
    return role && Object.hasOwn(nodeRoles, role) ? (role as NodeRole) : "NONE";
}

export function nodeName(node: MeshNodeRecord) {
    return node.name?.trim() || "Unnamed node";
}

export function nodePrefix({ advertPathPrefixWidth, publicKey }: MeshNodeRecord) {
    const bytes = advertPathPrefixWidth && pathPrefixBytes[advertPathPrefixWidth];
    return bytes && publicKey.length >= bytes * 2 ? publicKey.slice(0, bytes * 2) : undefined;
}

export function hasPrefixWarning(prefix: string | undefined, minimum: number | null) {
    return !!prefix && minimum !== null && prefix.length / 2 < minimum;
}

export function listNodes(
    nodesById: ReadonlyMap<string, MeshNodeRecord>,
    query: string,
    role: NodeRole | "all",
    { column, direction }: NodeSort,
) {
    const matches = searchNodes(nodesById, query);
    const rows = matches.filter(
        (node) => node.hasAcceptedAdvert && (role === "all" || nodeRole(node) === role),
    );
    const order = direction === "ascending" ? 1 : -1;

    return rows.sort((a, b) => {
        let comparison: number;
        switch (column) {
            case "prefix": {
                const left = nodePrefix(a);
                const right = nodePrefix(b);
                if (!left && right) return 1;
                if (left && !right) return -1;
                comparison = (left ?? "").localeCompare(right ?? "");
                break;
            }
            case "name":
                comparison = byText.compare(nodeName(a), nodeName(b));
                break;
            case "role":
                comparison = byText.compare(
                    nodeRoles[nodeRole(a)].label,
                    nodeRoles[nodeRole(b)].label,
                );
                break;
            case "location":
                if (!a.location || !b.location) {
                    // Keep missing coordinates last in both directions.
                    if (a.location) return -1;
                    if (b.location) return 1;
                    comparison = 0;
                    break;
                }
                comparison =
                    a.location.latitude - b.location.latitude ||
                    a.location.longitude - b.location.longitude;
                break;
            case "publicKey":
                comparison = a.publicKey.localeCompare(b.publicKey);
                break;
            case "regionCode":
                if (!a.regionCode && b.regionCode) return 1;
                if (a.regionCode && !b.regionCode) return -1;
                comparison = byText.compare(a.regionCode ?? "", b.regionCode ?? "");
                break;
        }
        return order * comparison || a.id.localeCompare(b.id);
    });
}
