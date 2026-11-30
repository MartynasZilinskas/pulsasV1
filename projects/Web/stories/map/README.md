# Map stories

Use the Storybook sidebar under **Map**: **Nodes** contains 11 scenarios, **Path evidence** contains 12, and **Packet flow** contains six. **Appearance and recovery** contains the dark-map and basemap-failure stories. Each story opens one fixture; selecting another story starts with a fresh map and inspector. Existing focused story links still work, and the old Catalogue link now opens **Single strong**.

The stories render the same `MapPreview`, `PacketPathChain`, and regional node tools as the app. Map search, selection, candidate filtering, clustering, basemap controls, and playback remain in the canvas where applicable. In **Packet flow**, use the Storybook **Controls** panel to change the time per hop or request reduced motion, then start playback in the canvas. The system reduced-motion preference takes precedence.

From `projects/Web`, run the Storybook interaction and accessibility checks:

```sh
npm run test:storybook -- stories/map/
```

For the full Chromium regression suite, build Storybook and let Playwright serve the static build on loopback:

```sh
npm run build:storybook
npm run test:storybook:visual -- stories/map/map-examples.spec.mjs
```

Both suites use installed Playwright Chromium. Tests never send requests to OpenFreeMap: stories return a fixed local style and tile, and the regression suite intercepts the provider to test failures and recovery.
