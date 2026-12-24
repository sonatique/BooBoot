// Checks of BooBoot Console. Without argument: the terminal buffer only.
// With a server URL: also the window, headless, against a server with a fake board, best the one of the tests,
// with three DUTs, dut3 having a console only:
//   cd server && python3 -m booboot_server --fake --config-dir ../tests/fake-board --port 8080
//   dotnet run --project client/csharp/BooBootConsole.Tests -- http://127.0.0.1:8080 [screenshot.png]

using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using BooBoot;
using BooBootConsole;

CheckBuffer();
CheckSettings();
if (args.Length > 0)
{
    TestApp.BuildAvaloniaApp().SetupWithoutStarting();
    using var done = new CancellationTokenSource();
    Exception? failure = null;
    Dispatcher.UIThread.Post(async () =>
    {
        try
        {
            await CheckAll(args[0], args.Length > 1 ? args[1] : null);
        }
        catch (Exception e)
        {
            failure = e;
        }
        done.Cancel();
    });
    Dispatcher.UIThread.MainLoop(done.Token);
    if (failure != null)
    {
        Console.WriteLine(failure);
        return 1;
    }
}
Console.WriteLine("all checks passed");
return 0;

static void CheckBuffer()
{
    var b = new TerminalBuffer();
    var done = new List<string>();
    b.LineDone += line => done.Add(line.Text);
    b.Feed("one\r\ntwo\nthr");
    Check(done.SequenceEqual(new[] { "one", "two" }) && b.Pending == "thr" && b.Count == 3, "lines");
    b.Feed("ee\r\n12345\rab");
    Check(b.Pending == "ab345", "carriage return overwrites");
    b.Feed("\r\nabc\b\bX");
    Check(b.Pending == "aXc", "backspace");
    b.Feed("\r\nabcdef\u001b[3D\u001b[K");
    Check(b.Pending == "abc", "erase to line end");
    b.Feed("\r\u001b[2K");
    Check(b.Pending == "", "erase line");
    // A shell that recalls a shorter command from its history redraws the line, then erases the rest of it.
    b.Feed("# umount /dev/mmcblk0p3\r\u001b[J# cd sentry/");
    Check(b.Pending == "# cd sentry/", "erase to the end of the screen");
    b.Feed("\r\nabcdef\u001b[3D\u001b[0J");
    Check(b.Pending == "abc", "erase to the end of the screen from the cursor");
    b.Feed("\u001b[1J");
    Check(b.Pending == "   ", "erase from the start of the screen to the cursor");
    b.Feed("\u001b[2Jkept");
    Check(b.Pending == "   kept", "clearing the screen keeps the lines");
    b.Feed("\r\u001b[2K");
    b.Feed("abcdef\u001b[4G\u001b[2P");
    Check(b.Pending == "abcf", "delete characters");
    b.Feed("\u001b[2D\u001b[2@");
    Check(b.Pending == "a  bcf", "insert characters");
    b.Feed("\r\na\tb");
    Check(b.Pending == "a       b", "tab");
    b.Feed("\r\n\u001b]0;window title\aafter\u001b(B");
    Check(b.Pending == "after", "title sequence dropped");

    b.Feed("\r\n\u001b[1;31mred\u001b[0m plain \u001b[38;5;196mX\u001b[48;2;1;2;3mY\u001b[3");
    b.Feed("2mG");
    var runs = b[b.Last].Runs!;
    Check(runs[0] == new StyleRun(0, new TermStyle(2, 0, TermFlags.Bold)), "bold red");
    Check(runs[1] == new StyleRun(3, default), "reset");
    Check(runs[2] == new StyleRun(10, new TermStyle(197, 0, TermFlags.None)), "256 colors");
    Check(runs[3].Style.Bg == (TermStyle.Rgb | 0x010203), "true color");
    Check(runs[4].Style.Fg == 3 && b.Pending.EndsWith("XYG"), "sequence split between reads");

    b.Feed("\u001b[0m\r\npartial");
    b.AddMarker("---- power on ----");
    var n = b.Last;
    Check(b[n - 2].Text == "partial" && b[n - 1].IsMarker && b[n].Text == "" && done[^1] == "---- power on ----",
        "marker after the output");
    Check(b.GetText(new TextPos(n - 2, 2), new TextPos(n - 1, 4)) == "rtial\n----", "text between positions");

    b.Feed(new string('x', TerminalBuffer.MaxLineLength + 10));
    Check(b.Pending.Length == 10, "very long lines are cut");

    // 8 MB, the output kept by the server, colored like a kernel log.
    var big = new TerminalBuffer(200_000);
    var chunk = string.Concat(Enumerable.Range(0, 1000).Select(i =>
        $"[{i,5}.123456] \u001b[0;32mOK\u001b[0m Started unit number {i} of the system.\r\n"));
    var watch = System.Diagnostics.Stopwatch.StartNew();
    for (var i = 0; i < 8 << 20; i += chunk.Length)
        big.Feed(chunk);
    Console.WriteLine($"   8 MB in {watch.ElapsedMilliseconds} ms, {big.Count} lines");
    Check(watch.ElapsedMilliseconds < 20000 && big.Count > 100_000, "large output");

    var small = new TerminalBuffer(100);
    for (var i = 0; i < 1000; i++)
        small.Feed($"line {i}\n");
    Check(small.Count <= 107 && small.First > 800 && small[small.Last - 1].Text == "line 999", "scrollback limit");
    Check(small.GetAllText().EndsWith("line 998\nline 999\n"), "all text");
    small.Clear();
    Check(small.Count == 1 && small.Pending == "" && small.First > 1000, "clear");
}

static void CheckSettings()
{
    var dir = Directory.CreateTempSubdirectory("booboot-settings-");
    try
    {
        var path = Path.Combine(dir.FullName, "settings.json");
        new Settings
        {
            Url = "http://test:8081", LogPrefix = "lab", NewLogAtPowerOn = true, TextSize = 15.5, Layout = "rows",
            WrapLines = false, HiddenDuts = { ["http://test:8080"] = new() { "dut2" } },
        }.Save(path);
        var s = Settings.Load(path);
        Check(s.Url == "http://test:8081" && s.LogPrefix == "lab" && s.NewLogAtPowerOn && s.TextSize == 15.5
            && s.Layout == "rows" && !s.WrapLines && s.ScrollbackLines == 200_000
            && s.HiddenDuts["http://test:8080"].SequenceEqual(new[] { "dut2" }),
            "settings saved and loaded");
        Check(File.ReadAllText(path).Contains("\n  \"LogPrefix\": \"lab\","), "settings file indented");
        Check(Settings.Load(Path.Combine(dir.FullName, "none.json")).Url == new Settings().Url, "default settings");
        File.WriteAllText(path, "{\"Url\": \"http://old:8080\"}");
        Check(Settings.Load(path).WrapLines, "lines wrap without the setting in the file");
    }
    finally
    {
        dir.Delete(true);
    }
}

