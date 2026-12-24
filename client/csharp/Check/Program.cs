// Checks all calls of BooBootClient against a server with a fake board, scripts on, best with several DUTs:
//   cd server && python3 -m booboot_server --fake --config-dir ../tests/fake-board --port 8080
//   dotnet run --project client/csharp/Check -- http://127.0.0.1:8080

using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BooBoot;

var url = args.Length > 0 ? args[0] : "http://127.0.0.1:8080";
var tmp = Path.Combine(Path.GetTempPath(), "booboot-check-" + Path.GetRandomFileName());
Directory.CreateDirectory(tmp);

// Numbers must be sent in the invariant format, also with a comma as decimal separator.
try
{
    CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
}
catch (CultureNotFoundException)
{
}

using var dut = new BooBootClient(url);
using var other = new BooBootClient(url);

Check((await dut.StatusAsync()).GetProperty("version").GetString() != null, "status");

// When the name of the server is not found, like a .local name over a VPN: its other addresses.
var server = new Uri(url);
using (var named = new BooBootClient($"http://booboot-none.invalid:{server.Port}") { Addresses = { server.Host } })
{
    var note = "";
    named.AddressUsed += text => note = text;
    Check((await named.StatusAsync()).GetProperty("name").GetString() == "dut1"
        && named.Base == $"http://{server.Host}:{server.Port}"
        && note == $"booboot-none.invalid not found, using {server.Host}", "other address when the name is not found");
}
using (var local = new BooBootClient($"http://booboot-none.local:{server.Port}"))
    Check((await Fails(() => local.StatusAsync())).Message.Contains(".local names work only on the local network"),
        "hint when a .local name is not found");

// The board: the messages of its server, and its load.
var activity = await dut.ActivityAsync();
Check(activity.TryGetProperty("cpu", out _) && activity.GetProperty("traffic").TryGetProperty("out", out _)
    && activity.GetProperty("disk").GetProperty("free").GetInt64() > 0, "board activity");
using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
{
    var log = dut.StreamBoardLogAsync("start", stop.Token).GetAsyncEnumerator(stop.Token);
    Check(await log.MoveNextAsync() && log.Current.Type == "hello"
        && log.Current.Data.GetProperty("name").GetString() == "BooBoot log", "board log stream");
    var messages = "";
    while (!messages.Contains(" INFO booboot: BooBoot ") && await log.MoveNextAsync())
        messages += log.Current.Text;
    Check(messages.Contains(" INFO booboot: BooBoot "), "messages of the server in the board log");
    await log.DisposeAsync();
}

// The DUTs of the board, each also at URL/duts/NAME.
var duts = (await dut.DutsAsync()).GetProperty("duts").EnumerateArray().ToList();
Check(duts[0].GetProperty("name").GetString() == "dut1" && duts[0].GetProperty("url").GetString() == "/duts/dut1",
    "DUTs of the board");
Check(BooBootClient.DutUrl("http://h:8080/duts/a/", "b c") == "http://h:8080/duts/b%20c"
    && BooBootClient.DutUrl("http://h:8080", "b") == "http://h:8080/duts/b", "URL of a DUT");
var lastDut = duts[^1].GetProperty("name").GetString()!;
using (var last = new BooBootClient(BooBootClient.DutUrl(url, lastDut)))
    Check((await last.StatusAsync()).GetProperty("name").GetString() == lastDut, "a DUT at its URL");
using (var named = new BooBootClient($"http://booboot-none.invalid:{server.Port}/duts/{lastDut}")
       {
           Addresses = { server.Host },
       })
{
    Check((await named.StatusAsync()).GetProperty("name").GetString() == lastDut
        && named.Base == $"http://{server.Host}:{server.Port}/duts/{lastDut}", "other address of a DUT, same path");
}

await dut.OpenSessionAsync("csharp-check");
var busy = await Fails(() => other.OpenSessionAsync("other"));
Check(busy.Status == 423 && busy.Code == "busy", "second client is refused");
Check(busy.Info?.GetProperty("session").GetProperty("client").GetString() == "csharp-check",
    "busy error names the client");
Check((await Fails(() => other.PowerOnAsync())).Code == "busy", "calls without the session are refused");
Check((await dut.HeartbeatAsync()).GetProperty("alive").GetBoolean(), "heartbeat");
Check((await dut.SetLabelAsync(" check ")).GetProperty("label").GetString() == "check"
    && (await other.StatusAsync()).GetProperty("label").GetString() == "check", "label");
