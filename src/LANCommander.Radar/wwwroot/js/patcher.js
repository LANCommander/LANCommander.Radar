// Radar's executable patcher.
//
// Points old games at a master server by rewriting the hostnames built into their executables
// (gamespy.com, activision.com, ...) to another domain. Everything happens in the browser: a
// dropped file is read with the File API, patched in memory and handed back as a download. This
// module makes no network requests.
//
// The pure functions (analyze, applyPatch, the hashes, parsePe, peChecksum) work in Node too. The
// <radar-patcher> element is only defined where custom elements exist, and renders when it's
// connected, so it also works when Blazor's enhanced navigation inserts it after page load.
//
// How a binary is patched: a domain is only replaced where it stands as a whole domain
// ("%s.master.gamespy.com", not "notgamespy.com"). The rest of its NUL-terminated string moves
// left over any characters saved and the freed bytes become NULs, so nothing after the string
// moves and everything before it (where other code might point) is untouched. A string can't grow
// in a binary, so a longer domain is refused. Text files (INI and the like) are edited normally.

/** The rules the page uses when it passes none. */
export const DEFAULT_RULES = [
    { id: 'gamespy', find: 'gamespy.com', label: 'GameSpy', note: 'Master, list, Peerchat, Presence and NAT negotiation hosts of GameSpy SDK games', enabled: true },
    { id: 'openspy', find: 'openspy.net', label: 'OpenSpy', note: 'Games already patched for OpenSpy', enabled: true },
    { id: 'activision', find: 'activision.com', label: 'Activision', note: 'Call of Duty masters and CD-key authorize hosts', enabled: true },
    { id: 'idsoftware', find: 'idsoftware.com', label: 'id Software', note: 'Quake III and Quake 4 masters', enabled: true },
    { id: 'quake3arena', find: 'quake3arena.com', label: 'Quake III Arena', note: "Quake III Arena's built-in master and CD-key authorize hosts", enabled: true },
    { id: 'uacorp', find: 'ua-corp.com', label: 'Doom 3', note: "Doom 3's master, idnet.ua-corp.com", enabled: true },
    { id: 'mta', find: 'master.multitheftauto.com', label: 'Multi Theft Auto', note: "MTA:SA's master, in the server's deathmatch module. The whole host becomes the domain", enabled: true },
    { id: 'warband', find: 'warbandmain.taleworlds.com', label: 'Mount & Blade: Warband', note: "Mount & Blade: Warband's master, in mb_warband_dedicated.exe. The whole host becomes the domain", enabled: true },
    { id: 'epicgames', find: 'epicgames.com', label: 'Epic Games', note: 'Unreal masters in UnrealTournament.ini / UT2004.ini', enabled: false },
];

/**
 * The patcher's text, in English. The page passes its own (data-text, from the Patcher.Ui.* strings
 * in SiteStrings.resx), in the visitor's language; a key it leaves out falls back to these.
 * {0}, {1}, ... are filled in with fmt, as with string.Format.
 */
export const TEXT = {
    privacyStrong: 'Your files never leave your browser.',
    privacyText: 'They are read, patched and saved on this device; this tool sends nothing anywhere. Keep a copy of the original: the patched file downloads under the same name.',
    domainPlaceholder: 'master.example.org',
    domainAria: 'Domain to point games at',
    pointGamesAt: 'Point games at',
    domainLength: '{0} characters',
    domainInvalid: 'Not a valid domain (lowercase letters, digits, hyphens and at least one dot)',
    domainEmpty: 'Enter a domain',
    hostnamesToReplace: 'Hostnames to replace',
    tooLongForExecutables: 'too long for executables',
    dropAria: 'Choose files to patch',
    dropTitle: 'Drop game files here',
    dropHint: 'Executables (.exe, .dll) or config files (.ini, .cfg). Several at once is fine. Or click to choose.',
    remove: 'Remove',
    removeAria: 'Remove {0}',
    reading: 'reading…',
    readError: "Couldn't read this file: {0}",
    hashesBefore: 'Before',
    hashesAfter: 'After',
    hashing: 'Hashing…',
    sha1Unavailable: 'n/a (needs HTTPS)',
    alreadyPatched: '{0} string(s) in this file already point at {1}.',
    nothingToPatch: 'Nothing to patch: none of the hostnames above appear in this file. The game may keep its master in another file (a DLL or a config file), or in an encrypted section.',
    seeGuides: 'See the guides for other ways to point it at a master.',
    nothingSelected: 'Nothing selected',
    patchOne: 'Patch 1 string and download',
    patchMany: 'Patch {0} strings and download',
    patched: 'Patched: {0} string(s), {1} bytes changed. The download is named {2}; replace the original with it (keep a backup).',
    nothingApplied: 'Nothing was applied.',
    log: 'Log',
    copyLog: 'Copy log',
    copied: 'Copied',
    copyFailed: 'Copy failed',
    downloadLog: 'Download log',
    changedBytes: 'Changed bytes',
    changedBytesPreview: 'Bytes that will change',
    changedBytesMore: '{0} more changed rows not shown.',
    changedBytesBefore: 'before',
    diffPeChecksum: 'PE checksum',
    diffPeChecksumNote: 'The 4 bytes at {0} are the executable\'s checksum, recalculated to match the patched file. Windows only enforces it for drivers and system files, but keeping it right means nothing reads the file as corrupted.',
    changedBytesAfter: 'after',
    columnRule: 'Rule',
    columnOffset: 'Offset',
    columnSection: 'Section',
    columnEncoding: 'Encoding',
    columnString: 'String: now / after',
    columnStatus: 'Status',
    patchAria: 'Patch {0}',
    cantPatch: "can't patch: {0}",
    ruleOff: 'rule is off',
    formatPe: 'Windows executable ({0}, {1}{2}, checksum {3}, sections {4})',
    formatPeBuilt: ', built {0}',
    formatText: 'Text ({0})',
    formatBinary: 'Binary file (not a Windows executable)',
    warnSigned: 'This file is digitally signed (Authenticode, {0} bytes). Patching invalidates the signature, so Windows will treat it as unsigned.',
    warnProtected: 'Its sections suggest {0}. Packed or copy-protected executables keep their code and strings encrypted on disk, so the hostnames may not be visible here, and changing the file may stop it from starting. Check the guides for another way to point this game at a master.',
    warnNotPe: "This isn't a Windows executable. Strings are still patched in place, but check the result carefully.",
    warnNoDomain: 'Enter the domain to point the game at before patching.',
    reasonNoDomain: 'no valid domain entered',
    reasonAlreadyPatched: 'already points at this domain',
    reasonTooLong: '"{0}" is {1} characters and "{2}" is {3}: a string can\'t grow inside an executable',
    reasonNoTerminator: 'the string has no NUL terminator nearby, so only a domain of the same length can replace it',
    statusApplied: 'applied',
    statusSkipped: 'skipped: not selected',
    statusRefused: 'refused: {0}',
    statusMoved: 'refused: the file no longer has the domain at this offset',
    statusOverlaps: 'refused: overlaps another match',
    statusTooLong: 'refused: the patched string would be longer than the original',
};