// Search in a console: matches, the current one, case, regular expressions, and the filter.
static void CheckSearch()
{
    var tab = new DutTab("search", new Settings(), () => { });
    var view = tab.View;
    tab.Buffer.Feed("boot: Error 1\r\nok\r\nerror 2 and ERROR 3\r\nnothing\r\n");
    view.Refresh();
    tab.ShowFind();
    tab.FindBox.Text = "error";
    Check(view.MatchCount == 3 && tab.FindStatus == "3 of 3", "search ignores case, the last match first");
    view.NextMatch(previous: true);
    Check(tab.FindStatus == "2 of 3", "previous match");
    view.NextMatch(previous: false);
    view.NextMatch(previous: false);
    Check(tab.FindStatus == "1 of 3", "next match goes round");
    tab.MatchCaseButton.IsChecked = true;
    Check(view.MatchCount == 1, "match case");
    tab.MatchCaseButton.IsChecked = false;
    tab.FindBox.Text = "error [0-9]";
    Check(view.MatchCount == 0 && tab.FindStatus == "No results", "plain text without regular expression");
    tab.RegexButton.IsChecked = true;
    Check(view.MatchCount == 3, "regular expression");
    tab.FindBox.Text = "error (";
    Check(view.MatchCount == 0 && tab.FindStatus == "not a valid expression", "invalid regular expression");
    tab.FindBox.Text = "error";
    tab.FilterButton.IsChecked = true;
    Check(view.Shown.GetAllText() == "boot: Error 1\nerror 2 and ERROR 3\n" && view.MatchCount == 3,
        "filter: only the lines that match");
    tab.Buffer.Feed("new error\r\nother\r\n");
    view.Refresh();
    Check(view.Shown.GetAllText().EndsWith("ERROR 3\nnew error\n") && view.MatchCount == 4, "filter: new lines");
    tab.FilterButton.IsChecked = false;
    Check(view.Shown == tab.Buffer && view.MatchCount == 4, "filter off: all the lines");
    tab.CloseFind();
    Check(!tab.FindBar.IsVisible && view.Search == null && view.MatchCount == 0, "search closed");
}

// Long lines: wrapped, or on one row that scrolls sideways.
static void CheckWrap()
{
    var settings = new Settings { WrapLines = false };
    var tab = new DutTab("wrap", settings, () => { });
    var view = tab.View;
    Check(!view.Wrap, "wrap setting given to the view");
    tab.Pane.IsVisible = true;
    var window = new Avalonia.Controls.Window { Content = tab.Pane, Width = 400, Height = 400 };
    window.Show();
    try
    {
        tab.Buffer.Feed(new string('x', 300) + "\r\nshort\r\n" + new string('y', 150) + "end\r\n");
        view.Refresh();
        // Pixels of the view, without a margin at the right and bottom.
        uint[] ViewPixels(int margin)
        {
            var origin = view.TranslatePoint(default, window)!.Value;
            var area = new PixelRect((int)origin.X, (int)origin.Y, (int)view.Bounds.Width - margin,
                (int)view.Bounds.Height - margin);
            return Pixels(window.CaptureRenderedFrame()!, area);
        }
        // Light pixels inside the scroll bars.
        int TextPixels() => ViewPixels(30).Count(p => (byte)(p >> 8) > 0x80);
        // The blue of the marks of cut lines, in BGRA or RGBA. Not the colored edges of text.
        int MarkPixels() => ViewPixels(0).Count(p =>
        {
            int c0 = (byte)p, c1 = (byte)(p >> 8), c2 = (byte)(p >> 16);
            return Math.Abs(c1 - 0x9C) < 6 && Math.Abs(Math.Max(c0, c2) - 0xD6) < 6
                && Math.Abs(Math.Min(c0, c2) - 0x56) < 6;
        });
        var oneRow = TextPixels();
        Check(MarkPixels() > 5, "mark where a line goes on to the right");

        view.Focus();
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Check(view.FirstColumn == 8, "Right scrolls sideways");
        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
        Check(view.FirstColumn == 0, "Left scrolls back");
        window.MouseWheel(new Point(100, 100), new Vector(0, -1), RawInputModifiers.Shift);
        Check(view.FirstColumn == 8, "Shift and wheel scroll sideways");
        view.ScrollColumns(10_000);
        var end = view.FirstColumn;
        view.ScrollColumns(1);
        Check(end > 200 && end < 300 && view.FirstColumn == end, "sideways up to the end of the longest line");
        view.ScrollColumns(-10_000);
        view.Search = new Regex("end");
        Check(view.FirstColumn > 100 && view.FirstColumn <= 150, "search scrolls sideways to the match");
        view.Search = null;

        settings.WrapLines = true;
        tab.ApplySettings();
        Check(view.Wrap && view.FirstColumn == 0, "wrap setting applied");
        view.ScrollColumns(8);
        Check(view.FirstColumn == 0, "no sideways scroll with wrap");
        Check(TextPixels() > 2 * oneRow, "long lines wrap: all the text drawn");
        Check(MarkPixels() == 0, "no mark with wrap");
    }
    finally
    {
        window.Close();
    }
}

