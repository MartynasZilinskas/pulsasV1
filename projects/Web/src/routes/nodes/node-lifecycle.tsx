"use client";

import { NodeModifierIcon } from "../../components/nodes/node-role";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import type { MeshNodeRecord } from "../../nodes/node-registry";
import { useNodeLifecycle } from "../../nodes/use-node-lifecycle";
import { trafficTimeZone } from "../packets/packet-traffic-receptions";

const date = new Intl.DateTimeFormat("en-GB", { timeZone: trafficTimeZone, dateStyle: "medium" });
const timestamp = createTimestampFormatter(trafficTimeZone);
const labels = {
    STALE: "Stale advert",
    PENDING_DELETION: "Pending deletion",
    DELETION_DUE: "Deletion due",
};

export function NodeLifecycle({ node, list = false }: { node: MeshNodeRecord; list?: boolean }) {
    const lifecycle = useNodeLifecycle(node);
    if (!lifecycle || lifecycle.state === "ACTIVE") return null;

    const { state, advertAt, deleteAt } = lifecycle;
    if (list) {
        return (
            <span className="node-lifecycle" data-lifecycle={state}>
                {labels[state]}
                {state !== "STALE" && (
                    <time dateTime={deleteAt}>{date.format(Date.parse(deleteAt))}</time>
                )}
            </span>
        );
    }

    return (
        <div className="node-lifecycle" data-lifecycle={state}>
            <strong>
                <NodeModifierIcon modifier="warning" />
                {labels[state]}
            </strong>
            This warning is based on the age of the last advert (
            <time dateTime={advertAt}>{date.format(Date.parse(advertAt))}</time>). The node may
            still be online.
            <div>
                Scheduled deletion:{" "}
                <time dateTime={deleteAt}>{timestamp.format(Date.parse(deleteAt))}</time>
            </div>
        </div>
    );
}
