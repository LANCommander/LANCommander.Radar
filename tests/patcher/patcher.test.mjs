// Tests for the browser patcher's pure functions. Run: node --test tests/patcher/
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import {
    analyze, applyPatch, byteDiff, parsePe, peChecksum, sectionAt, md5, crc32, sha1, sha256, sha256Pure, formatLog, isValidDomain, DEFAULT_RULES,
} from '../../src/LANCommander.Radar/wwwroot/js/patcher.js';

const ascii = (s) => Uint8Array.from(s, (c) => c.charCodeAt(0));
const wide = (s) => Uint8Array.from([...s].flatMap((c) => [c.charCodeAt(0), 0]));
const read = (bytes, at, length) => String.fromCharCode(...bytes.subarray(at, at + length));
const config = (domain = 'lancmdr.app', rules = DEFAULT_RULES) => ({ domain, rules });

/**
 * A small PE32 file: headers, .text at 0x200, .rdata at 0x400 (0x400 bytes) and, when signed, a
 * fake certificate table at 0x800.
 */
function buildPe({ checksum = 0x1234, signed = false, strings = [] } = {}) {
    const bytes = new Uint8Array(signed ? 0x900 : 0x800);
    const view = new DataView(bytes.buffer);

    bytes.set(ascii('MZ'), 0);
    view.setUint32(0x3c, 0x80, true);
    bytes.set(ascii('PE\0\0'), 0x80);

    const coff = 0x84;
    view.setUint16(coff, 0x14c, true);
    view.setUint16(coff + 2, 2, true);
    view.setUint32(coff + 4, 1_050_000_000, true);
    view.setUint16(coff + 16, 224, true);

    const optional = coff + 20;
    view.setUint16(optional, 0x10b, true);
    view.setUint32(optional + 64, checksum, true);
    view.setUint32(optional + 92, 16, true);

    if (signed) {
        view.setUint32(optional + 96 + 32, 0x800, true);
        view.setUint32(optional + 96 + 36, 0x100, true);
    }

    const section = (at, name, offset, size) => {
        bytes.set(ascii(name), at);
        view.setUint32(at + 8, size, true);
        view.setUint32(at + 12, offset * 4, true);
        view.setUint32(at + 16, size, true);
        view.setUint32(at + 20, offset, true);
    };

    section(optional + 224, '.text', 0x200, 0x200);
    section(optional + 224 + 40, '.rdata', 0x400, 0x400);

    let at = 0x400;

    for (const s of strings) {
        const encoded = typeof s === 'string' ? ascii(s + '\0') : s;
        bytes.set(encoded, at);
        at += encoded.length + ((4 - (encoded.length % 4)) % 4);
    }

    return bytes;
}

test('parsePe reads the headers and maps offsets to sections', () => {
    const pe = parsePe(buildPe());

    assert.equal(pe.kind, 'PE32');
    assert.equal(pe.machineName, 'i386');
    assert.equal(pe.checksum, 0x1234);
    assert.deepEqual(pe.sections.map((s) => s.name), ['.text', '.rdata']);
    assert.equal(sectionAt(pe, 0x10), 'headers');
    assert.equal(sectionAt(pe, 0x250), '.text');
    assert.equal(sectionAt(pe, 0x500), '.rdata');
    assert.equal(sectionAt(pe, 0x7ff), '.rdata');
    assert.equal(parsePe(ascii('not an exe at all, just some text')), null);
});

test('same-length domains are swapped in place and the PE checksum is recomputed', () => {
    const original = buildPe({ strings: ['%s.master.gamespy.com', 'peerchat.gamespy.com'] });
    const report = analyze(original, 'game.exe', config());

    assert.equal(report.format, 'pe');
    assert.equal(report.matches.length, 2);
    assert.ok(report.matches.every((m) => m.fits && m.selected && m.section === '.rdata' && m.encoding === 'ASCII'));
    assert.equal(report.matches[0].original, '%s.master.gamespy.com');
    assert.equal(report.matches[0].patched, '%s.master.lancmdr.app');

    const result = applyPatch(original, report);

    assert.equal(result.applied, 2);
    assert.equal(read(result.bytes, 0x400, 22), '%s.master.lancmdr.app\0');
    assert.equal(result.bytes.length, original.length);

    // The checksum field holds a fresh checksum of the patched file.
    const checksumOffset = report.pe.checksumOffset;
    const stored = new DataView(result.bytes.buffer).getUint32(checksumOffset, true);
    assert.equal(stored, peChecksum(result.bytes));
    assert.deepEqual(result.checksum, { old: 0x1234, new: stored });

    // Only the strings and the checksum changed.
    for (let i = 0; i < original.length; i++) {
        const inString = result.regions.some((r) => i >= r.offset && i < r.offset + r.length);
        const inChecksum = i >= checksumOffset && i < checksumOffset + 4;

        if (!inString && !inChecksum)
            assert.equal(result.bytes[i], original[i], `byte ${i.toString(16)} changed`);
    }

    assert.match(result.log, /PE checksum: 0x00001234 -> 0x/);
});

