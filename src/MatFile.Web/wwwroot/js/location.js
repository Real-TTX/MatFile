// Speicherort bearbeiten: Verbindung testen und den Ordner (oder die Freigabe) auf der Gegenstelle aussuchen.
import { api, errorText } from './explorer/api.js';
import { t, el, icon, emptyState, flash } from './ui.js';

const form = document.getElementById('location-form');
const field = name => form.elements[name];
const testButton = form.querySelector('[data-location-test]');

/** Die Angaben des Formulars, so wie sie gerade dastehen - auch ungespeichert. */
function values(overrides) {
    const text = name => field(name)?.value.trim() || '';
    const checked = name => !!form.querySelector(`input[type="checkbox"][name="${name}"]`)?.checked;

    return {
        id: Number(form.dataset.id) || null,
        name: text('Name') || 'Test',
        type: form.querySelector('input[name="Type"]:checked').value,
        path: text('Path'),
        host: text('Host') || null,
        port: Number(text('Port')) || 0,
        share: text('Share') || null,
        url: text('Url') || null,
        username: text('Login') || null,
        password: field('Password')?.value || null,
        useTls: checked('UseTls'),
        passive: checked('Passive'),
        isEnabled: checked('IsEnabled'),
        icon: null,
        sortOrder: Number(text('SortOrder')) || 0,
        ...overrides
    };
}

testButton.addEventListener('click', async () => {
    testButton.disabled = true;
    testButton.setAttribute('aria-busy', 'true');

    try {
        const result = await api.testRoot(values());
        // Der Server nennt den Grund schon als fertigen Satz.
        flash(result.ok ? t('TestOk') : (result.error || t('ErrorConnectionFailed')), !result.ok);
    } catch (error) {
        flash(errorText(error.code, t('ErrorConnectionFailed')), true);
    } finally {
        testButton.disabled = false;
        testButton.removeAttribute('aria-busy');
    }
});

form.querySelector('[data-location-browse]').addEventListener('click', () => {
    const local = values().type === 'Local';
    const smb = values().type === 'Smb';

    // Der eingetragene Ordner ist der Anfang; lokal beginnt der Weg an der Wurzel und kommt ohne den Schrägstrich davor aus.
    const chosen = { share: values().share, path: values().path.replace(/^\/+/, '') };

    const title = el('h2', { class: 'mat-dialog__title', id: 'mf-browse-title', text: t('ChooseFolder') });
    const where = el('p', { class: 'mf-browse__path mat-mono' });
    const list = el('ul', { class: 'mf-browse__list' });
    const apply = el('button', { type: 'button', class: 'mat-btn mat-btn--primary' }, icon('check'), el('span', { text: t('Apply') }));

    const dialog = el('dialog', { class: 'mat-dialog', 'aria-labelledby': 'mf-browse-title' },
        el('div', { class: 'mat-dialog__form' },
            el('div', { class: 'mat-dialog__head' }, icon('folder-open'), title,
                el('button', { type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--icon mat-dialog__close', 'data-dialog-close': true, 'aria-label': t('Close') }, icon('x'))),
            el('div', { class: 'mat-dialog__body mf-browse' }, where, list),
            el('div', { class: 'mat-dialog__foot' }, el('div', { class: 'mat-btn-row mat-btn-row--plain' }, apply,
                el('button', { type: 'button', class: 'mat-btn mat-btn--secondary', 'data-dialog-close': true, text: t('Cancel') })))));

    const row = (iconName, label, onclick) => el('li', {}, el('button', { type: 'button', class: 'mf-browse__row', onclick }, icon(iconName), el('span', { text: label })));

    async function load(share, path) {
        list.setAttribute('aria-busy', 'true');

        let data;

        try {
            data = await api.browseRoot(values({ share: share || null, path }), path);
        } catch (error) {
            // Den eingetragenen Ordner gibt es nicht (mehr): dann geht es an der Wurzel los.
            if (path) {
                await load(share, '');
                return;
            }

            apply.disabled = true;
            list.removeAttribute('aria-busy');
            list.replaceChildren(el('li', {}, emptyState('alert', errorText(error.code, t('ErrorConnectionFailed')))));
            return;
        }

        const shares = data.mode === 'shares';
        chosen.share = shares ? null : share;
        chosen.path = data.path || '';

        title.textContent = shares ? t('ChooseShare') : t('ChooseFolder');
        where.textContent = shares ? values().host : (share ? `${share}/` : '/') + chosen.path;
        apply.disabled = shares;
        list.removeAttribute('aria-busy');

        const hasParent = data.parentPath !== null && data.parentPath !== undefined;

        list.replaceChildren(
            ...(!shares && hasParent ? [row('arrow-up', t('Up'), () => load(share, data.parentPath))] : []),
            ...(!shares && !hasParent && smb && share ? [row('arrow-up', t('Up'), () => load(null, ''))] : []),
            ...data.entries.map(entry => row(shares ? 'server' : 'folder', entry.name,
                () => shares ? load(entry.name, '') : load(share, entry.path))),
            ...(data.entries.length === 0 ? [el('li', { class: 'mf-browse__none', text: t('NoFolders') })] : []));
        list.scrollTop = 0;
    }

    apply.addEventListener('click', () => {
        if (field('Share')) {
            field('Share').value = chosen.share || '';
        }

        const path = field('Path');
        path.value = local ? `/${chosen.path}` : chosen.path;
        path.dispatchEvent(new Event('input', { bubbles: true }));
        window.MatUi.dialog.close(dialog);
    });

    dialog.addEventListener('close', () => setTimeout(() => dialog.remove(), 0));
    document.body.append(dialog);
    window.MatUi.dialog.open(dialog);
    load(chosen.share, chosen.path);
});
