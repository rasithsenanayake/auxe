const routes = new Map();
let changes = Promise.resolve();

function serialize(action) {
  const result = changes.then(action);
  changes = result.catch(() => {});
  return result;
}

function stop(id) {
  const route = routes.get(id);
  if (!route) return;
  routes.delete(id);
  route.pcm.port.close();
  for (const track of route.stream.getTracks()) track.stop();
  void route.context.close();
}

async function start(id, streamId) {
  if (routes.has(id)) return;
  const stream = await navigator.mediaDevices.getUserMedia({
    audio: { mandatory: { chromeMediaSource: "tab", chromeMediaSourceId: streamId } },
    video: false
  });
  let context;
  try {
    context = new AudioContext({ sampleRate: 48000 });
    await context.audioWorklet.addModule("pcm.js");
    const input = context.createMediaStreamSource(stream);
    const local = context.createGain();
    const pcm = new AudioWorkletNode(context, "auxe-pcm", {
      channelCount: 2, channelCountMode: "explicit", numberOfOutputs: 0
    });
    const route = { stream, context, input, local, pcm, selected: null, status: null };
    pcm.port.onmessage = ({ data }) => {
      if (routes.get(id) !== route || !route.selected) return;
      const bytes = new Uint8Array(data.buffer);
      void chrome.runtime.sendMessage({
        kind: "tabPcm", Id: id, Pcm: btoa(String.fromCharCode(...bytes))
      }).catch(() => {});
    };
    input.connect(local).connect(context.destination);
    await context.resume();
    routes.set(id, route);
    for (const track of stream.getTracks()) track.addEventListener("ended", () => {
      stop(id);
      void chrome.runtime.sendMessage({ kind: "playbackChanged" }).catch(() => {});
    });
  } catch (error) {
    for (const track of stream.getTracks()) track.stop();
    if (context) void context.close();
    throw error;
  }
}

function select(id, output, status) {
  const route = routes.get(id);
  if (!route) return;
  if (!route.selected && output) route.input.connect(route.pcm);
  if (route.selected && !output) route.input.disconnect(route.pcm);
  route.selected = output;
  route.status = status;
  route.local.gain.value = output ? 0 : 1;
}

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  if (message.target !== "playback") return;
  serialize(async () => {
    switch (message.kind) {
      case "start": await start(message.id, message.streamId); break;
      case "stop": stop(message.id); break;
      case "select": select(message.id, message.output, message.status); break;
      case "state":
        return [...routes].map(([Id, route]) => ({
          Id, WindowsPlayback: true, Selected: route.selected, Status: route.status
        }));
    }
    return true;
  }).then(value => reply({ value }), error => reply({ error: error.message }));
  return true;
});