// The SD card of a DUT: switched off from the window, then its files, and a disk image.
static async Task CheckCard(MainWindow window, string tmp, Func<Task<string?>> powerState)
{
    var click = new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent);
    var tab = window.CurrentDut!;
    tab.CardButton.RaiseEvent(click);
    var card = window.CardShown(tab)!;
    Check(card.IsVisible && window.OpenCard(tab) == card, "one SD card window per DUT");
    Check(!card.Ready && card.State.Contains("is on, with the card") && card.PowerOffButton.IsVisible
        && !card.PutButton.IsEnabled, "the card waits for the DUT to be off");
    card.PowerOffButton.RaiseEvent(click);
    Check(card.Question == "Switch dut1 off?", "asked before switching off");
    card.YesButton.RaiseEvent(click);
    await WaitFor(() => card.Ready && !card.Busy && card.Entries.Any(e => e.Name == "BOOT.BIN"), "card read once off",
        () => card.State + " | " + card.Status);
    Check(await powerState() == "off" && card.Partitions.Count == 2 && card.Partitions[0] == "1: BOOT, vfat"
        && card.Directory == "1:/", "partitions and files");

    // A folder, files copied in, a question before replacing, files copied out.
    card.NewFolderButton.RaiseEvent(click);
    card.AskedName = "cardcheck";
    card.YesButton.RaiseEvent(click);
    await WaitFor(() => !card.Busy && card.Entries.Any(e => e is { Name: "cardcheck", Type: "dir" }), "folder created",
        () => card.Status);
    await card.OpenAsync("/cardcheck/");
    var data = new byte[300_000];
    new Random(7).NextBytes(data);
    var (a, b) = (Path.Combine(tmp, "a.bin"), Path.Combine(tmp, "b.txt"));
    File.WriteAllBytes(a, data);
    File.WriteAllText(b, "hello");
    await card.CopyHereAsync(new List<string> { a, b });
    Check(card.Directory == "1:/cardcheck/" && card.Entries.Select(e => (e.Name, e.Size)).SequenceEqual(
        new[] { ("a.bin", 300_000L), ("b.txt", 5L) }) && card.Status.StartsWith("Copied 2 files"), "files copied to the card");
    await card.CopyHereAsync(new List<string> { a });
    Check(card.Question.StartsWith("Replace a.bin on the card?"), "asked before replacing a file");
    card.NoButton.RaiseEvent(click);
    Check(card.Question == "", "not replaced");
    Check(card.State.StartsWith("The card is with the board") && card.StateShown && card.StatusShown,
        "state and status drawn in the color of the theme");
    var back = Path.Combine(tmp, "a-back.bin");
    await card.GetAsync(new[] { ("a.bin", back) });
    Check(File.ReadAllBytes(back).SequenceEqual(data) && card.Status.StartsWith("Copied a.bin"), "file copied back");
    await card.DeleteAsync(new[] { "a.bin" });
    Check(card.Entries.Select(e => e.Name).SequenceEqual(new[] { "b.txt" }), "file deleted");
    card.UpButton.RaiseEvent(click);
    await WaitFor(() => !card.Busy && card.Directory == "1:/", "up");
    await card.DeleteAsync(new[] { "cardcheck" });
    Check(!card.Entries.Any(e => e.Name == "cardcheck") && card.Entries.Any(e => e.Name == "BOOT.BIN"),
        "folder deleted with what it holds");

    // A disk image, read back.
    var image = Path.Combine(tmp, "disk.img");
    File.WriteAllBytes(image, data);
    card.AskImage(image);
    Check(card.Question.StartsWith("Write disk.img (292.97 KB)") || card.Question.StartsWith("Write disk.img (293.0 KB)"),
        "asked before writing an image");
    card.VerifyBox.IsChecked = true;
    card.YesButton.RaiseEvent(click);
    await WaitFor(() => !card.Busy && card.Status.StartsWith("Image written: 293.0 KB in")
        && card.Status.EndsWith("read back and checked."), "image written and checked", () => card.Status);

    // Back on.
    await tab.SwitchPower(true);
    await WaitFor(() => !card.Ready && card.State.Contains("is on"), "the card waits again once on");
    card.Close();
    await WaitFor(() => window.CardShown(tab) == null, "card window closed");
}

// Setup: the hardware that each DUT uses, moved from one DUT to another. The board of the tests allows it.
static async Task CheckSetup(MainWindow window, List<string> names, BooBootClient holder)
{
    if (!names.Contains("dut1") || !names.Contains("dut2") || !names.Contains("dut3"))
        return;
    // Each DUT has its USB-SD-Mux, except dut3: how the board of the tests is left, and how it starts.
    using var board = new BooBootClient(window.CurrentDut!.Url);
    static Dictionary<string, Dictionary<string, Dictionary<string, string>>> Serials(string a, string b, string c) => new()
    {
        ["dut1"] = new() { ["sdmux"] = new() { ["serial"] = a } },
        ["dut2"] = new() { ["sdmux"] = new() { ["serial"] = b } },
        ["dut3"] = new() { ["sdmux"] = new() { ["serial"] = c } },
    };
    await board.SetupChangeAsync(Serials("FAKE0001", "FAKE0002", "none"), force: true);
    var click = new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent);
    Check(window.SetupButtonShown, "Setup button for a board");
    var setup = window.OpenSetup()!;
    await WaitFor(() => setup.DutNames.Count == names.Count && setup.Message.StartsWith("What each DUT"), "setup shown",
        () => setup.Message);
    Check(window.SetupShown == setup && window.OpenSetup() == setup, "one setup window");
    Check(setup.Pending == "", "nothing changed");
    // Taking the USB-SD-Mux of another DUT: that DUT goes without it, as a note says.
    setup.Choose("dut3", "mux", "FAKE0001");
    Check(setup.NoteOf("dut1") == "dut1 goes without USB-SD-Mux FAKE0001: dut3 has it now."
        && setup.TextsOf("dut2", "mux").Contains("FAKE0001 (fast), used by dut3"), "a choice taken from another DUT");
    Check(setup.Pending == "dut1: USB-SD-Mux none (was FAKE0001)\ndut3: USB-SD-Mux FAKE0001 (was none)", "changes listed");
    // A relay through the USB-SD-Mux cannot go without one: the board says so.
    setup.Choose("dut1", "relay", "sdmux:0");
    setup.ApplyButton.RaiseEvent(click);
    Check(setup.Confirming && setup.ConfirmText.Contains("cannot restart its server by itself"),
        "asked before applying, a server that does not restart by itself says so");
    setup.ConfirmButton.RaiseEvent(click);
    await WaitFor(() => setup.ConfirmText.Contains("needs a USB-SD-Mux"), "the board refuses a relay without a USB-SD-Mux",
        () => setup.ConfirmText);
    Check(!setup.ConfirmButton.IsEnabled, "nothing to apply again");
    // The edits are dropped by reading the board again: dut2 has the same relay line, which a choice would take from it.
    await setup.LoadAsync();
    setup.Choose("dut3", "mux", "FAKE0001");
    // Another client has a session: asked again, then forced.
    await holder.OpenSessionAsync("somebody", force: true);
    setup.CancelButton.RaiseEvent(click);
    setup.ApplyButton.RaiseEvent(click);
    setup.ConfirmButton.RaiseEvent(click);
    await WaitFor(() => setup.ConfirmText.StartsWith("In use: dut2 (somebody)")
        && (string?)setup.ConfirmButton.Content == "Apply anyway", "asked again while a DUT is in use", () => setup.ConfirmText);
    setup.ConfirmButton.RaiseEvent(click);
    await WaitFor(() => setup.Status.StartsWith("Saved.") && setup.Pending == "", "applied, and read again", () => setup.Status);
    var shown = (await board.SetupAsync()).GetProperty("duts").EnumerateArray().ToDictionary(
        d => d.GetProperty("name").GetString()!, d => d.GetProperty("sdmux").GetProperty("serial").GetString());
    Check(shown["dut1"] == "none" && shown["dut2"] == "FAKE0002" && shown["dut3"] == "FAKE0001", "the board keeps it");
    // Back as it was: taking it back from dut3.
    setup.Choose("dut1", "mux", "FAKE0001");
    Check(setup.NoteOf("dut3").Contains("goes without USB-SD-Mux FAKE0001: dut1 has it now."), "taken back");
    setup.ApplyButton.RaiseEvent(click);
    setup.ConfirmButton.RaiseEvent(click);
    await WaitFor(() => setup.ConfirmText.StartsWith("In use: "), "asked again", () => setup.ConfirmText);
    setup.ConfirmButton.RaiseEvent(click);
    await WaitFor(() => setup.Status.StartsWith("Saved.") && setup.Pending == "", "back as it was", () => setup.Status);
    // A relay of a relay board on the network: its other relays are choices, and one relay goes to one DUT.
    await board.SetupChangeAsync(new() { ["dut3"] = new() { ["power"] = new()
        { ["backend"] = "relaynet", ["relaynet_host"] = "10.0.0.5", ["relaynet_relay"] = "2" } } }, force: true);
    await setup.LoadAsync();
    Check(setup.TextsOf("dut1", "relay").Contains("Relay 2 of the relay board 10.0.0.5, used by dut3")
        && setup.TextsOf("dut1", "relay").Contains("Relay 8 of the relay board 10.0.0.5"), "relays of a relay board");
    setup.Choose("dut1", "relay", "relaynet:10.0.0.5:2");
    Check(setup.NoteOf("dut3") == "dut3 goes without relay 2 of the relay board 10.0.0.5: dut1 has it now."
        && setup.Pending == "dut1: relay 2 of the relay board 10.0.0.5 (was relay on GPIO line GPIO17)\n"
        + "dut3: no relay (was relay 2 of the relay board 10.0.0.5)", "a relay of a relay board taken from another DUT");
    // Back as it was: dut3 without relay.
    await board.SetupChangeAsync(new() { ["dut3"] = new() { ["power"] = new() { ["backend"] = "none" } } }, force: true);
    await holder.CloseSessionAsync();
    setup.Close();
    await WaitFor(() => window.SetupShown == null, "setup closed");
}

