"""Setup of the hardware of the DUTs from a client: which USB-SD-Mux, relay line and serial adapter each DUT uses.

The changes go to the configuration files of the DUTs, which the server reads at start: it restarts to use
them. Only hardware settings can be changed, not the commands that a DUT can be configured to run.
"""

from __future__ import annotations

import configparser
import glob
import logging
import os
import re
import termios
import threading

from . import config, gpio
from .board import claims
from .console import find_serial_ports
from .errors import BadRequest, Conflict, NotFound, Unavailable
from .sdmux import find_muxes

log = logging.getLogger(__name__)

RESTART_DELAY = 1.0  # seconds, for the answer to reach the client first
COMMENT = ("#", ";")


def _choice(*values):
    def check(value):
        if value not in values:
            raise BadRequest("must be one of: " + ", ".join(v or "(empty)" for v in values))
        return value
    return check


def _pattern(regex, what, empty=False):
    def check(value):
        if (empty and value == "") or re.fullmatch(regex, value):
            return value
        raise BadRequest("is not %s" % what)
    return check


def _device(value):
    if value in ("auto", "none"):
        return value
    if re.fullmatch(r"/dev/[A-Za-z0-9_.:+/-]+", value) and ".." not in value.split("/"):
        return value
    raise BadRequest("must be auto, none, or a path under /dev")


def _baudrate(value):
    if value.isdigit() and int(value) > 0 and getattr(termios, "B" + value, None) is not None:
        return value
    raise BadRequest("is not a baud rate that the board supports")


def _port(value):
    if value.isdigit() and 0 < int(value) < 65536:
        return value
    raise BadRequest("is not a TCP port")


# The settings that a client may change. Anything else, like on_command, stays in the files.
SETTINGS = {
    ("sdmux", "serial"): _pattern(r"[A-Za-z0-9_.-]{1,64}", "a USB serial number, or none", empty=True),
    ("power", "backend"): _choice("gpio", "sdmux", "relaynet", "none"),
    ("power", "line"): _pattern(r"[A-Za-z0-9_.:+-]{1,64}", "a GPIO line name or number"),
    ("power", "chip"): _pattern(r"(/dev/)?gpiochip[0-9]+", "a GPIO chip like gpiochip0", empty=True),
    ("power", "active_low"): _choice("yes", "no"),
    ("power", "sdmux_gpio"): _choice("0", "1"),
    ("power", "relaynet_host"): _pattern(r"[A-Za-z0-9.-]{1,253}", "a host name or IP address", empty=True),
    ("power", "relaynet_port"): _port,
    ("power", "relaynet_relay"): _choice(*"12345678"),
    ("power", "relaynet_protocol"): _choice("tcp", "http"),
    ("console", "device"): _device,
    ("console", "baudrate"): _baudrate,
}


def dut_files(directory):
    """Return {name: path} of the DUT files of a configuration directory."""
    found = {}
    for path in sorted(glob.glob(os.path.join(directory, "*.ini"))):
        if os.path.basename(path) == config.SERVER_FILE:
            continue
        name = os.path.splitext(os.path.basename(path))[0]
        try:
            own = configparser.ConfigParser(interpolation=None)
            with open(path) as f:
                own.read_file(f)
            if own.has_option("server", "name"):
                name = own.get("server", "name")
        except (OSError, configparser.Error):
            pass
        found[name] = path
    return found


def edit_ini(text, changes):
    """Return text with the settings of changes ({(section, key): value}) set. Comments and the rest stay."""
    lines = text.splitlines()
    for (section, key), value in changes.items():
        header = None
        for i, line in enumerate(lines):
            s = line.strip()
            if s.startswith("[") and s.endswith("]") and s[1:-1].strip() == section:
                header = i
                break
        new = "%s = %s" % (key, value)
        if header is None:
            if lines and lines[-1].strip():
                lines.append("")
            lines += ["[%s]" % section, new]
            continue
        end = len(lines)
        for i in range(header + 1, len(lines)):
            s = lines[i].strip()
            if s.startswith("[") and s.endswith("]"):
                end = i
                break
        for i in range(header + 1, end):
            s = lines[i].strip()
            if not s.startswith(COMMENT) and re.match(r"%s\s*[=:]" % re.escape(key), s, re.I):
                lines[i] = new
                break
        else:
            at = end
            while at > header + 1 and not lines[at - 1].strip():
                at -= 1
            lines.insert(at, new)
    return "\n".join(lines) + "\n"


