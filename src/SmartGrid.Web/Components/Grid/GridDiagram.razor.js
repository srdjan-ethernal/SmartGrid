// Moves and zooms the picture at once in the browser; the server then draws what came into view.
export function attach(svg, host) {
    const box = () => svg.viewBox.baseVal;
    let drag = null, moved = false, timer = 0, grab = null;

    const set = (x, y, width) => {
        const height = width * box().height / box().width;
        svg.setAttribute('viewBox', `${x} ${y} ${width} ${height}`);
    };
    const report = () => {
        clearTimeout(timer);
        timer = setTimeout(async () => {
            const sent = svg.getAttribute('viewBox');
            try {
                const accepted = await host.invokeMethodAsync('SetView', box().x, box().y, box().width);
                // The server keeps the view inside the network. A newer move must not be undone.
                if (svg.getAttribute('viewBox') === sent) svg.setAttribute('viewBox', accepted);
            } catch { /* the connection is gone, the reconnect dialog takes over */ }
        }, 120);
    };
    const toDiagram = e => new DOMPoint(e.clientX, e.clientY).matrixTransform(svg.getScreenCTM().inverse());

    const wheel = e => {
        if (!e.ctrlKey) return;
        e.preventDefault();
        const p = toDiagram(e), factor = Math.exp(Math.sign(e.deltaY) * 0.2), b = box();
        set(p.x - (p.x - b.x) * factor, p.y - (p.y - b.y) * factor, b.width * factor);
        report();
    };
    // A turning point of a route being drawn, or a "+" between two points that becomes a new one. The line follows
    // the pointer at once; the server hears only where the point was dropped.
    const line = () => svg.querySelector('polyline.route-edit');
    const pointsOf = el => Array.from(el.points, p => ({ x: p.x, y: p.y }));
    const draw = (points) => line()?.setAttribute('points', points.map(p => `${p.x},${p.y}`).join(' '));
    const down = e => {
        moved = false;
        const pin = e.button === 0 && e.target.closest ? e.target.closest('.map-pin') : null;
        if (pin) {
            e.preventDefault();
            grab = { handle: pin, pin: true };
            return;
        }
        const handle = e.button === 0 && e.target.closest ? e.target.closest('.route-turn, .route-add') : null;
        if (handle && line()) {
            e.preventDefault();
            grab = { handle, add: handle.classList.contains('route-add'), index: +handle.dataset.index, points: pointsOf(line()) };
            return;
        }
        if (e.button === 0 && e.pointerType === 'mouse') drag = { x: e.clientX, y: e.clientY, left: box().x, top: box().y };
    };
    const moveTurn = e => {
        const p = toDiagram(e);
        moved = true;
        grab.at = p;
        grab.handle.setAttribute('cx', p.x);
        grab.handle.setAttribute('cy', p.y);
        if (grab.pin) return;
        const points = grab.points.slice();
        // The line runs from one station through the turns to the other, so turn i is its point i + 1.
        if (grab.add) points.splice(grab.index + 1, 0, { x: p.x, y: p.y }); else points[grab.index + 1] = { x: p.x, y: p.y };
        draw(points);
    };
    const dblclick = e => {
        const handle = e.target.closest ? e.target.closest('.route-turn') : null;
        if (!handle) return;
        e.preventDefault();
        host.invokeMethodAsync('RemoveTurn', +handle.dataset.index).catch(() => { });
    };
    const move = e => {
        if (grab) { moveTurn(e); return; }
        if (!drag) return;
        const dx = e.clientX - drag.x, dy = e.clientY - drag.y;
        if (!moved && Math.hypot(dx, dy) < 5) return;
        moved = true;
        const scale = box().width / svg.clientWidth;
        set(drag.left - dx * scale, drag.top - dy * scale, box().width);
    };
    const up = () => {
        if (grab) {
            const g = grab;
            grab = null;
            if (g.at && g.pin) host.invokeMethodAsync('DropPin', g.at.x, g.at.y).catch(() => { });
            else if (g.at) host.invokeMethodAsync('DropTurn', g.add, g.index, g.at.x, g.at.y).catch(() => { });
            return;
        }
        if (drag && moved) report();
        drag = null;
    };
    const click = e => {
        // The end of a drag is not a click on the element under the pointer.
        if (moved) { e.stopPropagation(); e.preventDefault(); moved = false; return; }
        if (!svg.classList.contains('overview')) return;
        const p = toDiagram(e);
        host.invokeMethodAsync('ZoomAt', p.x, p.y).catch(() => { });
    };

    svg.addEventListener('wheel', wheel, { passive: false });
    svg.addEventListener('pointerdown', down);
    svg.addEventListener('click', click, true);
    svg.addEventListener('dblclick', dblclick);
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', up);
    return {
        detach() {
            clearTimeout(timer);
            window.removeEventListener('pointermove', move);
            window.removeEventListener('pointerup', up);
        }
    };
}