/** Fills in {0}, {1}, ... */
export function fmt(template, ...args) {
    return String(template).replace(/\{(\d+)\}/g, (all, i) => (i < args.length ? String(args[i]) : all));
}

const textOf = (text) => (text ? { ...TEXT, ...text } : TEXT);

/** How far a string is followed either side of a match. Longer runs aren't strings. */
const MAX_STRING = 4096;


// Characters that may stand right before and right after a domain.
const PREV_OK = new Set([0x00, 0x2e /* . */, 0x2f /* / */, 0x40 /* @ */, 0x3d /* = */, 0x22 /* " */, 0x20, 0x09, 0x0a, 0x0d]);
const NEXT_OK = new Set([0x00, 0x2f /* / */, 0x3a /* : */, 0x22 /* " */, 0x2c /* , */, 0x29 /* ) */, 0x3b /* ; */, 0x5c /* \ */, 0x20, 0x09, 0x0a, 0x0d]);

const DOMAIN_PATTERN = /^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)+$/;

/** Whether a domain can replace others: lowercase letters, digits and hyphens, with at least one dot. */
export function isValidDomain(domain) {
    return typeof domain === 'string' && domain.length <= 253 && DOMAIN_PATTERN.test(domain);
}

const lower = (b) => (b >= 65 && b <= 90 ? b + 32 : b);
const hex = (n, width = 8) => '0x' + (n >>> 0).toString(16).toUpperCase().padStart(width, '0');

// ---------------------------------------------------------------------------------------------
// PE

const MACHINES = { 0x14c: 'i386', 0x8664: 'x64', 0x1c0: 'ARM', 0x1c4: 'ARMv7', 0xaa64: 'ARM64', 0x200: 'IA-64' };

// Section names left by packers and copy protection. Their code and strings are usually
// encrypted on disk, so the hostnames may not be visible to patch.
const PROTECTORS = [
    [/^\.securom$/i, 'SecuROM'],
    [/^\.stxt/i, 'SafeDisc'],
    [/^upx\d$/i, 'UPX'],
    [/^\.aspack$/i, 'ASPack'],
    [/^\.adata$/i, 'ASPack'],
    [/^\.pec/i, 'PECompact'],
    [/^pec\d$/i, 'PECompact'],
    [/^\.themida$/i, 'Themida'],
    [/^\.winlice/i, 'WinLicense'],
    [/^\.vmp/i, 'VMProtect'],
    [/^\.enigma/i, 'Enigma Protector'],
    [/^\.petite$/i, 'Petite'],
    [/^\.mpress/i, 'MPRESS'],
    [/^\.nsp\d$/i, 'NsPack'],
    [/^\.tages/i, 'TAGES'],
    [/^\.laserlok/i, 'LaserLok'],
];

const u16 = (b, o) => b[o] | (b[o + 1] << 8);
const u32 = (b, o) => (b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)) >>> 0;

/**
 * Reads a Windows executable's headers (PE32 and PE32+), or returns null for anything else.
 * Offsets are file offsets.
 */
export function parsePe(bytes) {
    if (!bytes || bytes.length < 0x40 || bytes[0] !== 0x4d || bytes[1] !== 0x5a)
        return null;

    const peOffset = u32(bytes, 0x3c);

    if (peOffset < 0x40 || peOffset + 24 > bytes.length || u32(bytes, peOffset) !== 0x00004550)
        return null;

    const coff = peOffset + 4;
    const machine = u16(bytes, coff);
    const sectionCount = u16(bytes, coff + 2);
    const timestamp = u32(bytes, coff + 4);
    const optionalSize = u16(bytes, coff + 16);
    const optional = coff + 20;

    if (optional + optionalSize > bytes.length || optionalSize < 96)
        return null;

    const magic = u16(bytes, optional);

    if (magic !== 0x10b && magic !== 0x20b)
        return null;

    const is64 = magic === 0x20b;
    const checksumOffset = optional + 64;
    const directoryCount = u32(bytes, optional + (is64 ? 108 : 92));
    const directories = optional + (is64 ? 112 : 96);
    let security = { offset: 0, size: 0 };

    if (directoryCount > 4 && directories + 5 * 8 <= optional + optionalSize)
        security = { offset: u32(bytes, directories + 32), size: u32(bytes, directories + 36) };

    const sections = [];
    const table = optional + optionalSize;

    for (let i = 0; i < sectionCount && table + (i + 1) * 40 <= bytes.length; i++) {
        const at = table + i * 40;
        let name = '';

        for (let k = 0; k < 8 && bytes[at + k] !== 0; k++)
            name += String.fromCharCode(bytes[at + k]);

        sections.push({
            name,
            virtualSize: u32(bytes, at + 8),
            virtualAddress: u32(bytes, at + 12),
            rawSize: u32(bytes, at + 16),
            rawOffset: u32(bytes, at + 20),
        });
    }

    const protectors = [...new Set(sections.flatMap((s) => PROTECTORS.filter(([pattern]) => pattern.test(s.name)).map(([, label]) => label)))];

    return {
        kind: is64 ? 'PE32+' : 'PE32',
        is64,
        machine,
        machineName: MACHINES[machine] ?? hex(machine, 4),
        timestamp,
        checksum: u32(bytes, checksumOffset),
        checksumOffset,
        security,
        sections,
        protectors,
    };
}

/** The section a file offset falls in: its name, "headers" before the first, "overlay" after the last. */
export function sectionAt(pe, offset) {
    if (!pe)
        return null;

    for (const s of pe.sections)
        if (s.rawSize > 0 && offset >= s.rawOffset && offset < s.rawOffset + s.rawSize)
            return s.name || '(unnamed)';

    const first = Math.min(...pe.sections.filter((s) => s.rawSize > 0).map((s) => s.rawOffset));

    return offset < first ? 'headers' : 'overlay';
}

/**
 * The PE image checksum (as IMAGEHLP's CheckSumMappedFile works it out): 16-bit one's-complement
 * sum of the file with the checksum field taken as zero, plus the file's length.
 */
export function peChecksum(bytes, checksumOffset) {
    if (checksumOffset === undefined) {
        const pe = parsePe(bytes);

        if (!pe)
            throw new Error('Not a PE file');

        checksumOffset = pe.checksumOffset;
    }

    const length = bytes.length;
    let sum = 0;

    for (let i = 0; i < length; i += 2) {
        if (i >= checksumOffset && i < checksumOffset + 4)
            continue;

        sum += i + 1 < length ? bytes[i] | (bytes[i + 1] << 8) : bytes[i];
        sum = (sum & 0xffff) + (sum >>> 16);
    }

    sum = (sum & 0xffff) + (sum >>> 16);

    return (sum + length) >>> 0;
}

// ---------------------------------------------------------------------------------------------
// Finding domains

