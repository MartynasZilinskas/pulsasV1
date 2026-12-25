"use client";

import { createLink, Link, Outlet, useMatches } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import { Menu, MenuContent, MenuItem, MenuItemIcon, MenuTrigger } from "@ui-sdk/react/menu";
import type { ComponentProps } from "react";
import {
    investigationSearchParams,
    investigationRoutes,
    presentedInvestigation,
} from "../../receptions/investigation-search";
import { MeshBrandMark } from "../mesh-brand-mark";
import { useAppearance } from "../ui/appearance";
import { HeaderControls } from "./header-controls";
import { NavigationIcon, type NavigationIconName } from "./navigation-icon";
import "./app-shell.css";

const SectionLink = createLink(function SectionAnchor({
    current,
    disabled: _disabled,
    ...props
}: ComponentProps<"a"> & { current: boolean; disabled?: boolean }) {
    // The persistent shell's router links can see a pending destination before the outlet does.
    return (
        <a
            {...props}
            aria-current={current ? "page" : undefined}
            data-status={current ? "active" : undefined}
        />
    );
});

const sections = [
    {
        to: "/packets",
        label: "Packets",
        icon: "packets",
        investigation: investigationRoutes.packets,
    },
    { to: "/channels", label: "Channels", icon: "channels" },
    { to: "/map", label: "Map", icon: "map", investigation: investigationRoutes.map },
    { to: "/nodes", label: "Nodes", icon: "nodes" },
    { to: "/analytics", label: "Analytics", icon: "analytics" },
    { to: "/network-health", label: "Network Health", icon: "health" },
] as const satisfies ReadonlyArray<{
    to: string;
    label: string;
    icon: NavigationIconName;
    investigation?: string;
}>;

export function AppShell() {
    const { appearance, setAppearance } = useAppearance();
    const investigation = useMatches({ select: presentedInvestigation });
    const section = useMatches({
        select: (matches) => {
            const path = matches.at(-1)?.fullPath;
            return path === "/nodes/$nodeId" ? "/nodes" : path;
        },
    });
    const notFound = useMatches({
        select: (matches) =>
            matches.some(({ status, _notFound }) => status === "notFound" || _notFound),
    });
    const search = investigation && investigationSearchParams(investigation.search);
    const mapSelected = investigation?.routeId === investigationRoutes.map;
    const workspaceSelected =
        Boolean(investigation) || section === "/channels" || section === "/nodes";
    const currentSection =
        investigation?.fullPath ??
        (!notFound &&
            sections.find(
                (destination) => destination.to === section && !("investigation" in destination),
            )?.to);
    const overflowSelected = sections.slice(4).some(({ to }) => currentSection === to);

    return (
        <div className={`app-shell${workspaceSelected ? " app-shell-workspace" : ""}`}>
            <Button className="app-skip-link" render={<a href="#app-content" />}>
                Skip to content
            </Button>
            <header className="app-header">
                <Button
                    className="app-brand"
                    aria-label="Pulsas home"
                    render={
                        <Link
                            to="/packets"
                            search={search}
                            state={investigation ? true : undefined}
                        />
                    }
                >
                    <MeshBrandMark size={24} />
                    <span>PULSAS</span>
                </Button>
                <nav className="app-navigation" aria-label="Main navigation">
                    {sections.map((destination, index) => {
                        const { to, label, icon } = destination;
                        return (
                            <Button
                                key={to}
                                aria-label={label}
                                className={`app-nav-link${index > 3 ? " app-desktop-destination" : ""}`}
                                render={
                                    <SectionLink
                                        to={to}
                                        search={"investigation" in destination ? search : undefined}
                                        state={
                                            "investigation" in destination && investigation
                                                ? true
                                                : undefined
                                        }
                                        current={currentSection === to}
                                        activeProps={{}}
                                    />
                                }
                            >
                                <NavigationIcon name={icon} />
                                <span>{label}</span>
                            </Button>
                        );
                    })}
                    <Menu>
                        <MenuTrigger
                            className="app-nav-link app-more-trigger"
                            aria-label="More"
                            data-overflow-selected={overflowSelected ? "" : undefined}
                        >
                            <NavigationIcon name="more" />
                            <span>More</span>
                        </MenuTrigger>
                        <MenuContent
                            className="app-more-menu"
                            align="end"
                            sideOffset={8}
                            collisionPadding={8}
                        >
                            {sections.slice(4).map(({ to, label, icon }) => (
                                <MenuItem
                                    key={to}
                                    value={to}
                                    className="app-more-item"
                                    render={
                                        <SectionLink
                                            to={to}
                                            current={currentSection === to}
                                            activeProps={{}}
                                        />
                                    }
                                >
                                    <MenuItemIcon>
                                        <NavigationIcon name={icon} />
                                    </MenuItemIcon>
                                    {label}
                                </MenuItem>
                            ))}
                        </MenuContent>
                    </Menu>
                </nav>
                <HeaderControls appearance={appearance} setAppearance={setAppearance} />
            </header>
            <main
                className={`app-content${workspaceSelected ? " app-content-workspace" : ""}`}
                id="app-content"
                tabIndex={-1}
            >
                <Outlet />
            </main>
            {!mapSelected && (
                <footer className="app-footer">
                    Pulsas <span aria-hidden="true">·</span> Atviras Tinklas
                </footer>
            )}
        </div>
    );
}
