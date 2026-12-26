"use client";

import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { Tabs, TabsList, TabsPanel, TabsTab } from "@ui-sdk/react/tabs";
import { useState } from "react";
import { NodeModifierIcon } from "../../components/nodes/node-role";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import { LucideGlyph } from "../../components/ui/lucide-glyph";
import { PathQualityDocument, type PathQualityQuery } from "../../generated/graphql";
import { packetGraphQL } from "../../receptions/packet-data";
import { useObserverLabels } from "../../receptions/use-packet-filter-options";
import { ListFilter, RegionSelect } from "../nodes/list-filter";
import { NodeLink } from "../nodes/node-link";
import { packetCount } from "../nodes/observer-values";
import { ObservationPeriod, observationRange, type Period } from "../observation-period";
import { MeshTraffic } from "./mesh-traffic";
import { ObserverActivity } from "./observer-activity";
import "../nodes/page.css";
import "./page.css";

type Quality = PathQualityQuery["meshPathQuality"];
type Width = Quality["widths"][number];

const outcomes = [
    ["resolved", "Resolved"],
    ["ambiguous", "Ambiguous"],
    ["unresolved", "Unresolved"],
    ["unknown", "Unknown"],
    ["pending", "Unassessed / pending"],
    ["excluded", "Policy excluded"],
    ["rejected", "Rejected advert"],
    ["unsupported", "Unsupported"],
] as const;

type AnalyticsView = "traffic" | "quality" | "observers";

export default function AnalyticsPage({
    view,
    onViewChange,
}: {
    view: AnalyticsView;
    onViewChange: (view: AnalyticsView) => void;
}) {
    return (
        <section className="app-section analytics" aria-labelledby="section-heading">
            <h1 id="section-heading" className="ks-visually-hidden">
                Analytics
            </h1>
            <Tabs<AnalyticsView>
                value={view}
                activation="manual"
                onValueChange={(next) => {
                    if (next) onViewChange(next);
                }}
            >
                <MeshTraffic active={view === "traffic"}>
                    <TabsList aria-label="Analytics view">
                        <TabsTab value="traffic">
                            <LucideGlyph name="waypoints" />
                            Mesh
                        </TabsTab>
                        <TabsTab value="quality">
                            <LucideGlyph name="route" />
                            Path quality
                        </TabsTab>
                        <TabsTab value="observers">
                            <NodeModifierIcon modifier="observer" />
                            Observers
                        </TabsTab>
                    </TabsList>
                </MeshTraffic>
                <TabsPanel value="quality" className="path-quality" keepMounted>
                    <PathQuality active={view === "quality"} />
                </TabsPanel>
                <TabsPanel value="observers" className="observer-activity" keepMounted>
                    <ObserverActivity active={view === "observers"} />
                </TabsPanel>
            </Tabs>
        </section>
    );
}

function PathQuality({ active }: { active: boolean }) {
    const [period, setPeriod] = useState<Period>("24h");
    const [regionCode, setRegion] = useState<string>();
    const [observerId, setObserver] = useState<string>();
    const query = useQuery({
        enabled: active,
        queryKey: ["path-quality", period, regionCode, observerId],
        queryFn: async ({ signal }) => {
            const result = await packetGraphQL().request({
                document: PathQualityDocument,
                variables: { ...observationRange(period), regionCode, observerId },
                signal,
            });
            return result.meshPathQuality;
        },
        // Keep filter choices available during a change, never the previous counts.
        placeholderData: keepPreviousData,
        gcTime: 0,
        retry: false,
    });
    const observers = new Set(query.data?.observers);
    if (observerId) observers.add(observerId);
    const labels = useObserverLabels(active && observers.size > 0);
    if (!active) return null;
    const items = [...observers].map((id) => ({ value: id, label: labels.get(id) ?? id }));
    items.sort((a, b) => a.label.localeCompare(b.label));
    return (
        <>
            <h2>Flood hop quality</h2>
            <p>
                Each hop in a recorded flood path counts once. Direct routes, traces and empty paths
                are not counted. These figures don’t measure packet loss.
            </p>
            <div className="analytics-filters" role="group" aria-label="Flood hop filters">
                <div>
                    <span>Period</span>
                    <ObservationPeriod label="Quality period" value={period} onChange={setPeriod} />
                </div>
                <RegionSelect
                    regions={new Set(query.data?.regions)}
                    value={regionCode}
                    onChange={(code) => setRegion(code ?? undefined)}
                />
                <ListFilter
                    label="Observer"
                    items={[{ value: "all", label: "All observers" }, ...items]}
                    value={observerId ?? "all"}
                    onChange={(id) => setObserver(id === "all" ? undefined : id)}
                />
            </div>
            {query.isPending || query.isPlaceholderData ? (
                <LoadingState label="Loading flood hop quality" />
            ) : query.isError ? (
                <SectionError
                    title="Couldn’t load flood hop quality"
                    description="Try again or change the filters."
                    onRetry={() => void query.refetch()}
                />
            ) : (
                <>
                    <p>
                        History coverage is unknown. Retained observations for this period may have
                        gaps.
                    </p>
                    <OutcomeTable
                        widths={query.data.widths}
                        minimum={query.data.minimumHopPrefixBytes}
                    />
                    <Collisions collisions={query.data.collisions} />
                </>
            )}
        </>
    );
}

