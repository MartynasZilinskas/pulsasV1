import type { ReceptionObserverFragment } from "../../generated/graphql";
import { advertSummary } from "../../receptions/packet-data";
import { PacketSummaryContent } from "./packet-summary";

export function ObserverNodeFact({ node }: { node: ReceptionObserverFragment["matchingNode"] }) {
    return (
        <div>
            <dt>Advertised node</dt>
            <dd>
                {node ? (
                    <>
                        <PacketSummaryContent summary={advertSummary(node, "Unnamed node")} />
                        <div className="observer-node-match">Matched by public key</div>
                    </>
                ) : (
                    "Unknown — no matching advert"
                )}
            </dd>
        </div>
    );
}
