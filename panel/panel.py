#!/usr/bin/env python3
"""Panel web de la FRDM-MCXN947 simulada.

    python panel/panel.py ruta/al/firmware.elf

Arranca Renode con el .elf, sirve la página en http://localhost:8947 y la abre en
el navegador. Solo usa la biblioteca estándar de Python (3.9 o posterior).

    navegador <--HTTP (POST /api/*) y eventos (GET /events)--> panel.py
    panel.py  <--XML-RPC: comandos del monitor--> Renode
    panel.py  <--TCP: bytes de la LPUART4-------> Renode

Busca Renode en --renode, en RENODE_DIR o en una carpeta tools/renode junto a
este repo o a cualquiera de las carpetas que lo contienen.
"""
import argparse
import codecs
import collections
import json
import math
import os
import queue
import signal
import socket
import subprocess
import sys
import threading
import time
import webbrowser
import xmlrpc.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
WEB = Path(__file__).resolve().parent / "web"
EXE = "renode.exe" if os.name == "nt" else "renode"

LEDS = {"red": "gpio0.led_red", "green": "gpio0.led_green", "blue": "gpio1.led_blue"}
BUTTONS = ("sw2", "sw3")
TOUCH_CHANNEL = 3
ADC_CHANNEL = 2
ADC_MAX = 3.3
CONSOLE = "sysbus.lpuart4"
POLL_S = 0.02
MAX_LINE = 256

FILES = {
    "/": ("index.html", "text/html; charset=utf-8"),
    "/panel.js": ("panel.js", "text/javascript; charset=utf-8"),
    "/panel.css": ("panel.css", "text/css; charset=utf-8"),
}


class PanelError(Exception):
    """Error que se le muestra al usuario tal cual."""


def find_renode(explicit=None):
    given = explicit or os.environ.get("RENODE_DIR")
    if given:
        path = Path(given)
        path = path / EXE if path.is_dir() else path
        if path.is_file():
            return path.resolve()
        raise PanelError(f"No encuentro Renode en '{given}'.")
    for base in (ROOT, *ROOT.parents):
        path = base / "tools" / "renode" / EXE
        if path.is_file():
            return path
    raise PanelError("No encuentro Renode. Usa --renode o define RENODE_DIR (ver README.md).")


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def monitor_path(path):
    """Ruta para el monitor de Renode: '/' como separador y espacios escapados."""
    return "@" + Path(path).resolve().as_posix().replace(" ", "\\ ")


def kill_with_us(process):
    """En Windows, hace que `process` se cierre aunque a este programa lo maten.

    Usa un Job Object: al desaparecer su último handle (el nuestro), Windows
    termina los procesos que contiene. Devuelve el handle, que hay que conservar.
    """
    import ctypes
    from ctypes import wintypes

    class Limits(ctypes.Structure):         # JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        _fields_ = [("times", ctypes.c_int64 * 2), ("flags", wintypes.DWORD),
                    ("working_set", ctypes.c_size_t * 2), ("active", wintypes.DWORD),
                    ("affinity", ctypes.c_size_t), ("classes", wintypes.DWORD * 2),
                    ("io", ctypes.c_uint64 * 6), ("memory", ctypes.c_size_t * 4)]

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.CreateJobObjectW.restype = wintypes.HANDLE
    kernel32.CreateJobObjectW.argtypes = [wintypes.LPVOID, wintypes.LPCWSTR]
    kernel32.SetInformationJobObject.argtypes = [
        wintypes.HANDLE, ctypes.c_int, wintypes.LPVOID, wintypes.DWORD]
    kernel32.AssignProcessToJobObject.argtypes = [wintypes.HANDLE, wintypes.HANDLE]

    job = kernel32.CreateJobObjectW(None, None)
    limits = Limits(flags=0x2000)           # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    if not (job and kernel32.SetInformationJobObject(job, 9, ctypes.byref(limits), ctypes.sizeof(limits))
            and kernel32.AssignProcessToJobObject(job, int(process._handle))):
        print("Aviso: si el panel se cierra a la fuerza, Renode puede quedar abierto.", file=sys.stderr)
    return job