// The conditions of a Raspberry Pi, from the load of the board.
static void CheckPi()
{
    static (bool Current, List<string> Lines) Of(string json) =>
        MainWindow.PiConditions(JsonDocument.Parse(json).RootElement);
    Check(Of("""{"cpu": 1}""").Lines.Count == 0 && Of("""{"pi": null}""").Lines.Count == 0
        && Of("""{"pi": {"now": [], "seen": {}}}""").Lines.Count == 0, "Raspberry Pi: nothing without condition");
    var now = Of("""{"pi": {"now": ["under-voltage"], "seen": {"under-voltage": 1762937000.5, "throttled": null}}}""");
    Check(now.Current && now.Lines.Count == 2 && now.Lines[0].StartsWith("Under-voltage now: the power supply")
        && now.Lines[1] == "CPU throttled before the server started",
        "Raspberry Pi: under-voltage now, throttled before");
    var earlier = Of("{\"pi\": {\"now\": [], \"seen\": {\"under-voltage\": "
        + DateTimeOffset.Now.ToUnixTimeSeconds() + "}}}");
    Check(!earlier.Current && Regex.IsMatch(earlier.Lines.Single(), @"^Under-voltage at \d\d:\d\d:\d\d$"),
        "Raspberry Pi: under-voltage earlier today");
    Check(MainWindow.IsOlder("0.9.2", "0.9.5") && MainWindow.IsOlder("0.9.5", "0.10.0")
        && !MainWindow.IsOlder("0.9.5", "0.9.5") && !MainWindow.IsOlder("0.10.0", "0.9.5")
        && !MainWindow.IsOlder("dev", "0.9.5") && !MainWindow.IsOlder("0.9.2", "0.0.0-dev"),
        "older server: releases only");
}

static async Task CheckAll(string url, string? screenshot)
{
    CheckSearch();
    CheckWrap();
    CheckPi();
    var tmp = Directory.CreateTempSubdirectory("booboot-console-");
    using var dut = new BooBootClient(url);
    await dut.OpenSessionAsync("console-check", force: true);
    var windows = new List<MainWindow>();
    try
    {
        await CheckWindow(dut, tmp.FullName, url, screenshot, windows.Add);
        if ((await dut.StatusAsync()).TryGetProperty("duts", out var duts) && duts.GetArrayLength() > 1)
            await CheckDuts(url, tmp.FullName, screenshot, windows.Add);
    }
    finally
    {
        foreach (var window in windows)
            window.Close();
        await dut.CloseSessionAsync();
        tmp.Delete(true);
    }
}

