import { Field, FieldLabel } from "@ui-sdk/react/field";
import { Input } from "@ui-sdk/react/input";
import { useState } from "react";
import { useStore } from "zustand";
import { PublicKey } from "../../components/public-key";
import { nodeRegistryStore, searchMeshNodes } from "../../nodes/node-registry";
import "./page.css";

export default function NodesPage() {
    const [query, setQuery] = useState("");
    const { nodesById, loadStatus, syncStatus } = useStore(nodeRegistryStore);
    const matches = searchMeshNodes(nodesById, query);

    let status = "";
    if (loadStatus === "idle") status = "Node registry not connected.";
    else if (loadStatus === "loading") status = "Loading nodes…";
    else if (loadStatus === "error" || loadStatus === "interrupted")
        status = "Couldn’t load the full node list. Reload the page to try again.";
    else if (syncStatus === "stale") status = "Live updates stopped. Nodes may be out of date.";

    let summary = "";
    if (matches.length > 0)
        summary = `${matches.length} ${matches.length === 1 ? "node" : "nodes"}`;
    else if (nodesById.size > 0) summary = "No matching nodes.";
    else if (loadStatus === "complete") summary = "No nodes in the registry.";

    return (
        <section className="app-section nodes-page" aria-labelledby="nodes-heading">
            <h1 id="nodes-heading">Nodes</h1>
            <Field>
                <FieldLabel>Search nodes</FieldLabel>
                <Input
                    type="search"
                    placeholder="Name, public key or ID"
                    autoComplete="off"
                    spellCheck={false}
                    value={query}
                    onValueChange={setQuery}
                />
            </Field>
            <output>{[summary, status].filter(Boolean).join(" · ")}</output>
            {matches.length > 0 && (
                <ul>
                    {matches.map((node) => (
                        <li key={node.id}>
                            <strong>{node.name?.trim() || "Unnamed node"}</strong>
                            <PublicKey value={node.publicKey} />
                        </li>
                    ))}
                </ul>
            )}
        </section>
    );
}
