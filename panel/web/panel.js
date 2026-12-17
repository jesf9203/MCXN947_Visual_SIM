"use strict";

const $ = (id) => document.getElementById(id);
const MAX_LOG_NODES = 3000;

// ---------------------------------------------------------------- panel -> placa
// Las peticiones van en orden: si "soltar" adelantara a "presionar", el botón
// quedaría presionado.
let pending = Promise.resolve();
function post(action, data = {}) {
  pending = pending.then(async () => {
    try {
      const reply = await fetch(`/api/${action}`, {
        method: "POST",
        keepalive: true,
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(data),
      });
      if (!reply.ok) append("info", `${(await reply.json()).error}\n`);
    } catch {
      // Sin conexión: lo avisa el estado de la cabecera.
    }
  });
  return pending;
}

/** Botón que actúa mientras se mantiene, con el ratón, el dedo o el teclado. */
function holdable(element, send) {
  let held = false;
  const set = (value) => {
    if (held === value) return;
    held = value;
    send(value);
  };
  element.addEventListener("pointerdown", (e) => {
    if (e.button !== 0) return;
    element.setPointerCapture(e.pointerId);
    set(true);
  });
  for (const type of ["pointerup", "pointercancel", "lostpointercapture", "blur"]) {
    element.addEventListener(type, () => set(false));
  }
  element.addEventListener("keydown", (e) => {
    if (e.key !== " " && e.key !== "Enter") return;
    e.preventDefault();
    set(true);
  });
  element.addEventListener("keyup", (e) => {
    if (e.key === " " || e.key === "Enter") set(false);
  });
  element.addEventListener("contextmenu", (e) => e.preventDefault());
  window.addEventListener("pagehide", () => set(false));
}

for (const name of ["sw2", "sw3"]) {
  holdable($(name), (pressed) => post("button", { name, pressed }));
}
holdable($("touch"), (touched) => post("touch", { touched }));
$("reset").addEventListener("click", () => post("reset"));

// Al arrastrar solo se envía el último valor, no uno por cada píxel.
let adcNext = null;
let adcBusy = false;
async function sendAdc(volts) {
  adcNext = volts;
  if (adcBusy) return;
  adcBusy = true;
  while (adcNext !== null) {
    const value = adcNext;
    adcNext = null;
    await post("adc", { volts: value });
  }
  adcBusy = false;
}
const showAdc = (volts) => { $("adc-value").textContent = `${volts.toFixed(2)} V`; };
$("adc").addEventListener("input", (e) => {
  showAdc(e.target.valueAsNumber);
  sendAdc(e.target.valueAsNumber);
});

// ---------------------------------------------------------------- consola
const log = $("log");
function append(kind, text) {
  const follow = log.scrollHeight - log.scrollTop - log.clientHeight < 30;
  const last = log.lastChild;
  if (kind !== "rx" && last && !last.textContent.endsWith("\n")) last.append("\n");
  if (kind === "tx") text = `> ${text}`;
  if (kind === "info") text = `-- ${text}`;
  const span = document.createElement("span");
  span.className = kind;
  span.textContent = text;
  log.append(span);
  while (log.childNodes.length > MAX_LOG_NODES) log.firstChild.remove();
  if (follow) log.scrollTop = log.scrollHeight;
}
$("clear").addEventListener("click", () => log.replaceChildren());

const sent = [];
let sentIndex = 0;
$("send").addEventListener("submit", (e) => {
  e.preventDefault();
  const line = $("line").value;
  if (!line) return;
  if (sent.at(-1) !== line) sent.push(line);
  sentIndex = sent.length;
  $("line").value = "";
  post("console", { line });
});
$("line").addEventListener("keydown", (e) => {
  const step = { ArrowUp: -1, ArrowDown: 1 }[e.key];
  if (!step || !sent.length) return;
  e.preventDefault();
  sentIndex = Math.min(Math.max(sentIndex + step, 0), sent.length);
  $("line").value = sent[sentIndex] ?? "";
});

// ---------------------------------------------------------------- placa -> panel
const LED_NAMES = { red: "rojo", green: "verde", blue: "azul" };

function setStatus(text, ok) {
  $("status").textContent = text;
  $("status").classList.toggle("off", !ok);
  document.body.classList.toggle("offline", !ok);
}

function render(state) {
  $("elf").textContent = state.elf;
  document.title = `${state.elf} en FRDM-MCXN947 simulada`;

  const on = Object.keys(LED_NAMES).filter((name) => state.leds[name]);
  const level = (name) => (state.leds[name] ? 255 : 50);
  $("led").classList.toggle("on", on.length > 0);
  if (on.length) {
    $("led").style.setProperty("--led", `rgb(${level("red")} ${level("green")} ${level("blue")})`);
  } else {
    $("led").style.removeProperty("--led");
  }
  $("led-text").textContent = on.map((name) => LED_NAMES[name]).join(" + ") || "apagado";

  for (const [name, pressed] of Object.entries(state.buttons)) {
    $(name).setAttribute("aria-pressed", pressed);
  }
  $("touch").setAttribute("aria-pressed", state.touch);

  if (!adcBusy) {
    $("adc").value = state.adc;
    showAdc(state.adc);
  }

  $("fault").hidden = !state.faults;
  if (state.faults) {
    $("fault").textContent = `El firmware accedió a un periférico sin reloj o en reset: ${state.lastFault}`;
  }
  if (state.alive) setStatus("Simulando", true);
  else setStatus("El simulador se cerró", false);
}

const events = new EventSource("/events");
events.onmessage = (e) => {
  const message = JSON.parse(e.data);
  if (message.type === "hello") {
    log.replaceChildren();
    for (const [kind, text] of message.console) append(kind, text);
  }
  if (message.type === "console") append(message.kind, message.text);
  else render(message.state);
};
events.onerror = () => setStatus("Sin conexión con el panel", false);
