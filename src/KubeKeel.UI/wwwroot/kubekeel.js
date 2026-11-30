window.KubeKeel = window.KubeKeel || {};

// Fills in an input (a FluentSearch: the fluent-search element, or a plain input) from code, e.g. a link's ?q=,
// without making it a controlled input (see FilterBox).
window.KubeKeel.setInputValue = function (element, text) {
    if (element) {
        element.value = text;
    }
};

// The startup splash (an overlay in the host page): fade it out over the loaded app, then remove it.
// the theme setting ("dark", "light" or "system"), kept for the next start's splash (index.html reads it before
// anything is drawn: the app's settings aren't readable that early)
window.KubeKeel.theme = {
    remember: function (mode) {
        try {
            localStorage.setItem("kp-theme", mode);
        } catch (e) {
            // storage refused: the splash follows the OS instead
        }
    }
};

window.KubeKeel.splash = {
    hide: function () {
        const splash = document.getElementById("kp-splash");
        if (!splash || splash.classList.contains("kp-splash-out")) {
            return;
        }
        splash.classList.add("kp-splash-out");
        setTimeout(function () { splash.remove(); }, 300);
    }
};

// A draggable divider that resizes a panel (to its right by default, or to its left with panelOnLeft); the width
// is remembered per storage key.
window.KubeKeel.splitter = {
    attach: function (handle, panel, storageKey, minWidth, panelOnLeft) {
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
                const delta = panelOnLeft ? e.clientX - startX : startX - e.clientX;
                const width = Math.min(max, Math.max(minWidth, startWidth + delta));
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
window.KubeKeel.monaco = {
    forget: function (id) {
        if (window.blazorMonaco && Array.isArray(window.blazorMonaco.editors)) {
            window.blazorMonaco.editors = window.blazorMonaco.editors.filter(h => h.id !== id && !String(h.id).startsWith(id + "_"));
        }
    }
};

// Log view auto-scroll: stay pinned to the bottom while new lines arrive, unless the user has scrolled up.
window.KubeKeel.logs = {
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
window.KubeKeel.copyText = async function (text) {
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

// Interactive terminal (xterm.js, vendored in lib/xterm) for pod shells. Keystrokes go to .NET's OnInput and size
// changes to OnResize; the terminal re-fits whenever its element is resized. Ctrl+Shift+C copies the selection.
window.KubeKeel.terminal = {
    open: function (element, dotNet) {
        if (!element || element._kpTerminal) {
            return null;
        }

        const term = new Terminal({
            cursorBlink: true,
            fontFamily: 'Consolas, "Cascadia Mono", Menlo, monospace',
            fontSize: 13,
            scrollback: 5000,
            theme: { background: "#1e1e1e", foreground: "#d4d4d4" }
        });
        const fit = new FitAddon.FitAddon();
        term.loadAddon(fit);
        term.open(element);

        term.attachCustomKeyEventHandler(function (e) {
            if (e.type === "keydown" && e.ctrlKey && e.shiftKey && (e.key === "C" || e.key === "c")) {
                const selection = term.getSelection();
                if (selection) {
                    window.KubeKeel.copyText(selection);
                }
                return false;
            }
            return true;
        });

        term.onData(function (data) { dotNet.invokeMethodAsync("OnInput", data); });
        term.onResize(function (size) { dotNet.invokeMethodAsync("OnResize", size.cols, size.rows); });

        let pending = false;
        const refit = function () {
            if (pending) {
                return;
            }
            pending = true;
            requestAnimationFrame(function () {
                pending = false;
                if (element.clientWidth > 0 && element.clientHeight > 0) {
                    try { fit.fit(); } catch { /* not attached yet */ }
                }
            });
        };
        const observer = new ResizeObserver(refit);
        observer.observe(element);

        try { fit.fit(); } catch { /* sized by the observer */ }
        element._kpTerminal = { term: term, observer: observer };
        term.focus();
        return [term.cols, term.rows];
    },
    write: function (element, text) {
        if (element && element._kpTerminal) {
            element._kpTerminal.term.write(text);
        }
    },
    reset: function (element) {
        if (element && element._kpTerminal) {
            element._kpTerminal.term.reset();
        }
    },
    focus: function (element) {
        if (element && element._kpTerminal) {
            element._kpTerminal.term.focus();
        }
    },
    size: function (element) {
        return element && element._kpTerminal ? [element._kpTerminal.term.cols, element._kpTerminal.term.rows] : null;
    },
    dispose: function (element) {
        const t = element && element._kpTerminal;
        if (t) {
            t.observer.disconnect();
            t.term.dispose();
            delete element._kpTerminal;
        }
    }
};

// Ctrl+K (Cmd+K on macOS) opens Search from anywhere, except where the key already means something: in the
// shell terminal (bash: delete to end of line) and in Monaco (a chord prefix).
window.KubeKeel.shortcuts = {
    attach: function (dotNet) {
        if (window.KubeKeel.shortcuts._attached) {
            return;
        }
        window.KubeKeel.shortcuts._attached = true;

        document.addEventListener("keydown", function (e) {
            if (!(e.ctrlKey || e.metaKey) || e.shiftKey || e.altKey || (e.key !== "k" && e.key !== "K")) {
                return;
            }
            const target = e.target instanceof Element ? e.target : null;
            if (target && target.closest(".xterm, .monaco-editor")) {
                return;
            }
            e.preventDefault();
            dotNet.invokeMethodAsync("OpenSearch");
        });

        // back/forward: Alt+←/→ (not in the shell, where Alt+arrow moves by word, nor in Monaco or text boxes) and
        // the mouse's back/forward buttons. The WebView's own history is bypassed: the app keeps its own (HistoryService).
        document.addEventListener("keydown", function (e) {
            if (!e.altKey || e.ctrlKey || e.metaKey || e.shiftKey || (e.key !== "ArrowLeft" && e.key !== "ArrowRight")) {
                return;
            }
            const target = e.target instanceof Element ? e.target : null;
            if (target && target.closest(".xterm, .monaco-editor, input, textarea, select")) {
                return;
            }
            e.preventDefault();
            dotNet.invokeMethodAsync(e.key === "ArrowLeft" ? "GoBack" : "GoForward");
        });
        // single keys (k9s-style: l logs, s shell, e YAML, Del delete, / filter, j/k rows, ? help): plain keys only,
        // and never while typing (text boxes, Fluent fields, the shell, Monaco) or while a dialog is open
        const singleKeys = new Set(["l", "s", "d", "e", "m", "y", "j", "k", "/", "?", "Delete", "Enter"]);
        const mac = /Mac/i.test(navigator.platform || navigator.userAgent);
        document.addEventListener("keydown", function (e) {
            // a Mac's ⌫ is the Delete key there (fn+⌫ is Delete itself); it still asks before deleting
            const key = mac && e.key === "Backspace" ? "Delete" : e.key;
            if (e.ctrlKey || e.metaKey || e.altKey || !singleKeys.has(key) || e.repeat && key !== "j" && key !== "k") {
                return;
            }
            const target = e.target instanceof Element ? e.target : null;
            if (target && (target.isContentEditable || target.closest(
                "input, textarea, select, [contenteditable], .xterm, .monaco-editor, fluent-search, fluent-text-field, fluent-text-area, fluent-number-field, fluent-combobox, fluent-select"))) {
                return;
            }
            if (document.querySelector(".action-backdrop, fluent-dialog[open], .kp-keys-backdrop")) {
                return; // a dialog (or this help) has the keyboard
            }
            if (key === "Enter" && target && target.closest("button, a, [role=button], fluent-button, fluent-tab, summary")) {
                return; // Enter on a button or link is that button's
            }
            e.preventDefault();
            dotNet.invokeMethodAsync("SingleKey", key);
        });

        // the browser goes back/forward as these buttons are released; cancel both halves so it doesn't as well
        document.addEventListener("mousedown", function (e) {
            if (e.button === 3 || e.button === 4) {
                e.preventDefault();
            }
        });
        document.addEventListener("mouseup", function (e) {
            if (e.button === 3 || e.button === 4) {
                e.preventDefault();
                dotNet.invokeMethodAsync(e.button === 3 ? "GoBack" : "GoForward");
            }
        });
    },
    // the row before or after the selected one, in the grid's own order (as sorted on screen), by its data-row-key;
    // with nothing selected, the first row. Scrolled into view. Null when there are no rows.
    // (any list on the page: resource lists, Clusters, Helm releases; the row "at" is the keyboard cursor, else the
    // selected one)
    neighbourRow: function (step) {
        const keys = Array.from(document.querySelectorAll(".content [data-row-key]"));
        if (keys.length === 0) {
            return null;
        }
        const rows = keys.map(k => k.closest("tr") || k.closest("[role=row]") || k);
        let current = rows.findIndex(r => r.classList.contains("kp-cursor-row"));
        if (current < 0) {
            current = rows.findIndex(r => r.classList.contains("selected-row"));
        }
        const next = current < 0 ? 0 : Math.max(0, Math.min(rows.length - 1, current + step));
        rows[next].scrollIntoView({ block: "nearest" });
        return keys[next].getAttribute("data-row-key");
    },
    // "/": the list's filter box
    focusFilter: function () {
        const box = document.querySelector(".content fluent-search");
        if (box) {
            box.focus();
            return true;
        }
        return false;
    },
    focusSearch: function () {
        const box = document.querySelector(".search-toolbar fluent-search");
        if (box) {
            box.focus();
            if (typeof box.select === "function") {
                box.select();
            }
        }
    }
};

// "Reveal in navigation": scroll the nav's current item (FluentNavLink marks it .active) into view, once the
// group it's in has had a frame to expand.
window.KubeKeel.nav = {
    revealActive: function (container) {
        if (!container) {
            return;
        }
        requestAnimationFrame(function () {
            requestAnimationFrame(function () {
                const active = container.querySelector("a.active");
                if (active) {
                    active.scrollIntoView({ block: "nearest" });
                }
            });
        });
    }
};

// No link-preview bubble. Like a browser, the web view shows a hovered link's address in a bubble at the bottom
// ("localhost/r/core/v1/..."); WebView2 can turn that off but Photino doesn't expose the setting. Chromium only shows
// it for <a href>, so while the pointer is over one of the app's own links its href is set aside, and a click
// navigates through Blazor instead (the same navigation the link would have done).
(function () {
    function isAppLink(href) {
        return href && !/^[a-z][a-z0-9+.-]*:/i.test(href) && !href.startsWith("//"); // relative: one of our routes
    }

    document.addEventListener("mouseover", function (e) {
        const link = e.target instanceof Element ? e.target.closest("a[href]") : null;
        if (!link || link.dataset.kpHref !== undefined || !isAppLink(link.getAttribute("href"))) {
            return;
        }

        link.dataset.kpHref = link.getAttribute("href");
        link.removeAttribute("href");

        link.addEventListener("mouseleave", function restore() {
            link.removeEventListener("mouseleave", restore);
            if (link.dataset.kpHref !== undefined) {
                if (!link.hasAttribute("href")) {
                    link.setAttribute("href", link.dataset.kpHref);
                }
                delete link.dataset.kpHref;
            }
        });
    }, true);

    document.addEventListener("click", function (e) {
        const link = e.target instanceof Element ? e.target.closest("a[data-kp-href]") : null;
        if (!link || e.defaultPrevented || e.button !== 0) {
            return;
        }

        e.preventDefault();
        if (window.Blazor && typeof window.Blazor.navigateTo === "function") {
            window.Blazor.navigateTo(link.dataset.kpHref);
        }
    }, true);
})();
