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

        // a theme change after startup: the splash's class mustn't keep painting the page (see splashDone). Not while
        // the splash still shows (this also runs as the app starts): it would flip to the OS's colours mid-fade; its
        // removal clears the class then.
        if (!document.getElementById("kp-splash")) {
            window.KubeKeel.theme.splashDone();
        }
    },

    // whether the OS is in dark mode (the theme setting back on "Follow the system")
    osPrefersDark: function () {
        return window.matchMedia("(prefers-color-scheme: dark)").matches;
    },

    // index.html puts kp-theme-dark/-light on <html> so the splash (and the body behind it) match the saved theme
    // before the app loads; its body rule outranks the app's own, so once the app has drawn it has to go, or
    // switching theme later leaves the old background behind the new colours
    splashDone: function () {
        document.documentElement.classList.remove("kp-theme-dark", "kp-theme-light");
    }
};

window.KubeKeel.splash = {
    hide: function () {
        const splash = document.getElementById("kp-splash");
        if (!splash || splash.classList.contains("kp-splash-out")) {
            return;
        }
        splash.classList.add("kp-splash-out");
        setTimeout(function () {
            splash.remove();
            window.KubeKeel.theme.splashDone();
        }, 300);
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
// Every Copy button ends up here (through IClipboardService, or a secret's copy), so a successful copy from a click
// shows a brief "Copied" by the button that was clicked: no button needs to do anything for it. Keyboard copies and
// clearing the clipboard (an empty text) don't show it.
window.KubeKeel.copyText = async function (text) {
    const clicked = window.KubeKeel.copied.clickedRecently(); // before the fallback below moves the focus
    window.KubeKeel.secretClipboard.copied(); // whatever's copied now is no longer a secret to clear
    let ok = false;
    if (navigator.clipboard && window.isSecureContext) {
        try {
            await navigator.clipboard.writeText(text);
            ok = true;
        } catch {
            // fall through to the legacy path
        }
    }

    if (!ok) {
        const textArea = document.createElement("textarea");
        textArea.value = text;
        textArea.setAttribute("readonly", "");
        textArea.style.position = "fixed";
        textArea.style.opacity = "0";
        document.body.appendChild(textArea);
        textArea.select();
        try {
            ok = document.execCommand("copy");
        } finally {
            document.body.removeChild(textArea);
        }
    }

    if (ok && text && clicked) {
        window.KubeKeel.copied.show(clicked);
    }

    return ok;
};

// The "Copied" bubble, and which button was just clicked (a copy within a moment of a click is that click's: the
// copy itself arrives after a round trip through .NET)
window.KubeKeel.copied = {
    _clicked: null,
    _at: 0,
    _tip: null,

    clickedRecently: function () {
        return this._clicked && this._clicked.isConnected && Date.now() - this._at < 2000 ? this._clicked : null;
    },

    show: function (anchor) {
        const rect = anchor.getBoundingClientRect();
        if (!rect.width && !rect.height) {
            return; // gone or hidden meanwhile
        }

        this._tip?.remove();
        const tip = this._tip = document.createElement("div");
        tip.className = "kp-copied";
        tip.setAttribute("role", "status"); // read out by screen readers too
        tip.textContent = "Copied";
        document.body.appendChild(tip);

        // above the button, centred on it; below when there's no room above; kept inside the window
        let top = rect.top - tip.offsetHeight - 6;
        if (top < 4) {
            top = rect.bottom + 6;
        }
        const left = Math.min(Math.max(4, rect.left + rect.width / 2 - tip.offsetWidth / 2), window.innerWidth - tip.offsetWidth - 4);
        tip.style.top = top + "px";
        tip.style.left = left + "px";

        requestAnimationFrame(() => tip.classList.add("show"));
        setTimeout(() => {
            tip.classList.remove("show");
            setTimeout(() => tip.remove(), 200);
        }, 1100);
    }
};

document.addEventListener("pointerdown", function (e) {
    const target = e.target instanceof Element ? e.target.closest("button, fluent-button, [role=button], a") : null;
    window.KubeKeel.copied._clicked = target;
    window.KubeKeel.copied._at = Date.now();
}, true);

// A copied secret value, cleared from the clipboard after a while (Settings → Privacy), as password managers do, but
// only while it's still what's there. Reading the clipboard back can need a permission prompt in a web view, so it's
// only checked when that's already been granted (asking whether it has never prompts); otherwise any other copy made
// in the app since (Copy buttons, Ctrl+C) means it isn't ours to clear. A copy made in another app meanwhile can't be
// seen without that permission.
window.KubeKeel.secretClipboard = {
    _copies: 0,
    _timer: null,

    copied: function () {
        this._copies++;
    },

    copy: async function (text, clearAfterMs) {
        await window.KubeKeel.copyText(text);
        const mine = this._copies; // copyText counted this copy
        clearTimeout(this._timer);
        if (clearAfterMs > 0) {
            this._timer = setTimeout(() => this._clear(mine, text), clearAfterMs);
        }
    },

    _clear: async function (mine, text) {
        if (mine !== this._copies) {
            return; // something else was copied in the app since
        }

        try {
            const permission = await navigator.permissions.query({ name: "clipboard-read" });
            if (permission.state === "granted" && (await navigator.clipboard.readText()) !== text) {
                return; // copied over elsewhere
            }
        } catch {
            // can't tell: clear it (it's the secret, as far as the app knows)
        }

        await window.KubeKeel.copyText("");
    }
};

// any copy in the page (Ctrl+C in a list, a log, an editor) replaces the secret, so it isn't ours to clear any more
document.addEventListener("copy", function () { window.KubeKeel.secretClipboard.copied(); }, true);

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

        // the window lost focus (another app, minimised, screen sharing switching away): revealed secrets hide
        // (Settings → Privacy). Both, as a minimised window may not get a blur first.
        window.addEventListener("blur", function () { dotNet.invokeMethodAsync("WindowBlurred"); });
        document.addEventListener("visibilitychange", function () {
            if (document.visibilityState === "hidden") {
                dotNet.invokeMethodAsync("WindowBlurred");
            }
        });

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
