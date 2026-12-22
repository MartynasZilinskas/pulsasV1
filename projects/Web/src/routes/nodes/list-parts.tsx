"use client";

import { Button } from "@ui-sdk/react/button";
import type { ReactNode } from "react";

const sortIcons = {
    none: "m4.5 6 3.5-3.5L11.5 6m-7 4 3.5 3.5 3.5-3.5",
    ascending: "M8 13.5v-11m-4.5 4.5L8 2.5 12.5 7",
    descending: "M8 2.5v11M3.5 9 8 13.5 12.5 9",
};

export type ListSort<Column> = { column: Column; direction: "ascending" | "descending" };

export function ListColumns<Column extends string>({
    columns,
    sort,
    onSort,
}: {
    columns: readonly (readonly [Column, string])[];
    sort: ListSort<Column>;
    onSort: (sort: ListSort<Column>) => void;
}) {
    return (
        <>
            <colgroup>
                {columns.map(([column]) => (
                    <col key={column} className={`nodes-col-${column}`} />
                ))}
            </colgroup>
            <thead>
                <tr>
                    {columns.map(([column, label]) => {
                        const direction = column === sort.column ? sort.direction : undefined;
                        return (
                            <th key={column} scope="col" aria-sort={direction}>
                                <Button
                                    aria-label={`Sort by ${label}`}
                                    onClick={() =>
                                        onSort({
                                            column,
                                            direction:
                                                direction === "ascending"
                                                    ? "descending"
                                                    : "ascending",
                                        })
                                    }
                                >
                                    <svg
                                        aria-hidden="true"
                                        width="14"
                                        height="14"
                                        viewBox="0 0 16 16"
                                        fill="none"
                                        stroke="currentColor"
                                        strokeWidth="1.25"
                                        strokeLinecap="round"
                                        strokeLinejoin="round"
                                    >
                                        <path d={sortIcons[direction ?? "none"]} />
                                    </svg>
                                    {label}
                                </Button>
                            </th>
                        );
                    })}
                </tr>
            </thead>
        </>
    );
}

export function ListMessage({
    columnCount,
    retry,
    children,
}: {
    columnCount: number;
    retry?: () => void;
    children: ReactNode;
}) {
    return (
        <tr className="nodes-message">
            <td colSpan={columnCount}>
                <div>
                    <span role={retry ? "alert" : "status"}>{children}</span>
                    {retry && <Button onClick={() => retry()}>Reload</Button>}
                </div>
            </td>
        </tr>
    );
}
