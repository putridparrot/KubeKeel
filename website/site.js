// KubePilot website settings: the product's name and repository in ONE place. Renaming the product means changing
// SITE.name (and SITE.repo if the repository moves), plus website/CNAME for the domain. The HTML keeps the current
// name as its default text so the page still reads right without scripts; this fills in every [data-name],
// [data-repo] and the title/meta tags from here.
const SITE = {
    name: "KubePilot",
    repo: "https://github.com/putridparrot/KubePilot",

    // the accent colour: "amber" (default), "teal", "violet" or "blue". Preview others with ?accent=teal in the URL.
    accent: "amber"
};

(function () {
    // the name, wherever it's shown
    document.querySelectorAll("[data-name]").forEach(function (el) { el.textContent = SITE.name; });

    // links to the repository: data-repo="" is the repo itself, data-repo="/releases/latest" a page in it
    document.querySelectorAll("[data-repo]").forEach(function (a) { a.href = SITE.repo + a.dataset.repo; });
    document.querySelectorAll("[data-repo-text]").forEach(function (el) { el.textContent = SITE.repo.replace(/^https?:\/\//, ""); });

    // title and meta tags: written with the default name, swapped for the current one
    const defaultName = document.documentElement.dataset.defaultName || "KubePilot";
    if (SITE.name !== defaultName) {
        document.title = document.title.split(defaultName).join(SITE.name);
        document.querySelectorAll("meta[content]").forEach(function (meta) {
            meta.setAttribute("content", meta.getAttribute("content").split(defaultName).join(SITE.name));
        });
    }

    // the accent: from ?accent= for previewing, else the setting
    const requested = new URLSearchParams(location.search).get("accent");
    const accent = ["amber", "teal", "violet", "blue"].includes(requested) ? requested : SITE.accent;
    document.documentElement.dataset.accent = accent;

    // copy buttons on install commands
    document.querySelectorAll("button.copy").forEach(function (button) {
        button.addEventListener("click", async function () {
            try {
                await navigator.clipboard.writeText(button.dataset.copy);
                button.textContent = "copied";
                setTimeout(function () { button.textContent = "copy"; }, 1500);
            } catch { /* clipboard unavailable (e.g. not https): the text is there to select */ }
        });
    });
})();
