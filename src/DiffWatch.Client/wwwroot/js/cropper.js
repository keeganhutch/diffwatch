function clamp(value, min, max) {
    return Math.min(Math.max(value, min), max);
}

export function attachCropper(containerEl, imgEl, draftEl, dotNetRef) {
    if (!containerEl || !imgEl || !draftEl || !dotNetRef) {
        return { dispose() {} };
    }

    let dragging = false;
    let activePointerId = null;
    let startX = 0;
    let startY = 0;
    let currentX = 0;
    let currentY = 0;
    let activeRect = null;
    let naturalWidth = 0;
    let naturalHeight = 0;

    function updateDraftElement() {
        draftEl.style.left = `${Math.min(startX, currentX)}px`;
        draftEl.style.top = `${Math.min(startY, currentY)}px`;
        draftEl.style.width = `${Math.abs(currentX - startX)}px`;
        draftEl.style.height = `${Math.abs(currentY - startY)}px`;
    }

    function hideDraft() {
        draftEl.style.display = "none";
        draftEl.style.width = "0px";
        draftEl.style.height = "0px";
    }

    function onPointerDown(e) {
        if (e.button !== 0) {
            return;
        }

        const rect = imgEl.getBoundingClientRect();
        if (rect.width <= 0 || rect.height <= 0 || imgEl.naturalWidth <= 0 || imgEl.naturalHeight <= 0) {
            return;
        }

        e.preventDefault();
        activeRect = rect;
        naturalWidth = imgEl.naturalWidth;
        naturalHeight = imgEl.naturalHeight;
        activePointerId = e.pointerId;
        dragging = true;

        startX = clamp(e.clientX - rect.left, 0, rect.width);
        startY = clamp(e.clientY - rect.top, 0, rect.height);
        currentX = startX;
        currentY = startY;

        try {
            containerEl.setPointerCapture(e.pointerId);
        } catch {
            // ignore environments where pointer capture is unavailable
        }

        draftEl.style.display = "block";
        updateDraftElement();
    }

    function onPointerMove(e) {
        if (!dragging || e.pointerId !== activePointerId || !activeRect) {
            return;
        }

        currentX = clamp(e.clientX - activeRect.left, 0, activeRect.width);
        currentY = clamp(e.clientY - activeRect.top, 0, activeRect.height);
        updateDraftElement();
    }

    function finishDrag(e, commit) {
        if (!dragging || e.pointerId !== activePointerId || !activeRect) {
            return;
        }

        const rect = activeRect;
        const sx = startX;
        const sy = startY;
        const ex = clamp(e.clientX - rect.left, 0, rect.width);
        const ey = clamp(e.clientY - rect.top, 0, rect.height);
        const nw = naturalWidth;
        const nh = naturalHeight;

        dragging = false;
        activeRect = null;
        activePointerId = null;
        hideDraft();

        try {
            if (containerEl.hasPointerCapture(e.pointerId)) {
                containerEl.releasePointerCapture(e.pointerId);
            }
        } catch {
            // ignore pointer capture release errors
        }

        if (commit && (Math.abs(ex - sx) >= 2 || Math.abs(ey - sy) >= 2)) {
            dotNetRef.invokeMethodAsync(
                "OnCropDragEnd",
                sx,
                sy,
                ex,
                ey,
                rect.width,
                rect.height,
                nw,
                nh
            ).catch(() => {});
        }
    }

    function onPointerUp(e) {
        finishDrag(e, true);
    }

    function onPointerCancel(e) {
        finishDrag(e, false);
    }

    containerEl.addEventListener("pointerdown", onPointerDown);
    containerEl.addEventListener("pointermove", onPointerMove);
    containerEl.addEventListener("pointerup", onPointerUp);
    containerEl.addEventListener("pointercancel", onPointerCancel);

    return {
        dispose() {
            dragging = false;
            activeRect = null;
            activePointerId = null;
            hideDraft();
            containerEl.removeEventListener("pointerdown", onPointerDown);
            containerEl.removeEventListener("pointermove", onPointerMove);
            containerEl.removeEventListener("pointerup", onPointerUp);
            containerEl.removeEventListener("pointercancel", onPointerCancel);
        }
    };
}
