import type { MeshNodeRecord } from "../../nodes/node-registry";

function foldName(value: string) {
    return value.toLowerCase().normalize("NFD").replace(/\p{M}/gu, "");
}

// After the first difference, only one insertion, deletion, substitution or swap is allowed.
function oneTypo(term: string[], word: string) {
    const letters = Array.from(word);
    const delta = letters.length - term.length;
    if (Math.abs(delta) > 1) return false;

    let i = 0;
    while (i < term.length && term[i] === letters[i]) i++;
    if (delta > 0) return term.slice(i).join("") === letters.slice(i + 1).join("");
    if (delta < 0) return term.slice(i + 1).join("") === letters.slice(i).join("");
    if (term[i] === letters[i + 1] && term[i + 1] === letters[i]) i++;
    return term.slice(i + 1).join("") === letters.slice(i + 1).join("");
}

export function searchNodes(
    nodesById: ReadonlyMap<string, MeshNodeRecord>,
    query: string,
): MeshNodeRecord[] {
    const text = query.trim().toLowerCase();
    const nodes = Array.from(nodesById.values());
    if (!text) return nodes;

    const terms = foldName(text)
        .split(/\s+/u)
        .map((term) => ({
            term,
            letters: /^\p{L}{4,}$/u.test(term) ? Array.from(term) : null,
        }));
    return nodes.filter((node) => {
        if (node.publicKey.toLowerCase().includes(text) || node.id.toLowerCase().includes(text))
            return true;
        if (!node.name) return false;
        const name = foldName(node.name);
        const words = name.match(/\p{L}+/gu) ?? [];
        return terms.every(
            ({ term, letters }) =>
                name.includes(term) || (letters && words.some((word) => oneTypo(letters, word))),
        );
    });
}
