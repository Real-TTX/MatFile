// Kleine Helfer der Oberfläche: Texte, Elemente, Icons, Dialoge und Kontextmenüs - alles in der Bauform von MatUi.

const texts = JSON.parse(document.getElementById('mf-texts')?.textContent || '{}');

/** Der Text zu einem Schlüssel; {0}, {1} ... werden der Reihe nach ersetzt. */
export function t(key, ...values) {
    const text = texts[key] ?? key;
    return values.length === 0 ? text : text.replace(/\{(\d)\}/g, (match, index) => values[index] ?? match);
}

/** Gibt es zu diesem Schlüssel einen Text? */
export const hasText = key => texts[key] !== undefined;

/**
 * Ein Element: Attribute, class, text, dataset und Ereignisse (onclick) in einem Objekt, danach die Kinder.
 * null, undefined und false lassen ein Attribut oder ein Kind weg.
 */
export function el(tag, attributes, ...children) {
    const element = document.createElement(tag);

    Object.entries(attributes || {}).forEach(([name, value]) => {
        if (value === null || value === undefined || value === false) {
            return;
        }

        if (name === 'text') {
            element.textContent = value;
        } else if (name === 'dataset') {
            Object.assign(element.dataset, value);
        } else if (name.startsWith('on')) {
            element.addEventListener(name.slice(2), value);
        } else if (name === 'checked' || name === 'disabled' || name === 'hidden' || name === 'value' || name === 'indeterminate') {
            element[name] = value;
        } else {
            element.setAttribute(name, value === true ? '' : value);
        }
    });

    element.append(...children.flat(Infinity).filter(child => child !== null && child !== undefined && child !== false));
    return element;
}

/** Ein Icon aus dem Sprite der Seite. */
export function icon(name, className) {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'mat-icon' + (className ? ' ' + className : ''));
    svg.setAttribute('aria-hidden', 'true');
    svg.setAttribute('focusable', 'false');

    const use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
    use.setAttribute('href', '#mat-i-' + name);
    svg.appendChild(use);
    return svg;
}

/** Ein Knopf nur mit Icon; der Name steht als Hinweis daneben. */
export function iconButton(name, label, onclick, attributes) {
    const { class: extra, ...rest } = attributes || {};

    return el('button', {
        type: 'button',
        class: 'mat-btn mat-btn--ghost mat-btn--icon' + (extra ? ' ' + extra : ''),
        'aria-label': label,
        'data-tip': label,
        onclick,
        ...rest
    }, icon(name));
}

/** Kurze Rückmeldung am Rand. */
export function flash(message, isError) {
    window.MatUi.toast(message, { tone: isError ? 'danger' : 'success' });
}

/** Leerer Zustand: Icon, Titel, ein Satz und vielleicht ein Weg weiter. */
export function emptyState(iconName, title, text, ...actions) {
    return el('div', { class: 'mat-empty' },
        el('span', { class: 'mat-empty__icon' }, icon(iconName)),
        el('div', { class: 'mat-empty__title', text: title }),
        text ? el('p', { text }) : null,
        ...actions);
}

// ---------------------------------------------------------------- Dialoge

let dialogNumber = 0;

/**
 * Ein Dialog mit Kopf, Inhalt und Knopfzeile. Das Ergebnis ist der Wert des Knopfes, null beim Schließen.
 * `validate(wert)` hält ihn offen, solange es false (oder ein Promise auf false) liefert.
 */
