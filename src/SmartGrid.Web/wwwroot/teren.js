// The crew's pages. They are ordinary pages: this sends forms without losing what was typed, keeps actions on the phone
// while there is no signal, and watches whether the place of work is still safe.
(() => {
    // The texts in the language of the installation, from /teren/jezik.js; the Serbian text is the key, {0} the first value.
    const t = (text, ...values) => (self.dmsText?.[text] || text).replace(/\{(\d+)\}/g, (_, i) => values[i] ?? '');
    const lang = document.documentElement.lang || 'en';

    // Pages open without a signal once they have been loaded. See teren-sw.js.
    navigator.serviceWorker?.register('/teren-sw.js', { scope: '/teren' }).catch(() => { });

    // ---- actions kept on the phone, in the order they were done
    const queue = (() => {
        const open = () => new Promise((done, fail) => {
            const request = indexedDB.open('teren', 1);
            request.onupgradeneeded = () => request.result.createObjectStore('red', { keyPath: 'id', autoIncrement: true });
            request.onsuccess = () => done(request.result);
            request.onerror = () => fail(request.error);
        });
        const run = async (mode, work) => {
            const db = await open();
            return new Promise((done, fail) => {
                const t = db.transaction('red', mode), result = work(t.objectStore('red'));
                t.oncomplete = () => done(result?.result);
                t.onerror = () => fail(t.error);
            });
        };
        return {
            all: () => run('readonly', s => s.getAll()),
            add: item => run('readwrite', s => s.add(item)),
            put: item => run('readwrite', s => s.put(item)),
            remove: id => run('readwrite', s => s.delete(id)),
            clear: () => run('readwrite', s => s.clear()),
        };
    })();

    // Signing out leaves nothing on the phone: neither the pages nor the actions that wait.
    for (const out of document.querySelectorAll('form[action="/nalog/odjava"]')) {
        out.addEventListener('submit', async event => {
            if ('odjava' in out.dataset) return;
            event.preventDefault();
            const left = (await queue.all().catch(() => [])).length;
            if (left && !confirm(t('Na telefonu čeka slanje {0} radnji. Odjavom se brišu i neće stići do dispečera. Odjaviti se?', left))) return;
            await queue.clear().catch(() => { });
            navigator.serviceWorker?.controller?.postMessage('odjava');
            Object.keys(localStorage).filter(k => k.startsWith('teren:')).forEach(k => localStorage.removeItem(k));
            out.dataset.odjava = '';
            out.submit();
        });
    }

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
        form.addEventListener('submit', event => { event.preventDefault(); send(form, event.submitter); });
    }

    // ---- the form filled from one sentence. The server only reads it: nothing is written before the crew sends the form.
    for (const button of page.querySelectorAll('[data-procitaj]')) {
        const form = button.closest('form'), out = form.querySelector('[data-procitano]'), flag = form.elements.procitano;
        const say = text => {
            const p = document.createElement('p');
            p.className = 'hint';
            p.textContent = text;
            return p;
        };
        const input = (name, value, type) => Object.assign(document.createElement('input'), { name, value, type });
        const set = (field, value) => {
            if (!field || !value) return;
            field.value = value;
            field.dispatchEvent(new Event('input'));
        };
        form.addEventListener('reset', () => { out.replaceChildren(); flag.value = ''; });
        button.addEventListener('click', async () => {
            const text = form.elements.tekst.value.trim();
            if (!text) return out.replaceChildren(say(t('Prvo napiši šta je urađeno.')));
            if (navigator.onLine === false) return out.replaceChildren(say(t('Nema signala. Popuni polja ručno.')));
            button.disabled = true;
            out.replaceChildren(say(t('Čitam…')));
            let read = null, silent = false;
            try {
                const response = await fetch(button.dataset.procitaj, { method: 'POST', body: new FormData(form), signal: AbortSignal.timeout(10000) });
                if (response.redirected) return location.reload();
                read = await response.json().catch(() => null);
            } catch { silent = true; } finally { button.disabled = false; }
            if (!read?.ok) return out.replaceChildren(say(read?.poruka ?? (silent ? t('Nema signala. Popuni polja ručno.') : t('Nije pročitano. Popuni polja ručno.'))));
            flag.value = '1';
            set(form.elements.broj, read.sati);
            set(form.elements.uzrok, read.uzrok);
            const some = read.sati || read.uzrok || read.materijal.length;
            out.replaceChildren(say(some ? t('Pročitano. Proveri pre slanja, sve može da se ispravi.') : t('U tekstu nije nađeno ništa za popunjavanje.')));
            if (read.materijal.length) {
                const list = document.createElement('fieldset'), legend = document.createElement('legend');
                list.className = 'read-materials';
                legend.textContent = t('Utrošen materijal');
                list.append(legend);
                for (const m of read.materijal) {
                    const row = document.createElement('div'), name = document.createElement('span'), unit = document.createElement('span'), drop = document.createElement('button');
                    const quantity = input('kolicina', m.kolicina, 'text');
                    quantity.inputMode = 'decimal';
                    quantity.setAttribute('aria-label', m.naziv);
                    name.textContent = m.naziv;
                    unit.textContent = m.mera;
                    drop.type = 'button';
                    drop.className = 'link';
                    drop.textContent = t('Ukloni');
                    drop.addEventListener('click', () => { row.remove(); if (!list.querySelector('div')) list.remove(); });
                    row.append(name, input('materijal', m.naziv, 'hidden'), quantity, unit, input('mera', m.mera, 'hidden'), drop);
                    list.append(row);
                }
                out.append(list);
            }
            for (const line of [...read.nejasno, read.dolazak].filter(Boolean)) out.append(say(line));
        });
    }

    // Drawn anew, a picture is smaller and no longer says where it was taken.
    async function smaller(file) {
        const image = await createImageBitmap(file), scale = Math.min(1, 1600 / Math.max(image.width, image.height));
        const canvas = document.createElement('canvas');
        [canvas.width, canvas.height] = [Math.round(image.width * scale), Math.round(image.height * scale)];
        canvas.getContext('2d').drawImage(image, 0, 0, canvas.width, canvas.height);
        return new Promise(done => canvas.toBlob(done, 'image/jpeg', .8));
    }

    // The dispatcher has to hear of these at once. Without a signal they are said on the telephone, never sent later.
    const urgent = ['manipulacija', 'dozvola'];

    // A form with more than one button says by the name and value of the button which one was pressed.
    async function send(form, submitter) {
        if ('salje' in form.dataset || (form.dataset.potvrda && !confirm(form.dataset.potvrda))) return;
        const error = form.querySelector('[data-greska]'), button = submitter ?? form.querySelector('button[type=submit]'), text = button.textContent;
        const failed = reason => {
            error.textContent = reason;
            button.textContent = text;
            delete form.dataset.salje;
        };
        form.dataset.salje = '';
        error.textContent = '';
        button.textContent = t('Šalje se…');
        const body = new FormData(form), photo = form.querySelector('input[type=file]')?.files[0];
        if (submitter?.name) body.set(submitter.name, submitter.value);
        if (photo) {
            const picture = await smaller(photo).catch(() => null);
            if (!picture) return failed(t('Ova datoteka ne može da se otvori kao slika.'));
            body.set('slika', picture, 'slika.jpg');
        }
        const action = body.get('radnja');
        const offline = t('Nema signala. Ovo ne može da čeka: pozovi dispečera telefonom i javi mu to.');
        const keep = async signal => {
            await queue.add({ url: form.action, order: Number(page.dataset.nalog) || 0, label: text.trim() + (String(body.get('tekst') ?? '').trim() ? `: ${String(body.get('tekst')).trim().slice(0, 40)}` : ''), time: Date.now(),
                fields: [...body.entries()].filter(([, v]) => typeof v === 'string'), photo: photo ? body.get('slika') : null });
            for (const field of fields(form)) localStorage.removeItem(draft(field));
            form.reset();
            button.textContent = text;
            delete form.dataset.salje;
            await show();
            if (!signal) message.textContent = t('Nema signala: sačuvano na telefonu. Šalje se samo čim se veza vrati.');
            else { message.textContent = t('Sačuvano na telefonu, šalje se posle onoga što već čeka.'); flush(); }
        };
        if (!urgent.includes(action)) {
            if (navigator.onLine === false) return keep(false);
            // What waits must go first, or the order would come apart.
            if ((await queue.all().catch(() => [])).some(i => i.order === Number(page.dataset.nalog))) return keep(true);
        }
        else if (navigator.onLine === false) return failed(offline);
        let response;
        try {
            response = await fetch(form.action, { method: 'POST', body, signal: AbortSignal.timeout(photo ? 60000 : 20000) });
        } catch {
            return urgent.includes(action) ? failed(offline) : keep(false);
        }
        if (response.redirected) return location.reload(); // the sign-in has run out
        const answer = await response.json().catch(() => null);
        if (!response.ok || !answer?.ok) return failed(answer?.poruka ?? t('Nije upisano. Ponovo učitaj stranicu, uneto ostaje.'));
        for (const field of fields(form)) localStorage.removeItem(draft(field));
        sessionStorage.setItem('poruka', answer.poruka);
        location.reload();
    }

    const list = document.createElement('section');
    list.className = 'panel field-queue';
    list.hidden = true;
    message.after(list);

    async function show() {
        const items = await queue.all().catch(() => []);
        list.hidden = items.length === 0;
        list.replaceChildren();
        if (!items.length) return;
        const head = document.createElement('h2');
        head.textContent = t('Čeka slanje: {0}', items.length);
        const ul = document.createElement('ul');
        ul.className = 'plain';
        for (const item of items) {
            const li = document.createElement('li'), at = new Date(item.time).toLocaleTimeString(lang, { hour: '2-digit', minute: '2-digit' });
            li.textContent = t('{0} nalog {1}: {2}', at, item.order, item.label) + (item.error ? t(' — nije prihvaćeno: {0}', item.error) : t(' — čeka signal'));
            if (item.error) {
                const drop = document.createElement('button');
                drop.className = 'link';
                drop.textContent = 'Ukloni';
                drop.addEventListener('click', async () => { await queue.remove(item.id); await show(); });
                li.append(' ', drop);
            }
            ul.append(li);
        }
        list.append(head, ul);
    }

    let flushing = false;
    async function flush() {
        if (flushing) return;
        flushing = true;
        let sent = 0;
        try {
            const items = await queue.all();
            const stopped = new Set(items.filter(i => i.error).map(i => i.order));
            for (const { id } of items.filter(i => !i.error)) {
                // Read again: an action sent before may have moved this one on to the new version.
                const item = (await queue.all()).find(i => i.id === id);
                if (!item) continue;
                if (stopped.has(item.order)) {
                    await queue.put({ ...item, error: t('prethodna radnja za ovaj nalog nije prihvaćena, pa ni ova nije poslata') });
                    continue;
                }
                const body = new FormData();
                for (const [k, v] of item.fields) body.append(k, v);
                if (item.photo) body.set('slika', item.photo, 'slika.jpg');
                let response;
                try {
                    response = await fetch(item.url, { method: 'POST', body, signal: AbortSignal.timeout(item.photo ? 60000 : 20000) });
                } catch { break; } // still no signal: the rest waits
                if (response.redirected) {
                    message.textContent = t('Prijava je istekla. Prijavi se ponovo na ovom telefonu, pa se sačuvano šalje samo.');
                    break;
                }
                const answer = await response.json().catch(() => null);
                if (response.status === 503 || (!answer && !response.ok)) break;
                if (answer?.ok) {
                    await queue.remove(item.id);
                    sent++;
                    // The next action was done on the same page: it is based on what this one has just made of the order.
                    const used = item.fields.find(([k]) => k === 'verzija')?.[1];
                    if (answer.verzija != null && used != null)
                        for (const next of (await queue.all()).filter(n => n.order === item.order && !n.error))
                            if (next.fields.find(([k]) => k === 'verzija')?.[1] === used)
                                await queue.put({ ...next, fields: next.fields.map(([k, v]) => [k, k === 'verzija' ? String(answer.verzija) : v]) });
                } else {
                    // Somebody changed the order in the centre meanwhile: what the crew did is not written over it.
                    await queue.put({ ...item, error: answer?.poruka ?? t('Nije prihvaćeno. Proveri nalog, pa uradi ponovo ako treba.') });
                    stopped.add(item.order);
                }
            }
        } catch { } finally { flushing = false; }
        await show();
        if (sent && !busy()) {
            sessionStorage.setItem('poruka', t('Poslato sa telefona: {0}.', sent));
            location.reload();
        }
    }

    // ---- is this still true
    // A page from the phone says what was true when it was made, not when it was opened.
    let heard = Math.min(Date.now(), Number(page.dataset.ucitano) || Date.now()), asking = false;
    const busy = () => document.activeElement?.matches('input, textarea, select') || page.querySelector('[data-salje]');

    function silent() {
        if (Date.now() - heard < 25000) return;
        const since = new Date(heard).toLocaleTimeString(lang, { hour: '2-digit', minute: '2-digit' });
        link.hidden = false;
        link.textContent = site
            ? t('Nema veze od {0}. Ne zna se da li je mesto rada i dalje bezbedno. Pozovite dispečera pre nego što nastavite.', since)
            : t('Nema veze od {0}. Spisak može da bude star.', since);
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
            await flush();
            if (site) {
                if (state.mesto === 'danger' && site.dataset.mesto !== 'danger') navigator.vibrate?.([600, 200, 600, 200, 600]);
                site.dataset.mesto = state.mesto;
                const now = site.querySelector('[data-tekst]');
                if (now.textContent !== state.tekst) now.textContent = state.tekst;
                site.querySelector('[data-vreme]').textContent = state.vreme;
            }
            if (state.oznaka === page.dataset.oznaka) return;
            if (!busy()) location.reload();
            else message.textContent = t('Nalog je u međuvremenu izmenjen. Ponovo učitaj stranicu, uneto ostaje upisano.');
        } catch { silent(); } finally { asking = false; }
    }

    show();
    silent();
    ask();
    setInterval(ask, 10000);
    addEventListener('online', ask);
    // A phone taken out of a pocket shows what was true when it was put there.
    document.addEventListener('visibilitychange', () => { if (!document.hidden) { silent(); ask(); } });
    addEventListener('pageshow', event => { if (event.persisted) { silent(); ask(); } });
})();