Check((await Fails(() => other.SetLabelAsync("x"))).Code == "busy", "label needs the session");
await dut.SetLabelAsync("");

// Setup of the hardware: turned on in the fake board of the tests. This client holds a session, so a change needs force.
var setup = await dut.SetupAsync();
if (setup.GetProperty("enabled").GetBoolean() && duts.Count > 2)
{
    Check(setup.GetProperty("hardware").GetProperty("sdmux").GetArrayLength() == 3
        && setup.GetProperty("duts").GetArrayLength() == duts.Count, "setup lists the hardware and the DUTs");
    string Serial(JsonElement s, string name) => s.GetProperty("duts").EnumerateArray()
        .First(d => d.GetProperty("name").GetString() == name).GetProperty("sdmux").GetProperty("serial").GetString()!;
    var was = Serial(setup, "dut3");
    Dictionary<string, Dictionary<string, Dictionary<string, string>>> Move(string serial) =>
        new() { ["dut3"] = new() { ["sdmux"] = new() { ["serial"] = serial } } };
    Check((await Fails(() => dut.SetupChangeAsync(Move("FAKE0003")))).Code == "duts_in_use", "setup waits for sessions");
    var changed = await dut.SetupChangeAsync(Move("FAKE0003"), force: true);
    Check(changed.GetProperty("changed").GetProperty("dut3")[0].GetString() == "sdmux.serial"
        && Serial(await dut.SetupAsync(), "dut3") == "FAKE0003", "setup change");
    await dut.SetupChangeAsync(Move(was), force: true);
    Check(Serial(await dut.SetupAsync(), "dut3") == was, "setup change back");
    var bad = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>
        { ["dut3"] = new() { ["power"] = new() { ["on_command"] = "reboot" } } };
    Check((await Fails(() => dut.SetupChangeAsync(bad, force: true))).Status == 400, "setup refuses commands");
}
var connected = await Fails(() => other.OpenSessionAsync("other", ifGone: true));
Check(connected.Code == "busy" && connected.Info?.GetProperty("session").GetProperty("alive").GetBoolean() == true,
    "a connected client keeps the session");
if (duts.Count > 1)
{
    using var second = new BooBootClient(BooBootClient.DutUrl(url, lastDut));
    await second.OpenSessionAsync("other");
    var status = await second.StatusAsync();
    Check(status.GetProperty("session").GetProperty("yours").GetBoolean(), "each DUT has its own session");
    // A DUT without USB-SD-Mux, like dut3 of the fake board of the tests.
    if (!status.GetProperty("hardware").EnumerateArray().Any(p => p.GetString() == "sd"))
    {
        var missing = await Fails(() => second.ListDirAsync("1:/"));
        Check(missing.Status == 503 && missing.Code == "no_sdmux", "no USB-SD-Mux");
    }
    await second.CloseSessionAsync();
}

// Files
await dut.PowerOffAsync();
var boot = Path.Combine(tmp, "BOOT.BIN");
File.WriteAllBytes(boot, Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray());
Check((await dut.PutFileAsync(boot, "1:/BOOT.BIN")).GetProperty("size").GetInt32() == 5000, "put file");
Check((await dut.ListDirAsync("1:/")).EnumerateArray().Any(e => e.GetProperty("name").GetString() == "BOOT.BIN"),
    "list directory");
var copy = Path.Combine(tmp, "copy.bin");
Check(await dut.GetFileAsync("/BOOT.BIN", copy) == 5000, "get file");
Check(File.ReadAllBytes(copy).SequenceEqual(File.ReadAllBytes(boot)), "same content");
Check((await Fails(() => dut.ListDirAsync("1:/BOOT.BIN"))).Code == "not_a_directory", "list a file");
Check((await Fails(() => dut.GetFileAsync("1:/", copy))).Code == "is_a_directory", "get a directory");
await dut.MkdirAsync("2:/dir with space");
Check((await dut.ListDirAsync("2:/")).EnumerateArray()
    .Any(e => e.GetProperty("name").GetString() == "dir with space"), "make directory");
await dut.DeleteAsync("2:/dir with space");
Check((await Fails(() => dut.ListDirAsync("2:/dir with space"))).Status == 404, "delete directory");

