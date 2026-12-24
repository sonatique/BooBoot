"""Relays of an Ethernet relay board, like the IOTZone RELAY-NET V5, simulated."""

import base64
import shutil
import socket
import socketserver
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlsplit

import common  # noqa: F401  (sets sys.path)
from booboot_server import config
from booboot_server.__main__ import build_units
from booboot_server.errors import HardwareError
from booboot_server.power import RelayNetPower


class Board:
    """The relays of a simulated board, and the commands it got."""

    def __init__(self):
        self.output = list("00000000")
        self.commands = []
        self.stuck = False

    def answer(self, cmd):
        return ('{"cmd":"%s","output":"%s","input":"00000000","sn":"v5fake"}' % (cmd, "".join(self.output))).encode()

    def setr(self, mask):
        for i, c in enumerate(mask):
            if c in "01" and not self.stuck:
                self.output[i] = c


class Tcp(socketserver.StreamRequestHandler):
    def handle(self):
        line = self.rfile.readline()
        board = self.server.board
        board.commands.append(line)
        text = line.decode().strip()
        if text.startswith("setr="):
            board.setr(text[5:])
            self.wfile.write(board.answer("setr"))
        elif text == "state=?":
            self.wfile.write(board.answer("state"))


class Http(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        board = self.server.board
        if self.headers.get("Authorization") != "Basic " + base64.b64encode(b"admin:secret").decode():
            self.send_response(401)
            self.end_headers()
            return
        url = urlsplit(self.path)
        board.commands.append(self.path)
        for key in parse_qs(url.query):
            if key.startswith("relayon"):
                board.setr("x" * (int(key[7:]) - 1) + "1")
            elif key.startswith("relayoff"):
                board.setr("x" * (int(key[8:]) - 1) + "0")
        data = board.answer("state") if url.path == "/state.cgi" else b"<html>ok</html>"
        self.send_response(200)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


class RelayNetTest(unittest.TestCase):
    def setUp(self):
        self.board = Board()
        tcp = socketserver.ThreadingTCPServer(("127.0.0.1", 0), Tcp)
        http = ThreadingHTTPServer(("127.0.0.1", 0), Http)
        for server in (tcp, http):
            server.daemon_threads = True
            server.board = self.board
            threading.Thread(target=server.serve_forever, daemon=True).start()
            self.addCleanup(server.server_close)
            self.addCleanup(server.shutdown)
        self.tcp_port = tcp.server_address[1]
        self.http_host = "127.0.0.1:%d" % http.server_address[1]

    def test_tcp(self):
        relay = RelayNetPower("127.0.0.1", 3, self.tcp_port)
        self.board.output[0] = "1"
        relay.set(True)
        self.assertEqual("".join(self.board.output), "10100000")  # the other relays are left as they are
        relay.set(False)
        self.assertEqual("".join(self.board.output), "10000000")
        self.assertEqual(self.board.commands, [b"setr=xx1xxxxx\r\n", b"setr=xx0xxxxx\r\n"])

    def test_not_switched(self):
        self.board.stuck = True
        with self.assertRaises(HardwareError) as e:
            RelayNetPower("127.0.0.1", 8, self.tcp_port).set(True)
        self.assertIn("relay 8 did not switch on (relays: 00000000)", e.exception.message)

    def test_unreachable(self):
        free = socket.socket()
        free.bind(("127.0.0.1", 0))
        port = free.getsockname()[1]
        free.close()
        with self.assertRaises(HardwareError) as e:
            RelayNetPower("127.0.0.1", 1, port, timeout=1).set(True)
        self.assertTrue(e.exception.message.startswith("relay board 127.0.0.1: "), e.exception.message)

    def test_http(self):
        relay = RelayNetPower(self.http_host, 2, protocol="http", user="admin", password="secret")
        relay.set(True)
        self.assertEqual("".join(self.board.output), "01000000")
        relay.set(False)
        self.assertEqual(self.board.commands, ["/relay.cgi?relayon2=on", "/state.cgi", "/relay.cgi?relayoff2=off",
                                               "/state.cgi"])
        with self.assertRaises(HardwareError) as e:
            RelayNetPower(self.http_host, 2, protocol="http", user="admin", password="wrong").set(True)
        self.assertIn("HTTP 401 Unauthorized: check relaynet_user and relaynet_password", e.exception.message)

    def test_settings(self):
        for bad, message in ((("", 1), "needs relaynet_host"), (("board", 9), "between 1 and 8")):
            with self.assertRaises(ValueError) as e:
                RelayNetPower(*bad)
            self.assertIn(message, str(e.exception))
        with self.assertRaises(ValueError):
            RelayNetPower("board", 1, protocol="udp")

    def test_one_relay_per_dut(self):
        tmp = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, tmp)

        def cfg(name, relay):
            c = config.load(None)
            c["server"].update(name=name, run_dir="/nonexistent/{name}", log_dir=tmp + "/{name}")
            c["power"].update(backend="relaynet", relaynet_host="10.0.0.5", relaynet_relay=relay)
            c["sdmux"]["serial"] = "none"
            c["console"]["device"] = "none"
            return name, c, None, ""
        units = build_units([cfg("a", "1"), cfg("b", "2"), cfg("c", "1")])
        for u in units:
            if u.dut:
                self.addCleanup(u.dut.console.stop)
        self.assertEqual({u.name: u.error for u in units}, {
            "a": "", "b": "",
            "c": "uses the same relay 1 of the relay board 10.0.0.5 as a: each DUT needs its own"})


if __name__ == "__main__":
    unittest.main()
