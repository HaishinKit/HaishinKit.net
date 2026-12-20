let animation;
let started;
let status = "loading";

function load() {
  animation = lottie.loadAnimation({
    container: document.getElementById("animation"),
    renderer: "svg",
    // The scene compositor fits the source composition; capture the viewport without a second fit.
    rendererSettings: { preserveAspectRatio: "none" },
    autoplay: false,
    path: "animation.json"
  });
  animation.addEventListener("DOMLoaded", () => {
    if (status === "loading") status = "ready";
  });
  animation.addEventListener("data_failed", () => { status = "failed"; });
  animation.addEventListener("error", () => { status = "failed"; });
}

// Seek from elapsed time so playback does not depend on the hidden window's refresh rate.
function renderFrame() {
  if (status === "ready") {
    const now = performance.now();
    started ??= now;
    animation.goToAndStop((now - started) * animation.frameRate / 1000 % animation.totalFrames, true);
  }
  return status;
}

try {
  load();
} catch {
  status = "failed";
}