test('byteDiff groups changed rows into hunks with context', () => {
    const original = buildPe({ strings: ['%s.master.gamespy.com', 'peerchat.gamespy.com'] });
    const report = analyze(original, 'game.exe', config());
    const result = applyPatch(original, report);
    const diff = byteDiff(original, result.bytes);

    // The checksum in the headers and the two strings in .rdata: two hunks.
    assert.equal(diff.hunks.length, 2);
    assert.equal(diff.hiddenRows, 0);

    const [checksumHunk, stringHunk] = diff.hunks;
    const checksumRow = checksumHunk.rows.find((r) => r.changed.length > 0);

    assert.ok(report.pe.checksumOffset >= checksumHunk.start && report.pe.checksumOffset < checksumHunk.end);
    assert.ok(checksumRow.changed.every((i) => checksumRow.offset + i >= report.pe.checksumOffset && checksumRow.offset + i < report.pe.checksumOffset + 4));

    // Rows are 16 bytes and aligned; one row of context either side.
    assert.ok(stringHunk.rows.every((r) => r.offset % 16 === 0 && r.before.length === 16));
    assert.equal(stringHunk.rows[0].changed.length, 0);
    assert.equal(stringHunk.rows.at(-1).changed.length, 0);

    // Every changed byte in the file is in a row, marked.
    let marked = 0;

    for (const hunk of diff.hunks)
        for (const row of hunk.rows)
            for (const i of row.changed) {
                assert.notEqual(row.before[i], row.after[i]);
                marked++;
            }

    assert.equal(marked, result.changedBytes);
});

test('byteDiff merges nearby changes, caps rows and skips files that changed length', () => {
    const before = new Uint8Array(256);
    const after = before.slice();

    after[0x10] = 1;
    after[0x30] = 1; // two rows apart: the context rows meet
    after[0xf0] = 1;

    const diff = byteDiff(before, after);

    assert.deepEqual(diff.hunks.map((h) => [h.start, h.end]), [[0x00, 0x50], [0xe0, 0x100]]);

    const capped = byteDiff(before, after, { maxRows: 2 });

    assert.equal(capped.hunks.length, 1);
    assert.equal(capped.hiddenRows, 2);
    assert.equal(byteDiff(before, new Uint8Array(255)), null);
    assert.deepEqual(byteDiff(before, before.slice()).hunks, []);
});

test('peChecksum ignores the checksum field itself', () => {
    const a = buildPe({ checksum: 0 });
    const b = buildPe({ checksum: 0xdeadbeef });

    assert.equal(peChecksum(a), peChecksum(b));
});

test('a zero checksum is left at zero', () => {
    const original = buildPe({ checksum: 0, strings: ['master.gamespy.com'] });
    const result = applyPatch(original, analyze(original, 'game.exe', config()));

    assert.equal(result.checksum, null);
    assert.equal(new DataView(result.bytes.buffer).getUint32(parsePe(original).checksumOffset, true), 0);
});

test('a shorter domain keeps the rest of the string and pads with NULs', () => {
    const original = buildPe({ strings: ['http://motd.gamespy.com/motd/motd.asp?userid=%d', 'NEXT'] });
    const report = analyze(original, 'game.exe', config('ab.io'));
    const [match] = report.matches;

    assert.ok(match.fits);
    assert.equal(match.patched, 'http://motd.ab.io/motd/motd.asp?userid=%d');

    const result = applyPatch(original, report);
    const length = 'http://motd.gamespy.com/motd/motd.asp?userid=%d'.length;

    assert.equal(read(result.bytes, 0x400, length), 'http://motd.ab.io/motd/motd.asp?userid=%d\0\0\0\0\0\0');
    // The next string didn't move.
    assert.equal(read(result.bytes, 0x400 + 48, 4), 'NEXT');
});

