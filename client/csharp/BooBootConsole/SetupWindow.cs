using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BooBoot;

namespace BooBootConsole;

/// <summary>
/// The hardware that each DUT of a board uses: its USB-SD-Mux, relay and serial adapter. A choice that another DUT
/// has takes it from that DUT. The board keeps the changes in its files and restarts, which switches every DUT off.
/// </summary>
public sealed class SetupWindow : Window
{
    static readonly string[] Bauds = { "9600", "19200", "38400", "57600", "115200", "230400", "460800", "921600", "1500000" };
    static readonly IBrush NoteBrush = new SolidColorBrush(Color.Parse("#D29922"));

    // What a DUT uses now, or as chosen. Relay: none, command, gpio:LINE:CHIP, sdmux:0, sdmux:1, relaynet:HOST:N.
    sealed class Row
    {
        public string Name = "";
        public string Mux = "", Relay = "none", Device = "auto", Baud = "921600";
        public bool ActiveLow;
        public string LoadedMux = "", LoadedRelay = "none", LoadedDevice = "auto", LoadedBaud = "921600";
        public bool LoadedActiveLow;
        // The line and chip of the relay in the file, and the backend: kept when the relay is not changed.
        public string LoadedLine = "", LoadedChip = "";
        public readonly ComboBox MuxBox = new(), RelayBox = new(), DeviceBox = new(), BaudBox = new();
        public readonly CheckBox LowBox = new() { Content = "Switches on with a low input (active low)" };
        public readonly TextBlock Note = new() { Foreground = NoteBrush, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        public List<string> MuxValues = new(), RelayValues = new(), DeviceValues = new();
    }

    readonly BooBootClient client;
    readonly List<Row> rows = new();
    readonly StackPanel list = new() { Spacing = 10 };
    readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock confirmText = new() { TextWrapping = TextWrapping.Wrap };
    readonly Border confirmPanel = new() { Padding = new Thickness(10), IsVisible = false, Background = new SolidColorBrush(Color.Parse("#20808080")) };
    readonly StackPanel buttons = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    readonly TextBlock confirmWait = new();
    readonly string board;
    readonly CancellationTokenSource closing = new();
    List<(string Serial, string Model)> muxes = new();
    List<string> ports = new();
    List<(string Chip, string Name)> lines = new();
    int chips;
    string restartMode = "";
    bool building;
    bool forceNext;