static async Task CheckWindow(BooBootClient dut, string tmp, string url, string? screenshot,
    Action<MainWindow> created)
{
    var bootFile = Path.Combine(tmp, "BOOT.BIN");
    File.WriteAllText(bootFile, "boot");

    // Output from before the viewer starts: shown, but not logged.
    await dut.PowerOffAsync();
    await dut.PutFileAsync(bootFile, "1:/BOOT.BIN");
    await dut.PowerOnAsync();
    Check((await dut.ExpectAsync("login: $", since: "boot", timeout: 10)).Matched, "boot before the viewer");
    await dut.PowerOffAsync();

    var settings = new Settings { LogFolder = tmp, LogOnConnect = true, NewLogAtPowerOn = true };
    var window = new MainWindow(settings, url, persist: false) { Width = 1180, Height = 540 };
    created(window);
    window.Show();
    Check(window.Icon != null, "window icon");
    Check(Regex.IsMatch(MainWindow.ProgramName, @"^BooBoot Console \d+\.\d+\.\d+")
        && window.Title == MainWindow.ProgramName, "version of the program in the title");
    await WaitFor(() => window.Status.Contains("Connected") && window.Status.Contains("used by console-check"),
        "connected", () => window.Status);
    // The window is at 127.0.0.1: it shows another address of the server, and keeps none for an address.
    var addresses = (await dut.StatusAsync()).GetProperty("network").GetProperty("addresses");
    if (addresses.GetArrayLength() > 0)
        await WaitFor(() => window.Status.Contains($"also at {addresses[0].GetString()}:{new Uri(url).Port}"),
            "other address of the server shown", () => window.Status);
    Check(settings.Addresses.Count == 0, "no address kept for a server given by address");
    await WaitFor(() => window.Buffer.GetAllText().Contains("U-Boot 2024.01"), "output from before the viewer");
    var firstLog = window.LogPath;
    Check(firstLog != null && firstLog.StartsWith(Path.Combine(tmp, "dut1-")), "log started on connect");

    await dut.PowerOnAsync();
    await WaitFor(() => window.Buffer.Pending.EndsWith("login: "), "live output");
    await dut.RunAsync("root", timeout: 5);
    await dut.RunAsync("uname -a", timeout: 5);
    // The whole line, then it is in the log.
    await WaitFor(() => window.Buffer.GetAllText().Contains("Linux fake 6.6.0-fake #1 SMP armv7l GNU/Linux\n"),
        "command output");
    var text = window.Buffer.GetAllText();
    Check(text.Contains("---- power off ") && text.Contains("---- power on "), "power markers");
    var ok = Enumerable.Range(0, window.Buffer.Count).Select(i => window.Buffer[window.Buffer.First + i])
        .First(l => l.Text.Contains("OK Reached target"));
    Check(ok.Runs != null && ok.Runs.Any(r => r.Style.Fg == 3), "colors");

    var secondLog = window.LogPath!;
    Check(secondLog != firstLog, "new log at power on");
    var first = File.ReadAllText(firstLog!);
    Check(!first.Contains("U-Boot") && !first.Contains("power on"), "first log without the earlier output");
    var second = File.ReadAllLines(secondLog);
    Check(second[0].StartsWith("---- power on ") && second.Contains("U-Boot 2024.01 (fake)")
        && second.Contains("Linux fake 6.6.0-fake #1 SMP armv7l GNU/Linux"), "second log");
    // The Log menu.
    var (startLog, stopLog) = (window.LogMenuItems[0], window.LogMenuItems[1]);
    Check(stopLog.IsEnabled, "stop log enabled while logging");
    stopLog.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
    Check(window.LogPath == null && !stopLog.IsEnabled, "log stopped from the menu");
    startLog.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
    Check(window.LogPath != null && window.LogPath != secondLog && stopLog.IsEnabled, "new log from the menu");

    var frame = window.CaptureRenderedFrame()!;
    if (screenshot != null)
        frame.Save(screenshot, new PngBitmapEncoderOptions());
    Check(CountPixels(frame, 0x0D, 0xBC, 0x79) > 20, "green text drawn");

    // Scrolled up, the view stays where it is when output comes.
    window.Height = 250;
    await Task.Delay(100);
    window.KeyPressQwerty(Avalonia.Input.PhysicalKey.PageUp, Avalonia.Input.RawInputModifiers.None);
    Check(!window.Terminal.Follow, "page up stops following");
    var origin = window.Terminal.TranslatePoint(default, window)!.Value;
    var area = new PixelRect((int)origin.X, (int)origin.Y, (int)window.Terminal.Bounds.Width - 30,
        (int)window.Terminal.Bounds.Height);
    var before = Pixels(window.CaptureRenderedFrame()!, area);
    await dut.WriteAsync("echo more", newline: true);
    await WaitFor(() => window.Buffer.GetAllText().Contains("\nmore"), "more output");
    Check(before.SequenceEqual(Pixels(window.CaptureRenderedFrame()!, area)), "view kept while scrolled up");
    window.KeyPressQwerty(Avalonia.Input.PhysicalKey.End, Avalonia.Input.RawInputModifiers.None);
    Check(window.Terminal.Follow, "end follows again");
    window.Terminal.SelectAll();
    Check(window.Terminal.SelectedText.Contains("U-Boot 2024.01") && window.Terminal.SelectedText.EndsWith("# "),
        "select all");
    window.Terminal.ClearSelection();

    // Typing: read only until Take control.
    window.KeyTextInput("x");
    await WaitFor(() => window.Status.Contains("read only"), "keys refused while read only");
    await dut.CloseSessionAsync();
    await window.TakeControl();
    await WaitFor(() => window.Status.Contains("in control") && window.CurrentDut!.InControl, "control taken");
    Check((await dut.StatusAsync()).GetProperty("session").GetProperty("client").GetString()!
        .StartsWith("BooBoot Console "), "session in the name of the program");
    var alive = false;
    for (var i = 0; i < 50 && !alive; i++)
    {
        alive = (await dut.StatusAsync()).GetProperty("session").GetProperty("alive").ValueKind == JsonValueKind.True;
        await Task.Delay(100);
    }
    Check(alive, "heartbeat while in control");
    window.KeyTextInput("echo typedd");
    window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
    window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
    await WaitFor(() => Regex.IsMatch(window.Buffer.GetAllText(), @"echo typed *\ntyped\n"), "typed command");
    // While typing, Ctrl+Shift+F finds: the keys go to the find bar, not to the DUT, until Escape.
    window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control | RawInputModifiers.Shift);
    var typingTab = window.CurrentDut!;
    Check(typingTab.FindBar.IsVisible, "Ctrl+Shift+F shows the find bar while typing");
    window.KeyTextInput("typed");
    Check(typingTab.View.MatchCount >= 2 && typingTab.FindStatus.EndsWith($" of {typingTab.View.MatchCount}"),
        "find bar takes the keys");
    window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
    Check(!typingTab.FindBar.IsVisible && typingTab.View.MatchCount == 0 && window.Terminal.Typing,
        "Escape closes the find bar");
    window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
    await WaitFor(() => window.Buffer.GetAllText().Contains("^C"), "Ctrl+C sent");
    var clipboard = window.Clipboard;
    if (clipboard != null)
    {
        await clipboard.SetTextAsync("echo pasted\n");
        window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
        await WaitFor(() => Regex.IsMatch(window.Buffer.GetAllText(), @"echo pasted *\npasted\n"), "pasted command");
    }

    // Another client takes the DUT: the next key ends the control.
    using var other = new BooBootClient(url);
    await other.OpenSessionAsync("colleague", force: true);
    window.KeyTextInput("y");
    await WaitFor(() => window.Status.Contains("control lost: the DUT is used by colleague"), "control lost",
        () => window.Status);
    Check(!window.Terminal.Typing, "read only again");
    await window.TakeControl(force: true);
    await WaitFor(() => window.Status.Contains("in control"), "control taken over");

    // The power button works in control. Power off asks first.
    var powerButton = window.Power;
    Func<Task<string?>> PowerState = async () =>
        (await dut.StatusAsync()).GetProperty("power").GetProperty("state").GetString();
    Action ClickPower = () => powerButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(
        Avalonia.Controls.Button.ClickEvent));
    Check(powerButton.IsEnabled && (string?)powerButton.Content == "Power off", "power button in control, DUT on");
    ClickPower();
    await WaitFor(() => window.AskingPowerOff, "power off asks first");
    window.AnswerPowerOff(false);
    Check(!window.AskingPowerOff && await PowerState() == "on", "power off canceled");
    ClickPower();
    await WaitFor(() => window.AskingPowerOff, "power off asks again");
    window.AnswerPowerOff(true);
    await WaitFor(() => (string?)powerButton.Content == "Power on" && powerButton.IsEnabled, "button after power off");
    Check(await PowerState() == "off", "DUT off");
    ClickPower();
    await WaitFor(() => (string?)powerButton.Content == "Power off" && powerButton.IsEnabled, "button after power on");
    Check(await PowerState() == "on", "DUT on");
    await CheckCard(window, tmp, PowerState);

    // The DUT panel: name, address and details, and the label, set in control, shown with the name.
    var tab = window.CurrentDut!;
    window.OpenDutPanel();
    await WaitFor(() => window.DutPanelOpen && window.DutPanelText.Contains("BooBoot "), "DUT panel",
        () => window.DutPanelText);
    var panel = window.DutPanelText.Split('\n');
    Check(panel[0] == "dut1" && panel[1].EndsWith("/duts/dut1") && panel[4].Contains(" baud")
        && panel[5].EndsWith("relay, on") && window.CanSetLabel, "DUT panel content");
    await window.SetLabelFromPanel("ZCU102 rev B");
    await WaitFor(() => tab.Label == "ZCU102 rev B" && window.Title == "ZCU102 rev B (dut1) - " + MainWindow.ProgramName
        && window.Status.Contains("ZCU102 rev B (dut1)") && window.DutPanelText.Contains("\nLabel set\n"),
        "label shown", () => window.Status);
    Check((await dut.StatusAsync()).GetProperty("label").GetString() == "ZCU102 rev B", "label on the server");
    await window.SetLabelFromPanel("");
    await WaitFor(() => tab.Label == "" && window.Title == "dut1 - " + MainWindow.ProgramName, "label removed");

    await window.ReleaseControl();
    Check(!powerButton.IsEnabled, "power button off without control");
    Check(!window.CanSetLabel && window.DutPanelText.Contains("Take control to change it"), "panel without control");
    Check(!await tab.SetLabel("x") && window.Status.Contains("take control to set the label"),
        "no label without control");
    Check(!(await dut.StatusAsync()).GetProperty("session").GetProperty("active").GetBoolean(), "control released");

    await dut.OpenSessionAsync("console-check");
    await dut.PowerOffAsync();
    await dut.DeleteAsync("1:/BOOT.BIN");
    await dut.CloseSessionAsync();

    // Closing the window releases the session.
    await window.TakeControl();
    await WaitFor(() => window.Status.Contains("in control"), "control taken before closing");
    window.Close();
    await WaitFor(() => window.LogPath == null, "log closed with the window");
    Check(!(await dut.StatusAsync()).GetProperty("session").GetProperty("active").GetBoolean(),
        "session released with the window");
}

