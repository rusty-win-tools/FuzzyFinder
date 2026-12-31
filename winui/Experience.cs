using System.Text;
using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace RustyPreview;

public sealed partial class MainWindow
{
    private sealed record Hit(string Path, string Name, bool Folder, int RootNumber, string Relative);

    private readonly List<string> folders = [];
    private readonly ListView folderList = new(), matches = new();
    private readonly CheckBox hidden = new() { Content = "Include hidden and dot items" };
    private readonly CheckBox skipBuild = new() { Content = "Skip build and cache folders", IsChecked = true };
    private readonly CheckBox rules = new() { Content = "Use local .gitignore and .ignore", IsChecked = true };
    private readonly TextBlock issues = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock scopeSummary = Caption("Choose up to 32 local folders. Nothing is indexed in the background.");
    private readonly TextBlock status = Caption("Your index stays in memory until you close Fuzzy Finder.");
    private readonly TextBlock empty = new() { Text = "Add or drop local folders to start", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox query = new() { MaxLength = 256, PlaceholderText = "Search names and paths · rpt finds report.txt" };
    private readonly TextBox include = new() { MaxLength = 256, PlaceholderText = "Include: *.rs;*.toml" };
    private readonly TextBox exclude = new() { MaxLength = 256, PlaceholderText = "Exclude: **/old/**" };
    private readonly CheckBox exactCase = new() { Content = "Match case" };
    private readonly ComboBox kind = new() { ItemsSource = new[] { "All items", "Files", "Folders" }, SelectedIndex = 0 };
    private readonly ProgressBar scanning = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private readonly ToggleSwitch preview = new() { OnContent = "Text preview", OffContent = "Text preview", IsOn = true };
    private readonly TextBlock selectedName = Heading("Select a match");
    private readonly TextBlock path = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MaxLines = 4 };
    private readonly TextBlock sample = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = new FontFamily("Consolas") };
    private readonly TextBlock sampleStatus = Caption("Preview is off. Files are never launched.");
    private readonly Button previous = IconButton("\uE76B", "Previous matches"), next = IconButton("\uE76C", "Next matches");
    private readonly TextBlock pages = Caption("");
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(135) };
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(85) };
    private readonly DispatcherTimer sampleDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly List<(Button Stop, Button Rescan)> scanActions = [];
    private int page, pageSize, shown, version, previewVersion;
    private bool reindex, rendering, pinned, changingRoots;
    private Hit? Selected => (matches.SelectedItem as ListViewItem)?.Tag as Hit;

    private static StackPanel Across(params UIElement[] controls)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var item in controls) line.Children.Add(item);
        return line;
    }

    private static Grid Columns(FrameworkElement left, FrameworkElement right, double share = 1)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(share, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    private static Grid Rows(int fill, params FrameworkElement[] controls)
    {
        var grid = new Grid { RowSpacing = 9 };
        for (int i = 0; i < controls.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = i == fill ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow(controls[i], i);
            grid.Children.Add(controls[i]);
        }
        return grid;
    }

    private void BuildPages()
    {
        ReceivePathsAsync = inputs => AddFolders(inputs, true);
        AutomationProperties.SetName(query, "Fuzzy search");
        AutomationProperties.SetName(include, "Include globs separated by semicolons");
        AutomationProperties.SetName(exclude, "Exclude globs separated by semicolons");
        AutomationProperties.SetName(kind, "Item type");
        AutomationProperties.SetName(folderList, "Folders to index");
        AutomationProperties.SetName(matches, "Ranked matches");
        selectedName.TextTrimming = TextTrimming.CharacterEllipsis;
        previous.IsEnabled = next.IsEnabled = false;
        previous.Click += async (_, _) => await GuardAsync(() => Update("poll", page - 1));
        next.Click += async (_, _) => await GuardAsync(() => Update("poll", page + 1));
        var fields = Row(new FontIcon { Glyph = "\uE721", FontSize = 18 }, query, Across(kind, exactCase));
        AutomationProperties.SetName(preview, "Text preview");
        var filters = Row(new Grid(), Columns(include, exclude), preview);
        var details = Card(Rows(3, selectedName, path, sampleStatus, new ScrollViewer { Content = sample }));
        var listing = Card(new Grid { Children = { matches, empty } });
        var split = Columns(listing, details, 1.65);
        var results = Row(Across(previous, pages, next), new Grid(),
            Across(ActionButton("Reveal in Explorer", Reveal, true), ActionButton("Copy full path", CopyPath)));
        var scope = ActionButton("Folders and issues", () => { GoTo(1); return Task.CompletedTask; });
        var find = Rows(4, fields, filters, Row(new Grid(), status, scope), scanning, split, results);
        HookDrop(Root);
        AddPage("Find", "\uE721", find, () =>
        {
            query.Focus(FocusState.Programmatic);
            SelectMatch();
            return Task.CompletedTask;
        }, Across(ScanActions(), ActionButton("Clear filters", Reset)));
        var options = new StackPanel
        {
            Spacing = 9, Children =
            {
                Heading("Index rules"), hidden, skipBuild, rules,
                new TextBlock { Text = "Choose Rescan (F5) to apply changes. Shares, shortcuts, links and offline or system items are always skipped.", TextWrapping = TextWrapping.Wrap },
                Heading("Scan issues"), issues
            }
        };
        var manage = Rows(1, scopeSummary, Columns(Card(Rows(1, Heading("Local folders"), folderList,
            Across(ActionButton("Remove", Remove), ActionButton("Clear list", ClearFolders)))), Card(new ScrollViewer { Content = options })));
        AddPage("Folders", "\uE8B7", manage, PausePreview, ScanActions());
        var keys = new StackPanel { Spacing = 12 };
        void Shortcut(string label, string action) => keys.Children.Add(Row(new TextBlock { Text = label, Width = 155 },
            new TextBlock { Text = action, TextWrapping = TextWrapping.Wrap }, new Grid()));
        keys.Children.Add(Heading("Keyboard"));
        Shortcut("Ctrl+O · F5", "Add one or more local folders · Rebuild the index");
        Shortcut("Ctrl+F · Esc", "Focus the query · Return to Find or clear filters");
        Shortcut("↑ ↓ · PgUp PgDn", "Move the selection by one or six matches across pages");
        Shortcut("Ctrl+Home · End", "Jump to the first or last ranked match");
        Shortcut("Enter", "Select in Explorer without opening the file");
        Shortcut("Ctrl+Shift+C · F4", "Copy full path · Toggle read-only text preview");
        keys.Children.Add(Heading("Search by name or path"));
        keys.Children.Add(new TextBlock { Text = "Type letters in order: rpt can match report.txt. Exact names rank above fuzzy names and paths. Underlines mark matched characters. #2 refers to the second folder.", TextWrapping = TextWrapping.Wrap });
        keys.Children.Add(new TextBlock { Text = "Separate globs with ;. Names match at any depth. Use src/** for a subtree and **/old/** to omit nested paths. Exclusion wins. Rules cannot restore skipped entries.", TextWrapping = TextWrapping.Wrap });
        keys.Children.Add(Heading("Local limits"));
        keys.Children.Add(new TextBlock { Text = "32 local folders · 500,000 entries or 96 MiB of relative names · top 1,000 results. Preview reads up to 32 KiB and displays at most 240 lines. Disable it before adding sensitive folders.", TextWrapping = TextWrapping.Wrap });
        AddPage("Shortcuts", "\uE897", Card(new ScrollViewer { Content = keys }), PausePreview);
        foreach (var input in new[] { query, include, exclude }) input.TextChanged += (_, _) => Schedule();
        exactCase.Click += (_, _) => Schedule();
        kind.SelectionChanged += (_, _) => Schedule();
        matches.SelectionChanged += (_, _) =>
        {
            if (rendering) return;
            pinned = Selected != null;
            SelectMatch();
        };
        preview.Toggled += (_, _) =>
        {
            details.Visibility = ShowIf(preview.IsOn);
            Grid.SetColumnSpan(listing, preview.IsOn ? 1 : 2);
            SelectMatch();
        };
        query.PreviewKeyDown += NavigateResults;
        matches.PreviewKeyDown += NavigateResults;
        debounce.Tick += async (_, _) => { debounce.Stop(); await GuardAsync(() => Update("find")); };
        poll.Tick += async (_, _) => { poll.Stop(); await GuardAsync(() => Update("poll", page, keepPin: true)); };
        sampleDelay.Tick += async (_, _) => { sampleDelay.Stop(); await GuardAsync(ReadSample); };
        AddAccelerator(VirtualKey.O, VirtualKeyModifiers.Control, async () => await GuardAsync(Pick));
        AddAccelerator(VirtualKey.F, VirtualKeyModifiers.Control, () => { GoTo(0); query.Focus(FocusState.Keyboard); query.SelectAll(); });
        AddAccelerator(VirtualKey.F5, VirtualKeyModifiers.None, async () => await GuardAsync(Rebuild));
        AddAccelerator(VirtualKey.F4, VirtualKeyModifiers.None, () => { if (hostIndex == 0) preview.IsOn = !preview.IsOn; });
        AddAccelerator(VirtualKey.C, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, async () => { if (hostIndex == 0) await GuardAsync(CopyPath); });
        AddAccelerator(VirtualKey.Escape, VirtualKeyModifiers.None, async () =>
        {
            if (hostIndex == 0) await GuardAsync(Reset);
            else GoTo(0);
            query.Focus(FocusState.Keyboard);
        });
    }

    private StackPanel ScanActions()
    {
        var stop = ActionButton("Stop", Stop);
        var rescan = ActionButton("Rescan", Rebuild);
        ToolTipService.SetToolTip(rescan, "Rebuild the index with the current rules (F5)");
        ToolTipService.SetToolTip(stop, "Keep results indexed so far");
        stop.Visibility = rescan.Visibility = Visibility.Collapsed;
        scanActions.Add((stop, rescan));
        return Across(ActionButton("Add folders", Pick, true), stop, rescan);
    }

    private void ShowScanActions(bool scanning)
    {
        foreach (var buttons in scanActions)
        {
            buttons.Stop.Visibility = ShowIf(folders.Count > 0 && scanning);
            buttons.Rescan.Visibility = ShowIf(folders.Count > 0 && !scanning);
        }
    }

    private void HookDrop(Grid grid)
    {
        grid.AllowDrop = true;
        grid.DragOver += (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Index local folders";
            e.Handled = true;
        };
        grid.Drop += async (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var wait = e.GetDeferral();
            try
            {
                e.Handled = true;
                await GuardAsync(async () =>
                {
                    var items = await e.DataView.GetStorageItemsAsync();
                    var paths = items.OfType<Windows.Storage.StorageFolder>().Select(f => f.Path).ToArray();
                    if (paths.Length != items.Count) throw new InvalidOperationException("Drop folders only, not files.");
                    await AddFolders(paths);
                });
            }
            finally { wait.Complete(); }
        };
    }

    private async Task Pick()
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(AppWindow.Id);
        var picked = await picker.PickMultipleFoldersAsync();
        if (picked.Count != 0) await AddFolders(picked.Select(folder => folder.Path).ToArray());
    }

    private async Task AddFolders(string[] paths, bool handoff = false)
    {
        if (changingRoots) throw new InvalidOperationException("Wait for the folder selection to finish.");
        changingRoots = true;
        try
        {
            var checkedFolders = await CallAsync(new { op = "check", paths, existing = folders.ToArray() });
            var additions = checkedFolders.Deserialize<string[]>()!;
            if (handoff)
            {
                string sample = preview.IsOn ? "Text preview will read a sample of the first matching file." : "Text preview is off.";
                if (!await ConfirmAsync("Add folders and rebuild the index?",
                    $"Search names under {additions.Length} new folders and the {folders.Count} existing folders. The index stays in memory.\n\n{sample}", "Index folders")) return;
                await CallAsync(new { op = "check", paths, existing = folders.ToArray() });
            }
            if (hostClosing) return;
            folders.AddRange(additions);
            GoTo(0);
            await Rebuild();
        }
        finally { changingRoots = false; }
    }

    private async Task Remove()
    {
        if (changingRoots) throw new InvalidOperationException("Wait for the folder selection to finish.");
        if (folderList.SelectedIndex < 0) throw new InvalidOperationException("Choose a folder to remove.");
        folders.RemoveAt(folderList.SelectedIndex);
        await Rebuild();
    }

    private async Task ClearFolders()
    {
        if (changingRoots || folders.Count == 0) return;
        if (!await ConfirmAsync("Clear the folder list?", "Remove all roots and the in-memory index. Files on disk stay untouched.", "Clear list")) return;
        folders.Clear();
        await Rebuild();
    }

    private Task Rebuild()
    {
        reindex = true;
        folderList.Items.Clear();
        for (int i = 0; i < folders.Count; i++)
            folderList.Items.Add(new TextBlock { Text = $"#{i + 1}   {folders[i]}", TextWrapping = TextWrapping.Wrap });
        return Update("index");
    }

    private async Task Stop()
    {
        if (folders.Count == 0) return;
        bool pendingQuery = debounce.IsEnabled;
        await Update("stop", page, keepPin: true);
        if (pendingQuery && !hostClosing) await Update("find");
    }

    private Task Reset()
    {
        query.Text = include.Text = exclude.Text = "";
        exactCase.IsChecked = false;
        kind.SelectedIndex = 0;
        Schedule();
        return Task.CompletedTask;
    }

    private void Schedule()
    {
        if (folders.Count == 0) return;
        poll.Stop();
        sampleDelay.Stop();
        previewVersion++;
        previous.IsEnabled = next.IsEnabled = false;
        version++;
        debounce.Stop();
        debounce.Start();
    }

    private async Task Update(string operation, int requestedPage = 0, int? rank = null, bool keepPin = false)
    {
        int requestVersion = ++version;
        if (operation == "poll" && debounce.IsEnabled) operation = "find";
        debounce.Stop();
        poll.Stop();
        if (reindex && operation != "stop") operation = "index";
        if (operation is "index" or "find")
        {
            if (operation == "index") ShowScanActions(true);
            pinned = false;
            matches.Items.Clear();
            empty.Text = operation == "index" ? "Reading folders…" : "Searching…";
            empty.Visibility = Visibility.Visible;
            scanning.Visibility = Visibility.Visible;
            previous.IsEnabled = next.IsEnabled = false;
            pages.Text = "";
        }
        try
        {
            var selected = keepPin && pinned ? Selected : null;
            var data = await CallAsync(new
            {
                op = operation, roots = folders.ToArray(), page = requestedPage, text = query.Text, include = include.Text, exclude = exclude.Text,
                kind = kind.SelectedItem?.ToString(), @case = exactCase.IsChecked == true,
                includeHidden = hidden.IsChecked == true, ignoreBuild = skipBuild.IsChecked == true, ignoreRules = rules.IsChecked == true,
                rank, pinned = selected == null ? null : new { root = selected.RootNumber, relative = selected.Relative },
            });
            if (requestVersion != version || hostClosing) return;
            reindex = false;
            bool busy = data.GetProperty("busy").GetBoolean();
            scanning.Visibility = ShowIf(busy);
            string stage = data.GetProperty("stage").GetString()!;
            ShowScanActions(stage == "Scanning");
            if (stage == "Limited") stage = "Index limit reached · narrow your roots";
            if (stage == "Cancelled") stage = "Stopped · partial index";
            scopeSummary.Text = $"{stage}  ·  {data.GetProperty("files")} files  ·  {data.GetProperty("folders")} folders  ·  {data.GetProperty("skipped")} skipped  ·  {data.GetProperty("errors")} errors";
            status.Text = $"{data.GetProperty("matches")} matches  ·  {data.GetProperty("searched")} searched  ·  {scopeSummary.Text}";
            ToolTipService.SetToolTip(status, status.Text);
            issues.Text = string.Join("\n\n", data.GetProperty("issues").EnumerateArray().Select(x => x.GetString()));
            if (issues.Text.Length == 0) issues.Text = "No read errors reported.";
            page = data.GetProperty("page").GetInt32();
            pageSize = data.GetProperty("pageSize").GetInt32();
            shown = data.GetProperty("shown").GetInt32();
            int total = data.GetProperty("pages").GetInt32();
            pages.Text = $"{page + 1} / {total}  ·  Top {data.GetProperty("shown")}";
            previous.IsEnabled = page > 0;
            next.IsEnabled = page + 1 < total;
            int? focus = data.GetProperty("focus").ValueKind == JsonValueKind.Number ? data.GetProperty("focus").GetInt32() : null;
            pinned = focus.HasValue;
            Render(data.GetProperty("items"), focus);
            empty.Text = data.GetProperty("filterError").GetString() ?? (folders.Count == 0 ? "Add or drop local folders to start" :
                busy ? "Searching…" : data.GetProperty("searched").GetInt32() == 0 ? "Nothing indexed. Review Folders for issues or ignore rules." :
                "No matches. Try fewer letters.");
            empty.Visibility = ShowIf(matches.Items.Count == 0);
            if (busy) poll.Start();
        }
        catch (Exception error)
        {
            if (requestVersion != version || hostClosing) return;
            ShowScanActions(false);
            status.Text = error.Message;
            empty.Text = "Check your folders and search filters.";
            scanning.Visibility = Visibility.Collapsed;
            throw;
        }
    }

    private static TextBlock MarkedPath(JsonElement item, string relative)
    {
        var text = Caption("");
        text.Inlines.Add(new Run { Text = $"#{item.GetProperty("root")}   " });
        var marks = item.GetProperty("marks").EnumerateArray().Select(x => x.GetInt32()).ToHashSet();
        int position = 0;
        var group = new StringBuilder();
        bool mark = false;
        void Flush()
        {
            if (group.Length == 0) return;
            var run = new Run { Text = group.ToString() };
            if (mark) run.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
            text.Inlines.Add(run);
            group.Clear();
        }
        foreach (var rune in relative.EnumerateRunes())
        {
            bool current = marks.Contains(position++);
            if (mark != current) Flush();
            mark = current;
            group.Append(rune);
        }
        Flush();
        return text;
    }

    private void Render(JsonElement rows, int? focus)
    {
        var saved = Selected;
        static Hit ReadHit(JsonElement item) => new(item.GetProperty("path").GetString()!, item.GetProperty("name").GetString()!,
            item.GetProperty("directory").GetBoolean(), item.GetProperty("root").GetInt32(),
            item.GetProperty("relative").GetString() ?? throw new InvalidDataException("Missing root-relative name."));
        var ranked = rows.EnumerateArray().Select(ReadHit).ToArray();
        if (ranked.Length > 0 && ranked.SequenceEqual(matches.Items.Cast<ListViewItem>().Select(x => (Hit)x.Tag)))
        {
            if (focus is int target && target != matches.SelectedIndex)
            {
                matches.SelectedIndex = target;
                matches.ScrollIntoView(matches.SelectedItem);
            }
            return;
        }
        rendering = true;
        matches.Items.Clear();
        for (int i = 0; i < ranked.Length; i++)
        {
            var hit = ranked[i];
            var content = new StackPanel { Children = { Label(hit.Name), MarkedPath(rows[i], hit.Relative) } };
            var row = new ListViewItem
            {
                Tag = hit, Content = Row(new FontIcon { Glyph = hit.Folder ? "\uE8B7" : "\uE8A5" }, content, new Grid()),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(5, 6, 5, 6),
            };
            ToolTipService.SetToolTip(row, hit.Path);
            AutomationProperties.SetName(row, hit.Path);
            row.DoubleTapped += async (_, _) => { matches.SelectedItem = row; await GuardAsync(Reveal); };
            var menu = new MenuFlyout();
            menu.Opening += (_, _) => matches.SelectedItem = row;
            var copy = new MenuFlyoutItem { Text = "Copy full path" };
            var reveal = new MenuFlyoutItem { Text = "Reveal in Explorer" };
            copy.Click += async (_, _) => await GuardAsync(CopyPath);
            reveal.Click += async (_, _) => await GuardAsync(Reveal);
            menu.Items.Add(copy);
            menu.Items.Add(reveal);
            row.ContextFlyout = menu;
            matches.Items.Add(row);
        }
        if (matches.Items.Count > 0)
        {
            matches.SelectedIndex = focus ?? 0;
            matches.ScrollIntoView(matches.SelectedItem);
        }
        rendering = false;
        if (saved != Selected || Selected == null) SelectMatch();
    }

    private void SelectMatch()
    {
        previewVersion++;
        sampleDelay.Stop();
        var hit = Selected;
        sample.Text = "";
        selectedName.Text = hit?.Name ?? "Select a match";
        path.Text = hit?.Path ?? "";
        ToolTipService.SetToolTip(path, path.Text);
        sampleStatus.Text = hit == null ? "Choose a result" : hit.Folder ? "Folder · no file preview" :
            !preview.IsOn ? "Preview off · no content read" : "Reading sample…";
        if (!hostClosing && hostIndex == 0 && preview.IsOn && hit is { Folder: false }) sampleDelay.Start();
    }

    private Task PausePreview()
    {
        previewVersion++;
        sampleDelay.Stop();
        sample.Text = "";
        return Task.CompletedTask;
    }

    private async Task ReadSample()
    {
        if (hostIndex != 0 || Selected is not { Folder: false } hit || !preview.IsOn) return;
        int selectedVersion = previewVersion;
        try
        {
            var data = await CallAsync(new { op = "preview", path = hit.Path });
            if (previewVersion != selectedVersion) return;
            sampleStatus.Text = $"{data.GetProperty("size").GetInt64():N0} bytes" +
                (data.GetProperty("clipped").GetBoolean() ? " · truncated" : "");
            sample.Text = data.GetProperty("text").GetString() ?? "Binary or unsupported text";
            if (sample.Text.Length == 0) sample.Text = "(Empty file)";
        }
        catch (PreviewException error)
        {
            if (previewVersion == selectedVersion) sampleStatus.Text = error.Message;
        }
    }

    private async Task Reveal()
    {
        if (debounce.IsEnabled) throw new InvalidOperationException("Wait for the filtered results.");
        if (Selected is not { } hit) throw new InvalidOperationException("Choose a match first.");
        await CallAsync(new { op = "reveal", path = hit.Path });
    }

    private Task CopyPath()
    {
        if (debounce.IsEnabled) throw new InvalidOperationException("Wait for the filtered results.");
        if (Selected is not { } hit) throw new InvalidOperationException("Choose a match first.");
        var package = new DataPackage();
        package.SetText(hit.Path);
        Clipboard.SetContent(package);
        Notify("Full path copied.");
        return Task.CompletedTask;
    }

    private async void NavigateResults(object sender, KeyRoutedEventArgs e)
    {
        if (matches.Items.Count == 0 || debounce.IsEnabled || hostDialog || hostClosing) return;
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await GuardAsync(Reveal);
            return;
        }
        int index = page * pageSize + matches.SelectedIndex;
        int? move = e.Key switch
        {
            VirtualKey.Up => index - 1, VirtualKey.Down => index + 1,
            VirtualKey.PageUp => index - 6, VirtualKey.PageDown => index + 6,
            VirtualKey.Home when ctrl => 0, VirtualKey.End when ctrl => shown - 1,
            _ => null
        };
        if (move.HasValue)
        {
            e.Handled = true;
            int target = Math.Clamp(move.Value, 0, shown - 1);
            if (target / pageSize != page) await GuardAsync(() => Update("poll", rank: target));
            else
            {
                pinned = true;
                matches.SelectedIndex = target % pageSize;
                matches.ScrollIntoView(matches.SelectedItem);
            }
        }
    }

    partial void OnPreviewClosed()
    {
        version++;
        previewVersion++;
        debounce.Stop();
        poll.Stop();
        sampleDelay.Stop();
    }
}
