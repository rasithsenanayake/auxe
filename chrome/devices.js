document.querySelector("#allow").addEventListener("click", async () => {
  const result = document.querySelector("#result");
  try {
    const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
    for (const track of stream.getTracks()) track.stop();
    const devices = await navigator.mediaDevices.enumerateDevices();
    const outputs = devices.filter(device => device.kind === "audiooutput" &&
      device.deviceId && device.deviceId !== "default" && device.deviceId !== "communications");
    result.textContent = outputs.length
      ? "Return to Auxe and choose an output for your tab."
      : "Chrome only exposed the default output. Check that your speakers or headset are connected and enabled in Windows.";
    await chrome.runtime.sendMessage({ kind: "devicesChanged" });
  } catch (error) {
    result.textContent = error.name === "NotAllowedError"
      ? "Chrome blocked microphone access. Allow it for Auxe Companion in Chrome and try again."
      : error.message;
  }
});
