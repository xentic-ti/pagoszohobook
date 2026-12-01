(() => {
    const tabs = document.getElementById('cobranzas-tabs');
    if (!tabs || !window.bootstrap?.Tab) return;

    const showTab = (id, focus = false) => {
        // Solo se admiten las tres secciones de esta página.
        if (!['resultados', 'origen', 'cuentas', 'importaciones'].includes(id)) return;
        const button = document.getElementById(`tab-${id}`);
        if (!button) return;
        bootstrap.Tab.getOrCreateInstance(button).show();
        if (focus) button.focus();
    };

    tabs.addEventListener('shown.bs.tab', event => {
        const hash = event.target.getAttribute('data-bs-target');
        const url = new URL(window.location.href);
        url.hash = hash;
        window.history.replaceState(null, '', url);
    });

    document.querySelectorAll('[data-cobranzas-tab]').forEach(link => {
        link.addEventListener('click', event => {
            event.preventDefault();
            showTab(link.dataset.cobranzasTab, true);
        });
    });

    window.addEventListener('hashchange', () => showTab(window.location.hash.slice(1)));
    showTab(window.location.hash.slice(1));
})();
