"use client";

import {
    Select,
    SelectContent,
    SelectItem,
    SelectItemIndicator,
    SelectLabel,
    SelectTrigger,
    SelectValue,
} from "@ui-sdk/react/select";

export function ListFilter<Value extends string>({
    label,
    items,
    value,
    onChange,
}: {
    label: string;
    items: { value: Value; label: string }[];
    value: Value;
    onChange: (value: Value) => void;
}) {
    return (
        <div className="nodes-filter">
            <Select<Value>
                items={items}
                value={value}
                onValueChange={(next) => onChange(next ?? items[0].value)}
            >
                <SelectLabel>{label}</SelectLabel>
                <SelectTrigger>
                    <SelectValue />
                    <svg
                        aria-hidden="true"
                        viewBox="0 0 16 16"
                        fill="none"
                        stroke="currentColor"
                        strokeWidth="1.5"
                    >
                        <path d="m4 6 4 4 4-4" />
                    </svg>
                </SelectTrigger>
                <SelectContent className="nodes-options" align="end" sideOffset={4}>
                    {items.map((item) => (
                        <SelectItem key={item.value} value={item.value} label={item.label}>
                            {item.label}
                            <SelectItemIndicator aria-hidden="true">✓</SelectItemIndicator>
                        </SelectItem>
                    ))}
                </SelectContent>
            </Select>
        </div>
    );
}

export type RegionFilter = string | null | undefined;

function optionValue(region: RegionFilter) {
    if (region === undefined) return "all";
    return region === null ? "unassigned" : `code:${region}`;
}

export function RegionSelect({
    regions,
    value,
    onChange,
}: {
    regions: ReadonlySet<string | null>;
    value: RegionFilter;
    onChange: (region: RegionFilter) => void;
}) {
    const codes = [...regions];
    // Keep an active filter visible while a snapshot reloads or its last row moves.
    if (value !== undefined && !regions.has(value)) codes.push(value);
    codes.sort((a, b) => {
        if (a === null || b === null) return Number(a === null) - Number(b === null);
        return a.localeCompare(b, "en", { numeric: true });
    });
    const items = [undefined, ...codes].map((code) => ({
        value: optionValue(code),
        label: code === undefined ? "All regions" : (code ?? "Unassigned"),
        code,
    }));
    return (
        <ListFilter
            label="Region"
            items={items}
            value={optionValue(value)}
            onChange={(next) => onChange(items.find((item) => item.value === next)?.code)}
        />
    );
}
