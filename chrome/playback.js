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
  clearTimeout(route.confirmation);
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
    const pcm = new AudioWorkletNode(context, "auxe-pcm", {
      channelCount: 2, channelCountMode: "explicit", outputChannelCount: [2]
    });
    const route = { stream, context, pcm, selected: null, status: null };
    pcm.port.onmessage = ({ data }) => {
      if (routes.get(id) !== route || !route.selected) return;
      const bytes = new Uint8Array(data.buffer);
      void chrome.runtime.sendMessage({
        kind: "tabPcm", Id: id, Pcm: btoa(String.fromCharCode(...bytes))
      }).catch(() => {});
    };
    input.connect(pcm).connect(context.destination);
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

async function select(id, output, status) {
  const route = routes.get(id);
  if (!route) return;
  clearTimeout(route.confirmation);
  if (route.selected) await route.context.setSinkId("");
  route.selected = output;
  route.status = status;
  route.pcm.port.postMessage(Boolean(output));
  if (output) route.confirmation = setTimeout(() => {
    void serialize(() => restoreDefault(id, route));
  }, 2000);
}

async function restoreDefault(id, route) {
  if (routes.get(id) !== route || !route.selected) return;
  const output = route.selected;
  await select(id, null, "Windows output did not receive audio. Using Chrome default.");
  await chrome.runtime.sendMessage({ kind: "tabPcm", Id: id, Output: output, Stop: true });
  await chrome.runtime.sendMessage({ kind: "playbackChanged" });
}

async function confirmOutput(id, output) {
  const route = routes.get(id);
  if (!route || route.selected !== output) return;
  clearTimeout(route.confirmation);
  try {
    await route.context.setSinkId({ type: "none" });
  } catch {
    await restoreDefault(id, route);
  }
}

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  if (message.target !== "playback") return;
  serialize(async () => {
    switch (message.kind) {
      case "start": await start(message.id, message.streamId); break;
      case "stop": stop(message.id); break;
      case "select": await select(message.id, message.output, message.status); break;
      case "confirm": await confirmOutput(message.id, message.output); break;
      case "state":
        return [...routes].map(([Id, route]) => ({
          Id, WindowsPlayback: true, ConfirmPlayback: true, Selected: route.selected, Status: route.status
        }));
    }
    return true;
  }).then(value => reply({ value }), error => reply({ error: error.message }));
  return true;
});
