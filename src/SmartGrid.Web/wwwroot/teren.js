// The crew's pages. They are ordinary pages: this only sends forms without losing what was typed, and watches
// whether the place of work is still safe.
(() => {
    const page = document.querySelector('[data-stanje]');
    if (!page) return;
    const message = page.querySelector('[data-poruka]'), link = page.querySelector('[data-veza]'), site = page.querySelector('[data-mesto]');
    const told = sessionStorage.getItem('poruka');
    if (told) { message.textContent = told; sessionStorage.removeItem('poruka'); }

    // ---- what was typed survives a reload, and a phone that has closed the page
    const fields = form => [...form.elements].filter(e => e.id && e.name && e.type !== 'file');
    const draft = field => `teren:${location.pathname}:${field.id}`;
    for (const form of page.querySelectorAll('form[data-radnja]')) {
        for (const field of fields(form)) {
            const saved = localStorage.getItem(draft(field));
            if (saved !== null) field.value = saved;
            field.addEventListener('input', () => field.value ? localStorage.setItem(draft(field), field.value) : localStorage.removeItem(draft(field)));
        }
        form.addEventListener('submit', event => { event.preventDefault(); send(form); });
    }

    // Drawn anew, a picture is smaller and no longer says where it was taken.
    async function smaller(file) {
        const image = await createImageBitmap(file), scale = Math.min(1, 1600 / Math.max(image.width, image.height));
        const canvas = document.createElement('canvas');
        [canvas.width, canvas.height] = [Math.round(image.width * scale), Math.round(image.height * scale)];
        canvas.getContext('2d').drawImage(image, 0, 0, canvas.width, canvas.height);
        return new Promise(done => canvas.toBlob(done, 'image/jpeg', .8));
    }

    async function send(form) {
        if ('salje' in form.dataset || (form.dataset.potvrda && !confirm(form.dataset.potvrda))) return;
        const error = form.querySelector('[data-greska]'), button = form.querySelector('button[type=submit]'), text = button.textContent;
        const failed = reason => {
            error.textContent = reason;
            button.textContent = text;
            delete form.dataset.salje;
        };
        form.dataset.salje = '';
        error.textContent = '';
        button.textContent = 'Šalje se…';
        const body = new FormData(form), photo = form.querySelector('input[type=file]')?.files[0];
        if (photo) {
            const picture = await smaller(photo).catch(() => null);
            if (!picture) return failed('Ova datoteka ne može da se otvori kao slika.');
            body.set('slika', picture, 'slika.jpg');
        }
        let response;
        try {
            response = await fetch(form.action, { method: 'POST', body, signal: AbortSignal.timeout(photo ? 60000 : 20000) });
        } catch {
            return failed('Nema odgovora, pa se ne zna da li je upisano. Uneto je ostalo ovde. Kada se veza vrati, pošalji ponovo: ista radnja se ne upisuje dvaput.');
        }
        if (response.redirected) return location.reload(); // the sign-in has run out
        const answer = await response.json().catch(() => null);
        if (!response.ok || !answer?.ok) return failed(answer?.poruka ?? 'Nije upisano. Ponovo učitaj stranicu, uneto ostaje.');
        for (const field of fields(form)) localStorage.removeItem(draft(field));
        sessionStorage.setItem('poruka', answer.poruka);
        location.reload();
    }

    // ---- is this still true
    let heard = Date.now(), asking = false;
    const busy = () => document.activeElement?.matches('input, textarea, select') || page.querySelector('[data-salje]');

    function silent() {
        if (Date.now() - heard < 25000) return;
        const since = new Date(heard).toLocaleTimeString('sr-Latn-RS', { hour: '2-digit', minute: '2-digit' });
        link.hidden = false;
        link.textContent = site
            ? `Nema veze od ${since}. Ne zna se da li je mesto rada i dalje bezbedno. Pozovite dispečera pre nego što nastavite.`
            : `Nema veze od ${since}. Spisak može da bude star.`;
        if (site) site.dataset.mesto = 'unknown';
    }

    async function ask() {
        if (asking) return;
        asking = true;
        try {
            const response = await fetch(page.dataset.stanje, { cache: 'no-store', signal: AbortSignal.timeout(8000) });
            // Signed out, or the order now belongs to somebody else. What the page says no longer holds, so typing does not wait.
            if (response.redirected || response.status === 403) return location.reload();
            if (!response.ok) return silent();
            const state = await response.json();
            heard = Date.now();
            link.hidden = true;
            if (site) {
                if (state.mesto === 'danger' && site.dataset.mesto !== 'danger') navigator.vibrate?.([600, 200, 600, 200, 600]);
                site.dataset.mesto = state.mesto;
                const now = site.querySelector('[data-tekst]');
                if (now.textContent !== state.tekst) now.textContent = state.tekst;
                site.querySelector('[data-vreme]').textContent = state.vreme;
            }
            if (state.oznaka === page.dataset.oznaka) return;
            if (!busy()) location.reload();
            else message.textContent = 'Nalog je u međuvremenu izmenjen. Ponovo učitaj stranicu, uneto ostaje upisano.';
        } catch { silent(); } finally { asking = false; }
    }

    setInterval(ask, 10000);
    // A phone taken out of a pocket shows what was true when it was put there.
    document.addEventListener('visibilitychange', () => { if (!document.hidden) { silent(); ask(); } });
    addEventListener('pageshow', event => { if (event.persisted) { silent(); ask(); } });
})();
