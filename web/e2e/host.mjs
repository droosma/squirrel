// Starts the REAL web host (src/Squirrel.Api.Web) for the *.host.mjs checks: built dll, Development environment,
// in-memory store and queue. Build first: dotnet build src/Squirrel.Api.Web.
// SQUIRREL_HOST_DLL: another build of the host (on Windows a running host locks bin/Debug, so build with -c Release and point here).
import { spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import { createServer } from 'node:net';
import { fileURLToPath } from 'node:url';

const projectDir = fileURLToPath(new URL('../../src/Squirrel.Api.Web/', import.meta.url));
const hostDll = process.env.SQUIRREL_HOST_DLL ?? `${projectDir}bin/Debug/net10.0/Squirrel.Api.Web.dll`;
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

export function freePort() {
  return new Promise((resolve, reject) => {
    const server = createServer().listen(0, '127.0.0.1', () => {
      const { port } = server.address();
      server.close(() => resolve(port));
    }).on('error', reject);
  });
}

/** Starts the host on base (http://127.0.0.1:<port>) and waits for /health. env: more settings (for example Web__Root). */
export async function startHost(base, env = {}) {
  if (!existsSync(hostDll)) throw new Error(`Build the host first: dotnet build src/Squirrel.Api.Web (missing ${hostDll})`);
  let log = '';
  // Development: web/ comes from the repo folder (Web:Root), like `dotnet run`, unless env sets Web__Root.
  const proc = spawn('dotnet', [hostDll], {
    cwd: projectDir,
    env: {
      ...process.env,
      ASPNETCORE_ENVIRONMENT: 'Development',
      ASPNETCORE_URLS: base,
      Store__Provider: 'InMemory',
      Queue__Provider: 'InMemory',
      DOTNET_hostBuilder__reloadConfigOnChange: 'false',
      ...env,
    },
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  for (const stream of [proc.stdout, proc.stderr]) stream.on('data', (chunk) => { log += chunk; });
  const exited = new Promise((resolve) => proc.once('exit', resolve));

  for (let i = 0; ; i++) {
    if (proc.exitCode !== null) throw new Error(`The host stopped (exit ${proc.exitCode}):\n${log}`);
    if (i >= 300) {
      proc.kill();
      throw new Error(`The host did not answer /health within 30 s:\n${log}`);
    }
    try {
      if ((await fetch(`${base}/health`)).ok) break;
    } catch { /* not listening yet */ }
    await sleep(100);
  }

  return {
    log: () => log,
    /** Stops the host and waits until the process is gone, so the port is free again. */
    async stop() {
      if (proc.exitCode === null) proc.kill();
      await exited;
    },
  };
}
