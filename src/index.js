import { readConfig } from './config.js';
import { createClipboardHubServer } from './server.js';
import { existsSync } from 'node:fs';
import { dirname, join } from 'node:path';

const config = readConfig();
if (!config.mobile && existsSync(join(dirname(config.historyPath), 'mobile', 'identities'))) {
  throw new Error('Paired Hub data detected. Restore the paired configuration before starting.');
}
const hub = await createClipboardHubServer(config);
await hub.listen();

const address = hub.address();
console.log(`clipboard-hub listening on ${address.address}:${address.port}`);

async function shutdown(signal) {
  console.log(`received ${signal}, shutting down`);
  await hub.close();
}

process.once('SIGINT', () => {
  shutdown('SIGINT').then(() => process.exit(0));
});

process.once('SIGTERM', () => {
  shutdown('SIGTERM').then(() => process.exit(0));
});

