import type { Meta } from "@storybook/react-vite";
import { MapScenario } from "./map-specimens";
import { installMapStoryEnvironment } from "./map-story-environment";

export const mapStoryMeta = {
    component: MapScenario,
    parameters: { layout: "fullscreen", basemap: "ready", controls: { disable: true } },
    beforeEach: ({ parameters }) => installMapStoryEnvironment(parameters.basemap),
} satisfies Meta<typeof MapScenario>;
