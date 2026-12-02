import { pathToFileURL } from 'node:url';

import {
  fail,
  packageTargets,
  validatePackagedAsar,
  validateForbiddenZipEntries,
  validatePackageTargetNames,
  validateRequiredZipEntries,
  withPackageReader
} from './verify-package-artifacts.mjs';

const publicTargets = packageTargets.map((target) => ({
  ...target,
  requiredEntries: target.requiredEntries.filter((entry) => entry !== target.proxyConfigEntry),
  forbiddenEntries: target.proxyConfigEntry ? [target.proxyConfigEntry] : []
}));

function validatePublicConfig(target, readEntry) {
  const config = JSON.parse(readEntry(target.path, target.configEntry).toString('utf8'));
  if (config.hubUrl || config.token) {
    fail(`${target.name} public package must not include a Hub URL or token`);
  }
  if (config.autoLaunch !== true) {
    fail(`${target.name} public package should keep first-run autoLaunch default enabled`);
  }
  if (config.publicPackage !== true) {
    fail(`${target.name} public package config must be marked publicPackage=true`);
  }
  return config;
}

function validateNoPrivateLanDefaults(target, entries, readEntry) {
  const privateLanPattern = /192\.168\.6\.(?:171|237)/;
  for (const entry of entries) {
    if (!/\.(asar|c|cmd|html|js|json|mjs|ps1|txt|yml|yaml)$/i.test(entry)) {
      continue;
    }
    if (privateLanPattern.test(readEntry(target.path, entry).toString('utf8'))) {
      fail(`${target.name} public package contains a private LAN default in ${entry}`);
    }
  }
}

function validateForbiddenPublicEntries(target, entries) {
  const forbidden = target.forbiddenEntries.filter((entry) => entries.includes(entry));
  if (forbidden.length > 0) {
    fail(`${target.name} public package contains private-only entries:\n${forbidden.join('\n')}`);
  }
}

export function verifyPublicPackageArtifacts({ targets = publicTargets } = {}) {
  validatePackageTargetNames(targets);
  for (const target of targets) {
    withPackageReader(target, ({ entries, label, readEntry }) => {
      validateForbiddenZipEntries(target, entries);
      validateRequiredZipEntries(target, entries);
      validateForbiddenPublicEntries(target, entries);
      validatePublicConfig(target, readEntry);
      validateNoPrivateLanDefaults(target, entries, readEntry);

      validatePackagedAsar(target, { label, readEntry });
    });
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  verifyPublicPackageArtifacts();
  console.log('public package artifacts verified');
}