test('a longer domain is refused for binaries', () => {
    const original = buildPe({ strings: ['%s.master.gamespy.com'] });
    const report = analyze(original, 'game.exe', config('master.example.org'));
    const [match] = report.matches;

    assert.equal(match.fits, false);
    assert.equal(match.selected, false);
    assert.match(match.reason, /can't grow/);

    const result = applyPatch(original, report, [match.id]);

    assert.equal(result.applied, 0);
    assert.deepEqual(result.bytes, original);
    assert.match(result.statuses.get(match.id), /^refused/);
});

test('only whole domains match', () => {
    const original = buildPe({ strings: ['notgamespy.com', 'gamespy.community', 'gamespy.com.au', 'x.GameSpy.COM', 'user@gamespy.com', 'a=gamespy.com;'] });
    const report = analyze(original, 'game.exe', config());

    assert.deepEqual(report.matches.map((m) => m.original), ['x.GameSpy.COM', 'user@gamespy.com', 'a=gamespy.com;']);
});

test('UTF-16LE strings are found and patched', () => {
    const original = buildPe({ strings: [wide('nwn.natneg1.gamespy.com\0'), 'plain'] });
    const report = analyze(original, 'game.exe', config());
    const [match] = report.matches;

    assert.equal(report.matches.length, 1);
    assert.equal(match.encoding, 'UTF-16LE');
    assert.equal(match.original, 'nwn.natneg1.gamespy.com');

    const result = applyPatch(original, report);
    const patched = result.bytes.subarray(0x400, 0x400 + 46);

    assert.deepEqual(patched, wide('nwn.natneg1.lancmdr.app'));
});

test('several domains in one string are rewritten together', () => {
    const original = buildPe({ strings: ['gpcm.gamespy.com gpsp.gamespy.com'] });
    const report = analyze(original, 'game.exe', config('ab.io'));
    const result = applyPatch(original, report);

    assert.equal(result.applied, 2);
    assert.equal(read(result.bytes, 0x400, 34), 'gpcm.ab.io gpsp.ab.io\0\0\0\0\0\0\0\0\0\0\0\0\0');
});

test('rules that are off are reported but not selected; deselected matches are skipped', () => {
    const original = buildPe({ strings: ['ut2004master1.epicgames.com', 'master.gamespy.com'] });
    const report = analyze(original, 'game.exe', config());
    const epic = report.matches.find((m) => m.ruleId === 'epicgames');
    const spy = report.matches.find((m) => m.ruleId === 'gamespy');

    assert.equal(epic.selected, false);
    assert.equal(spy.selected, true);

    const result = applyPatch(original, report, []);

    assert.equal(result.applied, 0);
    assert.equal(result.statuses.get(spy.id), 'skipped: not selected');
});

test('text files are edited normally and may change length', () => {
    const ini = '[IpDrv.MasterServerLink]\r\nMasterServerList=(Address="ut2004master1.epicgames.com",Port=28902)\r\n[UBrowserAll]\nMasterServerAddress=master0.gamespy.com\n';
    const rules = DEFAULT_RULES.map((r) => ({ ...r, enabled: true }));
    const report = analyze(ascii(ini), 'UT2004.ini', config('master.example.org', rules));

    assert.equal(report.format, 'text');
    assert.equal(report.matches.length, 2);
    assert.ok(report.matches.every((m) => m.fits));
    assert.equal(report.matches[0].original, 'MasterServerList=(Address="ut2004master1.epicgames.com",Port=28902)');

    const result = applyPatch(ascii(ini), report);
    const text = String.fromCharCode(...result.bytes);

    assert.equal(text, ini.replace('epicgames.com', 'master.example.org').replace('gamespy.com', 'master.example.org'));
});

test('UTF-16 text files keep their encoding', () => {
    const ini = Uint8Array.from([0xff, 0xfe, ...wide('Master=master.gamespy.com\r\n')]);
    const report = analyze(ini, 'game.ini', config('example.org'));

    assert.equal(report.format, 'text');
    assert.equal(report.encoding, 'UTF-16LE');

    const result = applyPatch(ini, report);

    assert.deepEqual(result.bytes, Uint8Array.from([0xff, 0xfe, ...wide('Master=master.example.org\r\n')]));
});

test('signatures and protectors are warned about', () => {
    const signed = buildPe({ signed: true });
    assert.ok(analyze(signed, 'a.exe', config()).warnings.some((w) => /signed/.test(w)));

    const packed = buildPe();
    packed.set(ascii('UPX0\0\0\0\0'), 0x84 + 20 + 224);
    const report = analyze(packed, 'a.exe', config());
    assert.deepEqual(report.pe.protectors, ['UPX']);
    assert.ok(report.warnings.some((w) => /UPX/.test(w)));
});

test('an invalid domain patches nothing', () => {
    assert.equal(isValidDomain('lancmdr.app'), true);
    assert.equal(isValidDomain('LANCMDR.app'), false);
    assert.equal(isValidDomain('localhost'), false);
    assert.equal(isValidDomain('-bad.app'), false);

    const original = buildPe({ strings: ['master.gamespy.com'] });
    const report = analyze(original, 'game.exe', config(''));

    assert.equal(report.matches[0].fits, false);
    assert.equal(applyPatch(original, report).applied, 0);
});

test('already patched strings are counted', () => {
    const original = buildPe({ strings: ['%s.master.lancmdr.app', 'peerchat.lancmdr.app'] });
    const report = analyze(original, 'game.exe', config());

    assert.equal(report.matches.length, 0);
    assert.equal(report.alreadyPatched, 2);
});

test('the log names every match, the domain and both hash sets', () => {
    const original = buildPe({ strings: ['master.gamespy.com'] });
    const report = analyze(original, 'game.exe', config());
    const result = applyPatch(original, report);
    const log = formatLog({ report, result, before: { sha256: 'aa', sha1: null, md5: 'bb', crc32: 'cc' }, after: { sha256: 'dd', sha1: 'ee', md5: 'ff', crc32: '00' } });

    assert.match(log, /Domain: lancmdr\.app/);
    assert.match(log, /\[applied\] 0x00000407 \.rdata ASCII GameSpy: "master\.gamespy\.com" -> "master\.lancmdr\.app"/);
    assert.match(log, /SHA-256 aa/);
    assert.match(log, /SHA-256 dd/);
});

test('hashes match known vectors and node:crypto', async () => {
    assert.equal(md5(ascii('')), 'd41d8cd98f00b204e9800998ecf8427e');
    assert.equal(md5(ascii('abc')), '900150983cd24fb0d6963f7d28e17f72');
    assert.equal(md5(ascii('The quick brown fox jumps over the lazy dog')), '9e107d9d372bb6826bd81d3542a419d6');
    assert.equal(sha256Pure(ascii('')), 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855');
    assert.equal(sha256Pure(ascii('abc')), 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad');
    assert.equal(crc32(ascii('123456789')), 'cbf43926');
    assert.equal(await sha1(ascii('abc')), 'a9993e364706816aba3e25717850c26c9cd0d89d');

    // Lengths around the padding boundaries, and one big buffer.
    for (const length of [1, 55, 56, 57, 63, 64, 65, 119, 120, 1000, 1 << 20]) {
        const data = Uint8Array.from({ length }, (_, i) => (i * 31 + 7) & 0xff);
        const node = (algorithm) => createHash(algorithm).update(data).digest('hex');

        assert.equal(md5(data), node('md5'), `md5 ${length}`);
        assert.equal(sha256Pure(data), node('sha256'), `sha256 ${length}`);
        assert.equal(await sha256(data), node('sha256'));
        assert.equal(await sha1(data), node('sha1'));
    }
});

// A real, signed system file, to check the checksum against one Windows wrote.
const kernel32 = 'C:/Windows/System32/kernel32.dll';

test('peChecksum agrees with a real Windows DLL', { skip: !existsSync(kernel32) }, () => {
    const bytes = new Uint8Array(readFileSync(kernel32));
    const pe = parsePe(bytes);

    assert.notEqual(pe.checksum, 0);
    assert.equal(peChecksum(bytes), pe.checksum);
});
