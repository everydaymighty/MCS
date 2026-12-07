const { test } = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const path = require('path');
const { tmp, PACKS, makeZip } = require('./helpers');
const modrinth = require('../src/modrinth');

function writeZip(name, entries) {
  const file = path.join(tmp, name);
  makeZip(entries).writeZip(file);
  return file;
}
const mrIndex = (deps) => JSON.stringify({ files: [], dependencies: { minecraft: '1.21.1', ...deps } });

test('.mrpack overrides cannot write outside the pack folder', async () => {
  const file = writeZip('evil.mrpack', {
    'modrinth.index.json': mrIndex({ 'quilt-loader': '1' }),
    'overrides/../../../escaped.txt': 'gotcha',
  });
  await assert.rejects(modrinth.installFromFile(file), /unsafe path/);
  for (const dir of [PACKS, tmp, path.dirname(tmp)]) assert.ok(!fs.existsSync(path.join(dir, 'escaped.txt')), dir);
});

test('.mrpack manifest file paths cannot leave the pack folder', async () => {
  const file = writeZip('evil2.mrpack', {
    'modrinth.index.json': JSON.stringify({
      files: [{ path: '../../escaped2.txt', downloads: ['https://example.invalid/x'], env: { server: 'required' } }],
      dependencies: { minecraft: '1.21.1', 'quilt-loader': '1' },
    }),
  });
  await assert.rejects(modrinth.installFromFile(file), /unsafe path/);
});

test('reinstalling a pack removes the previous version\'s mods but keeps the world', async () => {
  const dir = path.join(PACKS, 'my-pack');
  fs.mkdirSync(path.join(dir, 'mods'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'world'), { recursive: true });
  fs.writeFileSync(path.join(dir, 'mods', 'old-mod.jar'), 'old');
  fs.writeFileSync(path.join(dir, 'world', 'level.dat'), 'world');
  const file = writeZip('My Pack.mrpack', {
    'modrinth.index.json': mrIndex({ 'quilt-loader': '1' }), // stops before any download
    'overrides/mods/new-mod.jar': 'new',
  });
  await assert.rejects(modrinth.installFromFile(file), /Quilt/);
  assert.deepEqual(fs.readdirSync(path.join(dir, 'mods')), ['new-mod.jar']);
  assert.ok(fs.existsSync(path.join(dir, 'world', 'level.dat')));
});

// ---- server packs (All the Mods 10 style)

test('detects an ATM10-style NeoForge server pack', () => {
  const zip = makeZip({
    'Server-Files-4.2/startserver.sh': '#!/bin/bash\nNEOFORGE_VERSION=21.1.209\n',
    'Server-Files-4.2/startserver.bat': '@echo off\nset NEOFORGE_VERSION=21.1.209\n',
    'Server-Files-4.2/user_jvm_args.txt': '# memory\n-Xms4G\n-Xmx10G\n',
    'Server-Files-4.2/mods/allthemodium.jar': 'jar',
    'Server-Files-4.2/config/a.toml': 'x',
  });
  const info = modrinth.inspectServerPack(zip);
  assert.equal(info.prefix, 'Server-Files-4.2/');
  assert.equal(info.loader, 'neoforge');
  assert.equal(info.loaderVersion, '21.1.209');
  assert.equal(info.mcVersion, '1.21.1');
  assert.equal(info.memoryMb, 10240);
  assert.equal(info.installerEntry, null);
});

test('prefers an installer jar shipped in the pack', () => {
  const info = modrinth.inspectServerPack(makeZip({
    'neoforge-21.1.172-installer.jar': 'jar', 'mods/a.jar': 'a',
  }));
  assert.equal(info.loaderVersion, '21.1.172');
  assert.equal(info.installerEntry, 'neoforge-21.1.172-installer.jar');
  assert.equal(info.memoryMb, 8192);
});

test('detects a Forge server pack', () => {
  const info = modrinth.inspectServerPack(makeZip({
    'forge-1.20.1-47.3.0-installer.jar': 'jar', 'mods/a.jar': 'a',
  }));
  assert.deepEqual([info.loader, info.mcVersion, info.loaderVersion], ['forge', '1.20.1', '47.3.0']);
});

test('gives a clear error for client packs, mrpacks and unknown loaders', () => {
  assert.throws(() => modrinth.inspectServerPack(makeZip({ 'manifest.json': '{}', 'overrides/x': 'x' })), /SERVER files/);
  assert.throws(() => modrinth.inspectServerPack(makeZip({ 'modrinth.index.json': '{}', 'mods/a.jar': 'a' })), /\.mrpack/);
  assert.throws(() => modrinth.inspectServerPack(makeZip({ 'mods/a.jar': 'a', 'run.sh': 'java -jar x' })), /mod loader/);
});

test('maps NeoForge versions to Minecraft versions', () => {
  assert.equal(modrinth.mcVersionFromNeoForge('21.1.209'), '1.21.1');
  assert.equal(modrinth.mcVersionFromNeoForge('21.0.167'), '1.21');
  assert.equal(modrinth.mcVersionFromNeoForge('20.4.237'), '1.20.4');
  assert.equal(modrinth.mcVersionFromNeoForge('junk'), null);
});

test('server pack import refuses ../ entries and keeps the world and settings on re-import', async () => {
  const dir = path.join(PACKS, 'atm10-server');
  fs.mkdirSync(path.join(dir, 'world'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'mods'), { recursive: true });
  fs.writeFileSync(path.join(dir, 'world', 'level.dat'), 'our world');
  fs.writeFileSync(path.join(dir, 'server.properties'), 'motd=ours');
  fs.writeFileSync(path.join(dir, 'mods', 'removed-mod.jar'), 'old');

  const evil = writeZip('evil-server.zip', {
    'startserver.sh': 'NEOFORGE_VERSION=21.1.209', 'mods/a.jar': 'a', '../../escaped3.txt': 'bad',
  });
  await assert.rejects(modrinth.importServerPack(evil), /unsafe path/);
  assert.ok(!fs.existsSync(path.join(tmp, 'escaped3.txt')));

  // The loader install needs Java + network, so stop it with a bogus installer
  // and check what was laid down before it ran.
  const file = writeZip('ATM10 Server.zip', {
    'neoforge-21.1.209-installer.jar': 'not really a jar',
    'startserver.sh': 'NEOFORGE_VERSION=21.1.209',
    'mods/new-mod.jar': 'new',
    'server.properties': 'motd=from pack',
    'world/level.dat': 'pack world',
  });
  await assert.rejects(modrinth.importServerPack(file));
  assert.deepEqual(fs.readdirSync(path.join(dir, 'mods')), ['new-mod.jar']);
  assert.equal(fs.readFileSync(path.join(dir, 'world', 'level.dat'), 'utf8'), 'our world');
  assert.equal(fs.readFileSync(path.join(dir, 'server.properties'), 'utf8'), 'motd=ours');
});
