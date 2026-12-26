import assert from "node:assert/strict";

const panels = {
    "network-health": ["NetworkHealth", "observerReportFindings", observerReports],
    "observer-reception": ["ObserverReceptionHealth", "observerReceptionFindings", reception],
    "repeater-activity": ["RepeaterActivityHealth", "repeaterActivityFindings", activity],
    "forwarding-decline": ["ForwardingDeclineHealth", "forwardingDeclineFindings", forwarding],
    "link-decline": ["LinkDeclineHealth", "linkDeclineFindings", lostLink],
    "distant-link": ["DistantLinkHealth", "distantLinkFindings", distantLink],
    "night-gap": ["NightGapHealth", "nightGapFindings", nightGap],
    propagation: ["PropagationHealth", "propagationFindings", propagation],
    "routing-loop": ["RoutingLoopHealth", "routingLoopFindings", routingLoop],
    "route-change": ["RouteChangeHealth", "routeChangeFindings", routeChange],
    "resolution-decline": ["ResolutionDeclineHealth", "resolutionDeclineFindings", resolution],
};

export async function checkPanel(page, origin, panel, id) {
    assert.ok(Object.hasOwn(panels, panel), `Unknown Network Health panel: ${panel}`);
    assert.ok(id, `Missing ${panel} fixture ID`);
    const [operation, field, check] = panels[panel];
    // Firefox BiDi does not expose the POST body to Playwright response listeners.
    await page.addInitScript((operation) => {
        const send = window.fetch;
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string" &&
                JSON.parse(args[1].body).operationName === operation
            ) {
                window.healthRead = {
                    status: response.status,
                    body: await response.clone().text(),
                };
            }
            return response;
        };
    }, operation);
    await page.goto(`${origin}/network-health`);
    await page.waitForFunction(() => window.healthRead);
    const { status, body } = await page.evaluate(() => window.healthRead);
    assert.equal(status, 200, `${operation}: HTTP ${status}`);
    const { data, errors } = JSON.parse(body);
    assert.equal(errors, undefined, `${operation} returned GraphQL errors`);
    const findings = data[field].edges.map(({ node }) => node);
    await check(page, findings, id);
}

function active(findings, matches) {
    const results = findings.filter((node) => !node.recoveredAt && matches(node));
    assert.equal(results.length, 1, "Expected one matching active finding on the first page");
    return results[0];
}

function article(page, hasText, name = "Warnings") {
    return page.getByRole("region", { name, exact: true }).getByRole("article").filter({ hasText });
}

async function openNode(report, name, id) {
    await report.page().setViewportSize({ width: 320, height: 640 });
    await report.getByRole("link", { name }).click();
    await report.page().waitForURL(new URL(`/nodes/${id}`, report.page().url()).href);
    await report.page().getByRole("heading", { name: "Node details", level: 1 }).waitFor();
}

async function history(report, id) {
    const link = report.getByRole("link", { name: /Packet history/ });
    const url = new URL(await link.getAttribute("href"), report.page().url());
    assert.equal(url.pathname, "/packets");
    assert.equal(url.searchParams.get("packetMode"), "receptions");
    assert.deepEqual(JSON.parse(url.searchParams.get("observerIds")), [id]);
    return url.searchParams;
}

async function observerReports(page, findings, id) {
    assert.equal(findings.length, 2);
    assert.ok(findings.some((node) => node.observerId === id));
    assert.equal(new Set(findings.map((node) => node.observerId)).size, 2);
    for (const name of ["synthetic-observer-2", "synthetic-observer-3"]) {
        const node = active(findings, (node) => node.observerName === name);
        assert.equal(node.assessment, "INGESTION_FAILURE");
        assert.deepEqual(node.regionCodes, ["TST"]);
        const report = article(
            page,
            "The Worker observed an ingestion interruption",
            node.severity === "WARNING" ? "Warnings" : "Observations",
        ).filter({
            has: page.getByRole("heading", { name, exact: true }),
        });
        await report.getByText("Regions that lost this feed: TST", { exact: true }).waitFor();
        await history(report, node.observerId);
    }
    assert.doesNotMatch(await page.getByRole("main").innerText(), /synthetic-observer-1/);
}

async function reception(page, findings, id) {
    const node = active(findings, (node) => node.observerId === id && !node.insufficientEvidence);
    assert.equal(Number(node.receptions), 0);
    assert.ok(Number(node.expectedReceptions) > 0);
    assert.equal(node.noiseFloor, null);
    const drop = article(page, "Sustained reception drop");
    await drop.getByText(String(node.expectedReceptions), { exact: true }).first().waitFor();
    const params = await history(drop, id);
    assert.equal(params.get("from"), node.from);
    assert.equal(params.get("to"), node.to);
}

