import assert from "node:assert/strict";
import { test } from "node:test";
import { defaultStringifySearch } from "@tanstack/react-router";
import {
    investigationSearchParams,
    parseInvestigationUrl,
    showFullGroup,
    validateInvestigationSearch,
} from "../src/receptions/investigation-search.ts";
import { groupSelection } from "../src/receptions/packet-groups.ts";
import { receptionHistoryFilter } from "../src/receptions/reception-history.ts";

const nodeId = "eba00000-0000-4000-8000-000000000001";
const interval = { from: "2026-03-20T14:00:00.321Z", to: "2026-03-27T14:00:00.321Z" };

test("forwarding investigations carry the same time and selection into groups and receptions", () => {
    for (const kind of ["ALL", "NON_ADVERT", "ADVERT"]) {
        for (const scopeKey of [undefined, "#Kaunas", "code:ABCD", "unscoped"]) {
            const forwarding = { nodeId, kind, scopeKey };
            const url = defaultStringifySearch(
                investigationSearchParams({
                    ...interval,
                    forwarding,
                    regionCodes: ["KUN"],
                    packetTypes: ["ADVERT"],
                    observerIds: ["eba00000-0000-4000-8000-000000000002"],
                }),
            );
            const search = validateInvestigationSearch(parseInvestigationUrl(url));
            const expected = {
                arrivedFrom: "2026-03-20T14:00:00.321000000Z",
                arrivedTo: "2026-03-27T14:00:00.321000000Z",
                forwarding,
                regionCodes: ["KUN"],
                packetTypes: ["ADVERT"],
                observerIds: ["eba00000-0000-4000-8000-000000000002"],
            };
            assert.deepEqual(groupSelection(search).filter, expected);
            assert.deepEqual(receptionHistoryFilter(search), expected);
            assert.equal(showFullGroup(search), false);
            assert.equal(showFullGroup({ ...search, evidence: "all" }), true);
        }
    }
    assert.equal(showFullGroup(interval), true);
});

test("malformed forwarding links never become live or unfiltered investigations", () => {
    const valid = { nodeId, kind: "ALL" };
    assert.throws(() => validateInvestigationSearch({ forwarding: valid }), /arrival range/);
    for (const forwarding of [
        null,
        [],
        nodeId,
        {},
        { nodeId },
        { ...valid, nodeId: "ABCD" },
        { ...valid, kind: "OTHER" },
        ...["", "#", "code:XX", "Kaunas", 1].map((scopeKey) => ({ ...valid, scopeKey })),
    ]) {
        assert.throws(() => validateInvestigationSearch({ ...interval, forwarding }));
    }
});
