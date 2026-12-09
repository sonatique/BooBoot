# Installation from zero

From a blank SD card to the first boot of the DUT. Part A sets up the
Raspberry Pi, part B the desktop computer. Then [First bring-up](bringup.md)
checks each part of the hardware. An agent with a shell on your computer can
also lead you through all of it: give it [agent-setup.md](agent-setup.md).

What you need (which models and why: [hardware.md](hardware.md)):

- A Raspberry Pi with Ethernet (Pi 3 or later recommended), its power supply,
  and a micro SD card of 16 GB or more for its system.
- A relay driver board and a relay for the DUT power.
- A USB-SD-Mux FAST and its USB cable.
- A USB UART adapter at the DUT I/O voltage (3.3 V or 1.8 V).
- An Ethernet network with DHCP and internet access (for the installation and
  the clock).

## A. Raspberry Pi

### 1. Write the system

1. Install Raspberry Pi Imager on a computer (raspberrypi.com/software).
2. Choose the Raspberry Pi model, then the system: "Raspberry Pi OS (other)",
   then "Raspberry Pi OS Lite". 64-bit for Pi 3, 4 and 5; 32-bit for Pi 1, 2
   and Zero.
3. Choose the micro SD card.
4. When Imager offers to customise the system, set:
   - hostname: `booboot` (with several boards: `booboot1`, `booboot2`, ...),
   - user name and password,
   - time zone,
   - SSH on, with password.

   No Wi-Fi: the board uses Ethernet.
5. Write the card, and put it in the Raspberry Pi.

### 2. Wiring

Power off. The pins used, on the pin header of the Raspberry Pi (40 pins, 26
on the first models). Pin 1 is the square pad, at the end of the header away
from the USB ports. Odd pins are on the inner row, even pins on the board
edge (pinout.xyz shows them all).

| Pin | Signal | Use |
|---|---|---|
| 2 | 5 V | relay driver power (5 V driver) |
| 1 | 3.3 V | relay driver power (3.3 V driver) |
| 6 | GND | relay driver ground |
| 11 | GPIO17 | relay driver input (default) |
| 7 | GPIO4 | relay driver input, for a driver that switches on with a low input |

**Relay driver.** Best: a driver that switches on when its input is high, and
works with 3.3 V on its input (a relay module with its trigger jumper on "H",
or a transistor driver). Connect:

- driver power (VCC) to pin 2 (5 V), or to pin 1 (3.3 V) for a 3.3 V driver,
- driver GND to pin 6,
- driver input (IN) to pin 11 (GPIO17).

This is the default configuration: nothing to change. GPIO17 is low while the
Pi boots, so the DUT stays off.

If the driver switches on when its input is low: use pin 7 (GPIO4, high while
the Pi boots) and set `line = GPIO4` and `active_low = yes` in the
configuration (step 5). Some 5 V modules of this kind do not switch fully off
with 3.3 V: [First bring-up](bringup.md) step 3 shows it.

The relay contact goes in series with the DUT power supply. For mains voltage,
use a relay board made and rated for it, in a closed box, and have it wired by
someone qualified.

**USB.** The USB-SD-Mux FAST and the USB UART adapter go into USB ports of the
Pi. Do not connect them to the DUT yet: [First bring-up](bringup.md) does it
step by step.

**Network.** Ethernet cable to the network, then power on the Pi. The first
start takes one or two minutes.

### 3. Log in

From the desktop computer, in a terminal (PowerShell on Windows):

```sh
ssh USER@booboot.local
```

`USER` is the user name set in Imager. If `booboot.local` is not found, find
the address of the Pi in the list of devices of your router (DHCP), and use
`ssh USER@ADDRESS`. Then use this address instead of `booboot.local`
everywhere below.

### 4. Install

On the Pi:

```sh
sudo apt update
sudo apt install -y git
git clone https://github.com/sonatique/BooBoot.git
sudo BooBoot/server/install.sh
booboot --url http://localhost:8080 status
```