async function activity(page, findings, id) {
    const node = active(findings, (node) => node.nodeId === id && !node.coverageUnknown);
    assert.ok(node.lastAdvert);
    const warning = article(page, "Inactive repeater");
    await warning
        .getByText(`${node.reportingObservers} of ${node.usualObservers} usual observers reporting`)
        .waitFor();
    await openNode(warning, /Node details/, id);
}

async function forwarding(page, findings, id) {
    const node = active(findings, (node) => node.nodeId === id && !node.insufficientEvidence);
    assert.ok(node.lastAdvert);
    const warning = article(page, "Forwarding declined despite a recent advert");
    await warning
        .getByText(`${node.forwarded} actual · ${node.expectedForwarded} expected`, { exact: true })
        .first()
        .waitFor();
    await openNode(warning, /Repeater traffic/, id);
    await page.getByRole("region", { name: "Repeater traffic" }).waitFor();
}

function direction(node) {
    assert.notEqual(node.toNodeId, node.fromNodeId);
    return `${node.fromName?.trim() || node.fromNodeId} to ${node.toName?.trim() || node.toNodeId}`;
}

async function neighbors(page, report, node) {
    await report.getByRole("heading", { name: direction(node), exact: true }).waitFor();
    await openNode(report, /Neighbor history/, node.fromNodeId);
    await page.getByRole("region", { name: "Neighbors", exact: true }).waitFor();
}

async function lostLink(page, findings, id) {
    const node = active(
        findings,
        (node) => node.fromNodeId === id && !node.coverageUnknown && node.lost,
    );
    assert.equal(node.recentHours, 0);
    await neighbors(page, article(page, "Link lost · no activity observed"), node);
}

async function distantLink(page, findings, id) {
    const node = active(findings, (node) => node.fromNodeId === id && !node.historyUnknown);
    assert.ok(node.fromLocationSource && node.toLocationSource);
    await neighbors(page, article(page, "New distant link", "Observations"), node);
}

async function nightGap(page, findings, id) {
    const node = active(findings, (node) => node.nodeId === id && !node.coverageUnknown);
    assert.ok(node.periods.length > 0);
    assert.equal(node.periods.length, node.affectedNights);
    const warning = article(page, "Recurring overnight gaps");
    await warning
        .getByText(
            `${node.affectedNights} affected · ${node.coveredNights} with sufficient coverage`,
        )
        .waitFor();
    await openNode(warning, /Node details/, id);
}

async function propagation(page, findings, id) {
    const node = active(findings, (node) => node.id === id);
    assert.ok(node.links.some((link) => !link.historyUnknown));
    const report = article(page, "Possible propagation event", "Observations");
    await report.getByText(`${node.fromArea} and ${node.toArea}`, { exact: true }).waitFor();
    const links = report.getByRole("list", { name: "Participating links" });
    assert.equal(await links.getByRole("listitem").count(), node.links.length);
}

async function routingLoop(page, findings, id) {
    const node = active(findings, (node) => node.nodeId === id && !node.coverageUnknown);
    assert.ok(node.examples.length > 0);
    const report = article(page, "Recurring routing loops");
    await report
        .getByText(`${node.affectedReceptions} of ${node.eligibleReceptions} eligible`)
        .waitFor();
    await openNode(report, /Node details/, id);
}

async function routeChange(page, findings, id) {
    const node = active(findings, (node) => node.id === id && !node.coverageUnknown);
    assert.equal(node.currentHops, null);
    assert.ok(node.bridgeNodeId);
    const report = article(page, "No route observed").filter({
        has: page.getByRole("heading", { name: direction(node), exact: true }),
    });
    await openNode(report, /Simulated bridge removal/, node.bridgeNodeId);
}

async function resolution(page, findings, id) {
    const node = active(findings, (node) => node.id === id && !node.coverageUnknown);
    assert.equal(node.regionCode, "TST");
    assert.ok(node.newCollisions.length > 0);
    const report = article(page, "Hop resolution declined");
    await report
        .getByRole("heading", {
            name: `TST · ${node.prefixBytes} ${node.prefixBytes === 1 ? "byte" : "bytes"}`,
            exact: true,
        })
        .waitFor();
    await report
        .getByText(`New collisions may explain the decline: ${node.newCollisions.join(", ")}`, {
            exact: true,
        })
        .waitFor();
    await page.setViewportSize({ width: 320, height: 640 });
    await report.getByRole("link", { name: /Path Quality/ }).click();
    await page.waitForURL(new URL("/analytics?view=quality", page.url()).href);
    await page.getByRole("tab", { name: "Path quality", selected: true }).waitFor();
    await page.getByRole("heading", { name: "Flood hop quality" }).waitFor();
}