function unitAt(bytes, position, unit) {
    if (position < 0 || position + unit > bytes.length)
        return -1;

    return unit === 1 ? bytes[position] : bytes[position] | (bytes[position + 1] << 8);
}

function matchesAt(bytes, at, find, unit) {
    for (let k = 0; k < find.length; k++) {
        if (lower(bytes[at + k * unit]) !== find.charCodeAt(k))
            return false;

        if (unit === 2 && bytes[at + k * 2 + 1] !== 0)
            return false;
    }

    return true;
}

/** Every offset where `find` (lowercase ASCII) appears, case-insensitively, as one- or two-byte characters. */
function findAll(bytes, find, unit) {
    const span = find.length * unit;
    const first = find.charCodeAt(0);
    const starts = new Set([first, first >= 97 && first <= 122 ? first - 32 : first]);
    const found = [];

    for (const start of starts) {
        for (let i = bytes.indexOf(start); i !== -1 && i + span <= bytes.length; i = bytes.indexOf(start, i + 1))
            if (matchesAt(bytes, i, find, unit))
                found.push(i);
    }

    return found.sort((a, b) => a - b);
}

/** Whether the match at `at` is a whole domain rather than part of a longer name. */
function isWholeDomain(bytes, at, span, unit) {
    const previous = unitAt(bytes, at - unit, unit);
    const next = unitAt(bytes, at + span, unit);

    return (previous === -1 || PREV_OK.has(previous)) && (next === -1 || NEXT_OK.has(next));
}

const printable = (c) => (c >= 0x20 && c < 0x7f) || c === 0x09 || c === 0x0a || c === 0x0d;
const isLineBreak = (c) => c === 0x0a || c === 0x0d;

/** The string around a match: where it starts and ends, and whether a NUL ends it. */
function enclosing(bytes, at, span, unit, text) {
    const keep = text ? (c) => c !== -1 && !isLineBreak(c) : (c) => c !== -1 && printable(c);
    let start = at;

    while (at - start < MAX_STRING && keep(unitAt(bytes, start - unit, unit)))
        start -= unit;

    let end = at + span;

    while (end - at < MAX_STRING && keep(unitAt(bytes, end, unit)))
        end += unit;

    return { start, end, terminated: unitAt(bytes, end, unit) === 0 };
}

let utf8Decoder = null;

/** A string for display, with control and non-ASCII characters escaped so nothing is hidden. */
function describe(bytes, start, end, unit, text) {
    let units = [];

    for (let i = start; i < end; i += unit)
        units.push(unitAt(bytes, i, unit));

    let value;

    if (text && unit === 1 && units.some((c) => c >= 0x80) && typeof TextDecoder !== 'undefined') {
        utf8Decoder ??= new TextDecoder('utf-8');
        value = utf8Decoder.decode(bytes.subarray(start, end));
    } else {
        value = String.fromCharCode(...units);
    }

    return escapeText(value);
}

/** Control characters as \xNN, so a log shows exactly what's there. */
export function escapeText(value) {
    return value.replace(/[\x00-\x1f\x7f]/g, (c) => '\\x' + c.charCodeAt(0).toString(16).padStart(2, '0'));
}

function detectFormat(bytes, pe) {
    if (pe)
        return { format: 'pe', unitSets: [1, 2] };

    if (bytes.length >= 2 && bytes[0] === 0xff && bytes[1] === 0xfe)
        return { format: 'text', encoding: 'UTF-16LE', unitSets: [2] };

    // Text: no NULs near the start. A known config extension with NULs (an odd binary .ini) is
    // still patched in place like a binary, which is the safer of the two.
    const head = bytes.subarray(0, Math.min(bytes.length, 65536));

    if (head.indexOf(0) === -1)
        return { format: 'text', encoding: bytes[0] === 0xef && bytes[1] === 0xbb && bytes[2] === 0xbf ? 'UTF-8 (BOM)' : 'ASCII/UTF-8', unitSets: [1] };

    return { format: 'binary', unitSets: [1, 2] };
}

/**
 * Looks for every rule's domain in a file. Nothing is changed: the report lists each match, what
 * it would become and whether it can be patched, for applyPatch and for the page to show.
 *
 * @param {Uint8Array} bytes The file.
 * @param {string} fileName Its name, to tell text files apart.
 * @param {{ domain: string, rules?: object[], text?: object }} config The replacement domain, the rules, and the text (see TEXT) for warnings and reasons.
 */
export function analyze(bytes, fileName, config) {
    const domain = (config?.domain ?? '').trim().toLowerCase();
    const domainValid = isValidDomain(domain);
    const rules = (config?.rules ?? DEFAULT_RULES).map((r) => ({ ...r, find: String(r.find).toLowerCase() }));
    const pe = parsePe(bytes);
    const { format, encoding, unitSets } = detectFormat(bytes, pe);
    const text = format === 'text';
    const T = textOf(config?.text);
    const warnings = [];
    const matches = [];

    if (pe?.security.size > 0)
        warnings.push(fmt(T.warnSigned, pe.security.size));

    if (pe?.protectors.length > 0)
        warnings.push(fmt(T.warnProtected, pe.protectors.join(', ')));

    if (format === 'binary')
        warnings.push(T.warnNotPe);

    if (!domainValid)
        warnings.push(T.warnNoDomain);

    for (const rule of rules) {
        if (!rule.find)
            continue;

        for (const unit of unitSets) {
            const span = rule.find.length * unit;

            for (const offset of findAll(bytes, rule.find, unit)) {
                if (!isWholeDomain(bytes, offset, span, unit))
                    continue;

                const { start, end, terminated } = enclosing(bytes, offset, span, unit, text);
                const original = describe(bytes, start, end, unit, text);
                const before = describe(bytes, start, offset, unit, text);
                const after = describe(bytes, offset + span, end, unit, text);
                let fits = domainValid;
                let reason = domainValid ? null : T.reasonNoDomain;

                if (domainValid && domain === rule.find) {
                    fits = false;
                    reason = T.reasonAlreadyPatched;
                } else if (domainValid && !text) {
                    if (domain.length > rule.find.length) {
                        fits = false;
                        reason = fmt(T.reasonTooLong, domain, domain.length, rule.find, rule.find.length);
                    } else if (domain.length < rule.find.length && !terminated) {
                        fits = false;
                        reason = T.reasonNoTerminator;
                    }
                }

                matches.push({
                    id: `${rule.id}:${unit === 1 ? 'a' : 'w'}:${offset.toString(16)}`,
                    ruleId: rule.id,
                    ruleLabel: rule.label ?? rule.id,
                    find: rule.find,
                    offset,
                    offsetHex: hex(offset),
                    section: sectionAt(pe, offset),
                    encoding: unit === 1 ? (text ? 'text' : 'ASCII') : 'UTF-16LE',
                    unit,
                    start,
                    end,
                    terminated,
                    original,
                    patched: before + (domainValid ? domain : '<domain>') + after,
                    fits,
                    reason,
                    ruleEnabled: rule.enabled !== false,
                    selected: rule.enabled !== false && fits,
                });
            }
        }
    }

    matches.sort((a, b) => a.offset - b.offset);

    // Strings that already name the domain, from an earlier patch.
    let alreadyPatched = 0;

    if (domainValid)
        for (const unit of unitSets)
            alreadyPatched += findAll(bytes, domain, unit).filter((o) => isWholeDomain(bytes, o, domain.length * unit, unit)).length;

    return {
        fileName,
        size: bytes.length,
        format,
        encoding: encoding ?? null,
        pe,
        domain: domainValid ? domain : null,
        rules,
        warnings,
        matches,
        alreadyPatched,
        text: T,
    };
}

