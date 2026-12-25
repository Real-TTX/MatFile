// Der Suchtab: Formular, Fortschritt und Treffer. Die Treffer kommen stückweise und werden nur angehängt.
import { formatSize, formatDate, errorText } from './api.js';
import { t, el, icon, iconButton, emptyState, flash } from '../ui.js';
import { state, rootName } from './state.js';
import { fileIcon } from './files.js';
import { startSearch, cancelSearch, isRunning } from './search.js';

const number = value => value.toLocaleString(document.documentElement.lang || undefined);

/** Startet die Suche des Tabs, sofern die Eingabe lang genug ist. */
export function runSearch(tab, onUpdate) {
    if (tab.search.term.trim().length < 2) {
        flash(t('SearchQueryTooShort', 2), true);
        document.getElementById('mf-search-term')?.focus();
        return;
    }

    startSearch(tab.search, () => {
        updateSearch(tab);
        onUpdate(tab);
    });
}

/** @param actions {{open(rootId, hit), reveal(rootId, hit), onUpdate(tab)}} */
export function renderSearch(tab, actions) {
    const search = tab.search;
    const field = (id, label, control) => el('div', { class: 'mat-field' }, el('label', { class: 'mat-label', for: id, text: label }), control);
    const check = (label, key) => el('label', { class: 'mat-check' },
        el('input', { type: 'checkbox', checked: search[key], onchange: event => { search[key] = event.target.checked; } }),
        el('span', { text: label }));

    const form = el('form', {
        class: 'mat-card mf-search', novalidate: true,
        onsubmit: event => {
            event.preventDefault();
            runSearch(tab, actions.onUpdate);
        }
    },
    el('div', { class: 'mf-search__fields' },
        field('mf-search-term', t('SearchTerm'), el('input', {
            class: 'mat-input', id: 'mf-search-term', type: 'search', value: search.term, autocomplete: 'off',
            oninput: event => { search.term = event.target.value; }
        })),
        field('mf-search-root', t('SearchScope'), el('select', {
            class: 'mat-select', id: 'mf-search-root',
            onchange: event => {
                search.scopeRootId = tab.rootId = Number(event.target.value);
                search.scopePath = '';
                form.querySelector('#mf-search-folder').value = '';
            }
        }, state.roots.map(root => el('option', { value: String(root.id), selected: root.id === search.scopeRootId, text: root.name })))),
        field('mf-search-folder', t('SearchFolder'), el('input', {
            class: 'mat-input', id: 'mf-search-folder', type: 'text', value: search.scopePath,
            placeholder: t('SearchWholeLocation'), autocomplete: 'off', spellcheck: 'false',
            oninput: event => { search.scopePath = event.target.value.trim(); }
        }))),
    el('div', { class: 'mf-search__foot' },
        check(t('SearchContent'), 'content'),
        check(t('ShowHidden'), 'hidden'),
        el('div', { class: 'mf-search__buttons' },
            el('button', { type: 'submit', class: 'mat-btn mat-btn--primary' }, icon('search'), el('span', { text: t('SearchStart') })),
            el('button', { type: 'button', class: 'mat-btn mat-btn--secondary', id: 'mf-search-stop', onclick: () => cancelSearch(search) },
                icon('stop'), el('span', { text: t('Cancel') })))));

    const view = {
        meter: el('div', { class: 'mat-meter__fill' }),
        track: null,
        state: el('p', { class: 'mf-search__state', role: 'status' }),
        current: el('p', { class: 'mf-search__current mat-mono' }),
        hits: el('ul', { class: 'mf-hits' }),
        empty: el('div', {}),
        stop: form.querySelector('#mf-search-stop'),
        rendered: 0,
        actions
    };

    view.track = el('div', { class: 'mat-meter mat-meter--sm', 'aria-hidden': 'true' }, view.meter);
    tab.view = view;

    const result = el('section', { class: 'mat-card mf-results', 'aria-label': t('SearchTab') },
        el('header', { class: 'mf-results__head' }, view.state, view.current, view.track),
        view.hits, view.empty);

    updateSearch(tab);
    return [form, result];
}

function stateText(search) {
    const names = { running: 'SearchRunning', completed: 'SearchDone', cancelled: 'SearchCancelled' };

    return [
        search.state === 'failed' ? errorText(search.error) : t(names[search.state]),
        search.total === 1 ? t('SearchHitOne') : t('SearchHits', number(search.total)),
        search.truncated ? t('SearchTruncated') : '',
        t('SearchProgress', number(search.folders), number(search.files))
    ].filter(Boolean).join(' · ');
}

/** Fortschritt auffrischen und neue Treffer anhängen - ohne alles neu zu bauen. */
function updateSearch(tab) {
    const { view, search } = tab;

    if (!view) {
        return;
    }

    if (view.rendered > search.hits.length) {
        view.hits.replaceChildren();
        view.rendered = 0;
    }

    const idle = search.state === 'idle';
    const running = isRunning(search);

    view.state.textContent = idle ? '' : stateText(search);
    view.current.textContent = running && search.current ? `${rootName(search.runRootId)}/${search.current}` : '';
    view.track.hidden = !running;
    view.meter.style.setProperty('--mat-meter', `${search.percent}%`);
    view.stop.hidden = !running;
    view.state.parentElement?.toggleAttribute('hidden', idle);

    view.hits.append(...search.hits.slice(view.rendered).map(hit => hitRow(tab, hit)));
    view.rendered = search.hits.length;

    view.empty.replaceChildren(...(search.hits.length > 0 || running ? []
        : [idle ? emptyState('search', t('SearchIdleTitle'), t('SearchIdleText')) : emptyState('search', t('SearchNoHits'), t('SearchNoHitsText'))]));
}

/** Schreibt Text und hebt die Fundstelle hervor - ohne HTML aus dem Inhalt. */
function highlighted(text, needle) {
    const index = needle ? text.toLowerCase().indexOf(needle.toLowerCase()) : -1;

    return index < 0 ? [text] : [
        text.slice(0, index),
        el('mark', { text: text.slice(index, index + needle.length) }),
        text.slice(index + needle.length)
    ];
}

function hitRow(tab, hit) {
    const { runRootId: rootId, runTerm: term } = tab.search;

    return el('li', { class: 'mf-hit' },
        fileIcon(hit),
        el('div', { class: 'mf-hit__text' },
            hit.isUnusable ? el('span', { class: 'mf-name__label' }, highlighted(hit.name, term))
                : el('button', { type: 'button', class: 'mf-hit__name', onclick: () => tab.view.actions.open(rootId, hit) }, highlighted(hit.name, term)),
            el('span', { class: 'mf-hit__path', text: [rootName(rootId), hit.parentPath].filter(Boolean).join('/') }),
            hit.isUnusable ? el('span', { class: 'mf-name__hint', text: t('UnusableName') }) : null,
            hit.snippet ? el('span', { class: 'mf-hit__snippet' }, highlighted(hit.snippet, term)) : null),
        el('span', { class: 'mf-hit__meta', text: [hit.isDirectory ? '' : formatSize(hit.size), formatDate(hit.modified)].filter(Boolean).join(' · ') }),
        hit.isUnusable ? null : iconButton('folder-open', t('ShowInFolder'), () => tab.view.actions.reveal(rootId, hit), { 'data-tip-align': 'end' }));
}

