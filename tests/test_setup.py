"""Setup of the hardware of the DUTs from a client."""

import contextlib
import io
import os
import shutil
import tempfile
import threading
import time
import unittest
from unittest import mock

import common  # noqa: F401  (sets sys.path)
import booboot
from booboot_server import config, setup
from booboot_server.__main__ import build_units
from booboot_server.api import Server

SERVER_INI = "# the board\n[server]\nweb = no\n\n[setup]\nenabled = yes\n"
DUT_INI = """# DUT %(n)s
[server]
name = %(name)s

[power]
backend = none

[sdmux]
# USB serial number
serial = %(serial)s

[console]
device = none
"""


class SetupTest(unittest.TestCase):
    enabled = True

    def setUp(self):
        self.tmp = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, self.tmp)
        self.conf = os.path.join(self.tmp, "conf")
        os.makedirs(self.conf)
        self.write("server.ini", SERVER_INI if self.enabled else "[server]\nweb = no\n")
        for n, serial in ((1, "FAKE0001"), (2, "FAKE0002"), (3, "none")):
            self.write("dut%d.ini" % n, DUT_INI % {"n": n, "name": "dut%d" % n, "serial": serial})
        board, duts = config.load_dir(self.conf)
        self.units = build_units(duts, os.path.join(self.tmp, "fake"))
        self.restarts = []
        self.setup = setup.Setup(self.conf, self.units, board.getboolean("setup", "enabled"),
                                 lambda: self.restarts.append(1), setup.fake_hardware)
        self.server = Server(("127.0.0.1", 0), self.units, setup=self.setup)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.addCleanup(self.stop)
        self.url = "http://127.0.0.1:%d" % self.server.server_address[1]
        self.c = booboot.Client(self.url)
        patcher = mock.patch.object(setup, "RESTART_DELAY", 0.05)
        patcher.start()
        self.addCleanup(patcher.stop)

    def stop(self):
        self.server.shutdown()
        self.server.server_close()
        for u in self.units:
            if u.dut:
                u.scripts.close()
                u.dut.stop()

    def write(self, name, text):
        with open(os.path.join(self.conf, name), "w") as f:
            f.write(text)

    def read(self, name):
        with open(os.path.join(self.conf, name)) as f:
            return f.read()

    def serials(self):
        return {d["name"]: d["sdmux"]["serial"] for d in self.c.setup()["duts"]}

    def assertError(self, status, code, fn, *args, **kwargs):
        with self.assertRaises(booboot.Error) as e:
            fn(*args, **kwargs)
        self.assertEqual((e.exception.status, e.exception.code), (status, code), e.exception.message)
        return e.exception


class SetupOffTest(SetupTest):
    enabled = False

    def test_off_by_default(self):
        r = self.c.setup()
        self.assertFalse(r["enabled"])
        self.assertIn("[setup] enabled", r["message"])
        self.assertError(503, "setup_off", self.c.setup_change, {"dut1": {"sdmux": {"serial": "none"}}})
        self.assertEqual(self.read("dut1.ini"), DUT_INI % {"n": 1, "name": "dut1", "serial": "FAKE0001"})


