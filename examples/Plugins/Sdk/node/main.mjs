import { run } from './sonicroute.mjs';

await run(['ping'], async (frame, client) => {
  if (frame.type !== 'action') return;
  const status = await client.request({type:'host.describe'});
  client.send({type:'result', id:frame.id, ok:!!status.capabilities, text:'node'});
});