// Image
var raw = new byte[3 << 20];
new Random(1).NextBytes(raw.AsSpan(0, 1 << 20));
var image = Path.Combine(tmp, "card.img.gz");
using (var f = File.Create(image))
using (var gz = new GZipStream(f, CompressionLevel.Fastest))
    gz.Write(raw);
var written = await dut.WriteImageAsync(image, verify: true);
Check(written.GetProperty("bytes").GetInt64() == raw.Length && written.GetProperty("verified").GetBoolean(),
    "write image");
Check((await dut.PartitionsAsync()).GetProperty("partitions").GetArrayLength() > 0, "partitions");

// Boot and console
Check((await dut.PowerOnAsync()).GetProperty("power").GetString() == "on", "power on");
var login = await dut.ExpectAsync("login: $", since: "boot", timeout: 10);
Check(login.Matched && login.Text.Contains("U-Boot"), "expect login prompt");
Check(login.Time > 0.1 && login.Time < 2, "time from power on to the login prompt");
Check((await dut.RunAsync("root", timeout: 5)).Text == "", "log in");
var uname = await dut.RunAsync("uname -a", timeout: 5);
Check(uname.Matched && uname.Text == "Linux fake 6.6.0-fake #1 SMP armv7l GNU/Linux\n", "run command");
Check(!(await dut.ExpectAsync("never", since: "now", timeout: 0.3)).Matched, "expect timeout");
await dut.WriteAsync("echo written", newline: true);
Check((await dut.ExpectAsync("written\r\n")).Matched, "write");
var read = await dut.ReadAsync("boot", wait: 0.5, clean: true);
Check(read.GetProperty("text").GetString()!.Contains("Linux fake"), "read console");
Check((await dut.ReadAsync("boot", timestamps: true)).GetProperty("text").GetString()!.StartsWith("["),
    "read console with timestamps");
var (data, next) = await dut.ReadRawAsync("boot");
Check(data.Length > 0 && next == read.GetProperty("cursor").GetInt64() + data.Length, "read raw console");
// Bytes as they are, also those that are not UTF-8: the fake shell echoes each once.
var bytes = await dut.WriteBytesAsync(new byte[] { 0x80, 0xFE, 0xFF, 0xC3, 0x28 });
Check(bytes.GetProperty("written").GetInt64() == 5
    && (await dut.ExpectAsync(@"\x80\xfe\xff\xc3\(", since: bytes.GetProperty("cursor").GetInt64().ToString(),
        timeout: 5)).Matched, "write bytes");
await dut.WriteAsync("\u0003");

// Stream, without session
using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
{
    var events = other.StreamConsoleAsync("now", cts.Token).GetAsyncEnumerator(cts.Token);
    Check(await events.MoveNextAsync() && events.Current.Type == "hello"
        && events.Current.Data.GetProperty("name").GetString() == "dut1", "stream hello");
    var cycle = await dut.PowerCycleAsync(0);
    var text = "";
    ConsoleEvent? on = null;
    while (!text.EndsWith("login: ") && await events.MoveNextAsync())
    {
        if (events.Current is { Type: "power", State: "on" })
            on = events.Current;
        else if (on != null && events.Current.Type == "output")
            text += events.Current.Text;
    }
    Check(on?.Cursor == cycle.GetProperty("boot").GetInt64()
        && Math.Abs(on.Time - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0) < 10, "stream power on");
    Check(text.Contains("U-Boot 2024.01"), "stream output");
    cts.Cancel();
    Check(await Cancelled(() => events.MoveNextAsync().AsTask()), "stream cancel");
    await events.DisposeAsync();
}

var conflict = await Fails(() => dut.SdModeAsync("host"));
Check(conflict.Status == 409 && conflict.Code == "power_on", "card refused while powered");
Check((await dut.PowerCycleAsync(0)).GetProperty("power").GetString() == "on", "power cycle");
var bootTime = await dut.BootTimeAsync("login: $", timeout: 10, offTime: 0);
Check(bootTime > 0.1 && bootTime < 2, "boot time");
Check(await dut.BootTimeAsync("never", timeout: 0.5, offTime: 0) == null, "boot time timeout");
var powerOn = await dut.PowerOnAsync();
await dut.PowerOffAsync();
var switched = await Fails(() => dut.ExpectBootAsync(powerOn, "never", timeout: 10));
Check(switched.Status == 409 && switched.Code == "power_switched", "no wait in a boot that was switched off");
await dut.KeepaliveAsync();