    public SetupWindow(string board, IEnumerable<string> addresses)
    {
        this.board = board;
        client = new BooBootClient(board, TimeSpan.FromSeconds(10)) { Addresses = addresses.ToList() };
        Title = "Board setup - " + MainWindow.ProgramName;
        Width = 760;
        Height = 620;
        MinWidth = 480;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        ReloadButton.Click += async (_, _) => await LoadAsync();
        ApplyButton.Click += (_, _) => AskApply();
        CloseButton.Click += (_, _) => Close();
        ConfirmButton.Click += async (_, _) => await ApplyAsync(forceNext);
        CancelButton.Click += (_, _) =>
        {
            confirmPanel.IsVisible = false;
            forceNext = false;
        };
        buttons.Children.Add(status);
        buttons.Children.Add(ReloadButton);
        buttons.Children.Add(ApplyButton);
        buttons.Children.Add(CloseButton);
        DockPanel.SetDock(buttons, Dock.Bottom);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 8, 0, 0);
        var confirmButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Children = { ConfirmButton, CancelButton, confirmWait },
        };
        confirmPanel.Child = new StackPanel { Spacing = 8, Children = { confirmText, confirmButtons } };
        DockPanel.SetDock(confirmPanel, Dock.Bottom);
        DockPanel.SetDock(message, Dock.Top);
        Content = new DockPanel
        {
            Margin = new Thickness(12),
            Children =
            {
                buttons, confirmPanel, message, new ScrollViewer { Content = list, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto },
            },
        };
        Opened += async (_, _) => await LoadAsync();
        Closed += (_, _) =>
        {
            closing.Cancel();
            client.Dispose();
        };
    }

    public Button ReloadButton { get; } = new() { Content = "Reload" };

    public Button ApplyButton { get; } = new() { Content = "Apply...", IsEnabled = false };

    public Button CloseButton { get; } = new() { Content = "Close" };

    public Button ConfirmButton { get; } = new() { Content = "Apply and restart" };

    public Button CancelButton { get; } = new() { Content = "Cancel" };

    /// <summary>The text above the DUTs: why there is no setup, or what the DUTs show.</summary>
    public string Message => message.Text ?? "";

    /// <summary>The state: loading, saved, restarting, or the error of the board.</summary>
    public string Status => status.Text ?? "";

    /// <summary>The names of the DUTs shown.</summary>
    public IReadOnlyList<string> DutNames => rows.Select(r => r.Name).ToList();

    /// <summary>True while the question before applying shows.</summary>
    public bool Confirming => confirmPanel.IsVisible;

    /// <summary>The question before applying: what changes, and what the restart does.</summary>
    public string ConfirmText => confirmText.Text ?? "";

    /// <summary>The note under a DUT, like what it lost to another one.</summary>
    public string NoteOf(string dut) => Find(dut).Note.Text ?? "";

    /// <summary>Reads the setup of the board, and shows it.</summary>
    public async Task LoadAsync()
    {
        status.Text = "Loading...";
        confirmPanel.IsVisible = false;
        JsonElement setup;
        try
        {
            setup = await client.SetupAsync();
        }
        catch (BooBootException e)
        {
            Fail(e.Status == 404 ? "This board runs a BooBoot server without setup: update it." : e.Message);
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (!setup.GetProperty("enabled").GetBoolean())
        {
            Fail("Setup is off on this board. To turn it on, add these lines to /etc/booboot/server.ini on the board, "
                + "then run: sudo systemctl restart booboot\n\n[setup]\nenabled = yes");
            return;
        }
        restartMode = setup.GetProperty("restart").GetString() ?? "";
        var hardware = setup.GetProperty("hardware");
        muxes = hardware.GetProperty("sdmux").EnumerateArray()
            .Select(m => (m.GetProperty("serial").GetString() ?? "", m.GetProperty("model").GetString() ?? "")).ToList();
        ports = hardware.GetProperty("serial_ports").EnumerateArray().Select(p => p.GetString() ?? "").ToList();
        var gpio = hardware.GetProperty("gpio").EnumerateArray().ToList();
        chips = gpio.Count;
        lines = gpio.SelectMany(g => g.GetProperty("named").EnumerateArray()
            .Select(n => (g.GetProperty("chip").GetString() ?? "", n.GetProperty("name").GetString() ?? ""))).ToList();
        rows.Clear();
        list.Children.Clear();
        foreach (var d in setup.GetProperty("duts").EnumerateArray())
        {
            if (!string.IsNullOrEmpty(d.GetProperty("error").GetString()))
                continue;
            rows.Add(MakeRow(d));
        }
        foreach (var row in rows)
            list.Children.Add(Section(row));
        Redraw();
        Show($"What each DUT of {board} uses. A choice that another DUT has is taken from it. Applying restarts the "
            + "server of the board: every DUT is switched off, and all sessions end.", "");
    }

    // A message in place of the DUTs.
    void Fail(string text)
    {
        rows.Clear();
        list.Children.Clear();
        Show(text);
    }

    void Show(string text, string state = "")
    {
        message.Text = text;
        status.Text = state;
        if (rows.Count == 0 || state == "Restarting...")
            ApplyButton.IsEnabled = false;
        if (rows.Count == 0)
            list.Children.Clear();
    }

    Row MakeRow(JsonElement d)
    {
        string Text(string section, string key) => d.GetProperty(section).GetProperty(key).GetString() ?? "";
        var row = new Row { Name = d.GetProperty("name").GetString() ?? "" };
        row.Mux = row.LoadedMux = Text("sdmux", "serial");
        var backend = Text("power", "backend");
        row.LoadedLine = Text("power", "line");
        row.LoadedChip = Text("power", "chip");
        row.Relay = row.LoadedRelay = backend switch
        {
            "none" => "none",
            "sdmux" => "sdmux:" + Text("power", "sdmux_gpio"),
            "gpio" => $"gpio:{row.LoadedLine}:{row.LoadedChip}",
            "relaynet" => $"relaynet:{Text("power", "relaynet_host")}:{Text("power", "relaynet_relay")}",
            _ => "command",
        };
        row.ActiveLow = row.LoadedActiveLow = Text("power", "active_low") == "yes";
        row.Device = row.LoadedDevice = Text("console", "device");
        row.Baud = row.LoadedBaud = Text("console", "baudrate");
        row.MuxBox.SelectionChanged += (_, _) => Chosen(row, row.MuxBox, row.MuxValues, v => row.Mux = v, "USB-SD-Mux");
        row.RelayBox.SelectionChanged += (_, _) => Chosen(row, row.RelayBox, row.RelayValues, v => row.Relay = v, "relay line");
        row.DeviceBox.SelectionChanged += (_, _) => Chosen(row, row.DeviceBox, row.DeviceValues, v => row.Device = v, "serial adapter");
        row.BaudBox.SelectionChanged += (_, _) =>
        {
            if (!building && row.BaudBox.SelectedItem is string b)
                row.Baud = b;
        };
        row.LowBox.IsCheckedChanged += (_, _) =>
        {
            if (!building)
                row.ActiveLow = row.LowBox.IsChecked == true;
        };
        return row;
    }

    Control Section(Row row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowSpacing = 6, ColumnSpacing = 10 };
        void Add(string label, Control control)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var at = grid.RowDefinitions.Count - 1;
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(text, at);
            Grid.SetRow(control, at);
            Grid.SetColumn(control, 1);
            grid.Children.Add(text);
            grid.Children.Add(control);
        }
        foreach (var box in new[] { row.MuxBox, row.RelayBox, row.DeviceBox, row.BaudBox })
            box.HorizontalAlignment = HorizontalAlignment.Stretch;
        Add("USB-SD-Mux", row.MuxBox);
        Add("Relay", row.RelayBox);
        Add("", row.LowBox);
        Add("Serial adapter", row.DeviceBox);
        Add("Baud rate", row.BaudBox);
        Add("", row.Note);
        return new Border
        {
            BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.Parse("#40808080")),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(10),
            Child = new StackPanel
            {
                Spacing = 8, Children = { new TextBlock { Text = row.Name, FontWeight = FontWeight.SemiBold }, grid },
            },
        };
    }

    Row Find(string dut) => rows.FirstOrDefault(r => r.Name == dut) ?? throw new ArgumentException("no DUT " + dut);

    // Who has a choice: the other DUTs, for the kinds of hardware that two DUTs cannot share.
    static string Key(string kind, string value) =>
        kind == "USB-SD-Mux" && value is not ("" or "none") ? "mux:" + value
        : kind == "relay line" && (value.StartsWith("gpio:") || value.StartsWith("relaynet:")) ? value
        : kind == "serial adapter" && value is not ("auto" or "none") ? "dev:" + value
        : "";

    string Used(string kind, string value, Row except)
    {
        var key = Key(kind, value);
        return key == "" ? "" : string.Join(", ", rows.Where(r => r != except && Key(kind, KindValue(r, kind)) == key).Select(r => r.Name));
    }

    static string KindValue(Row r, string kind) => kind == "USB-SD-Mux" ? r.Mux : kind == "relay line" ? r.Relay : r.Device;

    void Chosen(Row row, ComboBox box, List<string> values, Action<string> set, string kind)
    {
        if (building || box.SelectedIndex < 0 || box.SelectedIndex >= values.Count)
            return;
        var value = values[box.SelectedIndex];
        set(value);
        foreach (var other in rows.Where(r => r != row))
            other.Note.IsVisible = false;
        var key = Key(kind, value);
        if (key != "")
        {
            foreach (var other in rows.Where(r => r != row && Key(kind, KindValue(r, kind)) == key))
            {
                // The one that had it goes without: none.
                if (kind == "USB-SD-Mux")
                    other.Mux = "none";
                else if (kind == "relay line")
                    other.Relay = "none";
                else
                    other.Device = "none";
                other.Note.Text = $"{other.Name} goes without {Describe(kind, value)}: {row.Name} has it now.";
                other.Note.IsVisible = true;
            }
        }
        Redraw();
    }

    // What a DUT has, like "USB-SD-Mux 000123" or "relay 3 of the relay board 192.168.1.166".
    static string Describe(string kind, string value) =>
        kind == "relay line" ? RelayText(value) : kind + " " + value;

    // Fills the lists from the choices of each DUT.
    void Redraw()
    {
        building = true;
        try
        {
            foreach (var row in rows)
            {
                Fill(row.MuxBox, row.MuxValues = MuxChoices(row, out var muxTexts), muxTexts, row.Mux);
                Fill(row.RelayBox, row.RelayValues = RelayChoices(row, out var relayTexts), relayTexts, row.Relay);
                Fill(row.DeviceBox, row.DeviceValues = DeviceChoices(row, out var deviceTexts), deviceTexts, row.Device);
                var bauds = Bauds.Contains(row.Baud) ? Bauds : Bauds.Append(row.Baud).ToArray();
                row.BaudBox.ItemsSource = bauds;
                row.BaudBox.SelectedItem = row.Baud;
                row.LowBox.IsChecked = row.ActiveLow;
                row.LowBox.IsEnabled = row.Relay.StartsWith("gpio:") || row.Relay.StartsWith("sdmux:");
            }
        }
        finally
        {
            building = false;
        }
        ApplyButton.IsEnabled = rows.Count > 0;
        status.Text = Changes().Count == 0 ? "" : "Changed, not applied.";
    }

    static void Fill(ComboBox box, List<string> values, List<string> texts, string selected)
    {
        box.ItemsSource = texts;
        box.SelectedIndex = Math.Max(0, values.IndexOf(selected));
    }

    string By(string kind, string value, Row row)
    {
        var used = Used(kind, value, row);
        return used == "" ? "" : ", used by " + used;
    }

    List<string> MuxChoices(Row row, out List<string> texts)
    {
        var values = new List<string> { "none", "" };
        texts = new List<string> { "None: no USB-SD-Mux", "The only one connected" };
        foreach (var (serial, model) in muxes)
        {
            values.Add(serial);
            texts.Add($"{serial} ({model}){By("USB-SD-Mux", serial, row)}");
        }
        if (!values.Contains(row.Mux))
        {
            values.Add(row.Mux);
            texts.Add(row.Mux + " (not seen)");
        }
        return values;
    }

    List<string> RelayChoices(Row row, out List<string> texts)
    {
        var values = new List<string> { "none" };
        texts = new List<string> { "None: no relay" };
        foreach (var (chip, name) in lines)
        {
            // The chip is named only when the board has several.
            var value = $"gpio:{name}:{(chips > 1 ? chip : "")}";
            values.Add(value);
            texts.Add($"GPIO line {name}{(chips > 1 ? " of " + chip : "")}{By("relay line", value, row)}");
        }
        foreach (var gpio in new[] { "0", "1" })
        {
            values.Add("sdmux:" + gpio);
            texts.Add($"GPIO {gpio} of the USB-SD-Mux");
        }
        // The relay boards on the network that a DUT uses: any of their relays.
        var boards = rows.SelectMany(r => new[] { r.LoadedRelay, r.Relay }).Where(v => v.StartsWith("relaynet:"))
            .Select(v => v.Split(':')[1]).Distinct().OrderBy(h => h).ToList();
        foreach (var host in boards)
        {
            for (var n = 1; n <= 8; n++)
            {
                var value = $"relaynet:{host}:{n}";
                values.Add(value);
                texts.Add($"Relay {n} of the relay board {host}" + By("relay line", value, row));
            }
        }
        if (!values.Contains(row.Relay))
        {
            values.Add(row.Relay);
            var parts = row.Relay.Split(':');
            texts.Add(parts[0] == "gpio" ? $"GPIO line {parts[1]}{(parts[2] != "" ? " of " + parts[2] : "")} (not seen)"
                : parts[0] == "relaynet" ? $"Relay {parts[2]} of the relay board {parts[1]}" : "Command (set in the file of the DUT)");
        }
        return values;
    }

    List<string> DeviceChoices(Row row, out List<string> texts)
    {
        var values = new List<string> { "none", "auto" };
        texts = new List<string> { "None: no serial console", "The only adapter connected" };
        foreach (var port in ports)
        {
            values.Add(port);
            texts.Add(port + By("serial adapter", port, row));
        }
        if (!values.Contains(row.Device))
        {
            values.Add(row.Device);
            texts.Add(row.Device + " (not seen)");
        }
        return values;
    }

    // What differs from the board, as DUT, section, setting, new value, and the text that tells it.
    List<(string Dut, string Section, string Key, string Value, string Text)> Changes()
    {
        var found = new List<(string, string, string, string, string)>();
        foreach (var r in rows)
        {
            if (r.Mux != r.LoadedMux)
                found.Add((r.Name, "sdmux", "serial", r.Mux, $"{r.Name}: USB-SD-Mux {Plain(r.Mux, "the only one")} (was {Plain(r.LoadedMux, "the only one")})"));
            if (r.Relay != r.LoadedRelay)
            {
                var p = r.Relay.Split(':');
                found.Add((r.Name, "power", "backend", p[0] == "command" ? "none" : p[0], $"{r.Name}: {RelayText(r.Relay)} (was {RelayText(r.LoadedRelay)})"));
                if (p[0] == "relaynet")
                {
                    found.Add((r.Name, "power", "relaynet_host", p[1], ""));
                    found.Add((r.Name, "power", "relaynet_relay", p[2], ""));
                }
                else if (p[0] == "gpio")
                {
                    found.Add((r.Name, "power", "line", p[1], ""));
                    found.Add((r.Name, "power", "chip", p[2], ""));
                }
                else if (p[0] == "sdmux")
                    found.Add((r.Name, "power", "sdmux_gpio", p[1], ""));
            }
            if (r.ActiveLow != r.LoadedActiveLow && r.Relay is not ("none" or "command"))
                found.Add((r.Name, "power", "active_low", r.ActiveLow ? "yes" : "no", $"{r.Name}: relay {(r.ActiveLow ? "active low" : "active high")}"));
            if (r.Device != r.LoadedDevice)
                found.Add((r.Name, "console", "device", r.Device, $"{r.Name}: serial adapter {Plain(r.Device, "")} (was {Plain(r.LoadedDevice, "")})"));
            if (r.Baud != r.LoadedBaud)
                found.Add((r.Name, "console", "baudrate", r.Baud, $"{r.Name}: {r.Baud} baud (was {r.LoadedBaud})"));
        }
        return found;
    }

    static string Plain(string value, string empty) => value == "" ? empty : value == "none" ? "none" : value;

    // How the power is switched, as a summary says it.
    static string RelayText(string relay)
    {
        var p = relay.Split(':');
        return p[0] switch
        {
            "none" => "no relay",
            "command" => "relay by command",
            "sdmux" => $"relay on GPIO {p[1]} of the USB-SD-Mux",
            "relaynet" => $"relay {p[2]} of the relay board {p[1]}",
            _ => $"relay on GPIO line {p[1]}{(p[2] != "" ? " of " + p[2] : "")}",
        };
    }

    /// <summary>Chooses for a DUT, as the lists do: what is "mux", "relay", "device" or "baud".</summary>
    public void Choose(string dut, string what, string value)
    {
        var row = Find(dut);
        var (box, values) = what switch
        {
            "mux" => (row.MuxBox, row.MuxValues),
            "relay" => (row.RelayBox, row.RelayValues),
            "device" => (row.DeviceBox, row.DeviceValues),
            _ => (row.BaudBox, Bauds.ToList()),
        };
        var at = values.IndexOf(value);
        if (at < 0)
            throw new ArgumentException($"{dut} has no {what} choice {value}");
        box.SelectedIndex = at;
    }

    /// <summary>The choices of a DUT, as the lists show them. For tests.</summary>
    public IReadOnlyList<string> TextsOf(string dut, string what) =>
        ((IEnumerable<object?>)(what switch { "mux" => Find(dut).MuxBox, "relay" => Find(dut).RelayBox, _ => Find(dut).DeviceBox })
            .ItemsSource!).Select(o => o?.ToString() ?? "").ToList();

    /// <summary>What differs from the board, one change per line. Empty: nothing.</summary>
    public string Pending => string.Join("\n", Changes().Where(c => c.Text != "").Select(c => c.Text));

    void AskApply()
    {
        var changes = Changes();
        if (changes.Count == 0)
        {
            status.Text = "Nothing changed.";
            return;
        }
        confirmText.Text = Pending + "\n\n" + (restartMode == "auto"
            ? "The board keeps this in its files and restarts its server: every DUT is switched off, and all sessions end."
            : "The board keeps this in its files. It cannot restart its server by itself: run sudo systemctl restart booboot on it.");
        confirmWait.Text = "";
        ConfirmButton.Content = forceNext ? "Apply anyway" : "Apply and restart";
        ConfirmButton.IsEnabled = true;
        confirmPanel.IsVisible = true;
    }

    /// <summary>Sends the changes to the board. force: also when a DUT is in use.</summary>
    public async Task ApplyAsync(bool force)
    {
        var duts = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>();
        foreach (var (dut, section, key, value, _) in Changes())
        {
            if (!duts.TryGetValue(dut, out var sections))
                duts[dut] = sections = new();
            if (!sections.TryGetValue(section, out var keys))
                sections[section] = keys = new();
            keys[key] = value;
        }
        ConfirmButton.IsEnabled = false;
        confirmWait.Text = "Sending...";
        try
        {
            var result = await client.SetupChangeAsync(duts, force);
            var restart = result.GetProperty("restart").GetString();
            confirmPanel.IsVisible = false;
            forceNext = false;
            if (restart == "scheduled")
            {
                status.Text = "Restarting...";
                ApplyButton.IsEnabled = false;
                _ = WaitForBoardAsync();
            }
            else
            {
                status.Text = restart == "none" ? "Nothing to change."
                    : "Saved. Run sudo systemctl restart booboot on the board to use it.";
                await ReloadSavedAsync();
            }
        }
        catch (BooBootException e)
        {
            ConfirmButton.IsEnabled = true;
            confirmWait.Text = "";
            if (e.Code == "duts_in_use")
            {
                forceNext = true;
                confirmText.Text = e.Message + "\n\n" + Pending;
                ConfirmButton.Content = "Apply anyway";
                return;
            }
            confirmText.Text = e.Message;
            ConfirmButton.IsEnabled = false;
            forceNext = false;
        }
    }

    // The files are the setup: what the board reads again, as it keeps it.
    async Task ReloadSavedAsync()
    {
        var state = status.Text;
        await LoadAsync();
        status.Text = state;
    }

    // The server is back when it answers after it stopped answering: then the setup shows what it uses.
    async Task WaitForBoardAsync()
    {
        try
        {
            var down = false;
            for (var i = 0; i < 60; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), closing.Token);
                try
                {
                    await client.SetupAsync();
                    // Still the old server, for a few seconds at first, unless it restarted between two calls.
                    if (down || i >= 15)
                    {
                        await LoadAsync();
                        status.Text = "Restarted.";
                        return;
                    }
                }
                catch (BooBootException)
                {
                    down = true;
                }
            }
            status.Text = "The board does not answer after the restart.";
        }
        catch (Exception e) when (closing.IsCancellationRequested && e is OperationCanceledException or ObjectDisposedException)
        {
            // The window was closed.
        }
    }
}