// ---------------------------------------------------------------------------------------------
// Patching

function unitsOf(value, unit) {
    const out = new Uint8Array(value.length * unit);

    for (let i = 0; i < value.length; i++)
        out[i * unit] = value.charCodeAt(i);

    return out;
}

/**
 * Applies the chosen matches of a report to a copy of the file.
 *
 * @param {Uint8Array} bytes The file the report was made from.
 * @param {object} report From analyze.
 * @param {Iterable<string>} [selectedMatchIds] Matches to apply; the report's defaults when omitted.
 * @returns {{ bytes: Uint8Array, log: string, applied: number, changedBytes: number, regions: {offset:number,length:number}[], checksum: {old:number,new:number}|null, statuses: Map<string,string> }}
 */
export function applyPatch(bytes, report, selectedMatchIds) {
    const selected = new Set(selectedMatchIds ?? report.matches.filter((m) => m.selected).map((m) => m.id));
    const T = textOf(report.text);
    const statuses = new Map();
    const appliedIds = new Set();
    const domain = report.domain;
    const chosen = [];

    for (const match of report.matches) {
        if (!selected.has(match.id))
            statuses.set(match.id, T.statusSkipped);
        else if (!match.fits || !domain)
            statuses.set(match.id, fmt(T.statusRefused, match.reason ?? T.reasonNoDomain));
        else if (!matchesAt(bytes, match.offset, match.find, match.unit))
            statuses.set(match.id, T.statusMoved);
        else
            chosen.push(match);
    }

    const regions = [];
    let out;

    if (report.format === 'text') {
        // Splice the replacements in; the file may change length. Everything else, line endings
        // included, is copied as it was.
        const pieces = [];
        let cursor = 0;

        for (const match of chosen.sort((a, b) => a.offset - b.offset)) {
            if (match.offset < cursor) {
                statuses.set(match.id, T.statusOverlaps);
                continue;
            }

            pieces.push(bytes.subarray(cursor, match.offset), unitsOf(domain, match.unit));
            cursor = match.offset + match.find.length * match.unit;
            statuses.set(match.id, T.statusApplied);
            appliedIds.add(match.id);
            regions.push({ offset: match.offset, length: match.find.length * match.unit });
        }

        pieces.push(bytes.subarray(cursor));
        out = new Uint8Array(pieces.reduce((n, p) => n + p.length, 0));

        let at = 0;

        for (const piece of pieces) {
            out.set(piece, at);
            at += piece.length;
        }
    } else {
        out = bytes.slice();

        // Matches in the same string are rewritten together: from the first match to the string's
        // end, so the bytes before the first domain never move.
        const groups = new Map();

        for (const match of chosen) {
            const key = `${match.unit}:${match.end}`;

            if (!groups.has(key))
                groups.set(key, []);

            groups.get(key).push(match);
        }

        for (const group of groups.values()) {
            group.sort((a, b) => a.offset - b.offset);

            const unit = group[0].unit;
            const regionStart = group[0].offset;
            const regionEnd = group[0].end;
            const units = [];

            for (let i = regionStart; i < regionEnd; i += unit)
                units.push(unitAt(bytes, i, unit));

            for (const match of [...group].reverse())
                units.splice((match.offset - regionStart) / unit, match.find.length, ...[...domain].map((c) => c.charCodeAt(0)));

            const slots = (regionEnd - regionStart) / unit;

            if (units.length > slots) {
                for (const match of group)
                    statuses.set(match.id, T.statusTooLong);
                continue;
            }

            for (let i = 0; i < slots; i++) {
                const value = i < units.length ? units[i] : 0;
                out[regionStart + i * unit] = value & 0xff;

                if (unit === 2)
                    out[regionStart + i * unit + 1] = value >> 8;
            }

            for (const match of group) {
                statuses.set(match.id, T.statusApplied);
                appliedIds.add(match.id);
            }

            regions.push({ offset: regionStart, length: regionEnd - regionStart });
        }
    }

    const applied = appliedIds.size;
    let checksum = null;

    if (report.pe && report.pe.checksum !== 0 && applied > 0) {
        const value = peChecksum(out, report.pe.checksumOffset);
        const at = report.pe.checksumOffset;

        out[at] = value & 0xff;
        out[at + 1] = (value >>> 8) & 0xff;
        out[at + 2] = (value >>> 16) & 0xff;
        out[at + 3] = (value >>> 24) & 0xff;
        checksum = { old: report.pe.checksum, new: value };
    }

    let changedBytes = Math.abs(out.length - bytes.length);

    for (let i = 0, n = Math.min(out.length, bytes.length); i < n; i++)
        if (out[i] !== bytes[i])
            changedBytes++;

    const lines = [];

    for (const match of report.matches)
        lines.push(`  [${statuses.get(match.id)}] ${match.offsetHex}${match.section ? ' ' + match.section : ''} ${match.encoding} ${match.ruleLabel}: "${match.original}" -> "${match.patched}"`);

    if (checksum)
        lines.push(`  PE checksum: ${hex(checksum.old)} -> ${hex(checksum.new)}`);
    else if (report.pe && applied > 0)
        lines.push('  PE checksum: 0 in the original (unused), left at 0');

    lines.push(`  ${applied} of ${report.matches.length} matches applied; ${changedBytes} bytes changed${report.format === 'text' ? `; size ${bytes.length} -> ${out.length} bytes` : ''}`);

    return { bytes: out, log: lines.join('\n'), applied, changedBytes, regions, checksum, statuses };
}

/**
 * The bytes that differ between two files of the same length, as hex-dump rows grouped into hunks
 * like a diff's: each changed row with `context` unchanged rows either side, and hunks whose context
 * meets merged. Null when the lengths differ (a text file that was spliced), where a byte diff means
 * nothing.
 *
 * @param {Uint8Array} before
 * @param {Uint8Array} after
 * @param {{ width?: number, context?: number, maxRows?: number }} [options] Bytes per row, context rows, and the most rows to return.
 * @returns {{ hunks: { start: number, end: number, rows: { offset: number, before: Uint8Array, after: Uint8Array, changed: number[] }[] }[], changedRows: number, hiddenRows: number } | null}
 */
