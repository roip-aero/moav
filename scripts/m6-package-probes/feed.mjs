// The directory of packed artifacts the isolated consumers install from. It must be complete and of one version.
import { existsSync, readdirSync } from 'node:fs';
import { checkArtifacts, npmTarballName, nugetPackages } from '../check-package-metadata.mjs';

export const artifactNames = (version) => [
  ...Object.keys(nugetPackages).map((id) => `${id}.${version}.nupkg`),
  npmTarballName(version),
];

const patterns = [
  ...Object.keys(nugetPackages).map((id) => new RegExp(`^${id.replaceAll('.', '\\.')}\\.(\\d.*)\\.nupkg$`)),
  /^moav-client-(\d.*)\.tgz$/,
];

/** The version of a complete, verified feed. Throws and lists every problem otherwise. */
export function readFeed(directory) {
  if (!existsSync(directory)) throw new Error(`Package directory ${directory} does not exist.`);
  const versions = new Set(
    readdirSync(directory).flatMap((name) => patterns.flatMap((pattern) => pattern.exec(name)?.[1] ?? [])),
  );
  if (versions.size === 0) throw new Error(`${directory} holds no Moav artifacts.`);
  if (versions.size > 1) throw new Error(`${directory} holds more than one version: ${[...versions].join(', ')}.`);
  const [version] = versions;
  const problems = checkArtifacts(directory, version);
  if (problems.length > 0) throw new Error(`Invalid package feed:\n${problems.map((p) => `- ${p}`).join('\n')}`);
  return version;
}