// A board with several DUTs: a tab for each, or all at once.
static async Task CheckDuts(string url, string tmp, string? screenshot, Action<MainWindow> created)
{
    var settings = new Settings { LogFolder = tmp, LogPrefix = "lab", LogOnConnect = true };
    var window = new MainWindow(settings, url, persist: false) { Width = 1180, Height = 540 };
    created(window);
    window.Show();
    using var board = new BooBootClient(url);
    var names = (await board.StatusAsync()).GetProperty("duts").EnumerateArray().Select(d => d.GetString()!).ToList();
    await WaitFor(() => window.Duts.Count == names.Count && window.Duts.All(d => d.Live),
        "a tab for each DUT", () => window.Status);
    var (first, second) = (window.Duts[0], window.Duts[1]);
    Check(first.Name == "dut1" && second.Name == "dut2" && window.CurrentDut == first && window.TabsShown
        && window.Title == "dut1 - " + MainWindow.ProgramName, "tabs, the first DUT shown");
    Check(Path.GetFileName(second.LogPath)!.StartsWith("lab-dut2-"), "log file with the prefix and the DUT name");

    // A DUT without relay, like dut3 of the fake board of the tests: no power button, no power state.
    if (window.Duts.FirstOrDefault(d => d.Name == "dut3") is DutTab third)
    {
        await WaitFor(() => third.Details != null, "details of dut3");
        window.SelectDut(third);
        Check(!third.HasRelay && !window.Power.IsVisible && !window.Status.Contains("power "), "no power button");
        Check(!third.CardButton.IsVisible && first.CardButton.IsVisible, "SD card button only with a USB-SD-Mux");
        window.OpenDutPanel();
        await WaitFor(() => window.DutPanelOpen && window.DutPanelText.Contains("BooBoot "), "DUT panel of dut3");
        var panel = window.DutPanelText.Split('\n');
        Check(panel[4].Contains(" baud") && panel[5] == "no relay" && panel[6] == "no USB-SD-Mux",
            "DUT panel says what is missing");
        window.CloseDutPanel();
        await WaitFor(() => !window.DutPanelOpen, "DUT panel closed");
        window.SelectDut(first);
        Check(window.Power.IsVisible, "power button of dut1");
    }

    // Output of the other DUT marks its tab.
    var bootFile = Path.Combine(tmp, "BOOT.BIN");
    File.WriteAllText(bootFile, "boot");
    using var dut2 = new BooBootClient(BooBootClient.DutUrl(url, "dut2"));
    await dut2.OpenSessionAsync("console-check", force: true);
    await dut2.PutFileAsync(bootFile, "1:/BOOT.BIN");
    await dut2.PowerOnAsync();
    Check((await dut2.ExpectAsync("login: $", since: "boot", timeout: 10)).Matched, "dut2 boots");
    await dut2.RunAsync("root", timeout: 5);
    await dut2.RunAsync("echo only-on-dut2", timeout: 5);
    await WaitFor(() => second.Buffer.GetAllText().Contains("\nonly-on-dut2") && second.NewOutput,
        "new output of the other DUT");
    Check(!first.Buffer.GetAllText().Contains("only-on-dut2") && !first.NewOutput, "output in its tab only");

    // Ctrl+Tab and Ctrl+Shift+Tab go through the DUTs, the status and buttons follow.
    window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Control);
    Check(window.CurrentDut == second && !second.NewOutput && window.Status.Contains("dut2    power on")
        && window.Title == "dut2 - " + MainWindow.ProgramName, "Ctrl+Tab shows the next DUT");
    window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
    Check(window.CurrentDut == first && window.Status.Contains("dut1    power off"), "Ctrl+Shift+Tab, the previous");
    window.SelectDut(second);

    // All the DUTs at once, side by side or top and bottom. The one clicked or typed into is the current one.
    window.SetLayout("columns");
    await WaitFor(() => window.Duts.All(d => d.Shown) && first.Pane.Bounds.Width > 0
        && second.Pane.Bounds.X > first.Pane.Bounds.Right && second.Pane.Bounds.Y == first.Pane.Bounds.Y,
        "side by side");
    Check(second.Bar.Classes.Contains("current") && !first.Bar.Classes.Contains("current")
        && second.Bar.BorderBrush is Avalonia.Media.ISolidColorBrush { Color.A: > 0 }
        && first.Bar.BorderBrush is Avalonia.Media.ISolidColorBrush { Color.A: 0 }, "the current DUT stands out");
    Check(!window.TabStripShown && window.TabsShown, "titles in place of the tabs, the DUTs and Layout buttons kept");
    first.View.Focus();
    Check(window.CurrentDut == first && window.Title == "dut1 - " + MainWindow.ProgramName
        && first.Bar.Classes.Contains("current"), "the DUT clicked becomes the current one");
    await dut2.RunAsync("echo shown-at-once", timeout: 5);
    await WaitFor(() => second.Buffer.GetAllText().Contains("\nshown-at-once"), "output of a DUT shown");
    Check(!second.NewOutput, "no new output mark for a DUT shown");
    var screen = window.CaptureRenderedFrame()!;
    if (screenshot != null)
        screen.Save(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(screenshot))!, "console-split.png"),
            new PngBitmapEncoderOptions());
    window.SetLayout("rows");
    await WaitFor(() => second.Pane.Bounds.Y > first.Pane.Bounds.Bottom && second.Pane.Bounds.X == first.Pane.Bounds.X,
        "top and bottom");
    Check(new Settings().Layout == "tabs" && settings.Layout == "rows", "layout kept in the settings");
    second.View.Focus();
    window.SetLayout("tabs");
    await WaitFor(() => window.CurrentDut == second && second.Shown && window.Duts.Count(d => d.Shown) == 1
        && window.TabStripShown, "tabs again, the current DUT shown");

    // A label set by another client shows in the tab.
    await dut2.SetLabelAsync("bench 3");
    await WaitFor(() => second.DisplayName == "bench 3 (dut2)", "label of another client", () => second.Status);
    await dut2.SetLabelAsync("");
    await WaitFor(() => second.DisplayName == "dut2", "label removed by another client");

    // A DUT in its own window: the same view, bar and keys, its tab kept here. Closed, it comes back here.
    window.SelectDut(first);
    window.Detach(second);
    var own = window.WindowOf(second)!;
    Check(own.IsVisible && own.Content == second.Pane && second.Detached && second.Shown && window.CurrentDut == first
        && window.Duts.Contains(second) && own.Title == "dut2 - " + MainWindow.ProgramName
        && settings.DutWindows[url].ContainsKey("dut2"), "DUT in its own window, its tab kept, remembered");
    await dut2.RunAsync("echo in-own-window", timeout: 5);
    await WaitFor(() => second.Buffer.GetAllText().Contains("\nin-own-window") && !second.NewOutput,
        "output in its own window");
    second.View.Focus();
    Check(window.CurrentDut == first, "the main window keeps its DUT");
    own.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
    Check(second.FindBar.IsVisible && !first.FindBar.IsVisible, "Ctrl+F in its own window");
    second.CloseFind();
    second.PropertiesButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
    await WaitFor(() => window.DutPanelOpen && window.DutPanelText.StartsWith("dut2\n"), "DUT panel in its own window");
    window.CloseDutPanel();
    window.SelectDut(second);
    Check(window.DetachedNoteShown && window.CurrentDut == second, "a note here for the DUT in its own window");
    window.SelectDut(first);
    Check(!window.DetachedNoteShown, "no note for a DUT here");
    own.Close();
    await WaitFor(() => !second.Detached, "window closed");
    Check(window.WindowOf(second) == null && second.Pane.Parent == first.Pane.Parent && window.CurrentDut == second
        && !settings.DutWindows.ContainsKey(url), "closed: back here, forgotten");
    // Remembered, it opens in its own window again, where it was.
    window.Detach(second);
    var place = settings.DutWindows[url]["dut2"];
    var other = new MainWindow(settings, url, persist: false) { Width = 800, Height = 300 };
    created(other);
    other.Show();
    await WaitFor(() => other.Duts.Count == names.Count && other.Duts.Single(d => d.Name == "dut2").Detached,
        "in its own window again at the next start");
    var otherSecond = other.Duts.Single(d => d.Name == "dut2");
    var otherWindow = other.WindowOf(otherSecond)!;
    Check(otherWindow.Position == new PixelPoint(place.X, place.Y) && otherWindow.Width == place.Width
        && otherWindow.Height == place.Height, "where it was, with its size");
    other.Close();
    Check(other.WindowOf(otherSecond) == null && settings.DutWindows[url].ContainsKey("dut2"),
        "its window closed with the main window, still remembered");
    window.Attach(second);
    Check(!second.Detached && window.WindowOf(second) == null && window.CurrentDut == second
        && !settings.DutWindows.ContainsKey(url), "back from its button");

    await dut2.CloseSessionAsync();
    await CheckSetup(window, names, dut2);

    // Each DUT has its session.
    await window.TakeControl();
    await WaitFor(() => second.InControl && window.Status.Contains("in control"), "control of dut2");
    Check(window.Power.IsEnabled && (string?)window.Power.Content == "Power off", "power button of dut2");
    window.SelectDut(first);
    Check(!window.Power.IsEnabled && (string?)window.Power.Content == "Power on" && !first.InControl,
        "power button of dut1, not in control");
    window.SelectDut(second);
    await window.SwitchPower(false);
    Check(second.PowerState == "off", "dut2 off from its tab");

    // A hidden DUT is released, and stays hidden for the board.
    window.ShowDut("dut2", false);
    Check(window.Duts.Count == names.Count - 1 && window.CurrentDut == first && window.TabsShown
        && settings.HiddenDuts[url].SequenceEqual(new[] { "dut2" }), "DUT hidden, the tabs still shown");
    await WaitForAsync(async () => !(await dut2.StatusAsync()).GetProperty("session").GetProperty("active").GetBoolean(),
        "session of a hidden DUT released");
    foreach (var name in names.Skip(2))
        window.ShowDut(name, false);
    window.ShowDut("dut1", false);
    Check(window.Duts.Count == 1 && window.CurrentDut == first, "one DUT at least stays shown");
    var again = new MainWindow(settings, url, persist: false) { Width = 800, Height = 300 };
    created(again);
    again.Show();
    await WaitFor(() => again.Duts.Count == 1 && again.Status.Contains("Connected"), "window after a DUT was hidden");
    Check(again.CurrentDut!.Name == "dut1" && again.TabsShown, "hidden DUT remembered");
    again.Close();
    foreach (var name in names.Skip(1))
        window.ShowDut(name, true);
    await WaitFor(() => window.Duts.Count == names.Count && window.Duts.All(d => d.Live),
        "DUTs shown again");
    Check(!settings.HiddenDuts.ContainsKey(url), "nothing hidden");

    // The load of the board, and the BooBoot log: the messages of its server, shown from the DUTs button.
    await WaitFor(() => window.ActivityShown && window.ActivityText.Contains("CPU ")
        && window.ActivityText.Contains("To the board: ") && window.ActivityText.Contains(" used"), "load of the board",
        () => window.ActivityText);
    Check(!window.PiWarningShown, "no warning sign for a board that is not a Raspberry Pi");
    Check(!window.VersionNoteShown, "no note to update a server run from the sources");
    window.ShowBoardLog(true);
    await WaitFor(() => window.BoardLog is DutTab shownLog && shownLog.Live
        && shownLog.Buffer.GetAllText().Contains(" INFO booboot: BooBoot "), "BooBoot log shown");
    var boardLog = window.BoardLog!;
    Check(window.Duts.Count == names.Count && settings.BoardLogs.SequenceEqual(new[] { url })
        && !boardLog.ControlButton.IsVisible && !boardLog.PowerButton.IsVisible && !boardLog.PropertiesButton.IsVisible
        && boardLog.LogButton.IsVisible && boardLog.Status.StartsWith("BooBoot log    "),
        "BooBoot log: read only, not a DUT, remembered for the board");
    window.ShowBoardLog(false);
    Check(window.BoardLog == null && settings.BoardLogs.Count == 0, "BooBoot log hidden");

    // The address of one DUT shows that DUT only, also with the layout of several at once. Given at start, like on
    // the command line of another instance, it is not kept as the address of the next start.
    var singleSettings = new Settings { LogFolder = tmp, Url = url, Layout = "columns" };
    var single = new MainWindow(singleSettings, BooBootClient.DutUrl(url, "dut2"), persist: false);
    created(single);
    single.Show();
    await WaitFor(() => single.Status.Contains("Connected"), "window of one DUT");
    Check(single.Duts.Count == 1 && single.CurrentDut!.Name == "dut2" && !single.TabsShown
        && single.CurrentDut.Shown && single.CurrentDut.Bar.IsVisible,
        "the address of one DUT shows that DUT only, without tabs");
    Check(singleSettings.Url == url, "address given at start not kept");
    single.Close();

    await dut2.OpenSessionAsync("console-check", force: true);
    await dut2.DeleteAsync("1:/BOOT.BIN");
    await dut2.CloseSessionAsync();
}

