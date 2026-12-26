// Fails within seconds when this computer cannot connect to itself on 127.0.0.1: then no test with a server can pass.
// Seen on 2026-12-25 on WSL with mirrored networking. factory.toml runs it before the tests.
import { connect, createServer } from 'node:net';
import { pathToFileURL } from 'node:url';

export function checkLoopback({ host = '127.0.0.1', port, timeoutMs = 4000 } = {}) {
  return new Promise((resolve, reject) => {
    const server = createServer((socket) => socket.end());
    const finish = (error) => {
      server.close();
      if (error) reject(error);
      else resolve();
    };
    server.once('error', finish);
    server.listen(0, '127.0.0.1', () => {
      const socket = connect({ host, port: port ?? server.address().port });
      socket.setTimeout(timeoutMs, () => { socket.destroy(); finish(new Error(`no answer in ${timeoutMs} ms`)); });
      socket.once('error', finish);
      socket.once('connect', () => { socket.destroy(); finish(); });
    });
  });
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    await checkLoopback();
  } catch (error) {
    console.error(`This computer cannot connect to itself on 127.0.0.1 (${error.message}). This is not a fault in the code.`);
    console.error('Do not change code or tests for it. Report BLOCKED: the operator restarts WSL (wsl --shutdown), which stops everything on it.');
    process.exit(1);
  }
}
