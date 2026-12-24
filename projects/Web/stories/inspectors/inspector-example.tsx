import { Button } from "@ui-sdk/react/button";
import { useRef, useState, type MouseEvent, type ReactNode } from "react";
import { flushSync } from "react-dom";
import type { PacketPathCandidate } from "../../src/components/packets/packet-path-chain";
import { PacketPathSection } from "../../src/components/packets/packet-path-section";
import { usePathInvestigation } from "../../src/components/packets/path-investigation";
import { ReceptionPacketOverview } from "../../src/components/packets/reception-packet-overview";
import {
    Panel,
    PanelActionBar,
    PanelActionGroup,
    PanelBody,
    PanelHeader,
    PanelIconButton,
} from "../../src/components/ui/panel";
import { CopyButton, NodeOverview } from "../../src/routes/nodes/node-overview";
import { GroupOverview, ParentGroup } from "../../src/routes/packets/group-overview";
import "../../src/routes/packets/packet-traffic-workspace.css";
import { investigatedPath } from "../packet-evidence/path-fixtures";
import { InspectorEnvironment } from "./inspector-environment";
import { groupRow, nodeFor, now, receptions } from "./inspector-fixtures";
import "./inspector-example.css";

type Reception = (typeof receptions)[number];
type Example = { initial: "group" | "node" | "observer" | number; grouped?: boolean };
const neighbors = investigatedPath.hops[0].candidates;

function ReceptionContent({
    example,
    grouped,
    openGroup,
    select,
    inspect,
    simulate,
}: {
    example: Reception;
    grouped: boolean;
    openGroup: () => void;
    select: (id: string) => void;
    inspect: (candidate: PacketPathCandidate, hopId: string) => void;
    simulate: (action: string) => void;
}) {
    const { overview, path, groupContext } = example;
    const investigation = usePathInvestigation(path);
    return (
        <ReceptionPacketOverview
            fixture={false}
            inspector
            overview={overview}
            now={now}
            groupContext={groupContext}
            onSelectReception={(row) => select(row.id)}
            parentGroup={
                !grouped && overview.reception.row.sharedPayloadId ? (
                    <ParentGroup
                        group={groupRow.group!}
                        inInspector
                        refreshing={false}
                        onView={openGroup}
                    />
                ) : undefined
            }
            pathSection={
                <>
                    {overview.packet?.path.kind === "direct" && (
                        <p className="reception-packet-note">
                            Remaining route · Path assessment not supported
                        </p>
                    )}
                    <PacketPathSection
                        investigation={investigation}
                        source={path.source}
                        observer={path.observer}
                        onShowEndpoint={(point) =>
                            simulate(`Focus endpoint on map: ${point.join(", ")}`)
                        }
                        onInspectNode={({ candidate, hop }) => inspect(candidate, hop.id)}
                        map={{
                            onViewPath: () => simulate("View path on map"),
                            onViewHop: ({ hopNumber, candidate }) =>
                                simulate(`Focus hop ${hopNumber} on map: ${candidate.name}`),
                        }}
                    />
                </>
            }
        />
    );
}

