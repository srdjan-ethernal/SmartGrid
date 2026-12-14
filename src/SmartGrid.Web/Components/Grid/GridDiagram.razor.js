// Moves and zooms the picture at once in the browser; the server then draws what came into view.
export function attach(svg, host) {
    const box = () => svg.viewBox.baseVal;
    let drag = null, moved = false, timer = 0;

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
    const down = e => {
        moved = false;
        if (e.button === 0 && e.pointerType === 'mouse') drag = { x: e.clientX, y: e.clientY, left: box().x, top: box().y };
    };
    const move = e => {
        if (!drag) return;
        const dx = e.clientX - drag.x, dy = e.clientY - drag.y;
        if (!moved && Math.hypot(dx, dy) < 5) return;
        moved = true;
        const scale = box().width / svg.clientWidth;
        set(drag.left - dx * scale, drag.top - dy * scale, box().width);
    };
    const up = () => {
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