def hardware():
    """The hardware that the board sees: USB-SD-Mux, serial ports, and GPIO lines that have a name."""
    chips = []
    for path in gpio.chips():
        try:
            label, count = gpio.chip_info(path)[1:]
            names = gpio.line_names(path)
        except OSError:
            continue
        chips.append({"chip": os.path.basename(path), "label": label, "lines": count,
                      "named": [{"offset": i, "name": n} for i, n in enumerate(names) if n]})
    return {"sdmux": [{"serial": m["serial"], "model": m["model"]} for m in find_muxes()],
            "serial_ports": find_serial_ports(), "gpio": chips}


def fake_hardware():
    """What a simulated board sees: three of each."""
    return {"sdmux": [{"serial": "FAKE%04d" % i, "model": "fast"} for i in (1, 2, 3)],
            "serial_ports": ["/dev/serial/by-id/usb-fake-%d" % i for i in (1, 2, 3)],
            "gpio": [{"chip": "gpiochip0", "label": "fake", "lines": 28,
                      "named": [{"offset": i, "name": "GPIO%d" % i} for i in (17, 22, 27)]}]}


def settings_of(cfg):
    """The hardware settings of a DUT, from its configuration."""
    return {s: {k: cfg[s].get(k) for (sec, k) in SETTINGS if sec == s} for s in ("sdmux", "power", "console")}


def conflicts(cfgs):
    """Return {(hardware, names)} for hardware that several DUTs use. cfgs: {name: configuration}."""
    used = {}
    for name, cfg in cfgs.items():
        for claim in claims(cfg):
            used.setdefault(claim, []).append(name)
    return {(claim, tuple(names)) for claim, names in used.items() if len(names) > 1}