class SetupOnTest(SetupTest):
    def test_status(self):
        r = self.c.setup()
        self.assertTrue(r["enabled"])
        self.assertEqual(r["restart"], "auto")
        self.assertEqual([m["serial"] for m in r["hardware"]["sdmux"]], ["FAKE0001", "FAKE0002", "FAKE0003"])
        self.assertEqual(self.serials(), {"dut1": "FAKE0001", "dut2": "FAKE0002", "dut3": "none"})
        dut1 = r["duts"][0]
        self.assertEqual((dut1["file"], dut1["power"]["backend"], dut1["console"]["device"]),
                         ("dut1.ini", "none", "none"))
        self.assertEqual(dut1["console"]["baudrate"], "921600")  # from the defaults

    def test_move_mux(self):
        old = {n: self.read(n) for n in ("dut1.ini", "dut2.ini", "dut3.ini")}
        r = self.c.setup_change({"dut1": {"sdmux": {"serial": "none"}}, "dut3": {"sdmux": {"serial": "FAKE0001"}}})
        self.assertEqual(r, {"changed": {"dut1": ["sdmux.serial"], "dut3": ["sdmux.serial"]},
                             "restart": "scheduled"})
        self.assertEqual(self.serials(), {"dut1": "none", "dut2": "FAKE0002", "dut3": "FAKE0001"})
        # Comments stay, other files are not touched, and the files before are kept.
        self.assertEqual(self.read("dut1.ini"), old["dut1.ini"].replace("= FAKE0001", "= none"))
        self.assertEqual(self.read("dut3.ini"),
                         old["dut3.ini"].replace("= none\n\n[console]", "= FAKE0001\n\n[console]"))
        self.assertEqual(self.read("dut2.ini"), old["dut2.ini"])
        self.assertEqual(self.read("dut1.ini.bak"), old["dut1.ini"])
        self.assertFalse(os.path.exists(os.path.join(self.conf, "dut2.ini.bak")))
        self.assertFalse(any(f.endswith(".tmp") for f in os.listdir(self.conf)))
        deadline = time.monotonic() + 5
        while not self.restarts and time.monotonic() < deadline:
            time.sleep(0.02)
        self.assertEqual(self.restarts, [1])

    def test_no_change(self):
        r = self.c.setup_change({"dut2": {"sdmux": {"serial": "FAKE0002"}}})
        self.assertEqual(r, {"changed": {}, "restart": "none"})
        time.sleep(0.2)
        self.assertEqual(self.restarts, [])

    def test_shared_hardware(self):
        before = self.read("dut2.ini")
        e = self.assertError(409, "hardware_shared", self.c.setup_change,
                             {"dut2": {"sdmux": {"serial": "FAKE0001"}}})
        self.assertIn("USB-SD-Mux FAKE0001", e.message)
        self.assertIn("dut1 and dut2", e.message)
        self.assertEqual(self.read("dut2.ini"), before)
        self.assertFalse(os.path.exists(os.path.join(self.conf, "dut2.ini.bak")))

    def test_only_hardware_settings(self):
        before = self.read("dut1.ini")
        for change, message in (
                ({"dut1": {"power": {"on_command": "reboot"}}}, "cannot be changed here"),
                ({"dut1": {"power": {"backend": "command"}}}, "must be one of"),
                ({"dut1": {"server": {"name": "x"}}}, "cannot be changed here"),
                ({"dut1": {"console": {"baudrate": "12345"}}}, "baud rate"),
                ({"dut1": {"console": {"baudrate": "0"}}}, "baud rate"),
                ({"dut1": {"console": {"device": "/dev/../etc/passwd"}}}, "path under /dev"),
                ({"dut1": {"sdmux": {"serial": "a\nb"}}}, "USB serial number"),
                ({"dut1": {"power": {"line": "GPIO17\n[x]"}}}, "GPIO line"),
                ({"dut1": "none"}, "expected"),
                ({"dut1": {"power": {"backend": "sdmux"}, "sdmux": {"serial": "none"}}}, "needs a USB-SD-Mux"),
                ({"dut1": {"power": {"backend": "relaynet"}}}, "needs the address of the board"),
                ({"dut1": {"power": {"relaynet_port": "70000"}}}, "TCP port"),
                ({"dut1": {"power": {"relaynet_relay": "9"}}}, "must be one of"),
                ({"dut1": {"power": {"relaynet_password": "x"}}}, "cannot be changed here"),
        ):
            e = self.assertError(400, "bad_request", self.c.setup_change, change)
            self.assertIn(message, e.message, change)
        self.assertError(404, "not_found", self.c.setup_change, {"nope": {"sdmux": {"serial": "none"}}})
        self.assertError(400, "bad_request", self.c.request, "PUT", "/setup")
        self.assertEqual(self.read("dut1.ini"), before)
        self.assertEqual(self.restarts, [])

    def test_in_use(self):
        other = booboot.Client(self.url + "/duts/dut2")
        other.open_session("somebody")
        self.addCleanup(other.close_session)
        change = {"dut3": {"sdmux": {"serial": "FAKE0003"}}}
        e = self.assertError(409, "duts_in_use", self.c.setup_change, change)
        self.assertEqual(e.info["duts"], ["dut2 (somebody)"])
        self.assertEqual(self.serials()["dut3"], "none")
        self.assertEqual(self.c.setup_change(change, force=True)["restart"], "scheduled")
        self.assertEqual(self.serials()["dut3"], "FAKE0003")

    def test_other_settings(self):
        self.c.setup_change({"dut1": {
            "power": {"backend": "gpio", "line": "GPIO22", "chip": "gpiochip0", "active_low": True},
            "console": {"device": "none", "baudrate": 115200}}})
        text = self.read("dut1.ini")
        self.assertIn("[power]\nbackend = gpio\nline = GPIO22\nchip = gpiochip0\nactive_low = yes\n", text)
        self.assertIn("[console]\ndevice = none\nbaudrate = 115200\n", text)
        d = self.c.setup()["duts"][0]
        self.assertEqual((d["power"]["line"], d["power"]["active_low"], d["console"]["baudrate"]),
                         ("GPIO22", "yes", "115200"))

    def test_relay_board(self):
        board = {"backend": "relaynet", "relaynet_host": "192.168.1.166", "relaynet_relay": "3"}
        self.c.setup_change({"dut1": {"power": board}})
        self.assertEqual({k: self.c.setup()["duts"][0]["power"][k] for k in board}, board)
        e = self.assertError(409, "hardware_shared", self.c.setup_change, {"dut2": {"power": board}})
        self.assertIn("relay 3 of the relay board 192.168.1.166 would be used by dut1 and dut2", e.message)

    def test_cli(self):
        def cli(*args):
            out = io.StringIO()
            with contextlib.redirect_stdout(out):
                self.assertEqual(booboot.main(["--url", self.url] + list(args)), 0)
            return out.getvalue()
        shown = cli("setup")
        self.assertIn("USB-SD-Mux: FAKE0001 (fast), FAKE0002 (fast), FAKE0003 (fast)", shown)
        self.assertIn("dut3: USB-SD-Mux none, relay none, serial none at 921600 baud", shown)
        done = cli("setup", "dut3.sdmux.serial=FAKE0003")
        self.assertIn("dut3: sdmux.serial", done)
        self.assertIn("The server restarts now", done)
        self.assertEqual(self.serials()["dut3"], "FAKE0003")
        with contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(booboot.main(["--url", self.url, "setup", "dut3.serial=1"]), 1)