class Renode:
    """Un proceso de Renode manejado por su servidor XML-RPC."""

    def __init__(self, exe):
        port = free_port()
        self._lock = threading.Lock()
        self.process = subprocess.Popen(
            [str(exe), "--disable-gui", "--hide-analyzers", "--plain",
             "--robot-server-port", str(port)],
            stdin=subprocess.DEVNULL)
        self._job = kill_with_us(self.process) if os.name == "nt" else None
        # Renode solo acepta el nombre "localhost", no 127.0.0.1.
        self._rpc = xmlrpc.client.ServerProxy(f"http://localhost:{port}")
        deadline = time.monotonic() + 60
        try:
            while True:
                try:
                    self._rpc.get_keyword_names()
                    return
                except OSError:
                    if self.process.poll() is not None:
                        raise PanelError("Renode se cerró al arrancar.") from None
                    if time.monotonic() > deadline:
                        raise PanelError("Renode no respondió en 60 s.") from None
                    time.sleep(0.1)
        except BaseException:
            self.close()
            raise

    def command(self, text):
        with self._lock:
            result = self._rpc.run_keyword("ExecuteCommand", [text])
        if result["status"] != "PASS":
            raise PanelError(result.get("error", "").strip() or f"Falló: {text}")
        return result["return"].strip()

    def close(self):
        if self.process.poll() is None:
            self.process.terminate()
            try:
                self.process.wait(5)
            except subprocess.TimeoutExpired:
                self.process.kill()


