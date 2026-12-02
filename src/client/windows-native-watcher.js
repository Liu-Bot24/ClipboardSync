import { execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, readdirSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

// The foreground/clipboard-owner sampler as a small C# program. Windows ships the
// .NET Framework 4 compiler, so the client compiles it once into its own data
// directory instead of keeping a ~100 MB PowerShell process alive. Any failure
// returns null and the watcher keeps using PowerShell.
export const NATIVE_WATCHER_SOURCE_PATH = fileURLToPath(new URL('./windows-foreground-watcher.cs', import.meta.url));

export function frameworkDirectory(systemRoot = process.env.SystemRoot || 'C:\\Windows', exists = existsSync) {
  for (const arch of ['Framework64', 'Framework']) {
    const directory = join(systemRoot, 'Microsoft.NET', arch, 'v4.0.30319');
    if (exists(join(directory, 'csc.exe'))) return directory;
  }
  return null;
}

export function compilerArguments(directory, sourcePath, outputPath) {
  return [
    '/nologo', '/target:exe', '/optimize+', '/platform:anycpu',
    `/reference:${join(directory, 'WPF', 'UIAutomationClient.dll')}`,
    `/reference:${join(directory, 'WPF', 'UIAutomationTypes.dll')}`,
    `/reference:${join(directory, 'WPF', 'WindowsBase.dll')}`,
    `/out:${outputPath}`,
    sourcePath
  ];
}

function run(execFileImpl, file, args, timeoutMs) {
  return new Promise((resolve, reject) => {
    execFileImpl(file, args, { windowsHide: true, timeout: timeoutMs }, (error, stdout) => {
      if (error) {
        error.message = `${error.message}\n${String(stdout || '').slice(0, 2000)}`;
        reject(error);
      } else {
        resolve();
      }
    });
  });
}

function removeStaleBuilds(cacheDir, keep) {
  for (const name of readdirSync(cacheDir)) {
    if (!/^foreground-watcher-.+\.(exe|cs)$/.test(name) || join(cacheDir, name) === keep) continue;
    // A build still running in another process stays locked; it is removed next time.
    try { rmSync(join(cacheDir, name), { force: true }); } catch {}
  }
}

export async function ensureNativeWatcher({
  cacheDir,
  sourcePath = NATIVE_WATCHER_SOURCE_PATH,
  systemRoot,
  execFileImpl = execFile,
  timeoutMs = 60_000,
  onError = () => {}
} = {}) {
  try {
    const source = readFileSync(sourcePath);
    const hash = createHash('sha256').update(source).digest('hex').slice(0, 16);
    const executable = join(cacheDir, `foreground-watcher-${hash}.exe`);
    if (existsSync(executable)) return executable;
    const directory = frameworkDirectory(systemRoot);
    if (!directory) return null;
    mkdirSync(cacheDir, { recursive: true });
    const stem = join(cacheDir, `foreground-watcher-${hash}-${process.pid}-${Date.now()}`);
    try {
      writeFileSync(`${stem}.cs`, source);
      await run(execFileImpl, join(directory, 'csc.exe'), compilerArguments(directory, `${stem}.cs`, `${stem}.exe`), timeoutMs);
      try {
        renameSync(`${stem}.exe`, executable);
      } catch (error) {
        // Another instance finished the same build first and may already be running it.
        if (!existsSync(executable)) throw error;
      }
    } finally {
      rmSync(`${stem}.cs`, { force: true });
      rmSync(`${stem}.exe`, { force: true });
    }
    removeStaleBuilds(cacheDir, executable);
    return executable;
  } catch (error) {
    onError(error);
    return null;
  }
}
