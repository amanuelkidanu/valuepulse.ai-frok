navigator.mediaDevices.getUserMedia({ audio: true }).then(
  (s) => { s.getTracks().forEach((t) => t.stop()); document.getElementById("msg").textContent = "Done. Your next recording includes your microphone. You can close this tab."; },
  () => { document.getElementById("msg").textContent = "Not allowed. Recordings will only have the meeting's sound."; },
);