`install.sh` installs the server in `/opt/booboot`, the `booboot` command,
and a service that starts at boot. `status` must answer, with the power off.
Errors about the mux or the console are normal while they are not connected.

### 5. Configuration

The configuration of the DUT is `/etc/booboot/dut1.ini`. Each setting is
explained in the file. The defaults fit the wiring above. The ones most often
changed:

- `[power] line` and `active_low`: the relay (step 2),
- `[console] baudrate`: the DUT serial speed (921600 by default),
- `[server] label`: free text shown with the DUT name, like
  `ZCU102 rev B, bench 3`. Clients can change it later, without a restart.
- `[console] device`: with several USB serial adapters, the path of the right
  one in `/dev/serial/by-id/`.

The settings of the board, for all its DUTs, are in
`/etc/booboot/server.ini`: the port (8080), the web pages, the session times,
and:

- `[scripts] enabled`: lets clients run Python scripts on the board
  ([scripts.md](scripts.md)). Off by default: turn it on only on a trusted
  network.
- `[setup] enabled`: lets clients change which USB-SD-Mux, relay line and
  serial adapter each DUT uses, so that moving a USB-SD-Mux from one DUT to
  another is a few clicks in BooBoot Console ([console.md](console.md), Setup)
  or `booboot setup`, not editing the files. Off by default: turn it on only
  on a trusted network.

```sh
sudo nano /etc/booboot/dut1.ini
sudo systemctl restart booboot
```

A restart switches the DUTs off. Service messages: `journalctl -u booboot -f`
(Ctrl+C to stop), or the BooBoot log in BooBoot Console and on the web page.

### 6. Clock

Most Raspberry Pi models have no clock that runs while they are off (the Pi 5
has one, with a battery): the Pi sets its time from the network. Log file names and the power on and off times shown by the viewers
use it. Check:

```sh
timedatectl
```

It must show the right local time and `System clock synchronized: yes`.
Without internet access, give it a time server of your network: in
`/etc/systemd/timesyncd.conf`, set `NTP=ADDRESS` under `[Time]`, then
`sudo systemctl restart systemd-timesyncd`. Time zone: `sudo raspi-config`,
Localisation Options.

### 7. Hardware checks

Follow [First bring-up](bringup.md) from step 2: it checks the relay, the SD
card and the serial console one by one, then connects the DUT.

## B. Desktop computer

### 1. Web page

Open `http://booboot.local:8080/` in a browser: the DUT console, live, with
nothing to install (see [web.md](web.md)). With several DUTs on the board, it
lists them, with a link to the console of each.

### 2. Command line tool

`booboot.py` needs Python 3.9 or later.

- Windows: install Python from python.org, with "Add python.exe to PATH"
  checked, or run `winget install Python.Python.3.12`.
- Linux and macOS: Python 3 is usually there (`python3 --version`).

Get the file, from the repository clone, or directly:
`https://raw.githubusercontent.com/sonatique/BooBoot/main/client/booboot.py`

```sh
python3 booboot.py status          # Windows: python booboot.py status
```

The server address is `http://booboot.local:8080` by default. For another
one, give `--url`, or set it once:

- Windows: `setx BOOBOOT_URL http://ADDRESS:8080` (for new terminals),
- Linux and macOS: `export BOOBOOT_URL=http://ADDRESS:8080` in `~/.bashrc`
  or `~/.zshrc`.

To type `booboot` instead of `python3 booboot.py`:

- Linux and macOS: `chmod +x booboot.py` and copy it as `booboot` into a
  folder of the `PATH`, like `~/.local/bin`.
- Windows: next to `booboot.py`, create `booboot.cmd` with this line, and add
  the folder to the `PATH`:

  ```bat
  @python "%~dp0booboot.py" %*
  ```

Then `booboot --help` lists the commands.

### 3. BooBoot Console (optional)

