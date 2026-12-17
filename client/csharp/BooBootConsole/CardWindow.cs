using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BooBoot;

namespace BooBootConsole;

/// <summary>
/// The SD card of a DUT, through its USB-SD-Mux: its partitions and files, copies to and from it, and a disk image
/// written to the whole card. The card goes to the board while it is used, so the DUT must be off, and in control.
/// </summary>
public sealed class CardWindow : Window
{
    static readonly IBrush WarnBrush = new SolidColorBrush(Color.Parse("#D29922"));

    public sealed record Entry(string Name, string Type, long Size, double Time);

    readonly DutTab tab;
    readonly TextBlock state = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly ComboBox parts = new() { MinWidth = 260 };
    readonly TextBlock path = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly ListBox list = new() { SelectionMode = SelectionMode.Multiple };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly ProgressBar progress = new() { Minimum = 0, Maximum = 1, IsVisible = false, Height = 6 };
    readonly TextBlock askText = new() { TextWrapping = TextWrapping.Wrap };
    readonly TextBox askName = new() { IsVisible = false, Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
    readonly Border askPanel = new()
    {
        Padding = new Thickness(10), IsVisible = false, Background = new SolidColorBrush(Color.Parse("#20808080")),
    };
    readonly List<Control> cardControls;
    List<(int Number, string Text)> partitions = new();
    List<Entry> entries = new();
    int part;
    string dir = "/";
    bool busy, ready, takeOver;
    Func<Task>? onYes;

    public CardWindow(DutTab tab)
    {
        this.tab = tab;
        Width = 720;
        Height = 560;
        MinWidth = 480;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        DragDrop.SetAllowDrop(list, true);
        list.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = ready && !busy ? DragDropEffects.Copy : DragDropEffects.None;
        });
        list.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            var files = e.DataTransfer.TryGetFiles();
            if (ready && !busy && files != null)
                await CopyHereAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
        });
        list.DoubleTapped += async (_, _) =>
        {
            if (list.SelectedItem is Control { Tag: Entry { Type: "dir" } entry })
                await OpenAsync(Join(dir, entry.Name) + "/");
        };
        parts.SelectionChanged += async (_, _) =>
        {
            if (!busy && parts.SelectedIndex >= 0 && parts.SelectedIndex < partitions.Count
                && partitions[parts.SelectedIndex].Number != part)
            {
                part = partitions[parts.SelectedIndex].Number;
                await OpenAsync("/");
            }
        };
        TakeButton.Click += async (_, _) => await TakeAsync();
        PowerOffButton.Click += (_, _) => Ask($"Switch {tab.DisplayName} off?", "Power off", () => tab.SwitchPower(false));
        UpButton.Click += async (_, _) => await OpenAsync(ParentOf(dir));
        RefreshButton.Click += async (_, _) => await LoadAsync();
        NewFolderButton.Click += (_, _) => AskName();
        PutButton.Click += async (_, _) => await PickFilesAsync();
        GetButton.Click += async (_, _) => await PickTargetAsync();
        DeleteButton.Click += (_, _) => AskDelete();
        ImageButton.Click += async (_, _) => await PickImageAsync();
        YesButton.Click += async (_, _) =>
        {
            var action = onYes;
            askPanel.IsVisible = false;
            onYes = null;
            if (action != null)
                await action();
        };
        NoButton.Click += (_, _) =>
        {
            askPanel.IsVisible = false;
            onYes = null;
        };

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var stateButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { TakeButton, PowerOffButton } };
        DockPanel.SetDock(stateButtons, Dock.Right);
        stateButtons.Margin = new Thickness(8, 0, 0, 0);
        top.Children.Add(stateButtons);
        top.Children.Add(state);
        var nav = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var navButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { UpButton, RefreshButton } };
        DockPanel.SetDock(parts, Dock.Left);
        DockPanel.SetDock(navButtons, Dock.Right);
        path.Margin = new Thickness(10, 0);
        nav.Children.Add(parts);
        nav.Children.Add(navButtons);
        nav.Children.Add(path);
        var actions = new WrapPanel
        {
            ItemSpacing = 6, LineSpacing = 6, Margin = new Thickness(0, 8, 0, 0),
            Children = { PutButton, GetButton, NewFolderButton, DeleteButton, new Border { Width = 12 }, ImageButton, VerifyBox },
        };
        askPanel.Child = new StackPanel
        {
            Spacing = 8,
            Children = { askText, askName, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { YesButton, NoButton } } },
        };
        askPanel.Margin = new Thickness(0, 8, 0, 0);
        var bottom = new StackPanel { Spacing = 6, Children = { actions, askPanel, progress, status } };
        bottom.Margin = new Thickness(0, 0, 0, 0);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(nav, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(12), Children = { top, nav, bottom, list } };
        cardControls = new List<Control> { parts, list, UpButton, RefreshButton, PutButton, GetButton, NewFolderButton,
            DeleteButton, ImageButton, VerifyBox };

        tab.Changed += Update;
        Closed += (_, _) => tab.Changed -= Update;
        Update();
    }

    public Button TakeButton { get; } = new() { Content = "Take control" };
    public Button PowerOffButton { get; } = new() { Content = "Power off" };
    public Button UpButton { get; } = new() { Content = "Up" };
    public Button RefreshButton { get; } = new() { Content = "Refresh" };
    public Button PutButton { get; } = new() { Content = "Copy files here...", [ToolTip.TipProperty] = "Or drop files on the list" };
    public Button GetButton { get; } = new() { Content = "Copy to this computer..." };
    public Button NewFolderButton { get; } = new() { Content = "New folder..." };
    public Button DeleteButton { get; } = new() { Content = "Delete..." };
    public Button ImageButton { get; } = new()
    {
        Content = "Write disk image...", [ToolTip.TipProperty] = "Replace the whole card with a disk image: raw, gz, xz, bz2 or zst",
    };
    public CheckBox VerifyBox { get; } = new() { Content = "Read back and check" };
    public Button YesButton { get; } = new() { Content = "Yes" };
    public Button NoButton { get; } = new() { Content = "Cancel" };

    /// <summary>The DUT is off and in control: the card can be used.</summary>
    public bool Ready => ready;

    /// <summary>What the window says about the DUT and its card.</summary>
    public string State => state.Text ?? "";

    /// <summary>True when the state and the status have a color to be drawn with. For tests.</summary>
    public bool StateShown => state.Foreground != null;

    public bool StatusShown => status.Foreground != null;

    /// <summary>The result of the last action, or its error.</summary>
    public string Status => status.Text ?? "";

    /// <summary>True while an action runs.</summary>
    public bool Busy => busy;

    /// <summary>The question that shows, like before a delete, or "".</summary>
    public string Question => askPanel.IsVisible ? askText.Text ?? "" : "";

    /// <summary>The partitions, as the list shows them.</summary>
    public IReadOnlyList<string> Partitions => partitions.Select(p => p.Text).ToList();

    /// <summary>The directory shown, like "1:/boot/".</summary>
    public string Directory => $"{part}:{dir}";

    /// <summary>The entries of the directory shown.</summary>
    public IReadOnlyList<Entry> Entries => entries;

    /// <summary>Follows the DUT: in control, power, connection.</summary>
    void Update()
    {
        var name = tab.DisplayName;
        Title = $"SD card of {name} - {MainWindow.ProgramName}";
        var wasReady = ready;
        ready = tab.Connected && tab.InControl && tab.PowerState == "off";
        TakeButton.IsVisible = tab.Connected && !tab.InControl;
        TakeButton.Content = takeOver ? "Take over" : "Take control";
        PowerOffButton.IsVisible = tab.InControl && tab.PowerState == "on";
        Paint(state, !ready);
        state.Text = !tab.Connected ? $"{name} is not connected."
            : !tab.InControl ? (takeOver ? State : $"Take control of {name} to use its SD card.")
            : tab.PowerState == "on" ? $"{name} is on, with the card. Switch it off to use the card."
            : tab.PowerState != "off" ? $"Waiting for the power state of {name}..."
            : $"The card is with the board while it is used here, and goes back to {name} at the next power on.";
        if (!tab.InControl)
            takeOver = takeOver && tab.Connected;
        Enable();
        if (ready && !wasReady)
            _ = LoadAsync();
    }

    void Enable()
    {
        foreach (var c in cardControls)
            c.IsEnabled = ready && !busy;
        UpButton.IsEnabled = ready && !busy && dir != "/";
        PowerOffButton.IsEnabled = TakeButton.IsEnabled = !busy;
    }

    async Task TakeAsync()
    {
        if (await tab.TakeControl(force: takeOver) is JsonElement busy)
        {
            takeOver = true;
            state.Text = $"{tab.DisplayName} is used by {busy.GetProperty("client").GetString()}. Taking over ends their "
                + "control.";
        }
        else
            takeOver = false;
        Update();
    }

    // Runs an action on the card, one at a time, with its errors in the status line.
    async Task<bool> Run(Func<Task> action)
    {
        if (busy)
            return false;
        busy = true;
        Enable();
        try
        {
            await action();
            return true;
        }
        catch (BooBootException e)
        {
            status.Text = e.Message;
            Paint(status, true);
            return false;
        }
        catch (IOException e)
        {
            status.Text = e.Message;
            Paint(status, true);
            return false;
        }
        finally
        {
            busy = false;
            progress.IsVisible = false;
            Enable();
        }
    }

    void Say(string text)
    {
        status.Text = text;
        Paint(status, false);
    }

    // A warning in amber, else the color of the theme.
    static void Paint(TextBlock text, bool warn)
    {
        if (warn)
            text.Foreground = WarnBrush;
        else
            text.ClearValue(TextBlock.ForegroundProperty);
    }

    /// <summary>Reads the partitions again, then the directory shown.</summary>
    public async Task LoadAsync()
    {
        await Run(async () =>
        {
            Say("Reading the card...");
            var info = await tab.CardAsync(c => c.PartitionsAsync());
            partitions = info.GetProperty("partitions").EnumerateArray().Select(p =>
            {
                var number = p.GetProperty("number").GetInt32();
                var label = p.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
                var type = p.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                var size = p.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                return (number, $"{number}: {(label != "" ? label + ", " : "")}{(type != "" ? type : "unknown")}"
                    + (size > 0 ? ", " + Size(size) : ""));
            }).ToList();
            if (!partitions.Any(p => p.Number == part))
                (part, dir) = (partitions.Count > 0 ? partitions[0].Number : 1, "/");
            parts.ItemsSource = partitions.Select(p => p.Text).ToList();
            parts.SelectedIndex = partitions.FindIndex(p => p.Number == part);
            Say(partitions.Count == 0 ? "No partition on the card." : "");
        });
        if (partitions.Count > 0)
            await OpenAsync(dir);
    }

    /// <summary>Shows a directory of the partition shown, like "/boot/".</summary>
    public async Task OpenAsync(string directory)
    {
        await Run(async () =>
        {
            var found = await tab.CardAsync(c => c.ListDirAsync($"{part}:{directory}"));
            dir = directory.EndsWith('/') ? directory : directory + "/";
            entries = found.EnumerateArray().Select(e => new Entry(
                e.GetProperty("name").GetString() ?? "", e.GetProperty("type").GetString() ?? "",
                e.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0,
                e.TryGetProperty("mtime", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetDouble() : 0))
                .OrderBy(e => e.Type != "dir").ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            path.Text = Directory;
            list.ItemsSource = entries.Select(Row).ToList();
        });
    }

    static Control Row(Entry e)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110,150"), Tag = e };
        var name = new TextBlock { Text = e.Type == "dir" ? e.Name + "/" : e.Name, TextTrimming = TextTrimming.CharacterEllipsis };
        if (e.Type == "dir")
            name.FontWeight = FontWeight.SemiBold;
        var size = new TextBlock { Text = e.Type == "file" ? Size(e.Size) : "", HorizontalAlignment = HorizontalAlignment.Right, Opacity = 0.75 };
        var time = new TextBlock
        {
            Text = e.Time > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)e.Time).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "",
            HorizontalAlignment = HorizontalAlignment.Right, Opacity = 0.75,
        };
        Grid.SetColumn(size, 1);
        Grid.SetColumn(time, 2);
        grid.Children.Add(name);
        grid.Children.Add(size);
        grid.Children.Add(time);
        return grid;
    }

    static string Size(long bytes) =>
        bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
        : bytes >= 1 << 20 ? (bytes / (double)(1 << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
        : bytes >= 1 << 10 ? (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB"
        : bytes + " bytes";

    static string Join(string directory, string name) => (directory.EndsWith('/') ? directory : directory + "/") + name;

    static string ParentOf(string directory)
    {
        var trimmed = directory.TrimEnd('/');
        var at = trimmed.LastIndexOf('/');
        return at <= 0 ? "/" : trimmed[..(at + 1)];
    }

    List<Entry> Selected() => list.SelectedItems?.OfType<Control>().Select(c => c.Tag).OfType<Entry>().ToList() ?? new();

    void Ask(string text, string yes, Func<Task> action, bool name = false)
    {
        askText.Text = text;
        YesButton.Content = yes;
        askName.IsVisible = name;
        askName.Text = "";
        onYes = action;
        askPanel.IsVisible = true;
        if (name)
            askName.Focus();
    }

    /// <summary>The name typed in the question, for a new folder.</summary>
    public string AskedName
    {
        get => askName.Text ?? "";
        set => askName.Text = value;
    }

    void AskName() => Ask("Name of the new folder:", "Create", async () =>
    {
        var name = AskedName.Trim();
        if (name == "" || name.Contains('/'))
        {
            Say("A folder name cannot be empty or have a /.");
            return;
        }
        if (await Run(async () => await tab.CardAsync(c => c.MkdirAsync($"{part}:{Join(dir, name)}"))))
        {
            await OpenAsync(dir);
            Say($"Folder {name} created.");
        }
    }, name: true);

    void AskDelete()
    {
        var chosen = Selected();
        if (chosen.Count == 0)
        {
            Say("Choose what to delete in the list.");
            return;
        }
        var folders = chosen.Count(e => e.Type == "dir");
        Ask($"Delete {Names(chosen)} from the card?" + (folders > 0 ? " A folder goes with all it holds." : ""), "Delete",
            () => DeleteAsync(chosen.Select(e => e.Name)));
    }

    static string Names(List<Entry> chosen) =>
        chosen.Count == 1 ? chosen[0].Name : $"{chosen.Count} items";

    /// <summary>Deletes entries of the directory shown; folders with all they hold.</summary>
    public async Task DeleteAsync(IEnumerable<string> names)
    {
        var chosen = entries.Where(e => names.Contains(e.Name)).ToList();
        if (await Run(async () =>
            {
                foreach (var e in chosen)
                {
                    Say($"Deleting {e.Name}...");
                    await tab.CardAsync(c => c.DeleteAsync($"{part}:{Join(dir, e.Name)}", recursive: e.Type == "dir"));
                }
            }))
        {
            await OpenAsync(dir);
            Say($"Deleted {Names(chosen)}.");
        }
    }

    async Task PickFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Files to copy to {Directory} of {tab.DisplayName}", AllowMultiple = true,
        });
        await CopyHereAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    /// <summary>Copies local files to the directory shown, as picked or dropped. Asks first to replace files.</summary>
    public async Task CopyHereAsync(List<string> paths)
    {
        var files = paths.Where(File.Exists).ToList();
        if (files.Count < paths.Count)
            Say("Folders are not copied, only files.");
        if (files.Count == 0)
            return;
        var there = files.Select(Path.GetFileName).Where(n => entries.Any(e => e.Name == n)).ToList();
        if (there.Count > 0)
        {
            Ask($"Replace {(there.Count == 1 ? there[0] : there.Count + " files")} on the card? The old "
                + (there.Count == 1 ? "file is" : "files are") + " replaced once the new one is complete.", "Replace",
                () => PutAsync(files));
            return;
        }
        await PutAsync(files);
    }

    /// <summary>Copies local files to the directory shown, replacing files of the same name.</summary>
    public async Task PutAsync(IReadOnlyList<string> files)
    {
        long total = files.Sum(f => new FileInfo(f).Length), before = 0;
        if (await Run(async () =>
            {
                progress.IsVisible = true;
                progress.Value = 0;
                for (var i = 0; i < files.Count; i++)
                {
                    var name = Path.GetFileName(files[i]);
                    Say($"Copying {name} ({i + 1} of {files.Count}) to {Directory}...");
                    var start = before;
                    var shown = new Progress<long>(n => progress.Value = total > 0 ? (double)(start + n) / total : 1);
                    await tab.CardAsync(c => c.PutFileAsync(files[i], $"{part}:{Join(dir, name)}", shown));
                    before += new FileInfo(files[i]).Length;
                }
            }))
        {
            await OpenAsync(dir);
            Say($"Copied {(files.Count == 1 ? Path.GetFileName(files[0]) : files.Count + " files")} ({Size(total)}) to {Directory}.");
        }
    }

    async Task PickTargetAsync()
    {
        var chosen = Selected().Where(e => e.Type == "file").ToList();
        if (chosen.Count == 0)
        {
            Say("Choose files in the list: folders are not copied.");
            return;
        }
        if (chosen.Count == 1)
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Copy to this computer", SuggestedFileName = chosen[0].Name,
            });
            if (file?.TryGetLocalPath() is string target)
                await GetAsync(new[] { (chosen[0].Name, target) });
            return;
        }
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Copy to this folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not string folder)
            return;
        var copies = chosen.Select(e => (e.Name, Path.Combine(folder, e.Name))).ToList();
        var there = copies.Count(c => File.Exists(c.Item2));
        if (there > 0)
            Ask($"Replace {there} file{(there == 1 ? "" : "s")} in {folder}?", "Replace", () => GetAsync(copies));
        else
            await GetAsync(copies);
    }

    /// <summary>Copies files of the directory shown to local paths.</summary>
    public async Task GetAsync(IReadOnlyList<(string Name, string Target)> copies)
    {
        long total = copies.Sum(c => entries.FirstOrDefault(e => e.Name == c.Name)?.Size ?? 0), before = 0;
        if (await Run(async () =>
            {
                progress.IsVisible = true;
                progress.Value = 0;
                for (var i = 0; i < copies.Count; i++)
                {
                    var (name, target) = copies[i];
                    Say($"Copying {name} ({i + 1} of {copies.Count}) to {Path.GetDirectoryName(target)}...");
                    var start = before;
                    var shown = new Progress<long>(n => progress.Value = total > 0 ? (double)(start + n) / total : 1);
                    before += await tab.CardAsync(c => c.GetFileAsync($"{part}:{Join(dir, name)}", target, shown));
                }
            }))
            Say($"Copied {(copies.Count == 1 ? copies[0].Name : copies.Count + " files")} ({Size(before)}) to this computer.");
    }

    async Task PickImageAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Disk image for the SD card of {tab.DisplayName}",
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Disk images") { Patterns = new[] { "*.img", "*.img.*", "*.wic", "*.wic.*", "*.sdcard", "*.sdcard.*", "*.raw", "*.gz", "*.xz", "*.bz2", "*.zst" } },
                FilePickerFileTypes.All,
            },
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is string image)
            AskImage(image);
    }

    /// <summary>Asks before writing a disk image to the whole card.</summary>
    public void AskImage(string image) =>
        Ask($"Write {Path.GetFileName(image)} ({Size(new FileInfo(image).Length)}) to the whole SD card of {tab.DisplayName}? "
            + "All that is on the card now is lost.", "Write image", () => WriteImageAsync(image, VerifyBox.IsChecked == true));

    /// <summary>Writes a disk image to the whole card. verify: read it back and compare.</summary>
    public async Task WriteImageAsync(string image, bool verify)
    {
        var size = new FileInfo(image).Length;
        JsonElement result = default;
        if (await Run(async () =>
            {
                progress.IsVisible = true;
                progress.Value = 0;
                Say($"Writing {Path.GetFileName(image)} to the card" + (verify ? ", then reading it back..." : "..."));
                var shown = new Progress<long>(n =>
                {
                    progress.Value = size > 0 ? (double)n / size : 1;
                    if (n >= size && verify)
                        Say("Reading the card back to check it...");
                });
                result = await tab.CardAsync(c => c.WriteImageAsync(image, verify, progress: shown));
            }))
        {
            var bytes = result.TryGetProperty("bytes", out var b) ? b.GetInt64() : 0;
            var seconds = result.TryGetProperty("seconds", out var s) ? s.GetDouble() : 0;
            var verified = result.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True;
            (part, dir) = (0, "/");
            await LoadAsync();
            Say($"Image written: {Size(bytes)} in {seconds.ToString("0", CultureInfo.InvariantCulture)} s"
                + (verified ? ", read back and checked." : "."));
        }
    }
}