function bytes(width: number) {
    return `${width} ${width === 1 ? "byte" : "bytes"}`;
}

function OutcomeTable({ widths, minimum }: { widths: readonly Width[]; minimum: number }) {
    const ordered = [...widths].sort((a, b) => a.width - b.width);
    const observed = ordered.some((row) => outcomes.some(([key]) => Number(row[key]) > 0));
    return (
        <section aria-labelledby="widths-heading">
            <h3 id="widths-heading">Hops by prefix width</h3>
            <p>
                Current minimum: <strong>{bytes(minimum)}</strong>. Policy exclusions include hops
                excluded when assessed or disabled now. Unassessed hops aren’t necessarily queued.
            </p>
            {!observed && <p role="status">No flood hops observed for this selection.</p>}
            {ordered.length > 0 && (
                <table aria-labelledby="widths-heading">
                    <thead>
                        <tr>
                            <th scope="col">Outcome</th>
                            {ordered.map(({ width }) => (
                                <th scope="col" key={width}>
                                    {bytes(width)}
                                    {width < minimum && <span>Disabled</span>}
                                </th>
                            ))}
                        </tr>
                    </thead>
                    <tbody>
                        {outcomes.map(([key, label]) => (
                            <tr key={key}>
                                <th scope="row">{label}</th>
                                {ordered.map((row) => (
                                    <td key={row.width}>{packetCount(Number(row[key]))}</td>
                                ))}
                            </tr>
                        ))}
                    </tbody>
                </table>
            )}
        </section>
    );
}

function Collisions({ collisions }: Pick<Quality, "collisions">) {
    const actual = collisions.filter((item) => Number(item.ambiguous) > 0);
    const possible = collisions.filter((item) => item.catalogueIds.length > 1);
    return (
        <>
            <section aria-labelledby="ambiguous-heading">
                <h3 id="ambiguous-heading">Observed ambiguity</h3>
                <p>
                    Ambiguous hops in this selection and the repeater candidates saved with those
                    assessments.
                </p>
                {!actual.length ? (
                    <p>No ambiguous prefixes observed.</p>
                ) : (
                    <ul aria-label="Observed ambiguity">
                        {actual.map(({ width, prefix, ambiguous, candidateIds }) => (
                            <li key={`${width}/${prefix}`}>
                                <strong>
                                    <code>{prefix}</code> · {bytes(width)}
                                </strong>
                                <span>Ambiguous hops: {packetCount(Number(ambiguous))}</span>
                                <Repeaters label="Saved candidates" ids={candidateIds} />
                            </li>
                        ))}
                    </ul>
                )}
            </section>
            <section aria-labelledby="collisions-heading">
                <h3 id="collisions-heading">Possible catalogue collisions</h3>
                <p>
                    Repeaters sharing an enabled prefix now, regardless of period, region or
                    observer. A shared prefix need not have appeared in traffic.
                </p>
                {!possible.length ? (
                    <p>No current catalogue collisions.</p>
                ) : (
                    <ul aria-label="Possible catalogue collisions">
                        {possible.map(({ width, prefix, catalogueIds }) => (
                            <li key={`${width}/${prefix}`}>
                                <strong>
                                    <code>{prefix}</code> · {bytes(width)}
                                </strong>
                                <Repeaters label="Current repeaters" ids={catalogueIds} />
                            </li>
                        ))}
                    </ul>
                )}
            </section>
        </>
    );
}

function Repeaters({ label, ids }: { label: string; ids: readonly string[] }) {
    return (
        <div className="quality-repeaters">
            <span>
                {label}: {packetCount(ids.length)}
            </span>
            {ids.map((id) => (
                <NodeLink key={id} id={id} />
            ))}
        </div>
    );
}