class Setup:
    """The setup of a board whose DUTs are configured in a directory.

    units: the DUTs of the server. restart: called a moment after a change is kept, to start again with it;
    None when the server cannot do that. discover: returns the hardware that the board sees.
    """

    def __init__(self, directory, units, enabled, restart=None, discover=hardware, reason=""):
        self.directory = directory
        self.units = units
        self.enabled = bool(enabled and directory)
        self.restart = restart
        self.discover = discover
        self.reason = reason or ("" if self.enabled else "setup is off ([setup] enabled = no in server.ini)")
        self._lock = threading.Lock()

    def status(self):
        if not self.enabled:
            return {"enabled": False, "message": self.reason}
        board, duts = config.load_dir(self.directory)
        files = dut_files(self.directory)
        return {"enabled": True, "restart": "auto" if self.restart else "manual", "hardware": self.discover(),
                "duts": [dict(name=name, file=os.path.basename(files.get(name, "")), error=error,
                              **(settings_of(cfg) if cfg else {})) for name, cfg, _, error in duts]}

    def _in_use(self):
        found = []
        for u in self.units:
            if u.error:
                continue
            s = u.sessions.status()
            if s.get("active"):
                found.append("%s (%s)" % (u.name, s.get("client")))
        return found

    def apply(self, request, force=False):
        """Change settings: request is {DUT: {section: {key: value}}}. Return what changed, and what happens next."""
        if not self.enabled:
            raise Unavailable(self.reason, code="setup_off")
        if not isinstance(request, dict) or not request:
            raise BadRequest("duts is required: {DUT: {section: {key: value}}}")
        with self._lock:
            return self._apply(request, force)

    def _apply(self, request, force):
        board, duts = config.load_dir(self.directory)
        files = dut_files(self.directory)
        cfgs = {name: cfg for name, cfg, _, error in duts if cfg}
        before = conflicts(cfgs)
        wanted = {}
        for name, sections in request.items():
            if name not in files or name not in cfgs:
                raise NotFound("no DUT %s with a readable configuration" % name)
            if not isinstance(sections, dict):
                raise BadRequest("%s: expected {section: {key: value}}" % name)
            changes = {}
            for section, keys in sections.items():
                if not isinstance(keys, dict):
                    raise BadRequest("%s.%s: expected {key: value}" % (name, section))
                for key, value in keys.items():
                    check = SETTINGS.get((section, key))
                    if check is None:
                        raise BadRequest("%s.%s.%s cannot be changed here: only hardware settings can" %
                                         (name, section, key))
                    value = "yes" if value is True else "no" if value is False else str(value).strip()
                    try:
                        value = check(value)
                    except BadRequest as e:
                        raise BadRequest("%s.%s.%s %s" % (name, section, key, e.message)) from None
                    if cfgs[name][section].get(key) != value:
                        changes[(section, key)] = value
            if changes:
                wanted[name] = changes
        if not wanted:
            return {"changed": {}, "restart": "none"}
        for name, changes in wanted.items():
            for (section, key), value in changes.items():
                cfgs[name][section][key] = value
        for name in wanted:
            power = cfgs[name]["power"]
            if power["backend"] == "sdmux" and cfgs[name]["sdmux"]["serial"] == "none":
                raise BadRequest("%s: a relay driven through the USB-SD-Mux needs a USB-SD-Mux" % name)
            if power["backend"] == "relaynet" and not power["relaynet_host"]:
                raise BadRequest("%s: a relay of a relay board needs the address of the board" % name)
        new = conflicts(cfgs) - before
        if new:
            claim, names = sorted(new)[0]
            raise Conflict("%s would be used by %s: each DUT needs its own" % (claim, " and ".join(names)),
                           code="hardware_shared")
        busy = self._in_use()
        if busy and not force:
            raise Conflict("In use: %s. Restarting ends their sessions and switches every DUT off." %
                           ", ".join(busy), code="duts_in_use", duts=busy)
        texts = {}
        for name, changes in wanted.items():
            with open(files[name]) as f:
                old = f.read()
            text = edit_ini(old, changes)
            try:
                configparser.ConfigParser(interpolation=None).read_string(text)
            except configparser.Error as e:
                raise BadRequest("%s: the file would not be valid: %s" % (os.path.basename(files[name]), e)) from None
            texts[name] = (old, text)
        written = []
        try:
            for name, (old, text) in texts.items():
                self._write(files[name], old, text)
                written.append(name)
        except OSError as e:
            for name in written:
                self._write(files[name], texts[name][1], texts[name][0], backup=False)
            raise Conflict("cannot write %s: %s" % (self.directory, e.strerror), code="setup_failed") from e
        changed = {name: ["%s.%s" % k for k in changes] for name, changes in wanted.items()}
        log.info("setup changed %s", "; ".join("%s: %s" % (n, ", ".join(c)) for n, c in changed.items()))
        if self.restart:
            threading.Timer(RESTART_DELAY, self.restart).start()
        return {"changed": changed, "restart": "scheduled" if self.restart else "manual"}

    @staticmethod
    def _write(path, old, text, backup=True):
        """Write text through a temporary file, after keeping old as PATH.bak."""
        mode = os.stat(path).st_mode & 0o7777
        if backup:
            with open(path + ".bak", "w") as f:
                f.write(old)
            os.chmod(path + ".bak", mode)
        tmp = path + ".tmp"
        try:
            with open(tmp, "w") as f:
                f.write(text)
                f.flush()
                os.fsync(f.fileno())
            os.chmod(tmp, mode)
            os.replace(tmp, path)
        finally:
            if os.path.exists(tmp):
                os.unlink(tmp)