function Inspection({ initial, grouped = false, close }: Example & { close: () => void }) {
    const [reception, setReception] = useState(
        typeof initial === "number" ? receptions[initial] : undefined,
    );
    const [fromGroup, setFromGroup] = useState(grouped || initial === "group");
    const [candidate, setCandidate] = useState<PacketPathCandidate | undefined>(
        initial === "node"
            ? neighbors[0]
            : initial === "observer"
              ? investigatedPath.hops[1].candidates[0]
              : undefined,
    );
    const [hidden, setHidden] = useState(false);
    const [feedback, simulate] = useState("");
    const root = useRef<HTMLElement>(null);
    const groupTrigger = useRef<HTMLElement | null>(null);
    const hopTrigger = useRef<HTMLElement | null>(null);
    const node = candidate && nodeFor(candidate);
    const peers = fromGroup
        ? receptions.filter((item) => item.pathKey === reception?.pathKey)
        : receptions;
    const position = reception ? peers.indexOf(reception) : -1;

    function navigate(change: () => void, trigger?: HTMLElement | null) {
        flushSync(() => {
            simulate("");
            change();
        });
        (trigger ?? root.current?.querySelector<HTMLElement>(".panel:not([hidden])"))?.focus();
    }

    function select(id: string) {
        const next = receptions.find((item) => item.overview.reception.row.id === id);
        if (!next) return;
        const active = root.current?.ownerDocument.activeElement;
        groupTrigger.current =
            active instanceof HTMLElement && root.current?.contains(active) ? active : null;
        navigate(() => setReception(next));
    }

    function capture(event: MouseEvent<HTMLElement>) {
        if (!(event.target instanceof Element)) return;
        const link = event.target.closest("a");
        const copy = event.target.closest(
            'button[aria-label="Copy link"], button[aria-label="Copy public key"]',
        );
        if (link || copy) {
            event.preventDefault();
            event.stopPropagation();
            simulate(
                copy?.getAttribute("aria-label") ??
                    link?.getAttribute("aria-label") ??
                    `Open ${link?.getAttribute("href")?.split("?")[0]}`,
            );
        } else simulate("");
    }

    const hide = (
        <PanelIconButton
            label="Hide"
            tooltip="Hide and keep selection"
            onClick={() => setHidden(true)}
        >
            −
        </PanelIconButton>
    );
    const header = (title: string, leading?: ReactNode) => (
        <PanelHeader
            leading={leading}
            title={<h3>{title}</h3>}
            trailing={
                <>
                    <CopyButton />
                    {hide}
                    <PanelIconButton
                        label="Close"
                        tooltip="Close and clear selection"
                        onClick={close}
                    >
                        ×
                    </PanelIconButton>
                </>
            }
        />
    );

    return (
        <main
            className="inspector-example"
            ref={root}
            onClickCapture={capture}
            onAuxClickCapture={capture}
        >
            <h1 className="ks-visually-hidden">Pulsas inspector preview</h1>
            {!node && !hidden && <h2 className="ks-visually-hidden">Packets</h2>}
            {hidden && (
                <Button
                    className="node-action"
                    autoFocus
                    onClick={() => navigate(() => setHidden(false))}
                >
                    Show{" "}
                    {node
                        ? "node overview"
                        : reception
                          ? "reception details"
                          : "packet group overview"}
                </Button>
            )}
            {fromGroup && (
                <Panel
                    className="panel-inspector ks-reception-details"
                    tabIndex={-1}
                    aria-label="Packet group overview"
                    hidden={hidden || !!reception}
                >
                    {header("Packet group overview")}
                    <PanelBody inset={false} scrollable={false}>
                        <GroupOverview
                            completeGroup
                            row={groupRow}
                            now={now}
                            refreshing={false}
                            onReception={select}
                            onMap={() => simulate("View packet group on map")}
                        />
                    </PanelBody>
                </Panel>
            )}
            {reception && (
                <Panel
                    className="panel-inspector ks-reception-details"
                    tabIndex={-1}
                    aria-label="Reception details"
                    hidden={hidden || !!node}
                >
                    {header(
                        "Reception details",
                        fromGroup && (
                            <PanelIconButton
                                label="Back to group overview"
                                onClick={() =>
                                    navigate(() => setReception(undefined), groupTrigger.current)
                                }
                            >
                                ←
                            </PanelIconButton>
                        ),
                    )}
                    {peers.length > 1 && (
                        <PanelActionBar className="ks-reception-browse">
                            <PanelActionGroup aria-label="Browse receptions">
                                <PanelIconButton
                                    label="Previous reception"
                                    disabled={!peers[position - 1]}
                                    onClick={() => setReception(peers[position - 1])}
                                >
                                    ↑
                                </PanelIconButton>
                                <PanelIconButton
                                    label="Next reception"
                                    disabled={!peers[position + 1]}
                                    onClick={() => setReception(peers[position + 1])}
                                >
                                    ↓
                                </PanelIconButton>
                                <span role="status" className="group-meta">
                                    {position + 1} of {peers.length}
                                    {fromGroup && " on this path"}
                                </span>
                            </PanelActionGroup>
                        </PanelActionBar>
                    )}
                    <PanelBody
                        className="packets-reception-overview"
                        inset={false}
                        scrollable={false}
                    >
                        <ReceptionContent
                            key={reception.overview.reception.row.id}
                            example={reception}
                            grouped={fromGroup}
                            select={select}
                            openGroup={() =>
                                navigate(() => {
                                    setFromGroup(true);
                                    setReception(undefined);
                                })
                            }
                            inspect={(item, hopId) => {
                                hopTrigger.current =
                                    root.current?.querySelector(
                                        `[data-hop-id="${CSS.escape(hopId)}"]`,
                                    ) ?? null;
                                navigate(() => setCandidate(item));
                            }}
                            simulate={simulate}
                        />
                    </PanelBody>
                </Panel>
            )}
            {node && (
                <Panel
                    className="panel-inspector nodes-overview ks-reception-details"
                    tabIndex={-1}
                    aria-label="Node overview"
                    hidden={hidden}
                >
                    <NodeOverview
                        nodeId={node.id}
                        node={node}
                        close={close}
                        onSelect={(id) => {
                            const neighbor = neighbors.find(
                                (item) => item.assessment?.nodeId === id,
                            );
                            if (neighbor) navigate(() => setCandidate(neighbor));
                        }}
                        receptionActions={{
                            hide,
                            back: reception && (
                                <PanelIconButton
                                    label="Back to reception"
                                    onClick={() =>
                                        navigate(() => setCandidate(undefined), hopTrigger.current)
                                    }
                                >
                                    ←
                                </PanelIconButton>
                            ),
                        }}
                    />
                </Panel>
            )}
            <output className="inspector-feedback">{feedback && `Simulated: ${feedback}`}</output>
        </main>
    );
}

export function InspectorExample(props: Example) {
    const [closed, setClosed] = useState(false);
    return closed ? (
        <main className="inspector-example">
            <Button className="node-action" autoFocus onClick={() => setClosed(false)}>
                Reopen inspector
            </Button>
        </main>
    ) : (
        <InspectorEnvironment>
            <Inspection {...props} close={() => setClosed(true)} />
        </InspectorEnvironment>
    );
}
