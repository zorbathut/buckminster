// The page's notice to the player when a game can't run, in plain DOM since there may be nothing to draw it with. Not a module of its own but the first part of two scripts, which can't import from each other: host.js (HostWeb.HostScriptUrl), for a game that can't draw, and the page's entry script (tools/lib/projectgen.py), for one that can't start.

// While a notice shows, the page's other elements are inert, the windows' canvases, mirrors and text agents among them, and so are those added after it: nothing behind it takes focus, so the browser's own keys (reloading, as its advice may say) work, and assistive tech meets only the notice. A page (or a test) that removes the notice gets back what this made inert, and only that.
const madeInert = new Set();

function quietBehindNotice(element) {
    if (element instanceof HTMLElement && !element.classList.contains('buckminster-notice') && !element.inert) {
        element.inert = true;
        madeInert.add(element);
    }
}

const inertBehindNotice = new MutationObserver((records) => {
    if (!document.querySelector('.buckminster-notice')) {
        for (const element of madeInert) {
            element.inert = false;
        }
        madeInert.clear();
        inertBehindNotice.disconnect();
        return;
    }
    for (const record of records) {
        for (const node of record.addedNodes) {
            quietBehindNotice(node);
        }
    }
});

// Shows the notice `diagnosis` calls for, in `copy`'s words (title, paragraphs, and steps to follow, if any), with `facts`, one text, beneath. The page has one notice, made by the first failure and kept for the page's life, even past the engine's shutdown; a later failure adds its facts to it, unless the same facts are there already (a game retrying in a loop). Found in the page rather than remembered here, so a page (or a test) that removes it gets a fresh one from the next failure, and the two scripts share one.
function showNotice(diagnosis, copy, facts) {
    let notice = document.querySelector('.buckminster-notice');
    if (!notice) {
        // At zero specificity, so any page rule on the same class replaces it: over the whole page, black on white, in the browser's own font.
        const style = document.createElement('style');
        style.textContent = [
            ':where(.buckminster-notice) { position: fixed; inset: 0; z-index: 1; overflow: auto; box-sizing: border-box; padding: 2em; background: #fff; color: #000; font: 16px/1.5 system-ui, sans-serif; }',
            ':where(.buckminster-notice pre) { white-space: pre-wrap; }',
        ].join('\n');
        document.head.prepend(style);
        notice = document.createElement('div');
        notice.className = 'buckminster-notice';
        notice.setAttribute('role', 'alert');
        notice.tabIndex = -1;
        notice.dataset.diagnosis = diagnosis;
        const title = document.createElement('h1');
        title.textContent = copy.title;
        notice.append(title);
        for (const text of copy.paragraphs) {
            const paragraph = document.createElement('p');
            paragraph.textContent = text;
            notice.append(paragraph);
        }
        if (copy.steps.length > 0) {
            const steps = document.createElement('ol');
            for (const text of copy.steps) {
                const step = document.createElement('li');
                step.textContent = text;
                steps.append(step);
            }
            notice.append(steps);
        }
        const heading = document.createElement('h2');
        heading.textContent = 'Details';
        notice.append(heading);
        document.body.append(notice);
        for (const element of document.body.children) {
            quietBehindNotice(element);
        }
        inertBehindNotice.observe(document.body, { childList: true });
        notice.focus({ preventScroll: true });
    }
    if ([...notice.querySelectorAll('pre[data-facts]')].some((shown) => shown.textContent === facts)) {
        return;
    }
    const shown = document.createElement('pre');
    shown.dataset.facts = '';
    shown.textContent = facts;
    notice.append(shown);
}
