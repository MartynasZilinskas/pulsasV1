export function SectionPage({ section }: { section: string }) {
    return (
        <section className="app-section" aria-labelledby="section-heading">
            <h1 id="section-heading">{section}</h1>
            <div className="app-section-message">
                <p>This section is not built yet.</p>
                <p>The {section} view has no live data connection.</p>
            </div>
        </section>
    );
}