export function byteDiff(before, after, { width = 16, context = 1, maxRows = 400 } = {}) {
    if (!before || !after || before.length !== after.length)
        return null;

    const changedRows = [];

    for (let i = 0; i < before.length; i++) {
        if (before[i] !== after[i]) {
            const row = Math.floor(i / width);

            if (changedRows[changedRows.length - 1] !== row)
                changedRows.push(row);
        }
    }

    const lastRow = Math.ceil(before.length / width) - 1;
    const ranges = [];

    for (const row of changedRows) {
        const from = Math.max(0, row - context);
        const to = Math.min(lastRow, row + context);
        const previous = ranges[ranges.length - 1];

        if (previous && from <= previous.to + 1)
            previous.to = to;
        else
            ranges.push({ from, to });
    }

    const hunks = [];
    let rowsLeft = maxRows;
    let shownChanged = 0;

    for (const { from, to } of ranges) {
        if (rowsLeft <= 0)
            break;

        const rows = [];

        for (let row = from; row <= to && rowsLeft > 0; row++, rowsLeft--) {
            const offset = row * width;
            const end = Math.min(offset + width, before.length);
            const changed = [];

            for (let i = offset; i < end; i++)
                if (before[i] !== after[i])
                    changed.push(i - offset);

            if (changed.length > 0)
                shownChanged++;

            rows.push({ offset, before: before.subarray(offset, end), after: after.subarray(offset, end), changed });
        }

        const last = rows[rows.length - 1];
        hunks.push({ start: rows[0].offset, end: last.offset + last.before.length, rows });
    }

    return { hunks, changedRows: changedRows.length, hiddenRows: changedRows.length - shownChanged };
}

/** The full plain-text log for one file: what was found, what changed and the hashes either side. */
export function formatLog({ report, result, before, after, date = new Date() }) {
    const lines = [
        'Radar executable patcher',
        `Date:   ${date.toISOString()}`,
        `File:   ${report.fileName} (${report.size} bytes)`,
        `Format: ${formatLabel(report)}`,
        `Domain: ${report.domain ?? '(none)'}`,
        `Rules:  ${report.rules.map((r) => `${r.find}${r.enabled === false ? ' (off)' : ''}`).join(', ')}`,
        '',
        'Before:',
        ...hashLines(before),
    ];

    if (report.warnings.length > 0)
        lines.push('', 'Warnings:', ...report.warnings.map((w) => `  - ${w}`));

    if (report.alreadyPatched > 0)
        lines.push('', `${report.alreadyPatched} string(s) already pointed at ${report.domain}.`);

    lines.push('', `Found ${report.matches.length} match(es):`);

    if (result)
        lines.push(result.log);
    else
        lines.push(...report.matches.map((m) => `  ${m.offsetHex} ${m.encoding} ${m.ruleLabel}: "${m.original}"`));

    if (after)
        lines.push('', 'After:', ...hashLines(after));

    return lines.join('\n') + '\n';
}

function hashLines(hashes) {
    if (!hashes)
        return ['  (not computed)'];

    return [
        `  SHA-256 ${hashes.sha256 ?? 'n/a'}`,
        `  SHA-1   ${hashes.sha1 ?? 'n/a (needs HTTPS)'}`,
        `  MD5     ${hashes.md5}`,
        `  CRC32   ${hashes.crc32}`,
    ];
}

export function formatLabel(report) {
    const T = textOf(report.text);

    if (report.pe) {
        const built = report.pe.timestamp ? fmt(T.formatPeBuilt, new Date(report.pe.timestamp * 1000).toISOString().replace('.000Z', 'Z')) : '';
        return fmt(T.formatPe, report.pe.kind, report.pe.machineName, built, hex(report.pe.checksum), report.pe.sections.map((s) => s.name || '?').join(' '));
    }

    return report.format === 'text' ? fmt(T.formatText, report.encoding) : T.formatBinary;
}

// ---------------------------------------------------------------------------------------------
// Hashes. SHA-256 and SHA-1 use the browser's crypto where it exists (HTTPS or localhost);
// SHA-256 falls back to the version here. MD5 and CRC32 are here because Web Crypto has neither.

const toHex = (buffer) => [...new Uint8Array(buffer)].map((b) => b.toString(16).padStart(2, '0')).join('');

const subtle = () => globalThis.crypto?.subtle ?? null;

export async function sha256(bytes) {
    if (subtle()) {
        try {
            return toHex(await subtle().digest('SHA-256', bytes));
        } catch {
            // Fall through to the version here.
        }
    }

    return sha256Pure(bytes);
}

/** SHA-1 from Web Crypto, or null where it isn't available. */
export async function sha1(bytes) {
    if (!subtle())
        return null;

    try {
        return toHex(await subtle().digest('SHA-1', bytes));
    } catch {
        return null;
    }
}

export async function hashAll(bytes) {
    return { sha256: await sha256(bytes), sha1: await sha1(bytes), md5: md5(bytes), crc32: crc32(bytes) };
}

let crcTable = null;

export function crc32(bytes) {
    if (!crcTable) {
        crcTable = new Uint32Array(256);

        for (let n = 0; n < 256; n++) {
            let c = n;

            for (let k = 0; k < 8; k++)
                c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;

            crcTable[n] = c >>> 0;
        }
    }

    let crc = 0xffffffff;

    for (let i = 0; i < bytes.length; i++)
        crc = crcTable[(crc ^ bytes[i]) & 0xff] ^ (crc >>> 8);

    return ((crc ^ 0xffffffff) >>> 0).toString(16).padStart(8, '0');
}

/** The last block(s) of an MD or SHA-2 hash: the leftover bytes, 0x80, zeros and the bit length. */
function finalBlocks(bytes, bigEndian) {
    const length = bytes.length;
    const rest = length % 64;
    const tail = new Uint8Array(rest < 56 ? 64 : 128);

    tail.set(bytes.subarray(length - rest));
    tail[rest] = 0x80;

    const bitsLow = (length * 8) >>> 0;
    const bitsHigh = Math.floor(length / 0x20000000) >>> 0;
    const at = tail.length - 8;

    for (let i = 0; i < 4; i++) {
        if (bigEndian) {
            tail[at + 7 - i] = (bitsLow >>> (8 * i)) & 0xff;
            tail[at + 3 - i] = (bitsHigh >>> (8 * i)) & 0xff;
        } else {
            tail[at + i] = (bitsLow >>> (8 * i)) & 0xff;
            tail[at + 4 + i] = (bitsHigh >>> (8 * i)) & 0xff;
        }
    }

    return tail;
}

const MD5_S = [7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20,
    4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21];
const MD5_K = Int32Array.from({ length: 64 }, (_, i) => Math.floor(Math.abs(Math.sin(i + 1)) * 0x100000000) | 0);
const MD5_G = Int32Array.from({ length: 64 }, (_, i) => (i < 16 ? i : i < 32 ? (5 * i + 1) % 16 : i < 48 ? (3 * i + 5) % 16 : (7 * i) % 16));