class Board:
    """La placa simulada: estado, entradas y consola, con avisos a los clientes."""

    def __init__(self, renode, elf):
        self._renode = renode
        self._lock = threading.Lock()       # estado, historial y clientes
        self._inputs = threading.RLock()    # una acción del usuario a la vez
        self._clients = set()
        self._history = collections.deque(maxlen=2000)
        self.closed = threading.Event()
        self.state = {
            "elf": Path(elf).name, "alive": True,
            "leds": dict.fromkeys(LEDS, False),
            "buttons": dict.fromkeys(BUTTONS, False),
            "touch": False, "adc": 0.0,
            "faults": 0, "lastFault": "",
        }

        uart_port = free_port()
        run = renode.command
        run(f"$bin={monitor_path(elf)}")
        run(f"include {monitor_path(ROOT / 'renode' / 'frdm_mcxn947.resc')}")
        run("logLevel 3")                   # solo errores en la terminal
        run(f'emulation CreateServerSocketTerminal {uart_port} "panel" false')
        run(f"connector Connect {CONSOLE} panel")
        self._uart = socket.create_connection(("127.0.0.1", uart_port), timeout=10)
        self._uart.settimeout(None)
        self.set_adc(0.0)
        threading.Thread(target=self._read_uart, daemon=True).start()
        run("start")
        threading.Thread(target=self._poll, daemon=True).start()

    # ------------------------------------------------------------- clientes
    def subscribe(self):
        client = queue.Queue(maxsize=4000)
        with self._lock:
            client.put({"type": "hello", "state": self.state, "console": list(self._history)})
            self._clients.add(client)
        return client

    def unsubscribe(self, client):
        with self._lock:
            self._clients.discard(client)

    def is_subscribed(self, client):
        with self._lock:
            return client in self._clients

    def _send(self, message):               # con self._lock tomado
        for client in list(self._clients):
            try:
                client.put_nowait(message)
            except queue.Full:              # navegador colgado: tendrá que reconectarse
                self._clients.discard(client)

    def _update(self, **changes):
        with self._lock:
            new = {**self.state, **changes}
            if new != self.state:
                self.state = new
                self._send({"type": "state", "state": new})

    def _log(self, kind, text):
        with self._lock:
            self._history.append([kind, text])
            self._send({"type": "console", "kind": kind, "text": text})

    # ------------------------------------------------------- Renode -> panel
    def _read_uart(self):
        decoder = codecs.getincrementaldecoder("utf-8")("replace")
        try:
            while data := self._uart.recv(4096):
                text = decoder.decode(data).replace("\r", "")
                if text:
                    self._log("rx", text)
        except OSError:
            pass

    def _poll(self):
        query = "; ".join([f"{path} State" for path in LEDS.values()]
                          + ["syscon GatedAccessCount", "syscon LastGatedAccess"])
        try:
            while not self.closed.is_set():
                lines = [x.strip() for x in self._renode.command(query).splitlines() if x.strip()]
                faults = int(lines[3], 0)
                self._update(leds={name: lines[i] == "True" for i, name in enumerate(LEDS)},
                             faults=faults, lastFault=" ".join(lines[4:]) if faults else "")
                time.sleep(POLL_S)
        except Exception as error:          # Renode se cerró o dejó de responder
            if not self.closed.is_set():
                print(f"Se perdió la conexión con Renode: {error}", file=sys.stderr)
        self._update(alive=False)
        self.closed.set()

    # ------------------------------------------------------- panel -> Renode
    def set_button(self, name, pressed):
        if name not in BUTTONS or not isinstance(pressed, bool):
            raise PanelError("Botón no válido.")
        with self._inputs:
            if self.state["buttons"][name] != pressed:
                self._renode.command(f"gpio0.{name} {'Press' if pressed else 'Release'}")
                self._update(buttons={**self.state["buttons"], name: pressed})

    def set_touch(self, touched):
        if not isinstance(touched, bool):
            raise PanelError("Valor de touch no válido.")
        with self._inputs:
            self._renode.command(f"tsi0 Touch {TOUCH_CHANNEL} {str(touched).lower()}")
            self._update(touch=touched)

    def set_adc(self, volts):
        if isinstance(volts, bool) or not isinstance(volts, (int, float)) \
                or not math.isfinite(volts) or not 0 <= volts <= ADC_MAX:
            raise PanelError(f"La tensión debe estar entre 0 y {ADC_MAX} V.")
        with self._inputs:
            self._renode.command(f"adc0 SetChannelVoltage {ADC_CHANNEL} {volts:.4f}")
            self._update(adc=round(float(volts), 4))

    def send_line(self, line):
        if not isinstance(line, str) or len(line) > MAX_LINE or not line.isprintable():
            raise PanelError("Línea no válida.")
        with self._inputs:
            self._log("tx", line + "\n")
            self._uart.sendall(line.encode() + b"\r")

    def reset(self):
        """Reinicia el MCU. Suelta botones y touch, y conserva la tensión del ADC."""
        with self._inputs:
            for name in BUTTONS:
                self.set_button(name, False)
            self.set_touch(False)
            self._log("info", "reset\n")
            self._renode.command("machine Reset")
            self.set_adc(self.state["adc"])


