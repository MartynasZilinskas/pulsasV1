"use client";

import { createLink, Link, Outlet, useMatches } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import { Menu, MenuContent, MenuItem, MenuItemIcon, MenuTrigger } from "@ui-sdk/react/menu";
import {
    Select,
    SelectContent,
    SelectItem,
    SelectItemIndicator,
    SelectLabel,
    SelectTrigger,
    SelectValue,
} from "@ui-sdk/react/select";
import type { ComponentProps } from "react";
import {
    investigationSearchParams,
    investigationRoutes,
    presentedInvestigation,
} from "../../receptions/investigation-search";
import { MeshBrandMark } from "../mesh-brand-mark";
import { useAppearance } from "../ui/appearance";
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
    { to: "/observers", label: "Observers", icon: "observers" },
    { to: "/analytics", label: "Analytics", icon: "analytics" },
] as const satisfies ReadonlyArray<{
    to: string;
    label: string;
    icon: NavigationIconName;
    investigation?: string;
}>;

const appearances = [
    { value: "system", label: "System" },
    { value: "light", label: "Light" },
    { value: "dark", label: "Dark" },
] satisfies { value: "system" | "light" | "dark"; label: string }[];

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
                <div className="app-appearance">
                    <Select<"system" | "light" | "dark">
                        items={appearances}
                        value={appearance}
                        onValueChange={(value) => {
                            if (value !== null) setAppearance(value);
                        }}
                    >
                        <SelectLabel className="ks-visually-hidden">Appearance</SelectLabel>
                        <SelectTrigger className="app-appearance-trigger">
                            <svg
                                aria-hidden="true"
                                viewBox="0 0 20 20"
                                fill="none"
                                stroke="currentColor"
                                strokeWidth="1.4"
                            >
                                <circle cx="10" cy="10" r="6.5" />
                                <path
                                    d="M10 3.5a6.5 6.5 0 0 1 0 13Z"
                                    fill="currentColor"
                                    stroke="none"
                                />
                            </svg>
                            <SelectValue />
                            <svg
                                className="app-appearance-chevron"
                                aria-hidden="true"
                                viewBox="0 0 16 16"
                                fill="none"
                                stroke="currentColor"
                                strokeWidth="1.4"
                            >
                                <path d="m4 6 4 4 4-4" />
                            </svg>
                        </SelectTrigger>
                        <SelectContent
                            className="app-appearance-content"
                            align="end"
                            sideOffset={6}
                            collisionPadding={8}
                        >
                            {appearances.map(({ value, label }) => (
                                <SelectItem
                                    className="app-appearance-item"
                                    key={value}
                                    value={value}
                                    label={label}
                                >
                                    <span>{label}</span>
                                    <SelectItemIndicator aria-hidden="true">✓</SelectItemIndicator>
                                </SelectItem>
                            ))}
                        </SelectContent>
                    </Select>
                </div>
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