// Scripts
var script = await dut.RunScriptAsync("import sys, booboot\nprint(booboot.Client.from_env().status()['name'], sys.argv[1])\n",
    "check.py", new[] { "x" });
var scriptId = script.GetProperty("id").GetInt32();
var (scriptText, scriptEnd) = await ScriptOutput(dut, scriptId);
Check(scriptText == "dut1 x\n" && scriptEnd.GetProperty("exit_code").GetInt32() == 0, "script run, output read");
Check((await dut.ScriptsAsync()).GetProperty("scripts")[0].GetProperty("id").GetInt32() == scriptId, "script listed");
var sleeper = (await dut.RunScriptAsync("import time\ntime.sleep(60)\n")).GetProperty("id").GetInt32();
await dut.StopScriptAsync(sleeper);
Check((await ScriptOutput(dut, sleeper)).Info.GetProperty("state").GetString() == "stopped", "script stopped");

// Clean up and release
await dut.PowerOffAsync();
await dut.DeleteAsync("1:/BOOT.BIN");
await dut.SdModeAsync("dut");
await dut.CloseSessionAsync();
await other.OpenSessionAsync("other");
await other.CloseSessionAsync();
Check(true, "session released");

// await using ends the session, also when the code in it fails.
async Task<bool> InSession() => (await other.StatusAsync()).GetProperty("session").GetProperty("active").GetBoolean();
var failed = await Fails(async () =>
{
    await using var brief = new BooBootClient(url);
    await brief.OpenSessionAsync("brief");
    Check(await InSession(), "session open in await using");
    throw new BooBootException("failed in await using");
});
Check(failed.Message == "failed in await using" && !await InSession(), "await using ends the session");
await other.OpenSessionAsync("other");
await using (new BooBootClient(url) { Session = other.Session })
{
}
Check(await InSession(), "await using keeps a session that another client opened");
await using (var loser = new BooBootClient(url))
{
    await loser.OpenSessionAsync("loser", force: true);
    await other.OpenSessionAsync("other", force: true);
}
Check(await InSession(), "await using of a client that lost its session");
await other.CloseSessionAsync();
var twice = new BooBootClient(url);
await twice.OpenSessionAsync("twice");
twice.Dispose();
await twice.DisposeAsync();
await other.OpenSessionAsync("other", force: true);
await other.CloseSessionAsync();

using var nobody = new BooBootClient("http://127.0.0.1:9", TimeSpan.FromSeconds(5));
Check((await Fails(() => nobody.StatusAsync())).Status == 0, "server not reachable");
// A server that never accepts: once its queue is full, a connection waits, here longer than the client allows
// for it, like after the computer slept.
using (var silent = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
{
    silent.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    silent.Listen(0);
    var address = (IPEndPoint)silent.LocalEndPoint!;
    using var queued = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    await queued.ConnectAsync(address);
    using var waiting = new BooBootClient($"http://127.0.0.1:{address.Port}", TimeSpan.FromSeconds(30));
    Check((await Fails(() => waiting.StatusAsync())).Status == 0, "connection not made in time");
}

Directory.Delete(tmp, true);
Console.WriteLine("all checks passed");
return 0;

static void Check(bool ok, string what)
{
    if (!ok)
        throw new Exception("check failed: " + what);
    Console.WriteLine("ok: " + what);
}

static async Task<bool> Cancelled(Func<Task> call)
{
    try
    {
        await call();
    }
    catch (OperationCanceledException)
    {
        return true;
    }
    return false;
}

static async Task<BooBootException> Fails(Func<Task> call)
{
    try
    {
        await call();
    }
    catch (BooBootException e)
    {
        return e;
    }
    throw new Exception("no error");
}

// The whole output of a script, once it ended, and its information.
static async Task<(string Text, System.Text.Json.JsonElement Info)> ScriptOutput(BooBootClient dut, int id)
{
    var text = "";
    long since = 0;
    while (true)
    {
        var r = await dut.ScriptOutputAsync(id, since, wait: 10);
        text += r.GetProperty("text").GetString();
        since = r.GetProperty("next").GetInt64();
        var info = r.GetProperty("script");
        if (info.GetProperty("state").GetString() != "running" && since >= info.GetProperty("output").GetInt64())
            return (text, info);
    }
}
