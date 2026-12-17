"""Tests del panel web: servidor, Renode y firmware de referencia de punta a punta.

    SIM_ELF_DIR=<carpeta de los .elf> python tests/test_panel.py
"""
import http.client
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "panel"))
import panel  # noqa: E402

ELF_DIR = Path(os.environ["SIM_ELF_DIR"])


class Client:
    """Un navegador mínimo: escucha /events y hace POST a /api."""

    def __init__(self, port):
        self.port = port
        self.state, self.console = {}, ""
        self._changed = threading.Condition()
        self._conn = http.client.HTTPConnection("127.0.0.1", port)
        self._conn.request("GET", "/events")
        self._stream = self._conn.getresponse()
        threading.Thread(target=self._listen, daemon=True).start()

    def _listen(self):
        try:
            for raw in self._stream:
                if not raw.startswith(b"data: "):
                    continue
                message = json.loads(raw[6:])
                with self._changed:
                    self.state = message.get("state", self.state)
                    if message["type"] == "console":
                        self.console += message["text"] if message["kind"] == "rx" else ""
                    elif message["type"] == "hello":
                        self.console = "".join(t for kind, t in message["console"] if kind == "rx")
                    self._changed.notify_all()
        except (OSError, ValueError, AttributeError):
            pass

    def wait(self, condition, what, timeout=10):
        with self._changed:
            if not self._changed.wait_for(lambda: condition(self), timeout):
                raise AssertionError(f"No pasó: {what}\nestado={self.state}\nconsola={self.console!r}")

    def wait_console(self, text):
        self.wait(lambda c: text in c.console, f"'{text}' en la consola")

    def post(self, action, data=None, headers=None):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=10)
        conn.request("POST", f"/api/{action}", json.dumps(data or {}),
                     {"Content-Type": "application/json", **(headers or {})})
        status = conn.getresponse().status
        conn.close()
        return status


class PanelCase(unittest.TestCase):
    elf = None

    @classmethod
    def setUpClass(cls):
        cls.renode = panel.Renode(panel.find_renode())
        cls.addClassCleanup(cls.renode.close)
        cls.board = panel.Board(cls.renode, cls.elf)
        cls.addClassCleanup(cls.board.closed.set)
        cls.server = panel.serve(cls.board, 0)
        cls.addClassCleanup(cls.server.shutdown)
        cls.client = Client(cls.server.server_address[1])


class PeriphDemo(PanelCase):
    elf = ELF_DIR / "periph_demo.elf"

    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.client.wait_console("ready\n")

    def setUp(self):
        self.reset()

    def reset(self):
        self.client.console = ""
        self.assertEqual(self.client.post("reset"), 200)
        self.client.wait_console("ready\n")
        self.client.console = ""

    def line(self, text):
        self.assertEqual(self.client.post("console", {"line": text}), 200)

    def test_consola(self):
        self.line("ping")
        self.client.wait_console("pong\n")

    def test_leds(self):
        for name in ("red", "green", "blue"):
            self.line(f"led {name[0]} 1")
            self.client.wait(lambda c: c.state["leds"][name], f"LED {name} encendido")
            self.line(f"led {name[0]} 0")
            self.client.wait(lambda c: not c.state["leds"][name], f"LED {name} apagado")

    def test_botones(self):
        for name in ("sw2", "sw3"):
            self.assertEqual(self.client.post("button", {"name": name, "pressed": True}), 200)
            self.client.wait_console(f"evt {name}\n")
            self.client.wait(lambda c: c.state["buttons"][name], f"{name} presionado")
        self.line("btn")
        self.client.wait_console("sw2=1 sw3=1\n")
        self.client.post("button", {"name": "sw2", "pressed": False})
        self.line("btn")
        self.client.wait_console("sw2=0 sw3=1\n")

    def test_adc_se_conserva_tras_reset(self):
        self.assertEqual(self.client.post("adc", {"volts": 1.65}), 200)
        self.line("adc 2")
        self.client.wait_console("raw=2048 mv=1650\n")
        self.reset()
        self.line("adc 2")
        self.client.wait_console("raw=2048 mv=1650\n")

    def test_avisa_accesos_sin_reloj(self):
        self.renode.command("syscon WriteDoubleWord 0x240 0x80000")    # apaga GPIO0
        self.line("btn")
        self.client.wait(lambda c: c.state["faults"] and "gpio0" in c.state["lastFault"],
                         "aviso de acceso sin reloj")
        self.reset()
        self.client.wait(lambda c: not c.state["faults"], "aviso retirado tras el reset")

    def test_rechaza_datos_no_validos(self):
        for action, data in [("adc", {"volts": 5}), ("adc", {"volts": "1; quit"}),
                             ("adc", {"volts": float("nan")}), ("adc", {}),
                             ("button", {"name": "sw2 Press; quit", "pressed": True}),
                             ("button", {"name": ["sw2"], "pressed": True}),
                             ("button", {"name": "sw2", "pressed": "si"}),
                             ("touch", {"touched": 1}),
                             ("console", {"line": "a\nb"}), ("console", {"line": 3})]:
            with self.subTest(action=action, data=data):
                self.assertEqual(self.client.post(action, data), 400)
        self.assertEqual(self.client.post("noexiste"), 404)

    def test_rechaza_otras_paginas_web(self):
        for headers in ({"Origin": "http://example.com"}, {"Host": "example.com"},
                        {"Content-Type": "text/plain"}):
            with self.subTest(headers=headers):
                self.assertEqual(self.client.post("reset", headers=headers), 403)


