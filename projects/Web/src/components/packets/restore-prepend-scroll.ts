export function restorePrependScroll(root: HTMLElement, top: number, spacer: HTMLElement | null) {
    if (spacer) {
        // A short final page may not have enough content below the anchor to scroll it back.
        spacer.style.blockSize = "0px";
        const tail =
            spacer.getBoundingClientRect().top -
            root.getBoundingClientRect().top +
            root.scrollTop -
            root.clientTop -
            root.clientHeight;
        spacer.style.blockSize = `${Math.max(0, Math.ceil(top - tail))}px`;
    }
    root.scrollTop = top;
}
