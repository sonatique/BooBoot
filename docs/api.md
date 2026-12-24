# BooBoot HTTP API

Base URL of a DUT: `http://HOST:PORT/api/v1` (default port 8080). A board can
serve several DUTs: then each one is at `http://HOST:PORT/duts/NAME/api/v1`
(see [DUTs of the board](#duts-of-the-board)). The paths below are relative to
the base URL of a DUT.

## Conventions

- **Parameters** can be sent as a JSON object body, as a query string, or as a
  form body. Names are the same. `true`/`false`, `1`/`0` and `yes`/`no` all
  work for booleans.
- **Uploads** (image, files) send the data as the request body, with
  `Content-Length` or chunked transfer encoding. Their parameters go in the
  query string.
- **Session**: all endpoints except `GET /status`, `POST /session`,
  `GET /console`, `GET /console/stream`, `GET /logs` and `GET /scripts` need
  the header `Authorization: Bearer TOKEN`. Reading the console needs no
  session, so viewers do not stop other clients. With a valid token,
  `GET /console` also keeps the session alive.
- **Answers** are JSON objects, except file and raw console downloads.
- **Errors** have an HTTP status and a JSON body:
  `{"error": "code", "message": "text", ...}`.

| Status | error | When |
|---|---|---|
| 400 | `bad_request` | Bad parameter, bad regex, bad image data |
| 401 | `no_session` | No session, or it expired: open one |
| 404 | `not_found` | Unknown endpoint, file, partition or DUT |
| 405 | `method_not_allowed` | Wrong HTTP method |
| 409 | `power_on` | The operation needs the power off |
| 409 | `operation_in_progress` | Another hardware operation runs (`operation` says which) |
| 409 | `script_running`, `script_ended` | A script runs already; the script to stop has ended |
| 409 | `power_switched` | The power was switched before a match of `expect` or `run`: the output after it is from another boot (`switch` says when) |
| 423 | `busy` | Another client has the session (`session` says who, and when it expires) |
| 500 | `hardware_error` | Relay, mux, card or serial port problem |
| 503 | `unavailable` | Hardware missing or not configured |
| 503 | `no_sdmux`, `no_console` | The DUT has no USB-SD-Mux, or no serial console (`none` in its configuration) |
| 503 | `scripts_off` | Scripts are off on this unit |
| 503 | `dut_unavailable` | The DUT could not start, like with hardware of another DUT (`message` says why) |

Some calls last long (image writes, `expect`, `run`): set the client timeout
accordingly.

## DUTs of the board

One server serves all the DUTs of a board, each with its own power, SD card,
console, session and scripts. DUT NAME is at `http://HOST:PORT/duts/NAME/api/v1`,
and its web page at `http://HOST:PORT/duts/NAME/`. The first DUT, the first
configuration file by name, is also at `http://HOST:PORT/api/v1`, as on a board
with one DUT. A DUT whose configuration sets its own port is also at
`http://HOST:OWNPORT/api/v1`.

### GET /duts

No session needed. The DUTs of the board, in order, with their state. The
same at the base URL of each DUT.

```json
{
  "duts": [
    {"name": "dut1", "url": "/duts/dut1", "label": "ZCU102 rev B", "hardware": ["power", "sd", "console"],
     "power": "on", "console": true, "operation": null,
     "session": {"active": true, "client": "me@desk", "...": "..."}, "script": null},
    {"name": "dut2", "url": "/duts/dut2",
     "error": "uses the same USB-SD-Mux m1 as dut1: each DUT needs its own"}
  ]
}
```

`url`: the path of the DUT on the board. `hardware`, `session` and `script`: as in
`GET /status`. `error`: the DUT could not start. Its calls then answer 503
`dut_unavailable`, saying why, and the other DUTs work.

## The board

No session needed. The same at the base URL of each DUT.

### GET /board/log

The BooBoot log: the messages of the server, one per line with its time, as
`journalctl -u booboot` shows them, the last 1 MB kept in memory. They are
the changes (sessions, power, SD card, console commands of clients, scripts)
and the problems (a serial adapter or USB-SD-Mux not found, a DUT that did not
start). Successful reads are not in it. Parameters and answer as for
`GET /console`; `since` defaults to the start.

### GET /board/log/stream

The BooBoot log as it grows, as `GET /console/stream` sends a console: a
`hello` with the name `BooBoot log`, then `output` and `ping`.

### GET /board/activity

The load of the board, measured every second:

```json
{"cpu": 12.5, "traffic": {"in": 1234, "out": 56789}, "temperature": 48.2,
 "disk": {"total": 31254904832, "free": 22906503168},
 "pi": {"now": ["under-voltage"], "seen": {"under-voltage": 1762937000.5, "throttled": null}},
 "interval": 1.0}
```

`cpu`: percent of the time of all cores busy. `traffic`: bytes per second
received (`in`) and sent (`out`) on the network interfaces of the board, for
all clients. `temperature`: degrees Celsius of the processor, `null` when the
board does not give it. `disk`: bytes in all (`total`) and still free for
files (`free`) on the file system of the board, `/`. `cpu` and `traffic` are
`null` for the first second.

`pi`: on a Raspberry Pi, the conditions that its firmware reports:
`under-voltage` (the power supply or its cable is too weak), `frequency
capped`, `throttled` and `soft temperature limit`. `now` lists those seen in
the last 10 s, `seen` gives when each was last seen, in Unix time, `null` for
before the server started. `pi` is `null` on another board. The BooBoot log
has a line when one comes and when it goes.

### GET /setup and PUT /setup

Which USB-SD-Mux, relay line and serial adapter each DUT uses, and a way to
change it, for a client like BooBoot Console that moves hardware from one DUT
to another. Off by default: the server needs `[setup] enabled = yes` in
`server.ini`, as anyone who reaches the port can then change them. No session
is needed. The server must be started with a configuration directory.

`GET /setup` answers `{"enabled": false, "message": "..."}` while it is off,
else:

```json
{"enabled": true, "restart": "auto",
 "hardware": {"sdmux": [{"serial": "000123", "model": "fast"}],
              "serial_ports": ["/dev/serial/by-id/usb-FTDI-if00-port0"],
              "gpio": [{"chip": "gpiochip0", "label": "pinctrl-bcm2711", "lines": 58,
                        "named": [{"offset": 17, "name": "GPIO17"}]}]},
 "duts": [{"name": "dut1", "file": "dut1.ini", "error": "",
           "sdmux": {"serial": "000123"},
           "power": {"backend": "gpio", "line": "GPIO17", "chip": "", "active_low": "no", "sdmux_gpio": "0",
                     "relaynet_host": "", "relaynet_port": "1234", "relaynet_relay": "1", "relaynet_protocol": "tcp"},
           "console": {"device": "auto", "baudrate": "921600"}}]}
```

`restart` is `auto` when the server restarts by itself after a change
(started by systemd), else `manual`. The settings of a DUT are those that it
uses, from its file, `server.ini` and the defaults.

`PUT /setup` changes settings: `duts` is `{DUT: {section: {setting: value}}}`,
and `force` lets it go on while a DUT has a session.

```json
{"duts": {"dut1": {"sdmux": {"serial": "none"}}, "dut3": {"sdmux": {"serial": "000123"}}}}
```

Only `sdmux.serial`, `power.backend` (`gpio`, `sdmux`, `relaynet` or
`none`), `power.line`, `power.chip`, `power.active_low`, `power.sdmux_gpio`,
`power.relaynet_host`, `power.relaynet_relay`, `power.relaynet_port`,
`power.relaynet_protocol`,
`console.device` and `console.baudrate` can be changed: commands to run stay
in the files. All changes are checked first, together: a USB-SD-Mux, relay
line or serial adapter that two DUTs would then share is refused (409
`hardware_shared`), so moving one is one request that sets it free on its DUT
and takes it on the other. While a DUT has a session, the answer is 409
`duts_in_use`, with `duts`, unless `force` is set. The answer is
`{"changed": {"dut3": ["sdmux.serial"]}, "restart": "scheduled"}`: the
changes are in the files of the DUTs, which the previous contents kept as
`NAME.ini.bak`, and the server restarts a second later, which switches every
DUT off and ends all sessions. `restart` is `manual` when the server cannot
restart by itself (run `sudo systemctl restart booboot`), and `none` when
nothing changed. Errors: 503 `setup_off`, 400 for a setting or value that is
not allowed, 404 for an unknown DUT.

## Status and session

### GET /status

No session needed.

```json
{
  "name": "dut1",
  "label": "ZCU102 rev B, bench 3",
  "version": "0.1.0",
  "power": {"state": "off", "backend": "gpio", "error": ""},
  "sd": {"mode": "dut", "error": "", "card": {"state": "written", "sha256": "...", "bytes": 123, "time": 1790000000.0}},
  "console": {"connected": true, "device": "/dev/serial/by-id/...", "baudrate": 921600,
              "cursor": 5120, "boot": 1024, "last": 4800, "switches": 7, "written": 37, "error": ""},
  "operation": null,
  "hardware": ["power", "sd", "console"],
  "session": {"active": true, "client": "me@desk", "opened": "2026-09-26T10:00:00",
              "timeout": 300, "idle": 12.5, "expires_in": 287.5, "alive": true,
              "heartbeat_age": 4.2, "yours": false},
  "network": {"hostname": "booboot", "addresses": ["10.1.2.3", "2001:db8::5"]},
  "duts": ["dut1", "dut2"]
}
```

`session.alive`: `true` while the client of the session sends heartbeats
(`POST /session/heartbeat`), `false` when it stopped for 30 s: the client is
gone. `null` for clients that send none, like `booboot` commands.
`session.heartbeat_age`: seconds since the last heartbeat, or `null`.
`session.script`: name of the script that runs in the session, or `null`;
`alive` is then `true`. `script`: the running script, as in
`GET /scripts/ID`, or `null`.
`hardware`: the parts of the DUT: `power` (a relay), `sd` (a USB-SD-Mux)
and `console` (a serial console). A part set to `none` in the configuration
is not listed: its calls answer 503 `no_sdmux` or `no_console`, and without a
relay the power calls only record the state, like for a switch made by hand.
A server without `hardware` in its status has all three.
`power.state`: `on`, `off` or `unknown`. `sd.mode`: `host`, `dut`, `off`,
`unknown`, or `none` without a USB-SD-Mux. `sd.card.state`: `unknown`, `writing`, `written`, `incomplete` or
`modified`. `operation`: running hardware operation or null.
`console.switches`: the number of the last power switch, counted from 1
since the server started. `console.written`: bytes that the serial driver of the BooBoot board took
since the server started, from `console/write` and `console/run`. It shows
that a write reached the driver, as successful writes are not logged (each
key typed in a viewer is a write). Like `written` (`POST /console/write`),
it does not show that the DUT received them. `network`: the host name of the
BooBoot board and its addresses (IPv4, then global IPv6), for clients where
its `.local` name does not work, like over a VPN ([remote.md](remote.md)).
`duts`: the names of the DUTs of the board, this one included. `label`: free
text shown with the name of the DUT, empty for none (`PUT /label`).

### POST /session

Parameters: `client` (name shown to others), `timeout` (idle seconds before
the session ends, default set on the server), `force`: `true` takes the
session from another client, `"gone"` takes it only if its client is gone
(`alive` false).

Answer: `{"session": "TOKEN", "client": ..., "timeout": ..., ...}`.
HTTP 423 `busy` if another client has the session.

### POST /session/keepalive

Keeps the session alive without doing anything. Answer: session state.

### POST /session/heartbeat

Says that the client is still there. Clients that stay connected (the
viewers, the MCP server) send it every 10 s while they have the session, so
that others see when they are gone: closed abruptly, or cut from the
network. Unlike other calls, it is not activity: the session still ends
after its idle time. Answer: session state.

### DELETE /session

Ends the session: `{"closed": true}`. While a script of the session runs,
the session ends when the script ends: `{"closed": false, "script": ...}`.

### PUT /label

Sets the label of the DUT: free text that the viewers and the clients show
with its name, like `ZCU102 rev B, bench 3`. The name stays the identifier of
the DUT, in its address. Parameter: `label`, one line of 100 characters at
most; empty removes it. Answer: `{"label": "ZCU102 rev B, bench 3"}`.

The server keeps it in `state_dir` of the `[server]` configuration (default
`/var/lib/booboot/NAME`), so that it survives restarts and updates. Until it
is set, the label is `label` of the `[server]` section of the DUT file.

## Power

### PUT /power

Parameter: `state`, `on` or `off`. Power on first switches the SD card to the
DUT if it was on the host side. Without a relay, the state is only recorded.

Answer: `{"power": "on", "boot": 1024, "switch": 7}`. `boot` is the console
cursor at power on. `switch` is the number of this power switch, or of the
last one when the power was already off: give it to `expect` with `since`
set to `boot`, to wait in this boot only.

### POST /power/cycle

Power off, wait, power on. Parameter: `off_time` (seconds, default set on the
server). Answer as for power on.

## SD card

All SD card operations need the power off. They switch the card to the host
side when needed and leave it there.

### PUT /sd

Parameter: `mode`: `host` (card on the BooBoot board), `dut` or `off`.

### PUT /sd/image

Body: disk image, raw or compressed. Query parameters: `compression` (`auto`
by default, `none`, `gz`, `xz`, `bz2`, `zst`), `verify` (read back and
compare).

Answer: `{"bytes": 1073741824, "sha256": "...", "compression": "xz", "verified": true, "seconds": 61.2}`.

### GET /sd/partitions

Answer: `{"device": "/dev/sda", "size": 31914983424, "partitions": [{"number": 1, "device": "/dev/sda1", "start": 4194304, "size": 268435456, "type": "vfat", "label": "BOOT"}, ...]}`.

### GET /sd/files/N/PATH

N is the partition number. For a directory, the answer is
`{"path": "/", "entries": [{"name": "BOOT.BIN", "type": "file", "size": 1234, "mtime": 1790000000}, ...]}`
(`type`: `file`, `dir`, `link` or `other`). For a file, the answer is the
file content (`application/octet-stream`).

### PUT /sd/files/N/PATH

Body: file content. Parent directories are created. With `dir=1` and an empty
body, creates a directory. Answer: `{"path": "/BOOT.BIN", "size": 1234}`.

### DELETE /sd/files/N/PATH

Deletes a file, or an empty directory. `recursive=1` deletes a directory and
its content.

## Console

Every received byte has a cursor. A `since` parameter is a cursor number, a
negative number (bytes before the end), or `start`, `boot`, `last`, `now`
(see the architecture document).

Regexes use Python syntax and apply to the raw bytes. `$` matches at the end
of the output received so far, which suits prompts (but also matches a line
that is still arriving). Inline flags work:
`(?i)` ignore case, `(?m)` multi-line, `(?s)` dot matches line breaks.

`clean=1` removes terminal escape codes and carriage returns from the
returned text.

### GET /console

Parameters: `since` (default `boot`), `wait` (seconds to wait for new output
when there is none, up to 60), `max` (bytes, default 1 MiB), `clean`,
`timestamps` (start each line with its time since power on, like
`[    12.345] `), `format=raw`.

Answer: `{"cursor": 1024, "next": 5120, "lost": false, "boot": 1024, "last": 4800, "text": "..."}`.
Read again from `next` to get what follows. `lost` is true when part of the
asked output is no longer in memory. With `format=raw`, the answer is the raw
bytes, and the cursors are in the `X-Cursor` and `X-Next` headers.

### GET /console/stream

The output and the power switches, as they come, on one connection that
stays open. No session needed. Parameters: `since` (default `boot`),
`format=raw`.

The answer is one JSON object per line (`application/x-ndjson`):

```json
{"type": "hello", "name": "dut1", "version": "0.1.0", "started": 1790000000.0, "time": 1790000100.0, "power": "on", "cursor": 1024, "end": 5120}
{"type": "power", "state": "on", "cursor": 1024, "time": 1790000050.0}
{"type": "output", "cursor": 1024, "next": 1100, "text": "U-Boot 2024.01\r\n"}
{"type": "ping"}
```

- `hello` comes first. `cursor` is the first cursor of the stream, `end` the
  end of the output at the call, `time` the server time (Unix time), and
  `started` the start of the server: cursors count from it. A new `started`
  means that the server was restarted and cursors start again from 0.
- `output`: `text` from `cursor` to `next`, decoded as UTF-8, escape codes
  included. A `cursor` greater than the previous `next` means that output was
  lost: the client fell behind by more than the server memory.
- `power`: `state` (`on` or `off`) switched at `cursor`, at `time`. Switches
  at the start cursor are included, also the ones just before the call. After
  a reconnection, skip the ones already seen (same `time`).
- `ping` comes after 10 s without other events. A client can take 30 s
  without any line as a lost connection.

To go on after a lost connection, call again with `since` set to the last
`next`.

With `format=raw`, the answer is the output bytes only, for terminals:
`curl -sN "$U/console/stream?format=raw"` shows the console live.

### POST /console/write

Parameters: `text`, or `data`, `newline` (add the line ending set on the
server). Answer: `{"written": 5, "cursor": 5120}`.

`text` is sent in UTF-8. `data` is bytes in base64, sent as they are, like an
image for a serial download: in a query string or form, `+` is written `%2B`.
A request body is at most 1 MiB, so send a large image in parts; the Python
and C# clients (`write_bytes`, `WriteBytesAsync`) send parts of 32 KiB. The
answer comes once all the bytes are written, about 11 KB per second at 115200
baud. Servers before 0.9.10 take only `text`: they write nothing of `data`.

`written` is the number of bytes the serial driver of the BooBoot board
accepted. It does not show that the DUT received them: a broken adapter, a
missing TX wire or a DUT that does not listen all give the same answer. To
know, wait for the reply with `console/expect` from `cursor`.

### POST /console/expect

Waits for a regex in the output after a cursor.

Parameters: `pattern`, `since` (default `last`), `timeout` (seconds, default
30), `clean`, `switch`.

Answer: `{"matched": true, "match": "login: ", "cursor": 1024, "next": 4800, "time": 12.345, "text": "..."}`.
`text` is the output from `cursor` to the end of the match. `time` is the
number of seconds from the last power on to the arrival of the end of the
match (see Boot time). After a match, `last` is `next`. Without a match
(timeout), `matched` is false, `time` is null and `text` has all the output
since `cursor`.

The output after a power switch is from another boot. When another request
switches the power before a match, `expect` stops with 409
`power_switched`, and `switch` in the error gives the `number`, `cursor`,
`power` and `time` of that switch. A match before the switch counts. Without
the `switch` parameter, a switch during the call counts. With it, the number
from the answer of a power on, a switch made since that power on also
counts: two clients that share a session cannot read each other's boot.
### POST /console/run

Sends a command line and waits for the prompt. The prompt is looked for
after the first line received, which is the echo of the command.

Parameters: `command`, `prompt` (regex, default set on the server:
`[#$>] $`), `timeout` (default 30), `clean` (default true), `switch`. A power
switch before the prompt stops it with 409 `power_switched`, as for expect.
With `switch`, the command is not sent if the power was switched since.

Answer: `{"matched": true, "next": 5120, "time": 15.678, "output": "..."}`.
`output` has neither the echoed command nor the prompt line. `time` is as for
expect, for the prompt.

## Scripts

Python scripts run on the BooBoot board ([scripts.md](scripts.md)), when the
configuration of the unit allows them. Starting and stopping one needs the
session; reading, not.

### POST /scripts

JSON body: `source` (the text of the script, 512 KB at most), `name` (file
name ending in `.py`, default `script.py`), `args` (list of strings),
`timeout` (seconds after which the script is stopped, default and maximum
set on the server).

The script runs in the session of the caller, with `BOOBOOT_URL` and
`BOOBOOT_SESSION` set for it. Answer: the script, as in `GET /scripts/ID`.

### GET /scripts

`{"enabled": true, "scripts": [...]}`: the scripts kept, the newest first.

### GET /scripts/ID

```json
{"id": 3, "name": "boots.py", "args": ["500"], "client": "me@desk", "state": "exited",
 "exit_code": 0, "reason": "", "started": "2026-10-06T18:00:00", "ended": "2026-10-07T02:13:20",
 "time": 29600.2, "timeout": 86400, "output": 52310}
```

`state`: `running`, `exited` (`exit_code` is the exit code of the script)
or `stopped` (`reason` says why: stopped by a client, time limit, session
taken over, server restarted; `exit_code` is minus the signal). `time`:
seconds it ran. `output`: bytes of output since its start.

### GET /scripts/ID/output

Parameters: `since` (cursor, default 0, or a negative number of bytes
before the end), `wait` (seconds to wait for new output while the script
runs, at most 60), `max` (bytes, default 1 MB), `clean`.

Answer: `{"cursor": 0, "next": 52310, "lost": false, "text": "...", "script": {...}}`.
As for the console, every byte of output has a cursor, from 0 at the start
of the script. The last 10 MB at least are kept: `lost` is true when the
output from `since` was dropped. `script` is as in `GET /scripts/ID`. The
whole output is read when `script.state` is not `running` and `next` is
`script.output`.

### POST /scripts/ID/stop

Stops the script: SIGTERM, then SIGKILL 5 s later. Answer: the script.

## Log files

The server writes the console output to a new log file at each power on,
each line starting with its time since power on. No session needed.

### GET /logs

Answer: `{"files": [{"name": "console-20260928-101500.log", "size": 12345, "mtime": 1790000000.0}, ...], "current": "console-20260928-101500.log"}`,
newest first. `current` is the file being written.

### GET /logs/NAME

The content of a log file (`text/plain`).

## Web page

`GET /` (outside `/api/v1`) is a web page that shows the console live: see
[web.md](web.md). With several DUTs, it lists them instead, and
`GET /duts/NAME/` shows the console of DUT NAME. `web = no` in the `[server]`
section of `server.ini` turns them off.

## Boot time

The server notes the time of each power on (just after the relay is switched)
and the arrival time of each piece of console output. `expect` and `run`
return `time`, the seconds from power on to their match, and `GET /console`
with `timestamps=1` gives the time of each line. So a boot time is:

1. `POST /power/cycle` (or `PUT /power` with `state=on`),
2. `POST /console/expect` with the pattern that ends the boot, like
   `login: `, `since` set to the `boot` of the answer of step 1, and `switch`
   set to its `switch`. Its `time` is the boot time.

All times are measured on the BooBoot board: the network does not change
them. They also do not depend on when `expect` is called. Accuracy is about
20 ms: the relay takes some milliseconds to close, and USB UART adapters pass
data in small delays (up to 16 ms for FTDI adapters).

The command line tool does it N times: `booboot boottime "login: " --runs 5`.

## Examples

### bash (curl and jq)

```bash
U=http://booboot.local:8080/api/v1
S=$(curl -s -X POST "$U/session?client=bash" | jq -r .session)
A="Authorization: Bearer $S"

curl -s -H "$A" -X PUT "$U/power?state=off"
curl -s -H "$A" -T BOOT.BIN "$U/sd/files/1/"      # curl adds the file name
curl -s -H "$A" -T image.ub "$U/sd/files/1/"
curl -s -H "$A" -X PUT "$U/power?state=on"
curl -s -H "$A" -X POST "$U/console/expect?since=boot&timeout=120" \
     --data-urlencode "pattern=login: " | jq -r .text
curl -s -H "$A" -X POST "$U/console/run" --data-urlencode "command=root" | jq -r .output
curl -s -H "$A" -X POST "$U/console/run" --data-urlencode "command=uname -a" | jq -r .output
curl -s -H "$A" -X DELETE "$U/session"

curl -sN "$U/console/stream?format=raw"               # live console, Ctrl-C to stop
```

### PowerShell

```powershell
$u = "http://booboot.local:8080/api/v1"
$s = Invoke-RestMethod -Method Post "$u/session?client=powershell"
$h = @{ Authorization = "Bearer $($s.session)" }

Invoke-RestMethod -Method Put "$u/power?state=off" -Headers $h
Invoke-RestMethod -Method Put "$u/sd/files/1/BOOT.BIN" -Headers $h -InFile BOOT.BIN
Invoke-RestMethod -Method Put "$u/power?state=on" -Headers $h
$body = @{ pattern = "login: "; since = "boot"; timeout = 120 } | ConvertTo-Json
$r = Invoke-RestMethod -Method Post "$u/console/expect" -Headers $h -Body $body `
     -ContentType application/json -TimeoutSec 150
$r.text
Invoke-RestMethod -Method Delete "$u/session" -Headers $h
```

### C#

`client/csharp/BooBootClient.cs` is a small client class for .NET 6 or
later, in one file with no package needed. Copy it into a project, or use
the NuGet package `BooBoot.Client` of a
[release](https://github.com/sonatique/BooBoot/releases/latest): download the
`.nupkg` file into a folder, then

```sh
dotnet nuget add source /path/to/folder --name booboot
dotnet add package BooBoot.Client
```

`client/csharp/Example` is a complete program.

```csharp
using BooBoot;

await using var dut = new BooBootClient("http://booboot.local:8080");
await dut.OpenSessionAsync("csharp");
await dut.PowerOffAsync();
await dut.PutFileAsync("BOOT.BIN", "1:/BOOT.BIN");
await dut.PowerOnAsync();
var boot = await dut.ExpectAsync("login: ", since: "boot", timeout: 120);
Console.WriteLine(boot.Text);
await dut.RunAsync("root");
Console.WriteLine((await dut.RunAsync("uname -a")).Text);
```

`await using` ends the session at the end of the block, also after an error.
With `using`, call `CloseSessionAsync()`, or the DUT stays busy until the
idle timeout.

Errors throw `BooBootException`, with `Status` (HTTP status) and `Code` (like
`busy`). Another DUT of the board:
`new BooBootClient(BooBootClient.DutUrl("http://booboot.local:8080", "dut2"))`;
`DutsAsync()` lists them. Without the class, `HttpClient` alone is enough:

```csharp
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

var http = new HttpClient {
    BaseAddress = new Uri("http://booboot.local:8080/api/v1/"),
    Timeout = TimeSpan.FromMinutes(10) };

var s = await (await http.PostAsJsonAsync("session", new { client = "csharp" }))
    .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
http.DefaultRequestHeaders.Authorization =
    new AuthenticationHeaderValue("Bearer", s.GetProperty("session").GetString());

(await http.PutAsJsonAsync("power", new { state = "off" })).EnsureSuccessStatusCode();
using (var f = File.OpenRead("BOOT.BIN"))
    (await http.PutAsync("sd/files/1/BOOT.BIN", new StreamContent(f))).EnsureSuccessStatusCode();
(await http.PutAsJsonAsync("power", new { state = "on" })).EnsureSuccessStatusCode();

var r = await (await http.PostAsJsonAsync("console/expect",
        new { pattern = "login: ", since = "boot", timeout = 120 }))
    .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
Console.WriteLine(r.GetProperty("text").GetString());
(await http.DeleteAsync("session")).EnsureSuccessStatusCode();
```

### Python

```python
import booboot  # client/booboot.py

dut = booboot.Client("http://booboot.local:8080")
dut.open_session("python")
dut.power_off()
dut.put_file("BOOT.BIN", "1:/BOOT.BIN")
dut.put_file("image.ub", "1:/image.ub")
dut.power_on()
print(dut.expect("login: ", since="boot", timeout=120)["text"])
dut.run("root")
print(dut.run("uname -a")["output"])
dut.close_session()
```

Another DUT of the board:
`booboot.Client(booboot.dut_url("http://booboot.local:8080", "dut2"))`;
`duts()` lists them.