class Handler(BaseHTTPRequestHandler):
    board = None            # los fija serve()
    allowed_hosts = ()

    def log_message(self, *args):
        pass

    def _reply(self, status, body=b"", content_type="application/json"):
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.end_headers()
        self.wfile.write(body)

    def _error(self, status, text):
        self._reply(status, json.dumps({"error": text}).encode())

    def _is_local(self):
        """Rechaza peticiones que otra página web haga a este servidor."""
        host, origin = self.headers.get("Host"), self.headers.get("Origin")
        return host in self.allowed_hosts and origin in (None, f"http://{host}")

    def do_GET(self):
        if not self._is_local():
            return self._error(403, "Origen no permitido.")
        if self.path == "/events":
            return self._events()
        if self.path not in FILES:
            return self._error(404, "No existe.")
        name, content_type = FILES[self.path]
        self._reply(200, (WEB / name).read_bytes(), content_type)

    def _events(self):
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        client = self.board.subscribe()
        try:
            while self.board.is_subscribed(client):
                try:
                    data = f"data: {json.dumps(client.get(timeout=5))}\n\n"
                except queue.Empty:
                    data = ": sigue vivo\n\n"
                self.wfile.write(data.encode())
                self.wfile.flush()
        except OSError:
            pass                            # se cerró la pestaña
        finally:
            self.board.unsubscribe(client)

    def do_POST(self):
        if not self._is_local() or self.headers.get("Content-Type") != "application/json":
            return self._error(403, "Origen no permitido.")
        actions = {
            "/api/button": lambda d: self.board.set_button(d.get("name"), d.get("pressed")),
            "/api/touch": lambda d: self.board.set_touch(d.get("touched")),
            "/api/adc": lambda d: self.board.set_adc(d.get("volts")),
            "/api/console": lambda d: self.board.send_line(d.get("line")),
            "/api/reset": lambda d: self.board.reset(),
        }
        if self.path not in actions:
            return self._error(404, "No existe.")
        try:
            length = int(self.headers.get("Content-Length") or 0)
            if not 0 <= length <= 4096:
                raise ValueError
            data = json.loads(self.rfile.read(length))
            if not isinstance(data, dict):
                raise ValueError
        except ValueError:
            return self._error(400, "Petición no válida.")
        try:
            actions[self.path](data)
        except PanelError as error:
            return self._error(400, str(error))
        except (OSError, xmlrpc.client.Error):
            return self._error(503, "El simulador no responde.")
        self._reply(200, b"{}")


class Server(ThreadingHTTPServer):
    daemon_threads = True
    # En Windows, SO_REUSEADDR dejaría abrir dos paneles en el mismo puerto.
    allow_reuse_address = os.name != "nt"

    def handle_error(self, request, client_address):
        if not isinstance(sys.exc_info()[1], ConnectionError):
            super().handle_error(request, client_address)


def serve(board, port):
    """Empieza a servir el panel en segundo plano y devuelve el servidor."""
    server = Server(("127.0.0.1", port), Handler)
    port = server.server_address[1]
    server.RequestHandlerClass = type("BoardHandler", (Handler,), {
        "board": board, "allowed_hosts": (f"localhost:{port}", f"127.0.0.1:{port}")})
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


def main():
    parser = argparse.ArgumentParser(description="Panel web de la FRDM-MCXN947 simulada.")
    parser.add_argument("elf", type=Path, help="firmware a simular")
    parser.add_argument("--port", type=int, default=8947, help="puerto de la página (8947)")
    parser.add_argument("--renode", help="carpeta o ejecutable de Renode")
    parser.add_argument("--no-browser", action="store_true", help="no abrir el navegador")
    args = parser.parse_args()

    def stop(*_):
        raise KeyboardInterrupt
    signal.signal(signal.SIGTERM, stop)
    if hasattr(signal, "SIGHUP"):           # se cerró la terminal (Linux)
        signal.signal(signal.SIGHUP, stop)

    renode = board = None
    try:
        if not args.elf.is_file():
            raise PanelError(f"No existe '{args.elf}'. Compila primero el firmware.")
        exe = find_renode(args.renode)
        # Antes que Renode, para avisar enseguida si el puerto está ocupado.
        with socket.socket() as probe:
            if probe.connect_ex(("127.0.0.1", args.port)) == 0:
                raise PanelError(f"El puerto {args.port} está ocupado (¿otro panel abierto?). Usa --port.")
        print("Arrancando Renode...", flush=True)
        renode = Renode(exe)
        board = Board(renode, args.elf)
        url = f"http://localhost:{serve(board, args.port).server_address[1]}"
        print(f"Panel listo en {url}  (Ctrl+C para cerrar)", flush=True)
        if not args.no_browser:
            webbrowser.open(url)
        while not board.closed.wait(0.5):
            pass
        time.sleep(0.5)                     # que la página alcance a saberlo
        return 1
    except KeyboardInterrupt:
        return 0
    except (PanelError, OSError) as error:
        print(f"Error: {error}", file=sys.stderr)
        return 1
    finally:
        if board:
            board.closed.set()
        if renode:
            renode.close()


if __name__ == "__main__":
    sys.exit(main())
