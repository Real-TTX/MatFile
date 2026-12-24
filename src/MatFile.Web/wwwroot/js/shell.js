// Das Gerüst jeder Seite: die Breite des Menüs lässt sich ziehen (oder mit den Pfeiltasten ändern) und bleibt gemerkt.
(function () {
    'use strict';

    const MIN = 220;
    const MAX = 480;
    const KEY = 'matfile-nav-w';
    const grip = document.querySelector('[data-nav-resizer]');
    const nav = document.getElementById('mat-nav');

    if (!grip || !nav) {
        return;
    }

    function apply(width, save) {
        const value = Math.round(Math.min(MAX, Math.max(MIN, width)));
        document.documentElement.style.setProperty('--mat-nav-w', value + 'px');
        grip.setAttribute('aria-valuenow', value);

        if (save) {
            try { localStorage.setItem(KEY, value); } catch { /* privates Fenster */ }
            document.dispatchEvent(new CustomEvent('matfile:nav-width', { detail: value }));
        }
    }

    grip.setAttribute('aria-valuemin', MIN);
    grip.setAttribute('aria-valuemax', MAX);

    grip.addEventListener('pointerdown', event => {
        event.preventDefault();
        grip.setPointerCapture(event.pointerId);
        document.documentElement.classList.add('is-nav-resizing');
        const left = nav.getBoundingClientRect().left;
        let width = nav.offsetWidth;

        const move = moved => { width = moved.clientX - left; apply(width, false); };
        const stop = () => {
            grip.removeEventListener('pointermove', move);
            document.documentElement.classList.remove('is-nav-resizing');
            apply(width, true);
        };

        grip.addEventListener('pointermove', move);
        grip.addEventListener('pointerup', stop, { once: true });
        grip.addEventListener('pointercancel', stop, { once: true });
    });

    grip.addEventListener('keydown', event => {
        const step = { ArrowLeft: -16, ArrowRight: 16 }[event.key];
        if (step) {
            event.preventDefault();
            event.stopPropagation();
            apply(nav.offsetWidth + step, true);
        }
    });

    grip.addEventListener('dblclick', () => apply(264, true));
})();
