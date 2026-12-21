// deterministic document-order visible text + key attributes extractor.
// accepts either a matched DOM Element (CSS selector mode) or a bounding box
// object `{ x, y, width, height }` in document coordinates (Box mode).

(target) => {
    const SKIP_SUBTREE_TAGS = new Set([
        'SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE', 'HEAD', 'META', 'LINK',
        'TITLE', 'DEFS', 'DESC', 'METADATA', 'SYMBOL'
    ]);
    const SKIP_CHILD_DESCENT_TAGS = new Set(['SELECT', 'TEXTAREA', 'OPTION']);

    function tagUpper(el) {
        return (el && el.tagName ? el.tagName : '').toUpperCase();
    }

    function normalizeText(value) {
        return (value || '').replace(/\s+/g, ' ').trim();
    }

    function isNonEmptyRect(rect) {
        return !!rect && rect.width > 0 && rect.height > 0;
    }

    function intersectsBox(rect, box) {
        if (!box) {
            return true;
        }
        if (!isNonEmptyRect(rect)) {
            return false;
        }
        const left = rect.left + window.scrollX;
        const top = rect.top + window.scrollY;
        const right = rect.right + window.scrollX;
        const bottom = rect.bottom + window.scrollY;
        return right > box.x && left < (box.x + box.width) && bottom > box.y && top < (box.y + box.height);
    }

    function textNodeIntersectsBox(textNode, box) {
        if (!box) {
            return true;
        }
        const range = document.createRange();
        range.selectNodeContents(textNode);
        const rects = range.getClientRects();
        for (let i = 0; i < rects.length; i++) {
            if (intersectsBox(rects[i], box)) {
                return true;
            }
        }
        return false;
    }

    function isSubtreeHidden(el) {
        if (!el || el.nodeType !== Node.ELEMENT_NODE) {
            return true;
        }
        if (SKIP_SUBTREE_TAGS.has(tagUpper(el))) {
            return true;
        }
        if (el.getAttribute('aria-hidden') === 'true') {
            return true;
        }
        const style = window.getComputedStyle(el);
        if (!style) {
            return false;
        }
        if (style.display === 'none') {
            return true;
        }
        if (parseFloat(style.opacity) === 0) {
            return true;
        }
        return false;
    }

    function isSelfVisible(el) {
        const style = window.getComputedStyle(el);
        if (!style) {
            return true;
        }
        return style.visibility !== 'hidden' && style.visibility !== 'collapse';
    }

    function hasVisibleText(el) {
        for (let child = el.firstChild; child; child = child.nextSibling) {
            if (child.nodeType === Node.TEXT_NODE) {
                if (isSelfVisible(el) && normalizeText(child.nodeValue).length > 0) {
                    return true;
                }
            } else if (child.nodeType === Node.ELEMENT_NODE) {
                if (!isSubtreeHidden(child) && !SKIP_CHILD_DESCENT_TAGS.has(tagUpper(child)) && hasVisibleText(child)) {
                    return true;
                }
            }
        }
        return false;
    }

    function walk(el, box, lines) {
        if (isSubtreeHidden(el)) {
            return;
        }

        const tag = tagUpper(el);
        const selfVisible = isSelfVisible(el);
        const elInBox = selfVisible && (!box || intersectsBox(el.getBoundingClientRect(), box));
        let emittedAlt = '';

        if (elInBox) {
            if (tag === 'IMG') {
                const alt = normalizeText(el.getAttribute('alt') || '');
                if (alt.length > 0) {
                    emittedAlt = alt;
                    lines.push('[img: ' + alt + ']');
                }
            } else if (tag === 'INPUT') {
                const inputType = (el.getAttribute('type') || '').trim().toLowerCase() || 'text';
                if (inputType !== 'password' && inputType !== 'hidden') {
                    if (inputType === 'checkbox' || inputType === 'radio') {
                        lines.push('[input(' + inputType + '): ' + (el.checked ? 'checked' : 'unchecked') + ']');
                    } else {
                        lines.push('[input(' + inputType + '): ' + normalizeText(el.value || '') + ']');
                    }
                }
            } else if (tag === 'TEXTAREA') {
                lines.push('[input(textarea): ' + normalizeText(el.value || '') + ']');
            } else if (tag === 'SELECT') {
                let selectedText = '';
                if (el.multiple) {
                    selectedText = Array.from(el.selectedOptions || [])
                        .map(opt => normalizeText(opt.textContent || opt.value || ''))
                        .filter(v => v.length > 0)
                        .join(', ');
                } else if (el.selectedIndex >= 0 && el.options && el.options[el.selectedIndex]) {
                    const opt = el.options[el.selectedIndex];
                    selectedText = normalizeText(opt.textContent || opt.value || '');
                } else {
                    selectedText = normalizeText(el.value || '');
                }
                lines.push('[input(select): ' + selectedText + ']');
            }

            const ariaLabel = normalizeText(el.getAttribute('aria-label') || '');
            if (ariaLabel.length > 0 && ariaLabel !== emittedAlt && !hasVisibleText(el)) {
                lines.push('[label: ' + ariaLabel + ']');
            }
        }

        if (!SKIP_CHILD_DESCENT_TAGS.has(tag)) {
            for (let child = el.firstChild; child; child = child.nextSibling) {
                if (child.nodeType === Node.TEXT_NODE) {
                    if (selfVisible) {
                        const text = normalizeText(child.nodeValue);
                        if (text.length > 0 && textNodeIntersectsBox(child, box)) {
                            lines.push(text);
                        }
                    }
                } else if (child.nodeType === Node.ELEMENT_NODE) {
                    walk(child, box, lines);
                }
            }
        }

        if (elInBox && tag === 'A') {
            const href = (el.getAttribute('href') || '').trim();
            if (href.length > 0 && !href.toLowerCase().startsWith('javascript:')) {
                lines.push('[link: ' + href + ']');
            }
        }
    }

    function extractDom(root, box) {
        if (!root) {
            return '';
        }
        const lines = [];
        walk(root, box, lines);
        return lines
            .map(line => line.replace(/\r\n?/g, '\n').trim())
            .filter(line => line.length > 0)
            .join('\n')
            .replace(/\n{2,}/g, '\n')
            .trim();
    }

    if (target && target.nodeType === Node.ELEMENT_NODE) {
        return extractDom(target, null);
    }

    return extractDom(document.body || document.documentElement, target || null);
}