A desktop program to watch the console, with log files on the desktop (see
[console.md](console.md)). From the latest release,
`https://github.com/sonatique/BooBoot/releases/latest`, download `BooBootConsole-win-x64.exe` (Windows),
`BooBootConsole-linux-x64` (Linux), or `BooBootConsole-osx-arm64.zip` (macOS,
Apple Silicon) or `BooBootConsole-osx-x64.zip` (macOS, Intel), and run it.
On ARM, take `BooBootConsole-win-arm64.exe` (Windows) or
`BooBootConsole-linux-arm64` (Linux, like a Raspberry Pi with a 64-bit
system). It is one file, or one app, with nothing else to install.

- Windows may warn that the program is not signed: "More info", then "Run
  anyway".
- Linux: `chmod +x BooBootConsole-linux-x64` first.
- macOS: open the zip and move "BooBoot Console" to Applications. It is not
  signed by Apple: the first time, macOS does not open it. Then in System
  Settings, Privacy & Security, click "Open Anyway".

### 4. MCP clients (optional)

To let an MCP client use the DUT through tools, add the MCP server of
`booboot.py` to its configuration: see [mcp.md](mcp.md).

## Later

**Update.** On the Pi, the configuration is kept:

```sh
cd ~/BooBoot && git pull && sudo server/install.sh
```

It restarts the service, which switches the DUTs off. New features that are
off by default stay off, like scripts ([scripts.md](scripts.md)). An agent can
do all this, with the tools on your computer: point it to
[agent-update.md](agent-update.md).

From a version before 0.5, each DUT had its own service, `booboot@NAME`, and
its own port. The update replaces them with the one service `booboot`, and
creates `/etc/booboot/server.ini` with the address and port of the first DUT
(`dut1`), which keeps its address. The other DUTs keep their port, like
`http://booboot.local:8081`, and also get the address
`http://booboot.local:8080/duts/NAME`.

**A second DUT on the same Pi.** Connect its relay driver to another GPIO
line, its mux and its UART adapter, then:

```sh
sudo ~/BooBoot/server/install.sh dut2
```

It creates `/etc/booboot/dut2.ini` and restarts the service. Set another
relay `line` in it. With two muxes and two UART adapters, each DUT file must
also name its own: `serial` in `[sdmux]` (from `sudo booboot-server --probe`)
and `device` in `[console]` (a `/dev/serial/by-id/` path), in both `dut1.ini`
and `dut2.ini`. A DUT that uses the hardware of another one does not start:
`booboot duts` and the service messages say why. Then
`sudo systemctl restart booboot`.

Clients use `http://booboot.local:8080/duts/dut2` for the second DUT, or
`booboot --dut dut2`. The web page `http://booboot.local:8080/` lists the
DUTs, and BooBoot Console shows a tab for each, or all of them at once.

**A DUT with some parts only.** A DUT can go without a relay, a USB-SD-Mux or
a serial console, in any combination: in its file, set `backend = none` in
`[power]`, `serial = none` in `[sdmux]`, or `device = none` in `[console]`.
For example, to only show the console of a DUT that is powered and loaded by
other means, set the first two. The status of the DUT lists the parts it has
(`hardware`). Without a relay, the viewers show no power button, and
`booboot power` only records the state, like for a switch made by hand.
Without a USB-SD-Mux, the SD card calls answer that the DUT has none.
`booboot deploy` and `booboot boottime` stop before switching anything when a
part they need is missing.

**Remove.**

```sh
sudo systemctl disable --now booboot
sudo rm -rf /opt/booboot /etc/booboot /var/log/booboot /var/lib/booboot /usr/local/bin/booboot \
    /usr/local/bin/booboot-server /etc/systemd/system/booboot.service /etc/udev/rules.d/99-booboot.rules \
    /etc/modules-load.d/booboot.conf
sudo systemctl daemon-reload
sudo userdel booboot-script
```

**From home or another site.** Through a VPN, `booboot.local` is not found:
use `booboot` or the address of the board. See [remote.md](remote.md).

**Security.** The service runs as root and has no password: keep it on a
trusted network, never reachable from the internet.