export function md5(bytes) {
    const state = new Int32Array([0x67452301, 0xefcdab89 | 0, 0x98badcfe | 0, 0x10325476]);
    const m = new Int32Array(16);

    const block = (src, offset) => {
        for (let j = 0; j < 16; j++) {
            const o = offset + j * 4;
            m[j] = src[o] | (src[o + 1] << 8) | (src[o + 2] << 16) | (src[o + 3] << 24);
        }

        let a = state[0], b = state[1], c = state[2], d = state[3];

        for (let i = 0; i < 64; i++) {
            let f;

            if (i < 16) f = (b & c) | (~b & d);
            else if (i < 32) f = (d & b) | (~d & c);
            else if (i < 48) f = b ^ c ^ d;
            else f = c ^ (b | ~d);

            f = (f + a + MD5_K[i] + m[MD5_G[i]]) | 0;
            a = d;
            d = c;
            c = b;
            b = (b + ((f << MD5_S[i]) | (f >>> (32 - MD5_S[i])))) | 0;
        }

        state[0] = (state[0] + a) | 0;
        state[1] = (state[1] + b) | 0;
        state[2] = (state[2] + c) | 0;
        state[3] = (state[3] + d) | 0;
    };

    const whole = bytes.length - (bytes.length % 64);

    for (let o = 0; o < whole; o += 64)
        block(bytes, o);

    const tail = finalBlocks(bytes, false);

    for (let o = 0; o < tail.length; o += 64)
        block(tail, o);

    return toHex(new Uint8Array(state.buffer));
}

const SHA256_K = new Uint32Array([
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
]);

/** SHA-256 without Web Crypto, for pages served over plain HTTP. */
export function sha256Pure(bytes) {
    const h = new Uint32Array([0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19]);
    const w = new Uint32Array(64);
    const rotr = (x, n) => (x >>> n) | (x << (32 - n));

    const block = (src, offset) => {
        for (let t = 0; t < 16; t++) {
            const o = offset + t * 4;
            w[t] = (src[o] << 24) | (src[o + 1] << 16) | (src[o + 2] << 8) | src[o + 3];
        }

        for (let t = 16; t < 64; t++) {
            const s0 = rotr(w[t - 15], 7) ^ rotr(w[t - 15], 18) ^ (w[t - 15] >>> 3);
            const s1 = rotr(w[t - 2], 17) ^ rotr(w[t - 2], 19) ^ (w[t - 2] >>> 10);
            w[t] = (w[t - 16] + s0 + w[t - 7] + s1) | 0;
        }

        let a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], k = h[7];

        for (let t = 0; t < 64; t++) {
            const t1 = (k + (rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25)) + ((e & f) ^ (~e & g)) + SHA256_K[t] + w[t]) | 0;
            const t2 = ((rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22)) + ((a & b) ^ (a & c) ^ (b & c))) | 0;
            k = g;
            g = f;
            f = e;
            e = (d + t1) | 0;
            d = c;
            c = b;
            b = a;
            a = (t1 + t2) | 0;
        }

        h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += k;
    };

    const whole = bytes.length - (bytes.length % 64);

    for (let o = 0; o < whole; o += 64)
        block(bytes, o);

    const tail = finalBlocks(bytes, true);

    for (let o = 0; o < tail.length; o += 64)
        block(tail, o);

    return [...h].map((x) => x.toString(16).padStart(8, '0')).join('');
}

// ---------------------------------------------------------------------------------------------
// The <radar-patcher> element

/** Builds an element. Text goes in as text nodes, never as HTML: file names and strings come from users' files. */
function h(tag, attributes, ...children) {
    const element = document.createElement(tag);

    for (const [name, value] of Object.entries(attributes ?? {})) {
        if (value === false || value === null || value === undefined)
            continue;

        if (name.startsWith('on') && typeof value === 'function')
            element.addEventListener(name.slice(2), value);
        else if (name === 'class')
            element.className = value;
        else if (value === true)
            element.setAttribute(name, '');
        else
            element.setAttribute(name, String(value));
    }

    for (const child of children.flat(Infinity))
        if (child !== null && child !== undefined && child !== false)
            element.append(child instanceof Node ? child : String(child));

    return element;
}

function formatSize(size) {
    if (size < 1024)
        return `${size} bytes`;

    return size < 1024 * 1024 ? `${(size / 1024).toFixed(1)} KB` : `${(size / 1024 / 1024).toFixed(2)} MB`;
}

function saveFile(bytes, name, type = 'application/octet-stream') {
    const url = URL.createObjectURL(new Blob([bytes], { type }));
    const link = h('a', { href: url, download: name, style: 'display:none' });

    document.body.append(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 10_000);
}

async function copyText(text) {
    try {
        await navigator.clipboard.writeText(text);
        return true;
    } catch {
        const area = h('textarea', { style: 'position:fixed;opacity:0' });
        area.value = text;
        document.body.append(area);
        area.select();
        const ok = document.execCommand('copy');
        area.remove();
        return ok;
    }
}

