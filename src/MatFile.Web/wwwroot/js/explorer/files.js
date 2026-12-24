// Was für eine Datei ist das? Icon und Farbe je Art - dieselben in Liste, Kacheln, Suche und Details.
import { t, el, icon } from '../ui.js';

const KINDS = {
    document: ['file-doc', 'doc docx docm dot dotx odt ott rtf pages'],
    spreadsheet: ['file-sheet', 'xls xlsx xlsm xlsb xlt xltx ods csv tsv numbers'],
    presentation: ['file-slides', 'ppt pptx pptm pps ppsx pot potx odp key'],
    database: ['database', 'mdb accdb accde db sqlite sqlite3 db3 sql bak'],
    pdf: ['file-pdf', 'pdf'],
    image: ['file-image', 'jpg jpeg png gif webp bmp svg ico tif tiff heic heif avif raw cr2 cr3 nef arw dng psd ai'],
    video: ['file-video', 'mp4 m4v mov mkv avi wmv webm mpg mpeg flv ts m2ts 3gp'],
    audio: ['file-audio', 'mp3 flac wav ogg oga opus m4a aac wma aiff mid midi'],
    archive: ['file-archive', 'zip rar 7z tar gz tgz bz2 xz zst iso img dmg cab jar'],
    code: ['file-code', 'js mjs ts tsx jsx cs csproj sln slnx vb fs java kt go rs py rb php c h cpp hpp swift sh bash ps1 bat cmd html htm css scss less vue razor cshtml json jsonc xml xsd xsl yml yaml toml ini conf cfg env dockerfile lua r pl'],
    text: ['file-text', 'txt md markdown log nfo readme srt vtt tex']
};

const byExtension = new Map(Object.entries(KINDS)
    .flatMap(([kind, [name, extensions]]) => extensions.split(' ').map(extension => [extension, { kind, icon: name }])));

/** Art und Icon eines Eintrags. */
export function kindOf(entry) {
    if (entry.isDirectory) {
        return { kind: 'folder', icon: 'folder' };
    }

    const extension = entry.name.slice(entry.name.lastIndexOf('.') + 1).toLowerCase();
    return byExtension.get(extension) || { kind: 'other', icon: 'file' };
}

/** Das farbige Icon eines Eintrags. */
export function fileIcon(entry) {
    const { kind, icon: name } = kindOf(entry);
    return el('span', { class: 'mf-icon', dataset: { kind } }, icon(name));
}

const THUMBNAIL_LIMIT = 8 * 1024 * 1024;

/** Lohnt sich ein Vorschaubild? Es kommt in voller Größe, sehr große Bilder bleiben deshalb beim Icon. */
export const hasThumbnail = entry => !entry.isDirectory && entry.preview === 'image' && entry.size > 0 && entry.size <= THUMBNAIL_LIMIT;

/** Ein Vorschaubild, das erst beim Hinsehen lädt; geht es schief, steht wieder das Icon da. */
export function thumbnail(entry, url) {
    const image = el('img', { src: url, alt: '', loading: 'lazy', decoding: 'async', draggable: 'false' });
    image.addEventListener('error', () => image.replaceWith(fileIcon(entry)), { once: true });
    return image;
}

const TYPE_ICONS = { Smb: 'server', Sftp: 'terminal', Ftp: 'exchange', WebDav: 'cloud' };

/** Icon eines Speicherorts: jede Art hat ihr eigenes. */
export const rootIcon = root => TYPE_ICONS[root.type] || 'folder';

/** Name der Speicherart, so wie man sie schreibt. */
export const rootType = root => ({ Local: t('TypeLocal'), Smb: 'SMB', Sftp: 'SFTP', Ftp: 'FTP', WebDav: 'WebDAV' })[root.type] || root.type;
