window.kubePilot = window.kubePilot || {};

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
