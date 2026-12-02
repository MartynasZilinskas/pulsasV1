# Kitchen Sink regression inventory

The catalogue now lives under `stories/`. These examples use shipped components;
the browser suites on app routes still verify the real shell, production layout,
and route-specific interactions. The fullscreen Packets and Channels page stories
also render the shipped route components. Channels substitutes deterministic reads
at the GraphQL boundary in Storybook only.

| Former example or check                                                                                                                                                   | Replacement                                                                                                                        |
| ------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------- |
| Node roles, Client artwork, unknown fallback, avatar sizes, contact and marker contexts, modifiers, picker focus and SDK actions                                          | `node-identity.stories.tsx`, `node-identity.spec.ts`                                                                               |
| Live and stale badge, largest whole elapsed unit, pause and resume, reduced motion, channel icons and mesh mark in both themes                                            | `shared-icons.stories.tsx`, `shared-icons.spec.ts`                                                                                 |
| Loading delay, immediate completion, cancellation and reset, empty results, explicit retry, section and page errors, agent controls, narrow/large text                    | `generic-states.stories.tsx`, `generic-states.spec.ts`; app module loading and recovery remain in `tests/route-states.browser.mjs` |
| Channel directory, kinds, selection, message wrapping, distinct counts and empty conversation                                                                             | `channels/`; real channel navigation, paging, evidence and SDK actions remain in `tests/channels-api.browser.mjs`                  |
| Compact packet and route badge labels, icons, transport, scope and explanations                                                                                           | `packet-evidence/`; also table tooltip interaction in `tests/packet-table-map.browser.mjs`                                         |
| Seven path indicator styles, dense paths, missing or uncertain evidence, keyboard/touch candidate popovers, long candidate list and SDK actions                           | `packet-evidence/`                                                                                                                 |
| Standalone searchable multi-select: independent sections, hidden choices, Only, no matches, keyboard focus, touch and SDK                                                 | `searchable-multi-select.stories.tsx`, `searchable-multi-select.spec.ts`                                                           |
| Older receptions, virtual scrolling, timeline markers and row navigation                                                                                                  | `tests/packets-page.browser.mjs`                                                                                                   |
| Exact reception activation, excluded selection, text selection, previous/next, prefetch, keyboard navigation, focus fallback, desktop inspector and touch drawer          | `tests/packets-page.browser.mjs`; external overview in `tests/map-page.browser.mjs`                                                |
| Search, combining all filters, independently scrolling rail/drawer, editor and calendar bounds, histogram brush/Zoom, filter persistence and SDK commands                 | `tests/packets-page.browser.mjs`, `tests/arrival-time-range.test.mjs`                                                              |
| Map path evidence, nameplates and zoom, clusters and overlap/fan, regional node search, traffic and reduced motion, basemap retry and WebGL recovery, map credits and SDK | `map/*.stories.tsx`, `map/map-examples.spec.mjs`; shipped Map workspace and resize coverage remain in `tests/map-page.browser.mjs` |
| Navigation, footer, skip link and keyboard/touch/SDK shell controls                                                                                                       | `tests/app-shell.browser.mjs`                                                                                                      |
| Appearance initialization, system preference, persistence/synchronization, keyboard/touch focus and sizes, contrast, theme propagation and texture                        | `tests/appearance.browser.mjs`; unchanged explicitly themed samples in `shared-icons.spec.ts`                                      |

The Storybook sidebar selects loading, failure, and map examples. Controls set
the node explorer’s role and modifiers, the packet path indicator style, and
packet-flow timing and reduced motion. Test-only examples exercise interactions
that would otherwise change the public map examples on load. Playback, candidate
visibility, Retry, node search, and Only remain interactive in the canvas.

Story specs check the original narrow-layout assertions against their individual
components rather than depending on one long showcase page.
