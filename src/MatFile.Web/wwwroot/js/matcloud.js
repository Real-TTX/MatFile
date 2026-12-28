// Verwaltung › MatCloud: solange sich von selbst etwas ändern kann (der Code wird bestätigt, der Tunnel kommt oder geht), sieht die Seite alle
// paar Sekunden nach und lädt sich neu, wenn der Stand ein anderer ist - nie unter einer offenen Rückfrage.
(function () {
    'use strict';

    const page = document.querySelector('[data-matcloud-state]');
    const shown = page && page.getAttribute('data-matcloud-state');

    if (!shown) {
        return;
    }

    async function look() {
        if (!document.hidden && !document.querySelector('dialog[open]')) {
            try {
                const answer = await fetch('/Admin/MatCloud?handler=State', { headers: { Accept: 'text/plain' }, cache: 'no-store' });
                if (answer.redirected || (answer.ok && await answer.text() !== shown)) {
                    // Nicht reload(): die Seite kann die Antwort auf ein Formular sein.
                    location.replace('/Admin/MatCloud');
                    return;
                }
            } catch { /* MatFile oder das Netz ist kurz weg: beim nächsten Mal */ }
        }

        setTimeout(look, 2000);
    }

    setTimeout(look, 1000);
})();
