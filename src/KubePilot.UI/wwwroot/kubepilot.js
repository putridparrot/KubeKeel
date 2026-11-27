window.kubePilot = window.kubePilot || {};

// A draggable divider that resizes the panel to its right; the width is remembered per storage key.
window.kubePilot.splitter = {
    attach: function (handle, panel, storageKey, minWidth) {
        if (!handle || !panel || handle.dataset.attached) {
            return;
        }
        handle.dataset.attached = "true";

        try {
            const saved = parseInt(localStorage.getItem(storageKey), 10);
            if (saved > 0) {
                panel.style.width = saved + "px";
            }
        } catch { /* storage unavailable */ }

        handle.addEventListener("pointerdown", function (down) {
            down.preventDefault();
            handle.setPointerCapture(down.pointerId);
            const startX = down.clientX;
            const startWidth = panel.getBoundingClientRect().width;
            const max = Math.max(minWidth, window.innerWidth - 500);

            function move(e) {
                const width = Math.min(max, Math.max(minWidth, startWidth + (startX - e.clientX)));
                panel.style.width = width + "px";
            }

            function up(e) {
                handle.releasePointerCapture(e.pointerId);
                handle.removeEventListener("pointermove", move);
                handle.removeEventListener("pointerup", up);
                try {
                    localStorage.setItem(storageKey, Math.round(panel.getBoundingClientRect().width));
                } catch { /* storage unavailable */ }
            }

            handle.addEventListener("pointermove", move);
            handle.addEventListener("pointerup", up);
        });
    }
};

// BlazorMonaco keeps a registry entry (holding .NET callback references) for every editor it has created,
// even after the editor is disposed; drop the entries for an editor (and a diff editor's inner editors).
window.kubePilot.monaco = {
    forget: function (id) {
        if (window.blazorMonaco && Array.isArray(window.blazorMonaco.editors)) {
            window.blazorMonaco.editors = window.blazorMonaco.editors.filter(h => h.id !== id && !String(h.id).startsWith(id + "_"));
        }
    }
};

// Log view auto-scroll: stay pinned to the bottom while new lines arrive, unless the user has scrolled up.
window.kubePilot.logs = {
    attach: function (element, dotNet) {
        if (!element || element.dataset.attached) {
            return;
        }
        element.dataset.attached = "true";
        element.dataset.pinned = "true";

        element.addEventListener("scroll", function () {
            const pinned = element.scrollHeight - element.scrollTop - element.clientHeight < 30;
            if (String(pinned) !== element.dataset.pinned) {
                element.dataset.pinned = String(pinned);
                dotNet.invokeMethodAsync("OnPinnedChanged", pinned);
            }
        });
    },
    scrollIfPinned: function (element) {
        if (element && element.dataset.pinned === "true") {
            element.scrollTop = element.scrollHeight;
        }
    },
    scrollToBottom: function (element) {
        if (element) {
            element.dataset.pinned = "true";
            element.scrollTop = element.scrollHeight;
        }
    }
};

// Copy text to the clipboard. The async Clipboard API needs a secure context, which a
// custom web view scheme may not provide, so fall back to a hidden textarea + execCommand.
window.kubePilot.copyText = async function (text) {
    if (navigator.clipboard && window.isSecureContext) {
        try {
            await navigator.clipboard.writeText(text);
            return;
        } catch {
            // fall through to the legacy path
        }
    }

    const textArea = document.createElement("textarea");
    textArea.value = text;
    textArea.setAttribute("readonly", "");
    textArea.style.position = "fixed";
    textArea.style.opacity = "0";
    document.body.appendChild(textArea);
    textArea.select();
    try {
        document.execCommand("copy");
    } finally {
        document.body.removeChild(textArea);
    }
};
