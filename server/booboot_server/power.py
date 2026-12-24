"""Power switch backends. Each has set(on) and close()."""

from __future__ import annotations

import base64
import re
import socket
import subprocess
import time
import urllib.error
import urllib.request

from . import gpio
from .errors import HardwareError, Unavailable


class GpioPower:
    """Relay driven by a GPIO line of the board."""

    name = "gpio"

    def __init__(self, line, chip="", active_low=False):
        self._spec = (line, chip)
        self._active_low = active_low
        self._line = None

    def set(self, on):
        try:
            if self._line is None:
                chip, offset = gpio.find_line(*self._spec)
                self._line = gpio.OutputLine(chip, offset, self._active_low, on)
            else:
                self._line.set(on)
        except (gpio.GpioError, OSError) as e:
            raise HardwareError("GPIO: %s" % e) from e

    def close(self):
        if self._line:
            self._line.close()
            self._line = None


class SdmuxGpioPower:
    """Relay driven by GPIO 0 or 1 of a USB-SD-Mux FAST (open drain)."""

    name = "sdmux"

    def __init__(self, mux, index=0, active_low=False):
        self._mux = mux
        self._index = index
        self._active_low = active_low

    def set(self, on):
        self._mux.set_gpio(self._index, on != self._active_low)

    def close(self):
        pass


class CommandPower:
    """Power switched by shell commands."""

    name = "command"

    def __init__(self, on_command, off_command):
        self._commands = {True: on_command, False: off_command}

    def set(self, on):
        cmd = self._commands[bool(on)]
        if not cmd:
            raise Unavailable("no %s_command set in [power]" % ("on" if on else "off"))
        try:
            p = subprocess.run(cmd, shell=True, capture_output=True, text=True, timeout=30)
        except subprocess.TimeoutExpired as e:
            raise HardwareError("power command timed out: %s" % cmd) from e
        if p.returncode != 0:
            raise HardwareError("power command failed (%d): %s" % (p.returncode, p.stderr.strip()))

    def close(self):
        pass


class RelayNetPower:
    """One relay of an Ethernet relay board, like the IOTZone RELAY-NET V5 (ZMRN0808) with 8 relays.

    tcp: "setr=" with a mask on port 1234, which leaves the other relays as they are. http: relay.cgi and
    state.cgi, with a login. Either way, the state of the board must show the relay switched.
    """

    name = "relaynet"
    RELAYS = 8

    def __init__(self, host, relay, port=1234, protocol="tcp", user="admin", password="12345678", timeout=5.0):
        if not host:
            raise ValueError("the power backend relaynet needs relaynet_host in [power]")
        if not 1 <= relay <= self.RELAYS:
            raise ValueError("relaynet_relay must be between 1 and %d" % self.RELAYS)
        if protocol not in ("tcp", "http"):
            raise ValueError("relaynet_protocol must be tcp or http")
        self.host, self.relay, self.port, self.protocol = host, relay, port, protocol
        self._auth = "Basic " + base64.b64encode(("%s:%s" % (user, password)).encode()).decode()
        self._timeout = timeout
        # The board is on the local network: no proxy.
        self._opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def set(self, on):
        try:
            output = self._tcp(on) if self.protocol == "tcp" else self._http(on)
        except urllib.error.HTTPError as e:
            raise HardwareError("relay board %s: HTTP %d %s%s" % (
                self.host, e.code, e.reason, ": check relaynet_user and relaynet_password" if e.code == 401 else ""
            )) from e
        except (OSError, urllib.error.URLError) as e:
            raise HardwareError("relay board %s: %s" % (self.host, getattr(e, "reason", e))) from e
        want = "1" if on else "0"
        if len(output) < self.relay or output[self.relay - 1] != want:
            raise HardwareError("relay board %s: relay %d did not switch %s (relays: %s)" %
                                (self.host, self.relay, "on" if on else "off", output or "no state"))

    @staticmethod
    def _output(text):
        """The relay states of an answer of the board, like "10000000", relay 1 first."""
        m = re.search(r'"output"\s*:\s*"([01]+)"', text)
        return m.group(1) if m else ""

    def _tcp(self, on):
        mask = "x" * (self.relay - 1) + ("1" if on else "0") + "x" * (self.RELAYS - self.relay)
        with socket.create_connection((self.host, self.port), timeout=self._timeout) as s:
            s.sendall(("setr=%s\r\n" % mask).encode())
            data = b""
            deadline = time.monotonic() + self._timeout
            # The answer is one JSON object.
            while b"}" not in data and time.monotonic() < deadline:
                chunk = s.recv(1024)
                if not chunk:
                    break
                data += chunk
        return self._output(data.decode("utf-8", "replace"))

    def _get(self, path):
        req = urllib.request.Request("http://%s%s" % (self.host, path), headers={"Authorization": self._auth})
        with self._opener.open(req, timeout=self._timeout) as resp:
            return resp.read(65536).decode("utf-8", "replace")

    def _http(self, on):
        word = "on" if on else "off"
        self._get("/relay.cgi?relay%s%d=%s" % (word, self.relay, word))
        return self._output(self._get("/state.cgi"))

    def close(self):
        pass


class NoPower:
    """No relay: only keeps track of the requested state, like to mark a switch made by hand."""

    name = "none"
    present = False

    def __init__(self, on_change=None):
        self._on_change = on_change

    def set(self, on):
        if self._on_change:
            self._on_change(on)

    def close(self):
        pass