class EditIniTest(unittest.TestCase):
    def test_edit(self):
        text = "# top\n[a]\n; x = 1\nx = 1\ny = 2\n\n[b]\nz: 3\n"
        self.assertEqual(setup.edit_ini(text, {("a", "x"): "9", ("b", "z"): "4"}),
                         "# top\n[a]\n; x = 1\nx = 9\ny = 2\n\n[b]\nz = 4\n")
        # A setting that is not there goes at the end of its section, before the blank lines.
        self.assertEqual(setup.edit_ini(text, {("a", "w"): "5"}),
                         "# top\n[a]\n; x = 1\nx = 1\ny = 2\nw = 5\n\n[b]\nz: 3\n")
        # A commented out setting is not the setting, and a section that is not there is added.
        self.assertEqual(setup.edit_ini("[a]\n# w = 1\n", {("a", "w"): "2", ("c", "v"): "3"}),
                         "[a]\n# w = 1\nw = 2\n\n[c]\nv = 3\n")
        self.assertEqual(setup.edit_ini("", {("a", "x"): "1"}), "[a]\nx = 1\n")
        # Setting names are not case sensitive.
        self.assertEqual(setup.edit_ini("[a]\nX = 1\n", {("a", "x"): "2"}), "[a]\nx = 2\n")


if __name__ == "__main__":
    unittest.main()
