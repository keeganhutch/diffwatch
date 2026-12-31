function clamp(value, min, max) {
    return Math.min(Math.max(value, min), max);
}

export function getImageDimensions(imgEl) {
    if (!imgEl) {
        return { width: 0, height: 0 };
    }

    return {
        width: imgEl.naturalWidth || 0,
        height: imgEl.naturalHeight || 0
    };
}

export function attachCurtainSlider(stageEl, readoutEl, initialPercent) {
    if (!stageEl) {
        return { dispose() {} };
    }

    let split = clamp(Number.isFinite(initialPercent) ? initialPercent : 50, 0, 100);
    let dragging = false;
    let activePointerId = null;

    function applySplit(pct) {
        split = clamp(pct, 0, 100);
        stageEl.style.setProperty("--split", `${split}%`);
        if (readoutEl) {
            readoutEl.textContent = `${Math.round(split)}%`;
        }
    }

    function updateFromClientX(clientX) {
        const rect = stageEl.getBoundingClientRect();
        if (rect.width <= 0) {
            return;
        }

        const pct = ((clientX - rect.left) / rect.width) * 100;
        applySplit(pct);
    }

    function onPointerDown(e) {
        if (e.pointerType === "mouse" && e.button !== 0) {
            return;
        }

        e.preventDefault();
        stageEl.focus({ preventScroll: true });
        dragging = true;
        activePointerId = e.pointerId;

        try {
            stageEl.setPointerCapture(e.pointerId);
        } catch {
            // ignore environments where pointer capture is unavailable
        }

        updateFromClientX(e.clientX);
    }

    function onPointerMove(e) {
        if (!dragging || e.pointerId !== activePointerId) {
            return;
        }

        updateFromClientX(e.clientX);
    }

    function finishDrag(e) {
        if (!dragging || e.pointerId !== activePointerId) {
            return;
        }

        dragging = false;
        activePointerId = null;

        try {
            if (stageEl.hasPointerCapture(e.pointerId)) {
                stageEl.releasePointerCapture(e.pointerId);
            }
        } catch {
            // ignore pointer capture release errors
        }
    }

    function onKeyDown(e) {
        if (e.key === "ArrowLeft" || e.key === "ArrowRight") {
            e.preventDefault();
            const step = e.shiftKey ? 10 : 2;
            applySplit(split + (e.key === "ArrowRight" ? step : -step));
        } else if (e.key === "Home") {
            e.preventDefault();
            applySplit(0);
        } else if (e.key === "End") {
            e.preventDefault();
            applySplit(100);
        }
    }

    applySplit(split);

    stageEl.addEventListener("pointerdown", onPointerDown);
    stageEl.addEventListener("pointermove", onPointerMove);
    stageEl.addEventListener("pointerup", finishDrag);
    stageEl.addEventListener("pointercancel", finishDrag);
    stageEl.addEventListener("keydown", onKeyDown);

    return {
        dispose() {
            dragging = false;
            activePointerId = null;
            stageEl.removeEventListener("pointerdown", onPointerDown);
            stageEl.removeEventListener("pointermove", onPointerMove);
            stageEl.removeEventListener("pointerup", finishDrag);
            stageEl.removeEventListener("pointercancel", finishDrag);
            stageEl.removeEventListener("keydown", onKeyDown);
        }
    };
}
