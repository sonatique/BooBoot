# BooBoot.Client

Client for a [BooBoot](https://github.com/sonatique/BooBoot) board: power, SD
card and serial console of a device under test (DUT), over the network. For
.NET 6 or later, without other packages.

```csharp
using BooBoot;

await using var dut = new BooBootClient("http://booboot.local:8080");
await dut.OpenSessionAsync("my-test");
await dut.PowerOffAsync();
await dut.PutFileAsync("BOOT.BIN", "1:/BOOT.BIN");
await dut.PowerOnAsync();
var boot = await dut.ExpectAsync("login: ", since: "boot", timeout: 120);
Console.WriteLine(boot.Text);
await dut.RunAsync("root");
Console.WriteLine((await dut.RunAsync("uname -a")).Text);
```

One client at a time has the session of a DUT. `await using` ends it at the
end of the block, also after an error. Errors throw `BooBootException`, with
`Code` like `busy`.

All calls: [HTTP API](https://github.com/sonatique/BooBoot/blob/main/docs/api.md).
