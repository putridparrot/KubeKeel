// KubeKeel website settings: the product's name and repository in ONE place. Renaming the product means changing
// SITE.name (and SITE.repo if the repository moves), plus website/CNAME for the domain. The HTML keeps the current
// name as its default text so the page still reads right without scripts; this fills in every [data-name],
// [data-repo] and the title/meta tags from here.
const SITE = {
    name: "KubeKeel",
    repo: "https://github.com/putridparrot/KubeKeel",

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
    const defaultName = document.documentElement.dataset.defaultName || "KubeKeel";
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

    // the showcase's Dark/Light switch: swaps the Overview screenshot
    const showcaseImg = document.getElementById("showcase-img");
    const showcaseLink = document.getElementById("showcase-link");
    document.querySelectorAll(".theme-switch button").forEach(function (button, _, all) {
        button.addEventListener("click", function () {
            const src = "img/screens/" + button.dataset.shot + ".webp";
            showcaseImg.src = src;
            showcaseLink.href = src;
            all.forEach(function (b) { b.setAttribute("aria-pressed", String(b === button)); });
        });
    });

    // the tour: one screenshot, chosen from the list (click, or arrow keys between the tabs)
    const tabs = Array.from(document.querySelectorAll(".tour-tabs [role=tab]"));
    const tourImg = document.getElementById("tour-img");
    const tourLink = document.getElementById("tour-link");
    const tourTitle = document.getElementById("tour-title");
    const tourCaption = document.getElementById("tour-caption");

    function select(tab, focus) {
        tabs.forEach(function (t) {
            t.setAttribute("aria-selected", String(t === tab));
            t.tabIndex = t === tab ? 0 : -1;
        });
        const src = "img/screens/" + tab.dataset.shot + ".webp";
        tourImg.src = src;
        tourImg.alt = tab.dataset.alt;
        tourLink.href = src;
        tourTitle.textContent = SITE.name + " · " + tab.dataset.title;
        const text = tab.querySelector("span");
        tourCaption.textContent = text ? text.textContent : "";
        if (focus) {
            tab.focus();
        }
    }

    tabs.forEach(function (tab, i) {
        tab.addEventListener("click", function () { select(tab, false); });
        tab.addEventListener("keydown", function (e) {
            const step = { ArrowDown: 1, ArrowRight: 1, ArrowUp: -1, ArrowLeft: -1 }[e.key];
            if (step) {
                e.preventDefault();
                select(tabs[(i + step + tabs.length) % tabs.length], true);
            }
        });
    });
    if (tabs.length) {
        select(tabs[0], false);
        // fetch the others once the page has loaded, so switching is instant
        window.addEventListener("load", function () {
            tabs.slice(1).forEach(function (t) { new Image().src = "img/screens/" + t.dataset.shot + ".webp"; });
            new Image().src = "img/screens/overview-dark.webp";
        });
    }

    // the guide's contents: the section being read is marked
    const tocLinks = Array.from(document.querySelectorAll(".guide-toc a[href^='#']"));
    if (tocLinks.length && "IntersectionObserver" in window) {
        const byId = new Map(tocLinks.map(function (a) { return [a.getAttribute("href").slice(1), a]; }));
        const observer = new IntersectionObserver(function (entries) {
            entries.forEach(function (entry) {
                if (entry.isIntersecting) {
                    tocLinks.forEach(function (a) { a.classList.toggle("current", a === byId.get(entry.target.id)); });
                }
            });
        }, { rootMargin: "-20% 0px -70% 0px" });
        byId.forEach(function (_, id) {
            const section = document.getElementById(id);
            if (section) { observer.observe(section); }
        });
    }

    // paths in the user's home (~/.kubekeel, ~/.kube/config) as Windows writes them, for Windows visitors
    if (/Windows/i.test(navigator.userAgent)) {
        document.querySelectorAll("code").forEach(function (code) {
            if (code.children.length === 0 && /^~\/\.kube/.test(code.textContent)) {
                code.textContent = "%USERPROFILE%\\" + code.textContent.slice(2).replace(/\//g, "\\");
            }
        });
    }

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