export function openDialog({ title, icon: iconName, size, body, buttons, validate, onOpen }) {
    return new Promise(resolve => {
        const titleId = `mf-dialog-${++dialogNumber}`;
        const row = el('div', { class: 'mat-btn-row mat-btn-row--plain' });

        buttons.forEach((button, index) => {
            if (button.kind === 'danger') {
                row.append(el('span', { class: 'mat-btn-row__spacer' }));
            }

            const isClose = button.value === null;
            row.append(el('button', {
                type: isClose ? 'button' : 'submit',
                value: isClose ? null : button.value,
                class: `mat-btn mat-btn--${button.kind || 'secondary'}`,
                'data-dialog-close': isClose,
                autofocus: index === 0 && !onOpen
            }, button.icon ? icon(button.icon) : null, el('span', { text: button.label })));
        });

        const form = el('form', { method: 'dialog', class: 'mat-dialog__form', novalidate: true },
            el('div', { class: 'mat-dialog__head' },
                iconName ? icon(iconName) : null,
                el('h2', { class: 'mat-dialog__title', id: titleId, text: title }),
                el('button', {
                    type: 'button', class: 'mat-btn mat-btn--ghost mat-btn--icon mat-dialog__close',
                    'data-dialog-close': true, 'aria-label': t('Close')
                }, icon('x'))),
            el('div', { class: 'mat-dialog__body' }, body),
            el('div', { class: 'mat-dialog__foot' }, row));

        const dialog = el('dialog', { class: `mat-dialog mat-dialog--${size || 'sm'}`, 'aria-labelledby': titleId }, form);
        let answer = null;

        form.addEventListener('submit', async event => {
            event.preventDefault();
            const value = event.submitter?.value || buttons[0].value;

            if (validate && await validate(value) === false) {
                return;
            }

            answer = value;
            window.MatUi.dialog.close(dialog, value);
        });

        dialog.addEventListener('close', () => {
            resolve(answer);
            setTimeout(() => dialog.remove(), 0);
        });

        document.body.append(dialog);
        window.MatUi.dialog.open(dialog);
        onOpen?.(dialog);
    });
}

const saveButtons = label => [
    { label, value: 'ok', kind: 'primary', icon: 'check' },
    { label: t('Cancel'), value: null }
];

/** Markiert den Namen ohne seine Endung, damit man gleich tippen kann. */
function selectStem(input) {
    const dot = input.value.lastIndexOf('.');
    input.focus();
    input.setSelectionRange(0, dot > 0 ? dot : input.value.length);
}

/**
 * Fragt einen Namen ab. Liefert null beim Abbrechen.
 * @param extensions Endungen zum Anklicken, zum Beispiel ['.txt', '.md']
 */
export async function askName(title, { value, icon: iconName, label, extensions } = {}) {
    const input = el('input', { class: 'mat-input', id: 'mf-name', type: 'text', value: value || '', autocomplete: 'off', spellcheck: 'false', maxlength: '255' });
    const error = el('span', { class: 'mat-error', id: 'mf-name-error', 'aria-live': 'polite' });
    const field = el('div', { class: 'mat-field' },
        el('label', { class: 'mat-label', for: 'mf-name', text: t('Name') }), input, error);

    const chips = extensions && el('div', { class: 'mf-extensions', role: 'group', 'aria-label': t('Type') }, extensions.map(extension =>
        el('button', {
            type: 'button', class: 'mat-btn mat-btn--secondary mat-btn--sm', text: extension,
            onclick: () => {
                const name = input.value.trim();
                const dot = name.lastIndexOf('.');
                input.value = (dot > 0 ? name.slice(0, dot) : name || t('NewFileStem')) + extension;
                selectStem(input);
            }
        })));

    const answer = await openDialog({
        title,
        icon: iconName || 'edit',
        body: el('div', { class: 'mat-form' }, field, chips),
        buttons: saveButtons(label || t('Save')),
        onOpen: () => selectStem(input),
        validate: () => {
            const empty = input.value.trim().length === 0;
            field.classList.toggle('is-invalid', empty);
            error.textContent = empty ? t('NameRequired') : '';

            if (empty) {
                input.focus();
            }

            return !empty;
        }
    });

    return answer === null ? null : input.value.trim();
}

/** Sicherheitsabfrage. Liefert true, wenn bestätigt wurde. */
export function askConfirm(title, message, confirmLabel, danger) {
    return window.MatUi.confirm(message, { title, ok: confirmLabel, cancel: t('Cancel'), danger: !!danger });
}

