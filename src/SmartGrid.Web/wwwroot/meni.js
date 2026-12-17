// The menu on the left: "full", "rail" (icons only), "hidden" (a phone) or "over" (opened above the page on a small screen).
// The state is an attribute of <html>, because Blazor may replace everything inside <body>.
(() => {
    const root = document.documentElement, key = 'smartgrid-meni';
    const phone = matchMedia('(max-width: 559px)'), small = matchMedia('(max-width: 899px)');
    let over = false;

    const narrow = () => { try { return localStorage.getItem(key) === 'rail'; } catch { return false; } };
    const remember = rail => { try { localStorage.setItem(key, rail ? 'rail' : 'full'); } catch { /* private window */ } };
    const apply = () => {
        root.dataset.nav = small.matches ? (over ? 'over' : phone.matches ? 'hidden' : 'rail') : narrow() ? 'rail' : 'full';
        document.querySelector('.side a.active')?.scrollIntoView({ block: 'nearest' });
    };
    // The button that was pressed has just been replaced by its opposite.
    const focusToggle = () => [...document.querySelectorAll('[data-nav-toggle]')].find(b => b.checkVisibility())?.focus();
    const close = () => { over = false; apply(); };

    apply();
    for (const size of [phone, small]) size.addEventListener('change', close);

    document.addEventListener('click', e => {
        for (const menu of document.querySelectorAll('details[data-menu][open]')) if (!menu.contains(e.target)) menu.open = false;
        if (e.target.closest('[data-nav-toggle]')) {
            if (small.matches) over = !over; else remember(!narrow());
            apply();
            focusToggle();
        }
        else if (over && e.target.closest('[data-nav-close], .side a')) close();
    });
    document.addEventListener('keydown', e => {
        if (e.key !== 'Escape') return;
        const menu = document.querySelector('details[data-menu][open]');
        if (menu) { menu.open = false; menu.querySelector('summary').focus(); }
        else if (over) { close(); focusToggle(); }
    });
})();