function defineElement() {
    class RadarPatcherElement extends HTMLElement {
        connectedCallback() {
            if (this._ready)
                return;

            this._ready = true;
            this._domain = (this.dataset.domain ?? '').trim().toLowerCase();
            this._guides = this.dataset.guidesUrl ?? '';
            this._files = [];

            try {
                this._text = textOf(JSON.parse(this.dataset.text ?? 'null'));
            } catch {
                this._text = TEXT;
            }

            try {
                this._rules = JSON.parse(this.dataset.rules ?? 'null') ?? DEFAULT_RULES;
            } catch {
                this._rules = DEFAULT_RULES;
            }

            this._rules = this._rules.map((r) => ({ ...r, find: String(r.find).toLowerCase(), enabled: r.enabled !== false }));
            this._render();
        }

        _config() {
            return { domain: this._domain, rules: this._rules, text: this._text };
        }

        _render() {
            const T = this._text;

            this.replaceChildren();

            this._picker = h('input', { type: 'file', multiple: true, class: 'patcher-picker', onchange: () => this._add(this._picker.files) });
            this._domainStatus = h('span', { class: 'patcher-domain-status' });
            this._rulesList = h('div', { class: 'patcher-rules' });
            this._fileList = h('div', { class: 'patcher-files' });

            const domainInput = h('input', {
                type: 'text',
                class: 'patcher-domain',
                value: this._domain,
                placeholder: T.domainPlaceholder,
                spellcheck: 'false',
                autocomplete: 'off',
                'aria-label': T.domainAria,
            });

            let timer = 0;
            domainInput.addEventListener('input', () => {
                this._domain = domainInput.value.trim().toLowerCase();
                this._renderSettings();
                clearTimeout(timer);
                timer = setTimeout(() => this._reanalyze(), 250);
            });

            const drop = h('div', { class: 'patcher-drop', tabindex: '0', role: 'button', 'aria-label': T.dropAria },
                h('div', { class: 'patcher-drop-title' }, T.dropTitle),
                h('div', { class: 'patcher-drop-hint' }, T.dropHint));

            drop.addEventListener('click', () => this._picker.click());
            drop.addEventListener('keydown', (e) => {
                if (e.key === 'Enter' || e.key === ' ') {
                    e.preventDefault();
                    this._picker.click();
                }
            });
            drop.addEventListener('dragover', (e) => {
                e.preventDefault();
                drop.classList.add('patcher-drop-active');
            });
            drop.addEventListener('dragleave', () => drop.classList.remove('patcher-drop-active'));
            drop.addEventListener('drop', (e) => {
                e.preventDefault();
                drop.classList.remove('patcher-drop-active');
                this._add(e.dataTransfer?.files);
            });

            this.append(h('div', { class: 'patcher' },
                h('p', { class: 'patcher-privacy' },
                    h('strong', null, T.privacyStrong), ' ',
                    T.privacyText),
                h('div', { class: 'patcher-settings' },
                    h('label', { class: 'patcher-field' },
                        h('span', { class: 'patcher-label' }, T.pointGamesAt),
                        domainInput,
                        this._domainStatus),
                    this._rulesList),
                drop,
                this._picker,
                this._fileList));

            this._renderSettings();
        }

        _renderSettings() {
            const T = this._text;
            const valid = isValidDomain(this._domain);

            this._domainStatus.className = 'patcher-domain-status ' + (valid ? 'patcher-ok' : 'patcher-bad');
            this._domainStatus.textContent = valid
                ? fmt(T.domainLength, this._domain.length)
                : this._domain ? T.domainInvalid : T.domainEmpty;

            this._rulesList.replaceChildren(
                h('div', { class: 'patcher-label' }, T.hostnamesToReplace),
                ...this._rules.map((rule) => {
                    const fits = !valid || this._domain.length <= rule.find.length;
                    const checkbox = h('input', { type: 'checkbox', checked: rule.enabled });

                    checkbox.addEventListener('change', () => {
                        rule.enabled = checkbox.checked;
                        this._reanalyze();
                    });

                    return h('label', { class: 'patcher-rule' },
                        checkbox,
                        h('span', { class: 'patcher-rule-name' }, rule.label ?? rule.id),
                        h('code', null, rule.find),
                        h('span', { class: 'patcher-arrow' }, '→'),
                        h('code', null, valid ? this._domain : '…'),
                        valid && !fits ? h('span', { class: 'patcher-tag patcher-bad' }, T.tooLongForExecutables) : null,
                        rule.note ? h('span', { class: 'patcher-note' }, rule.note) : null);
                }));
        }

        async _add(fileList) {
            for (const file of [...(fileList ?? [])]) {
                const entry = { name: file.name, size: file.size, bytes: null, report: null, selected: new Set(), before: null, after: null, result: null, error: null, element: h('section', { class: 'patcher-file' }) };

                this._files.push(entry);
                this._fileList.append(entry.element);
                this._renderFile(entry);

                try {
                    entry.bytes = new Uint8Array(await file.arrayBuffer());
                    this._analyze(entry);
                    this._renderFile(entry);
                    entry.before = await hashAll(entry.bytes);
                } catch (error) {
                    entry.error = String(error?.message ?? error);
                }

                this._renderFile(entry);
            }

            this._picker.value = '';
        }

        _analyze(entry) {
            entry.report = analyze(entry.bytes, entry.name, this._config());
            entry.selected = new Set(entry.report.matches.filter((m) => m.selected).map((m) => m.id));
            entry.after = null;
            entry.result = null;
            entry.diff = null;
        }

        _reanalyze() {
            for (const entry of this._files) {
                if (!entry.bytes)
                    continue;

                this._analyze(entry);
                this._renderFile(entry);
            }
        }

        async _patch(entry) {
            entry.result = applyPatch(entry.bytes, entry.report, entry.selected);
            entry.diff = null;
            entry.after = null;
            this._renderFile(entry);
            saveFile(entry.result.bytes, entry.name);
            entry.after = await hashAll(entry.result.bytes);
            this._renderFile(entry);
        }

        _log(entry) {
            return formatLog({ report: entry.report, result: entry.result, before: entry.before, after: entry.after });
        }

        _renderFile(entry) {
            const T = this._text;
            const report = entry.report;
            const remove = h('button', { type: 'button', class: 'patcher-button patcher-button-text', title: T.remove, 'aria-label': fmt(T.removeAria, entry.name) }, '×');

            remove.addEventListener('click', () => {
                this._files = this._files.filter((f) => f !== entry);
                entry.element.remove();
            });

            const header = h('header', { class: 'patcher-file-header' },
                h('div', null,
                    h('div', { class: 'patcher-file-name' }, entry.name),
                    h('div', { class: 'patcher-muted' }, formatSize(entry.size), report ? ' · ' + formatLabel(report) : ' · ' + T.reading)),
                remove);

            if (entry.error) {
                entry.element.replaceChildren(header, h('p', { class: 'patcher-bad' }, fmt(T.readError, entry.error)));
                return;
            }

            if (!report) {
                entry.element.replaceChildren(header);
                return;
            }

            const parts = [header, this._hashTable(T.hashesBefore, entry.before)];

            if (report.warnings.length > 0)
                parts.push(h('ul', { class: 'patcher-warnings' }, report.warnings.map((w) => h('li', null, w))));

            if (report.alreadyPatched > 0)
                parts.push(h('p', { class: 'patcher-muted' }, fmt(T.alreadyPatched, report.alreadyPatched, report.domain)));

            if (report.matches.length === 0) {
                parts.push(h('p', { class: 'patcher-empty' },
                    T.nothingToPatch, ' ',
                    this._guides ? h('a', { href: this._guides }, T.seeGuides) : null));
            } else {
                parts.push(this._matchTable(entry));

                const count = report.matches.filter((m) => entry.selected.has(m.id) && m.fits).length;
                const button = h('button', { type: 'button', class: 'patcher-button patcher-button-primary', disabled: count === 0 || !report.domain },
                    count === 0 ? T.nothingSelected : count === 1 ? T.patchOne : fmt(T.patchMany, count));

                button.addEventListener('click', () => this._patch(entry));
                parts.push(h('div', { class: 'patcher-actions' }, button));
            }

            if (entry.result) {
                parts.push(h('p', { class: entry.result.applied > 0 ? 'patcher-ok' : 'patcher-bad' },
                    entry.result.applied > 0
                        ? fmt(T.patched, entry.result.applied, entry.result.changedBytes, entry.name)
                        : T.nothingApplied));
                parts.push(this._hashTable(T.hashesAfter, entry.after));
            }

            // The bytes that change: a preview of the current selection, then the patch itself.
            if (report.format !== 'text' && report.domain && report.matches.some((m) => entry.selected.has(m.id) && m.fits)) {
                entry.diff ??= byteDiff(entry.bytes, (entry.result ?? applyPatch(entry.bytes, report, entry.selected)).bytes);

                if (entry.diff?.hunks.length > 0)
                    parts.push(this._diffView(entry.diff, report, !entry.result));
            }

            const log = this._log(entry);
            const copy = h('button', { type: 'button', class: 'patcher-button' }, T.copyLog);
            const save = h('button', { type: 'button', class: 'patcher-button' }, T.downloadLog);

            copy.addEventListener('click', async () => {
                copy.textContent = (await copyText(this._log(entry))) ? T.copied : T.copyFailed;
                setTimeout(() => (copy.textContent = T.copyLog), 2000);
            });
            save.addEventListener('click', () => saveFile(new TextEncoder().encode(this._log(entry)), `${entry.name}.patch-log.txt`, 'text/plain'));

            parts.push(h('details', { class: 'patcher-log', open: !!entry.result },
                h('summary', null, T.log),
                h('pre', null, log),
                h('div', { class: 'patcher-actions' }, copy, save)));

            entry.element.replaceChildren(...parts);
        }

        _hashTable(title, hashes) {
            const T = this._text;
            const row = (name, value) => h('tr', null, h('th', null, name), h('td', null, h('code', null, value)));

            return h('table', { class: 'patcher-hashes' },
                h('caption', null, title),
                h('tbody', null, hashes
                    ? [row('SHA-256', hashes.sha256), row('SHA-1', hashes.sha1 ?? T.sha1Unavailable), row('MD5', hashes.md5), row('CRC32', hashes.crc32)]
                    : [h('tr', null, h('td', { colspan: '2', class: 'patcher-muted' }, T.hashing))]));
        }

        /** A hex dump of the changed rows, before (-) and after (+), with the changed bytes marked. */
        _diffView(diff, report, preview) {
            const T = this._text;

            // Consecutive bytes with the same changed/unchanged state share a span, to keep the DOM small.
            // A gap between hex bytes is marked only when the bytes either side of it both changed.
            const cells = (bytes, changed, render, spaced) => {
                const marks = new Set(changed);
                const tokens = [];

                for (let i = 0; i < bytes.length; i++) {
                    if (spaced && i > 0)
                        tokens.push([i === 8 ? '  ' : ' ', marks.has(i) && marks.has(i - 1)]);

                    tokens.push([render(bytes[i]), marks.has(i)]);
                }

                const out = [];

                for (let i = 0; i < tokens.length;) {
                    const isChanged = tokens[i][1];
                    let run = '';

                    for (; i < tokens.length && tokens[i][1] === isChanged; i++)
                        run += tokens[i][0];

                    out.push(isChanged ? h('mark', { class: 'patcher-hex-changed' }, run) : run);
                }

                return out;
            };

            const hexByte = (b) => b.toString(16).toUpperCase().padStart(2, '0');
            const asciiChar = (b) => (b >= 0x20 && b < 0x7f ? String.fromCharCode(b) : '.');
            const fullRow = 16 * 3; // 16 bytes, 15 spaces and the extra one in the middle

            const line = (kind, sign, row, bytes, changed, label) => {
                const hexCells = cells(bytes, changed, hexByte, true);
                // The last row of a file can be short; pad it so the ASCII column lines up.
                const pad = ' '.repeat(Math.max(0, fullRow - (bytes.length * 3 - 1 + (bytes.length > 8 ? 1 : 0))));

                return h('div', { class: `patcher-hex-line patcher-hex-${kind}`, title: label ?? null },
                    h('span', { class: 'patcher-hex-sign' }, sign),
                    h('span', { class: 'patcher-hex-offset' }, row.offset.toString(16).toUpperCase().padStart(8, '0')),
                    h('span', { class: 'patcher-hex-bytes' }, hexCells, pad),
                    h('span', { class: 'patcher-hex-ascii' }, cells(bytes, changed, asciiChar, false)));
            };

            const hunks = diff.hunks.map((hunk) => {
                const section = sectionAt(report.pe, hunk.start);
                const lines = [];
                const checksumAt = report.pe?.checksumOffset ?? -1;
                const hasChecksum = checksumAt >= 0 && hunk.rows.some((row) =>
                    row.changed.some((i) => row.offset + i >= checksumAt && row.offset + i < checksumAt + 4));

                for (const row of hunk.rows) {
                    if (row.changed.length === 0) {
                        lines.push(line('context', ' ', row, row.before, []));
                    } else {
                        lines.push(line('removed', '-', row, row.before, row.changed, T.changedBytesBefore));
                        lines.push(line('added', '+', row, row.after, row.changed, T.changedBytesAfter));
                    }
                }

                return h('div', { class: 'patcher-hunk' },
                    h('div', { class: 'patcher-hunk-header' }, `@@ ${hex(hunk.start)}–${hex(hunk.end - 1)}${section ? ' · ' + section : ''}${hasChecksum ? ' · ' + T.diffPeChecksum : ''} @@`),
                    hasChecksum ? h('div', { class: 'patcher-hunk-note' }, fmt(T.diffPeChecksumNote, hex(checksumAt))) : null,
                    h('div', { class: 'patcher-hex' }, lines));
            });

            return h('details', { class: 'patcher-diff', open: true },
                h('summary', null, preview ? T.changedBytesPreview : T.changedBytes),
                h('div', { class: 'patcher-hunks' }, hunks),
                diff.hiddenRows > 0 ? h('p', { class: 'patcher-muted' }, fmt(T.changedBytesMore, diff.hiddenRows)) : null);
        }

        _matchTable(entry) {
            const T = this._text;
            const report = entry.report;

            const rows = report.matches.map((match) => {
                const checkbox = h('input', { type: 'checkbox', checked: entry.selected.has(match.id) && match.fits, disabled: !match.fits, 'aria-label': fmt(T.patchAria, match.offsetHex) });

                checkbox.addEventListener('change', () => {
                    if (checkbox.checked)
                        entry.selected.add(match.id);
                    else
                        entry.selected.delete(match.id);

                    entry.result = null;
                    entry.after = null;
                    entry.diff = null;
                    this._renderFile(entry);
                });

                const status = entry.result
                    ? entry.result.statuses.get(match.id)
                    : !match.fits ? fmt(T.cantPatch, match.reason) : !match.ruleEnabled ? T.ruleOff : '';

                return h('tr', { class: match.fits ? null : 'patcher-row-refused' },
                    h('td', null, checkbox),
                    h('td', null, match.ruleLabel),
                    h('td', null, h('code', null, match.offsetHex)),
                    h('td', null, match.section ?? '–'),
                    h('td', null, match.encoding),
                    h('td', { class: 'patcher-strings' },
                        h('div', null, h('code', { class: 'patcher-old' }, match.original)),
                        h('div', null, h('code', { class: 'patcher-new' }, match.patched))),
                    h('td', { class: 'patcher-status' }, status));
            });

            return h('div', { class: 'patcher-table-wrap' },
                h('table', { class: 'patcher-matches' },
                    h('thead', null, h('tr', null, ['', T.columnRule, T.columnOffset, T.columnSection, T.columnEncoding, T.columnString, T.columnStatus].map((t) => h('th', null, t)))),
                    h('tbody', null, rows)));
        }
    }

    if (!customElements.get('radar-patcher'))
        customElements.define('radar-patcher', RadarPatcherElement);
}

if (globalThis.customElements && globalThis.HTMLElement)
    defineElement();