static async Task WaitFor(Func<bool> condition, string what, Func<string>? state = null)
{
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (!condition())
    {
        if (DateTime.UtcNow > deadline)
            throw new Exception($"timeout: {what} {state?.Invoke()}");
        await Task.Delay(20);
    }
    Check(true, what);
}

static async Task WaitForAsync(Func<Task<bool>> condition, string what)
{
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (!await condition())
    {
        if (DateTime.UtcNow > deadline)
            throw new Exception($"timeout: {what}");
        await Task.Delay(100);
    }
    Check(true, what);
}

static unsafe int CountPixels(WriteableBitmap bitmap, byte r, byte g, byte b)
{
    using var fb = bitmap.Lock();
    var count = 0;
    for (var y = 0; y < fb.Size.Height; y++)
    {
        var row = (uint*)(fb.Address + y * fb.RowBytes);
        for (var x = 0; x < fb.Size.Width; x++)
        {
            var p = row[x];
            // BGRA or RGBA: accept both orders. Text edges are blended with the background.
            int c0 = (byte)p, c1 = (byte)(p >> 8), c2 = (byte)(p >> 16);
            if (Math.Abs(c1 - g) < 24 && ((Math.Abs(c0 - b) < 24 && Math.Abs(c2 - r) < 24)
                                          || (Math.Abs(c0 - r) < 24 && Math.Abs(c2 - b) < 24)))
                count++;
        }
    }
    return count;
}

static unsafe uint[] Pixels(WriteableBitmap bitmap, PixelRect area)
{
    using var fb = bitmap.Lock();
    var pixels = new uint[area.Width * area.Height];
    for (var y = 0; y < area.Height; y++)
        new ReadOnlySpan<uint>((uint*)(fb.Address + (area.Y + y) * fb.RowBytes) + area.X, area.Width)
            .CopyTo(pixels.AsSpan(y * area.Width));
    return pixels;
}

static void Check(bool ok, string what)
{
    if (!ok)
        throw new Exception("check failed: " + what);
    Console.WriteLine("ok: " + what);
}

class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
