// Prüft die Texte: jeder im Code benutzte Schlüssel steht in beiden Sprachen, keiner liegt ungenutzt herum.
//
//   node tests/text-check.mjs
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, extname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', 'src', 'MatFile.Web');

const files = readdirSync(root, { recursive: true, withFileTypes: true })
    .filter(entry => entry.isFile() && ['.cs', '.cshtml', '.js'].includes(extname(entry.name)))
    .map(entry => join(entry.parentPath ?? entry.path, entry.name))
    .filter(path => !/[\\/](bin|obj)[\\/]/.test(path));

const keys = language => new Set([...readFileSync(join(root, 'Resources', `SharedResource${language}.resx`), 'utf8')
    .matchAll(/<data name="([^"]+)"/g)].map(match => match[1]));

const english = keys('');
const german = keys('.de');

const used = new Set();
// Schlüssel, die der Code zusammensetzt: t('State' + name), T("Permission." + key), errorText(code).
const prefixes = new Set(['Explorer.Error']);

for (const file of files) {
    const text = readFileSync(file, 'utf8');

    if (file.endsWith('.js')) {
        for (const [, key, joined] of text.matchAll(/\bt\(\s*'([^']+)'(\s*\+)?/g)) {
            (joined ? prefixes : used).add(`Explorer.${key}`);
        }
        for (const [, prefix] of text.matchAll(/\bt\(\s*`(\w+)\$\{/g)) {
            prefixes.add(`Explorer.${prefix}`);
        }
        // Schlüssel, die in Tabellen oder in „Bedingung ? 'A' : 'B'“ stehen.
        for (const [, key] of text.matchAll(/'([A-Z][A-Za-z.]+)'/g)) {
            if (english.has(`Explorer.${key}`)) {
                used.add(`Explorer.${key}`);
            }
        }
    } else {
        for (const [, key, joined] of text.matchAll(/"([A-Z][A-Za-z]+\.[A-Za-z0-9.]*)"(\s*\+)?/g)) {
            (joined || key.endsWith('.') ? prefixes : used).add(key);
        }
    }
}

const groups = new Set([...english].map(key => key.split('.')[0]));
const problems = [
    ...[...used].filter(key => groups.has(key.split('.')[0]) && !english.has(key)).map(key => `fehlt: ${key}`),
    ...[...english].filter(key => !german.has(key)).map(key => `fehlt auf Deutsch: ${key}`),
    ...[...german].filter(key => !english.has(key)).map(key => `fehlt auf Englisch: ${key}`),
    ...[...english].filter(key => !used.has(key) && ![...prefixes].some(prefix => key.startsWith(prefix))).map(key => `ungenutzt: ${key}`)
];

problems.forEach(problem => console.log(`FAIL  ${problem}`));
console.log(`\n${english.size} Texte, ${problems.length} Fehler`);
process.exit(problems.length > 0 ? 1 : 0);
