import assert from "node:assert/strict";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { createServer } from "vite";
import { createExpression, validateStyleMin } from "@maplibre/maplibre-gl-style-spec";

test("selected markers stay compact across the dot threshold while unselected roles begin at zoom 9 and names at zoom 12", async () => {
    const vite = await createServer({
        root: fileURLToPath(new URL("../", import.meta.url)),
        configFile: false,
        server: { middlewareMode: true, hmr: false, ws: false, watch: null },
        optimizeDeps: { noDiscovery: true },
    });
    try {
        const { applyMapPreviewTheme, branchProperties, offlineStyle } = await vite.ssrLoadModule(
            "/src/components/map/map-preview-style.ts",
        );
        const evaluate = (input, zoom, properties) => {
            if (!Array.isArray(input) || typeof input[0] !== "string") return input;
            const expression = createExpression(input, "test");
            assert.equal(expression.result, "success");
            return expression.value.evaluate({ zoom }, { type: "Point", properties });
        };
        const stable = {
            "preview-raised-confidence-ring": ["paint", ["circle-radius"]],
            "preview-raised-confidence-ink": ["paint", ["circle-radius"]],
            "preview-raised-ordinary-ring": ["paint", ["circle-radius"]],
            "preview-hop-number": ["layout", ["text-offset"]],
            "preview-ambiguous": ["layout", ["text-offset"]],
            "preview-raised-hop": ["layout", ["text-offset"]],
            "preview-raised-ambiguous": ["layout", ["text-offset"]],
        };
        for (const theme of ["light", "dark"]) {
            const style = offlineStyle(theme);
            assert.deepEqual(validateStyleMin(style), []);
            const layer = (id) => style.layers.find((layer) => layer.id === id);
            const branches = Array.from({ length: 65 }, (_, i) => branchProperties(i - 1));
            const markers = branches.map((properties) =>
                evaluate(layer("preview-branch").paint["circle-color"], 8, properties),
            );
            for (const id of ["preview-path", "preview-path-weak"]) {
                const paint = layer(id).paint["line-color"];
                const colors = branches.map((properties) => evaluate(paint, 8, properties));
                assert.deepEqual(colors, markers);
                assert.equal(
                    new Set(colors.map((color) => JSON.stringify(color))).size,
                    colors.length,
                    `${theme} ${id} distinct branches and trunk`,
                );
            }
            for (const properties of [
                {},
                { confidence: "strong" },
                { confidence: "weak", ambiguous: true },
            ]) {
                for (const [id, [group, keys]] of Object.entries(stable)) {
                    for (const key of keys) {
                        const value = layer(id)[group][key];
                        const expected = evaluate(value, 12.5, properties);
                        for (const zoom of [9, 9.1, 11.5, 12, 16])
                            assert.deepEqual(
                                evaluate(value, zoom, properties),
                                expected,
                                `${id} ${key} at ${zoom}`,
                            );
                    }
                }
                for (const zoom of [8.5, 8.99, 9, 9.5, 12.5]) {
                    const evidence = "confidence" in properties;
                    const visibleCircles = evidence
                        ? [
                              ["preview-raised-confidence-ring", 15, 4],
                              ["preview-raised-confidence-ink", 14, 3],
                          ]
                        : [["preview-raised-ordinary-ring", 12.5, 2]];
                    for (const [id, radius, stroke] of visibleCircles) {
                        const circle = layer(id);
                        assert.ok((circle.minzoom ?? 0) <= zoom, `${id} visible at ${zoom}`);
                        assert.equal(
                            evaluate(circle.paint["circle-radius"], zoom, properties),
                            radius,
                            `${id} radius at ${zoom}`,
                        );
                        assert.equal(
                            evaluate(circle.paint["circle-stroke-width"], zoom, properties),
                            stroke,
                            `${id} stroke at ${zoom}`,
                        );
                        if (circle.filter)
                            assert.equal(evaluate(circle.filter, zoom, properties), true);
                    }
                    const hitArea = layer("preview-raised").paint;
                    assert.equal(
                        evaluate(hitArea["circle-radius"], zoom, properties),
                        evidence ? 18 : 22,
                    );
                    assert.equal(
                        evaluate(hitArea["circle-stroke-width"], zoom, properties),
                        evidence ? 0 : 4,
                    );
                    assert.equal(evaluate(hitArea["circle-opacity"], zoom, properties), 0);
                    assert.equal(evaluate(hitArea["circle-stroke-opacity"], zoom, properties), 0);
                    assert.equal(
                        evaluate(layer("preview-raised-ordinary-ring").filter, zoom, properties),
                        !evidence,
                    );
                    assert.equal(
                        evaluate(layer("preview-raised-confidence-ink").filter, zoom, properties),
                        evidence,
                    );
                    if (evidence) {
                        assert.equal(
                            evaluate(
                                layer("preview-raised-confidence-ink").paint["circle-stroke-color"],
                                zoom,
                                properties,
                            ),
                            theme === "dark"
                                ? properties.confidence === "weak"
                                    ? "#ffca82"
                                    : "#92e4bc"
                                : properties.confidence === "weak"
                                  ? "#8b5719"
                                  : "#165e47",
                        );
                        assert.deepEqual(
                            evaluate(
                                layer("preview-raised-hop").layout["text-offset"],
                                zoom,
                                properties,
                            ),
                            [0, -15.5 / 12],
                        );
                        assert.deepEqual(
                            evaluate(
                                layer("preview-raised-ambiguous").layout["text-offset"],
                                zoom,
                                properties,
                            ),
                            [15.5 / 14, 0],
                        );
                    }
                    assert.deepEqual(
                        evaluate(
                            layer("preview-raised-label").layout["text-offset"],
                            zoom,
                            properties,
                        ),
                        [0, (evidence ? 22 : 20) / 12],
                    );
                }
            }
            assert.equal(layer("preview-role").minzoom, 9);
            assert.equal(layer("preview-confidence-ring").maxzoom, 9);
            assert.equal(layer("preview-role-face"), undefined);
            assert.equal(layer("preview-raised-role-face"), undefined);
            const layerIds = style.layers.map(({ id }) => id);
            assert.ok(layerIds.indexOf("preview-raised-role") > layerIds.indexOf("preview-role"));
            const themedIcons = new Map();
            applyMapPreviewTheme(
                {
                    setPaintProperty() {},
                    setLayoutProperty: (id, property, value) => {
                        if (property === "icon-image") themedIcons.set(id, value);
                    },
                },
                theme,
            );
            for (const id of ["preview-role", "preview-raised-role"]) {
                const badge = layer(id);
                const raised = id === "preview-raised-role";
                assert.equal(badge.type, "symbol");
                assert.equal(badge.layout["symbol-z-order"], "source");
                assert.equal(badge.layout["icon-allow-overlap"], true);
                assert.equal(badge.layout["icon-ignore-placement"], true);
                assert.equal(badge.layout["icon-size"] ?? 1, 1);
                const icon = badge.layout["icon-image"];
                assert.deepEqual(themedIcons.get(id), icon);
                const suffix = theme === "dark" ? "-dark" : "";
                for (const zoom of raised ? [8.5, 9.5, 12.5, 18] : [9, 11.5, 12.5, 18]) {
                    assert.ok((badge.minzoom ?? 0) <= zoom);
                    for (const role of ["CLIENT", "ROOM_SERVER", "REPEATER", "SENSOR", "NONE"]) {
                        const roleImage = `node-role-${role}`;
                        assert.equal(evaluate(icon, zoom, { roleImage }), `${roleImage}${suffix}`);
                        for (const confidence of ["weak", "strong"]) {
                            assert.equal(
                                evaluate(icon, zoom, { roleImage, confidence }),
                                `${roleImage}${raised ? "" : `-${confidence}`}${suffix}`,
                            );
                        }
                    }
                    assert.equal(evaluate(icon, zoom, {}), `node-role-NONE${suffix}`);
                }
            }
            const roleFilter = layer("preview-role").filter;
            assert.equal(evaluate(roleFilter, 9, {}), true);
            assert.equal(evaluate(roleFilter, 9, { point_count: 2 }), false);
            assert.equal(evaluate(roleFilter, 9, { presentation: "gap" }), false);
            assert.equal(layer("preview-name").minzoom, 12);
            assert.equal(layer("preview-evidence-name").minzoom, undefined);
            const dot = layer("preview-dot");
            assert.equal(dot.maxzoom, 9);
            assert.deepEqual(dot.filter, roleFilter);
            assert.equal(
                evaluate(layer("preview-confidence-ring").paint["circle-radius"], 8.5, {
                    confidence: "weak",
                }),
                10,
            );
            const hit = layer("preview-marker").paint;
            assert.equal(hit["circle-opacity"], 0);
            assert.equal(hit["circle-stroke-opacity"], 0);
            for (const properties of [{}, { confidence: "weak" }]) {
                const radius = properties.confidence ? 6 : 5;
                assert.equal(evaluate(dot.paint["circle-radius"], 8.99, properties), radius);
                assert.equal(evaluate(hit["circle-radius"], 8.99, properties), radius);
                assert.equal(
                    evaluate(hit["circle-radius"], 9, properties),
                    properties.confidence ? 16 : 18,
                );
            }
            assert.deepEqual(
                layer("preview-raised-label").layout["icon-text-fit-padding"],
                [0, 6, 2, 6],
            );
            const evidence = layer("preview-evidence-name").layout;
            assert.equal(evidence["text-variable-anchor-offset"], undefined);
            assert.equal(evidence["text-anchor"], "top");
            assert.equal(evidence["text-allow-overlap"] ?? false, false);
            assert.deepEqual(evaluate(layer("preview-name").layout["text-offset"], 12.5, {}), [
                0,
                15 / 12,
            ]);
            assert.deepEqual(
                evaluate(layer("preview-raised-label").layout["text-offset"], 12.5, {}),
                [0, 20 / 12],
            );
        }
    } finally {
        await vite.close();
    }
});