/** Bezeichnung und Wert untereinander. */
export function factList(facts, className) {
    return el('dl', { class: className || 'mf-facts' },
        facts.map(([label, value]) => [el('dt', { text: label }), el('dd', {}, value)]));
}

// ---------------------------------------------------------------- Menüs am Zeiger

let menu = null;
let menuOrigin = null;

export function closeMenu(restoreFocus) {
    if (!menu) {
        return false;
    }

    menu.remove();
    menu = null;

    if (restoreFocus && menuOrigin?.isConnected) {
        menuOrigin.focus({ preventScroll: true });
    }

    return true;
}

/**
 * Öffnet ein Menü an einer Stelle des Fensters. Ein Eintrag ist '-' (Linie) oder
 * { label, icon, action, danger, disabled, checked, keys }; `checked` macht ihn zum Schalter.
 */
export function openMenu(x, y, items) {
    closeMenu();
    menuOrigin = document.activeElement;

    menu = el('div', { class: 'mat-menu mf-menu', role: 'menu' });

    items.filter(Boolean).forEach(item => {
        if (item === '-') {
            menu.append(el('div', { class: 'mat-menu__sep', role: 'separator' }));
            return;
        }

        const isSwitch = item.checked !== undefined;

        menu.append(el('button', {
            type: 'button',
            class: 'mat-menu__item' + (item.danger ? ' mat-menu__item--danger' : ''),
            role: isSwitch ? 'menuitemcheckbox' : 'menuitem',
            'aria-checked': isSwitch ? String(!!item.checked) : null,
            disabled: !!item.disabled,
            onclick: () => {
                closeMenu(true);
                item.action();
            }
        },
        icon(item.icon || 'file'),
        el('span', { text: item.label }),
        item.keys ? el('kbd', { class: 'mf-menu__keys', text: item.keys }) : null,
        isSwitch ? icon('check', 'mat-menu__check') : null));
    });

    document.body.append(menu);

    const width = menu.offsetWidth;
    const height = menu.offsetHeight;
    menu.style.left = `${Math.max(8, Math.min(x, window.innerWidth - width - 8))}px`;
    menu.style.top = `${Math.max(8, Math.min(y, window.innerHeight - height - 8))}px`;
    menu.querySelector('.mat-menu__item:not(:disabled)')?.focus({ preventScroll: true });
}

/** Dasselbe Menü unter einem Knopf, rechtsbündig, wenn es sonst über den Rand ginge. */
export function openMenuAt(button, items) {
    const rect = button.getBoundingClientRect();
    openMenu(rect.left, rect.bottom + 4, items);

    if (menu && rect.left + menu.offsetWidth > window.innerWidth - 8) {
        menu.style.left = `${Math.max(8, rect.right - menu.offsetWidth)}px`;
    }
}

document.addEventListener('pointerdown', event => {
    if (menu && !menu.contains(event.target)) {
        closeMenu();
    }
}, true);

window.addEventListener('resize', () => closeMenu());
window.addEventListener('blur', () => closeMenu());

document.addEventListener('scroll', event => {
    if (menu && !menu.contains(event.target)) {
        closeMenu();
    }
}, true);

document.addEventListener('keydown', event => {
    if (!menu) {
        return;
    }

    const items = [...menu.querySelectorAll('.mat-menu__item:not(:disabled)')];
    const index = items.indexOf(document.activeElement);
    const target = {
        ArrowDown: () => items[(index + 1) % items.length],
        ArrowUp: () => items[(index - 1 + items.length) % items.length],
        Home: () => items[0],
        End: () => items[items.length - 1]
    }[event.key];

    if (target) {
        event.preventDefault();
        event.stopPropagation();
        target()?.focus();
    } else if (event.key === 'Escape' || event.key === 'Tab') {
        event.preventDefault();
        event.stopPropagation();
        closeMenu(true);
    }
}, true);
