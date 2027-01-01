import { createConnection } from 'node:net';
import { createInterface } from 'node:readline';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';

export async function run(nodes, receive) {
  const { SR_PLUGIN_PIPE: pipe, SR_PLUGIN_TOKEN: token } = process.env;
  if (!pipe || !token) throw new Error('Start through SonicRoute');
  const socket = createConnection('\\\\.\\pipe\\' + pipe);
  const input = createInterface({ input: socket, crlfDelay: Infinity });
  const pending = new Map();
  let timer, registered = false;
  function send(frame) {
    const line = JSON.stringify(frame) + '\n';
    if (socket.destroyed || socket.writableLength > 1048576 || Buffer.byteLength(line) > 10485760)
      throw new Error('pipe busy or closed');
    socket.write(line);
  }
  function request(frame, timeout = 5000) {
    const id = 'r' + randomUUID();
    return new Promise((resolve, reject) => {
      if (pending.size >= 64) return reject(new Error('busy'));
      send({ ...frame, id });
      const deadline = setTimeout(() => {
        pending.delete(id);
        reject(new Error('timeout'));
      }, timeout);
      pending.set(id, (reply) => {
        clearTimeout(deadline);
        pending.delete(id);
        if (reply) resolve(reply);
        else reject(new Error('offline'));
      });
    });
  }
  const client = { send, request };
  try {
    await once(socket, 'connect');
    send({type:'hello', api:1, token});
    for await (const line of input) {
      const frame = JSON.parse(line);
      if (frame.type === 'shutdown') break;
      if (frame.type === 'pong') continue;
      if (frame.type === 'configure') {
        client.configuration = frame;
        if (!registered) {
          send({type:'register', nodes, verb:'host.describe'});
          registered = true;
          timer = setInterval(() => {
            try { send({type:'heartbeat'}); } catch { socket.destroy(); }
          }, 4000);
        }
      }
      if (frame.type === 'host.capabilities') client.capabilities = frame.capabilities;
      if (['reply','ui.error','host.capabilities'].includes(frame.type) && pending.has(frame.id))
        pending.get(frame.id)(frame);
      else Promise.resolve(receive(frame, client)).catch(error => {
        console.error(error.message);
        socket.destroy();
      });
    }
  } finally {
    clearInterval(timer);
    for (const callback of pending.values()) callback(null);
    input.close();
    socket.destroy();
  }
}
