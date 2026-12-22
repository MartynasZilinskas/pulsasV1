"use client";

import { Link } from "@tanstack/react-router";
import type { ReceptionPreview } from "../../routes/packets/packet-overview";
import { useObserverIdentity } from "../../routes/packets/use-observer-identity";
import { NodeReference } from "../nodes/node-reference";

type ObserverProps = Pick<ReceptionPreview, "observer" | "observerKey" | "matchingNode" | "region">;

export function receptionSignal({ rssi, snr }: Pick<ReceptionPreview, "rssi" | "snr">) {
    return {
        rssi: rssi === null ? "Unknown" : `${rssi} dBm`,
        snr: snr === null ? "Unknown" : `${snr} dB`,
    };
}

export function ReceptionObserver(props: ObserverProps & { linkToNode?: boolean }) {
    const { observer, observerKey, observerRole, observerNodeId } = useObserverIdentity(props);
    const identity = (
        <NodeReference
            name={observer === observerKey ? observer.slice(0, 6) : observer}
            publicKey={observerKey}
            role={observerRole}
            observer
            linked={!props.linkToNode || !!observerNodeId}
            topRight={
                <span className="group-reception-region">
                    <span className="ks-visually-hidden">Region </span>
                    <bdi>{props.region}</bdi>
                </span>
            }
        />
    );
    if (!props.linkToNode) return identity;
    if (observerNodeId)
        return (
            <Link
                className="group-evidence-link group-reception reception-observer"
                to="/nodes/$nodeId"
                params={{ nodeId: observerNodeId }}
            >
                <span className="ks-visually-hidden">View node </span>
                {identity}
            </Link>
        );
    return <div className="group-reception reception-observer">{identity}</div>;
}