class Aplicacion(PanelCase):
    """También comprueba que el .elf pueda estar en una ruta con espacios."""

    @classmethod
    def setUpClass(cls):
        folder = tempfile.mkdtemp(prefix="panel con espacios ")
        cls.addClassCleanup(shutil.rmtree, folder, ignore_errors=True)
        cls.elf = Path(shutil.copy(ELF_DIR / "frdm_mcxn947_baremetal.elf", folder))
        super().setUpClass()

    def test_touch_enciende_el_azul(self):
        time.sleep(2)       # secuencia de arranque y calibración del touch
        self.client.wait(lambda c: not any(c.state["leds"].values()), "LEDs apagados")
        self.assertEqual(self.client.post("touch", {"touched": True}), 200)
        self.client.wait(lambda c: c.state["leds"]["blue"] and c.state["touch"], "azul encendido")
        self.client.post("touch", {"touched": False})
        self.client.wait(lambda c: not c.state["leds"]["blue"], "azul apagado")


class Programa(unittest.TestCase):
    """panel.py como lo usa una persona, desde la terminal."""

    def start(self, *args):
        process = subprocess.Popen(
            [sys.executable, "-u", panel.__file__, "--no-browser", *map(str, args)],
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8",
            env={**os.environ, "PYTHONIOENCODING": "utf-8"})
        self.addCleanup(process.stdout.close)
        self.addCleanup(process.wait)
        self.addCleanup(process.kill)
        return process

    def test_avisa_si_no_existe_el_elf(self):
        process = self.start("no_existe.elf")
        self.assertIn("No existe 'no_existe.elf'", process.stdout.read())
        self.assertEqual(process.wait(), 1)

    def test_renode_no_queda_huerfano(self):
        port = panel.free_port()
        process = self.start(ELF_DIR / "periph_demo.elf", "--port", port)
        while "Panel listo" not in (line := process.stdout.readline()):
            self.assertTrue(line, "el panel terminó antes de estar listo")
        if os.name == "nt":
            process.kill()          # a la fuerza, sin que pueda limpiar
        else:
            process.terminate()
        # Renode hereda la salida: solo termina de leerse si también se cerró.
        done = threading.Thread(target=process.stdout.read, daemon=True)
        done.start()
        done.join(10)
        self.assertFalse(done.is_alive(), "Renode sigue abierto")


if __name__ == "__main__":
    unittest.main(verbosity=2)
