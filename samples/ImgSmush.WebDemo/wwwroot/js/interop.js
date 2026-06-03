// ImgSmush web demo — thin JS interop.
// Decoding is delegated to the browser (it speaks PNG/JPEG/WebP/... natively);
// everything past that — quantization + PNG/WebP encoding — is pure C# in WASM.
window.imgsmush = {
    // Decode image bytes to raw RGBA via a <canvas>.
    // Returns a Uint8Array laid out as: [width u32 LE][height u32 LE][R,G,B,A ...].
    async decode(bytes) {
        let bitmap;
        try {
            bitmap = await createImageBitmap(new Blob([bytes]));
        } catch (e) {
            throw new Error('Not a decodable image (unsupported format or corrupt file).');
        }
        const w = bitmap.width, h = bitmap.height;
        const canvas = document.createElement('canvas');
        canvas.width = w;
        canvas.height = h;
        const ctx = canvas.getContext('2d', { willReadFrequently: true });
        ctx.drawImage(bitmap, 0, 0);
        if (bitmap.close) bitmap.close();

        const rgba = ctx.getImageData(0, 0, w, h).data; // Uint8ClampedArray, length w*h*4
        const out = new Uint8Array(8 + rgba.length);
        const dv = new DataView(out.buffer);
        dv.setUint32(0, w, true);
        dv.setUint32(4, h, true);
        out.set(rgba, 8);
        return out;
    },

    // Wrap bytes in a Blob and return an object URL (for <img> previews).
    objectUrl(bytes, mime) {
        return URL.createObjectURL(new Blob([bytes], { type: mime || 'application/octet-stream' }));
    },

    revoke(url) {
        try { URL.revokeObjectURL(url); } catch { /* ignore */ }
    },

    // Trigger a browser download of the given bytes.
    download(name, bytes, mime) {
        const url = URL.createObjectURL(new Blob([bytes], { type: mime || 'application/octet-stream' }));
        const a = document.createElement('a');
        a.href = url;
        a.download = name;
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 2000);
    },

    // Wire native drag-and-drop on a dropzone. We can't rely on the browser
    // routing a drop to the overlaid <input type=file> (the surrounding element
    // claims the drag, so the browser just opens the file). Instead we cancel
    // the default everywhere, then hand the dropped FileList to the InputFile's
    // <input> and fire `change` so Blazor's OnChange runs. Also toggles the
    // visual drag class. Idempotent per element.
    wireDropzone(dropzone, dragClass) {
        if (!dropzone || dropzone._smushWired) return;
        dropzone._smushWired = true;
        dragClass = dragClass || 'over';

        // Stop the page from navigating to a file dropped anywhere outside the
        // dropzone (which would blow away the current results). Wired once.
        if (!window._smushDropGuard) {
            window._smushDropGuard = true;
            const swallow = e => { e.preventDefault(); };
            window.addEventListener('dragover', swallow);
            window.addEventListener('drop', swallow);
        }

        // dragenter/dragleave fire for every descendant; count depth so moving
        // over child elements doesn't flicker the highlight off.
        let depth = 0;
        const setDrag = on => dropzone.classList.toggle(dragClass, on);

        dropzone.addEventListener('dragenter', e => {
            e.preventDefault();
            depth++;
            setDrag(true);
        });
        dropzone.addEventListener('dragover', e => {
            e.preventDefault();
            if (e.dataTransfer) e.dataTransfer.dropEffect = 'copy';
        });
        dropzone.addEventListener('dragleave', e => {
            e.preventDefault();
            if (--depth <= 0) { depth = 0; setDrag(false); }
        });
        dropzone.addEventListener('drop', e => {
            e.preventDefault();
            e.stopPropagation();
            depth = 0;
            setDrag(false);

            const files = e.dataTransfer && e.dataTransfer.files;
            const input = dropzone.querySelector('input[type=file]');
            if (!input || !files || !files.length) return;

            // Copy into a fresh DataTransfer; assigning input.files directly from
            // the event's list is rejected in some browsers.
            const dt = new DataTransfer();
            for (const f of files) dt.items.add(f);
            input.files = dt.files;
            input.dispatchEvent(new Event('change', { bubbles: true }));
        });
    },

    // Fullscreen before/after comparison. Self-contained overlay: drag the
    // divider to wipe between original and smushed, scroll / pinch to zoom about
    // the cursor, drag to pan when zoomed, double-click to toggle. The card's
    // object URLs are reused directly so the zoomed-in artifacts are genuine.
    // payload: { name, dims, inText, outText, accent, beforeURL, afterURL }
    openCompare(payload) {
        if (window._smushCompareOpen) return;
        window._smushCompareOpen = true;

        const MAX_Z = 24;
        const accent = payload.accent || '#bef264';
        let divider = 50;                 // % from left
        let view = { z: 1, x: 0, y: 0 };
        let dragMode = null;              // 'divider' | 'pan' | null
        let last = { x: 0, y: 0 };

        const el = (tag, cls) => { const n = document.createElement(tag); if (cls) n.className = cls; return n; };

        // --- header ---
        const head = el('div', 'cmp-head');
        const nameWrap = el('div', 'cmp-name');
        const dot = el('span', 'cmp-dot');
        const fname = el('span', 'cmp-fname'); fname.textContent = payload.name || '';
        nameWrap.append(dot, fname);
        const meta = el('div', 'cmp-meta mono');
        const dims = el('span'); dims.textContent = (payload.dims || '') + '  ·  ';
        const inSpan = el('span', 'struck'); inSpan.textContent = payload.inText || '';
        const sep = el('span'); sep.textContent = '  →  ';
        const outSpan = el('span', 'gain'); outSpan.textContent = payload.outText || '';
        meta.append(dims, inSpan, sep, outSpan);
        const xBtn = el('button', 'cmp-x'); xBtn.textContent = '✕'; xBtn.setAttribute('aria-label', 'Close');
        head.append(nameWrap, meta, xBtn);

        // --- stage ---
        const stage = el('div', 'cmp-stage');

        const makeLayer = (src) => {
            const wrap = el('div', 'cmp-layer');
            const img = el('img'); img.src = src; img.alt = ''; img.draggable = false;
            wrap.appendChild(img);
            return { wrap, img };
        };
        const after = makeLayer(payload.afterURL);   // smushed — full, underneath
        const before = makeLayer(payload.beforeURL); // original — clipped on top (left side)
        const tagL = el('div', 'cmp-tag cmp-tag-l mono'); tagL.textContent = 'ORIGINAL';
        const tagR = el('div', 'cmp-tag cmp-tag-r mono'); tagR.textContent = 'SMUSHED';
        const divEl = el('div', 'cmp-divider');
        const divLine = el('div', 'cmp-divline');
        const handle = el('div', 'cmp-handle'); handle.innerHTML = '<span>‹</span><span>›</span>';
        divEl.append(divLine, handle);
        stage.append(after.wrap, before.wrap, tagL, tagR, divEl);

        // --- footer ---
        const foot = el('div', 'cmp-foot');
        const hint = el('div', 'cmp-hint mono'); hint.textContent = 'drag divider · scroll to zoom · drag to pan · double-click to toggle';
        const zoom = el('div', 'cmp-zoom');
        const minus = el('button'); minus.textContent = '−';
        const zval = el('span', 'mono cmp-zval');
        const plus = el('button'); plus.textContent = '+';
        const resetBtn = el('button', 'cmp-reset mono'); resetBtn.textContent = 'reset';
        zoom.append(minus, zval, plus, resetBtn);
        foot.append(hint, zoom);

        const shell = el('div', 'cmp-shell');
        shell.append(head, stage, foot);
        const backdrop = el('div', 'cmp-backdrop');
        backdrop.appendChild(shell);

        // accent-driven colors
        dot.style.background = accent;
        outSpan.style.color = accent;
        handle.style.borderColor = accent;

        document.body.appendChild(backdrop);

        // --- render (direct DOM writes; no framework round-trip) ---
        const render = () => {
            const tf = `translate(${view.x}px, ${view.y}px) scale(${view.z})`;
            const pix = view.z > 6 ? 'pixelated' : 'auto';
            after.img.style.transform = tf; before.img.style.transform = tf;
            after.img.style.imageRendering = pix; before.img.style.imageRendering = pix;
            before.wrap.style.clipPath = `inset(0 ${100 - divider}% 0 0)`;
            divEl.style.left = divider + '%';
            tagL.style.opacity = divider < 12 ? 0 : 1;
            tagR.style.opacity = divider > 88 ? 0 : 1;
            zval.textContent = Math.round(view.z * 100) + '%';
            resetBtn.disabled = view.z <= 1;
            const panning = view.z > 1;
            stage.style.cursor = panning ? (dragMode === 'pan' ? 'grabbing' : 'grab') : 'default';
        };
        const reset = () => { view = { z: 1, x: 0, y: 0 }; render(); };

        // wheel / pinch zoom about the cursor
        const onWheel = (e) => {
            e.preventDefault();
            const rect = stage.getBoundingClientRect();
            const px = e.clientX - rect.left - rect.width / 2;
            const py = e.clientY - rect.top - rect.height / 2;
            const delta = -e.deltaY * (e.ctrlKey ? 0.015 : 0.0022);
            let nz = Math.min(MAX_Z, Math.max(1, view.z * Math.exp(delta)));
            if (nz === view.z) return;
            if (nz <= 1.001) { view = { z: 1, x: 0, y: 0 }; }
            else { const f = nz / view.z; view = { z: nz, x: px - f * (px - view.x), y: py - f * (py - view.y) }; }
            render();
        };
        stage.addEventListener('wheel', onWheel, { passive: false });

        // pointer handling: divider drag vs pan
        const capture = (e) => { try { e.currentTarget.setPointerCapture(e.pointerId); } catch (_) {} };
        const moveDivider = (e) => {
            const rect = stage.getBoundingClientRect();
            divider = Math.max(0, Math.min(100, ((e.clientX - rect.left) / rect.width) * 100));
            render();
        };
        const onPointerMove = (e) => {
            if (dragMode === 'divider') { moveDivider(e); return; }
            if (dragMode === 'pan') {
                const dx = e.clientX - last.x, dy = e.clientY - last.y;
                last = { x: e.clientX, y: e.clientY };
                view = { z: view.z, x: view.x + dx, y: view.y + dy };
                render();
            }
        };
        const endDrag = () => { dragMode = null; render(); };

        const startDivider = (e) => { e.stopPropagation(); dragMode = 'divider'; moveDivider(e); capture(e); };
        const startPan = (e) => { if (view.z <= 1) return; dragMode = 'pan'; last = { x: e.clientX, y: e.clientY }; capture(e); render(); };

        stage.addEventListener('pointerdown', startPan);
        stage.addEventListener('pointermove', onPointerMove);
        stage.addEventListener('pointerup', endDrag);
        stage.addEventListener('pointercancel', endDrag);
        stage.addEventListener('dblclick', () => { view = view.z > 1 ? { z: 1, x: 0, y: 0 } : { z: 3, x: 0, y: 0 }; render(); });

        divEl.addEventListener('pointerdown', startDivider);
        divEl.addEventListener('pointermove', onPointerMove);
        divEl.addEventListener('pointerup', endDrag);
        divEl.addEventListener('pointercancel', endDrag);

        // footer controls
        minus.addEventListener('click', () => { const nz = Math.max(1, view.z / 1.4); view = nz <= 1 ? { z: 1, x: 0, y: 0 } : { ...view, z: nz }; render(); });
        plus.addEventListener('click', () => { view = { ...view, z: Math.min(MAX_Z, view.z * 1.4) }; render(); });
        resetBtn.addEventListener('click', reset);

        // close paths
        const close = () => {
            window.removeEventListener('keydown', onKey);
            backdrop.remove();
            window._smushCompareOpen = false;
        };
        xBtn.addEventListener('click', close);
        backdrop.addEventListener('mousedown', (e) => { if (e.target === backdrop) close(); });

        const onKey = (e) => {
            if (e.key === 'Escape') close();
            else if (e.key === '0') reset();
            else if (e.key === '+' || e.key === '=') { view = { ...view, z: Math.min(MAX_Z, view.z * 1.3) }; render(); }
            else if (e.key === '-') { const nz = Math.max(1, view.z / 1.3); view = nz <= 1 ? { z: 1, x: 0, y: 0 } : { ...view, z: nz }; render(); }
            else if (e.key.toLowerCase() === 'f') { divider = divider > 50 ? 0 : 100; render(); }
        };
        window.addEventListener('keydown', onKey);

        render();
    }
};
