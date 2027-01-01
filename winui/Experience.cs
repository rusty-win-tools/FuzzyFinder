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
    private readonly TextBlock status = Caption("The index stays in memory until you close Fuzzy Finder.");
    private readonly ScrollViewer empty = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid results = new();
    private readonly Border listing = new() { Style = StyleFor("Card"), Padding = new Thickness(8) };
    private readonly Border inspector = new() { Style = StyleFor("Card") };
    private readonly ScrollViewer findView = new();
    private readonly Grid resultActions = new();
    private readonly Button scope = new() { Content = "Folders and issues" };
    private readonly Border noFolders = RustyUi.Empty("\uE8B7", "No search folders", "Add or drop folders to build a local index. Files on disk stay untouched.");
    private static readonly string[] ScanFields = ["files", "folders", "skipped", "errors"];
    private readonly TextBlock[] scanCounts = ScanFields.Select(_ => RustyUi.Cell("—", numeric: true)).ToArray();
    private readonly TextBox query = new() { MaxLength = 256, PlaceholderText = "Search names and paths · rpt finds report.txt" };
    private readonly TextBox include = new() { MaxLength = 256, PlaceholderText = "*.rs;*.toml" };
    private readonly TextBox exclude = new() { MaxLength = 256, PlaceholderText = "**/old/**" };
    private readonly CheckBox exactCase = new() { Content = "Match case", MinWidth = 0 };
    private readonly ComboBox kind = new() { ItemsSource = new[] { "All items", "Files", "Folders" }, SelectedIndex = 0 };
    private readonly ProgressBar scanning = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private readonly ToggleSwitch preview = new() { OnContent = "Text preview", OffContent = "Text preview", IsOn = true };
    private readonly TextBlock selectedName = Heading("Select a match");
    private readonly TextBlock path = new() { Style = StyleFor("Caption"), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MaxLines = 3 };
    private readonly TextBlock sample = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = new FontFamily("Consolas") };
    private readonly TextBlock sampleStatus = Caption("");
    private readonly Button previous = IconButton("\uE76B", "Previous matches"), next = IconButton("\uE76C", "Next matches");
    private readonly TextBlock pages = Caption("");
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(135) };
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(85) };
    private readonly DispatcherTimer sampleDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly List<(Button Stop, Button Rescan)> scanActions = [];
    private int page, pageSize, shown, version, previewVersion;
    private bool reindex, rendering, pinned, changingRoots;
    private Hit? Selected => (matches.SelectedItem as ListViewItem)?.Tag as Hit;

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
        AutomationProperties.SetName(preview, "Text preview");
        ToolTipService.SetToolTip(preview, "Read a text sample of the selected file (F4)");
        BuildFind();
        HookDrop(Root);
        AddPage("Find", "\uE721", findView, () =>
        {
            query.Focus(FocusState.Programmatic);
            SelectMatch();
            return Task.CompletedTask;
        }, RustyUi.Toolbar(ScanActions(), ActionButton("Clear filters", Reset)));
        AddPage("Folders", "\uE8B7", BuildFolders(), PausePreview, ScanActions());
        AddPage("Shortcuts", "\uE897", BuildShortcuts(), PausePreview);
        foreach (var input in new[] { query, include, exclude }) input.TextChanged += (_, _) => Schedule();
        exactCase.Click += (_, _) => Schedule();
        kind.SelectionChanged += (_, _) => Schedule();
        matches.SelectionChanged += (_, _) =>
        {
            if (rendering) return;
            pinned = Selected != null;
            SelectMatch();
        };
        preview.Toggled += (_, _) => SelectMatch();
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

    private void BuildFind()
    {
        static Grid GlobField(string label, TextBox field)
        {
            var line = RustyUi.Cells((RustyUi.Cell(label, muted: true), 1), (field, 1));
            line.ColumnDefinitions[0].Width = GridLength.Auto;
            return line;
        }
        var fields = Row(new FontIcon { Glyph = "\uE721", FontSize = 17 }, query, RustyUi.Toolbar(kind, exactCase));
        var filters = RustyUi.Pair(GlobField("Include", include), GlobField("Exclude", exclude), 520);
        scope.Click += (_, _) => GoTo(1);
        status.VerticalAlignment = VerticalAlignment.Center;
        var indicators = Row(preview, status, scope);
        matches.Header = MatchLine("Rank", RustyUi.Cell("Name and relative path", muted: true), "Root", true);
        listing.Child = matches;
        results.Children.Add(listing);
        results.Children.Add(empty);
        ShowStart();
        sampleStatus.TextWrapping = TextWrapping.Wrap;
        var reader = new ScrollViewer { Content = sample };
        AutomationProperties.SetName(reader, "Read-only text sample");
        inspector.Child = Rows(3, selectedName, path, sampleStatus, RustyUi.Inset(reader));
        var split = RustyUi.Cells((results, 1.36), (inspector, 1));
        split.RowDefinitions.Add(new RowDefinition());
        split.RowDefinitions.Add(new RowDefinition());
        split.RowSpacing = 12;
        var reveal = ActionButton("Reveal in Explorer", Reveal, true);
        var copy = ActionButton("Copy full path", CopyPath);
        ToolTipService.SetToolTip(reveal, "Select in Explorer without opening the file (Enter)");
        ToolTipService.SetToolTip(copy, "Copy full path (Ctrl+Shift+C)");
        pages.VerticalAlignment = VerticalAlignment.Center;
        var actions = RustyUi.Toolbar(reveal, copy);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var pager = Row(previous, pages, next);
        pager.HorizontalAlignment = HorizontalAlignment.Left;
        resultActions.Children.Add(RustyUi.Pair(pager, actions, 550, .8));
        findView.Content = Rows(4, fields, filters, indicators, scanning, split, resultActions);
        findView.SizeChanged += (_, _) => FitResults();
        FitResults();
    }

    private void FitResults()
    {
        bool show = preview.IsOn && Selected != null;
        bool stacked = show && findView.ActualWidth < 660;
        inspector.Visibility = ShowIf(show);
        resultActions.Visibility = ShowIf(matches.Items.Count > 0);
        Grid.SetColumnSpan(results, stacked || !show ? 2 : 1);
        Grid.SetRowSpan(results, stacked ? 1 : 2);
        Grid.SetColumn(inspector, stacked ? 0 : 1);
        Grid.SetColumnSpan(inspector, stacked ? 2 : 1);
        Grid.SetRow(inspector, stacked ? 1 : 0);
        Grid.SetRowSpan(inspector, stacked ? 1 : 2);
        ((Grid)findView.Content).Height = Math.Max(findView.ActualHeight, stacked ? 690 : 370);
    }

    private void ShowStart() => ShowEmpty("Add folders to search",
        "Use Add folders (Ctrl+O) or drop up to 32 local folders. Turn off text preview before adding sensitive folders.");

    private void ShowEmpty(string title, string detail)
    {
        listing.Visibility = Visibility.Collapsed;
        empty.Visibility = Visibility.Visible;
        if (empty.Tag as string == title + detail) return;
        empty.Tag = title + detail;
        empty.Content = RustyUi.Empty("\uE721", title, detail);
    }

    private ScrollViewer BuildFolders()
    {
        var readings = RustyUi.Cells(ScanFields.Select((key, i) =>
            ((FrameworkElement)Rows(-1, RustyUi.Cell(char.ToUpperInvariant(key[0]) + key[1..], numeric: true, muted: true), scanCounts[i]), 1d)).ToArray());
        scopeSummary.TextWrapping = TextWrapping.Wrap;
        var locations = Card(Rows(2, Heading("Local folders"), scopeSummary,
            new Grid { Children = { folderList, noFolders } }, RustyUi.Toolbar(ActionButton("Remove", Remove),
            ActionButton("Clear list", ClearFolders)), RustyUi.Inset(readings)));
        issues.Text = "Add a folder to check for read errors.";
        var options = Card(new ScrollViewer
        {
            Content = Rows(-1, Heading("Index rules"), hidden, skipBuild, rules,
                Note("Rescan (F5) to apply changes. Shares, shortcuts, links and offline or system items are always skipped."),
                Heading("Scan issues"), issues)
        });
        var view = new ScrollViewer { Content = RustyUi.Pair(locations, options, 680, 1.18) };
        view.SizeChanged += (_, e) =>
        {
            var size = e.NewSize;
            locations.Height = options.Height = Math.Max(390, size.Width < 680 ? (size.Height - 12) / 2 : size.Height);
        };
        return view;
    }

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static ScrollViewer BuildShortcuts()
    {
        var keys = new StackPanel { Spacing = 12, Children = { Heading("Keyboard") } };
        void Shortcut(string label, string action)
        {
            var row = RustyUi.Cells((RustyUi.Badge(label), 1), (Note(action), 2));
            row.ColumnDefinitions[0].Width = new GridLength(136);
            keys.Children.Add(row);
        }
        Shortcut("Ctrl+O", "Add local folders");
        Shortcut("F5", "Rebuild the index");
        Shortcut("Ctrl+F", "Focus the query");
        Shortcut("Esc", "Return to Find or clear filters");
        Shortcut("↑  ↓", "Move one match across pages");
        Shortcut("PgUp / PgDn", "Move six matches across pages");
        Shortcut("Ctrl+Home / End", "First or last ranked match");
        Shortcut("Enter", "Select in Explorer without opening");
        Shortcut("Ctrl+Shift+C", "Copy the full path");
        Shortcut("F4", "Toggle read-only text preview");
        var guide = Rows(-1, Card(Rows(-1, Heading("Search by name or path"),
            Note("Type letters in order: rpt can match report.txt. Exact names rank above fuzzy names and paths. Underlines mark matched characters. Root #2 is the second folder."),
            Note("Separate globs with ;. Names match at any depth. Use src/** for a subtree and **/old/** to omit nested paths. Exclusion wins. Rules cannot restore skipped entries."))),
            Card(Rows(-1, Heading("Local limits"),
                Note("32 local folders · 500,000 entries or 96 MiB of relative names · top 1,000 results."),
                Note("Preview reads up to 32 KiB and displays at most 240 lines. Disable it before adding sensitive folders."))));
        return new ScrollViewer { Content = RustyUi.Pair(Card(keys), guide, 720) };
    }

    private Panel ScanActions()
    {
        var stop = ActionButton("Stop", Stop);
        var rescan = ActionButton("Rescan", Rebuild);
        ToolTipService.SetToolTip(rescan, "Rebuild the index with the current rules (F5)");
        ToolTipService.SetToolTip(stop, "Keep results indexed so far");
        stop.Visibility = rescan.Visibility = Visibility.Collapsed;
        scanActions.Add((stop, rescan));
        return RustyUi.Toolbar(ActionButton("Add folders", Pick, true), stop, rescan);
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
        noFolders.Visibility = ShowIf(folders.Count == 0);
        for (int i = 0; i < folders.Count; i++)
        {
            string folder = folders[i];
            var root = RustyUi.Cell($"#{i + 1}", numeric: true, muted: true);
            root.Width = 32;
            var item = new ListViewItem
            {
                Style = StyleFor("ResultItem"),
                Content = Row(root, Note(folder), new FontIcon { Glyph = "\uE8B7", FontSize = 16 })
            };
            AutomationProperties.SetName(item, $"Root {i + 1}, {folder}");
            folderList.Items.Add(item);
        }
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
            ShowEmpty(operation == "index" ? "Reading folders…" : "Searching…", "Results appear as the index is searched.");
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
            for (int i = 0; i < ScanFields.Length; i++)
                scanCounts[i].Text = data.GetProperty(ScanFields[i]).GetInt64().ToString("N0");
            scopeSummary.Text = folders.Count == 0 ? "Choose up to 32 local folders. Nothing is indexed in the background." :
                $"{folders.Count:N0} of 32 roots   ·   {stage}";
            string errors = scanCounts[3].Text;
            scope.Content = data.GetProperty("errors").GetInt64() == 0 ? "Folders and issues" : $"Folders · {errors} errors";
            int count = data.GetProperty("matches").GetInt32();
            int searched = data.GetProperty("searched").GetInt32();
            status.Text = folders.Count == 0 ? "The index stays in memory until you close Fuzzy Finder." :
                $"{count:N0} matches   ·   {searched:N0} searched   ·   {stage}";
            ToolTipService.SetToolTip(status, $"{status.Text}\n{scanCounts[0].Text} files · {scanCounts[1].Text} folders · {scanCounts[2].Text} skipped · {errors} errors");
            issues.Text = string.Join("\n\n", data.GetProperty("issues").EnumerateArray().Select(x => x.GetString()));
            if (issues.Text.Length == 0) issues.Text = folders.Count == 0 ? "Add a folder to check for read errors." : "No read errors reported.";
            page = data.GetProperty("page").GetInt32();
            pageSize = data.GetProperty("pageSize").GetInt32();
            shown = data.GetProperty("shown").GetInt32();
            int total = data.GetProperty("pages").GetInt32();
            int first = page * pageSize + 1;
            int last = Math.Min(shown, first + pageSize - 1);
            pages.Text = shown == 0 ? "" : $"{first:N0}–{last:N0} of {(count > shown ? "top " : "")}{shown:N0}";
            previous.Visibility = next.Visibility = ShowIf(total > 1);
            previous.IsEnabled = page > 0;
            next.IsEnabled = page + 1 < total;
            int? focus = data.GetProperty("focus").ValueKind == JsonValueKind.Number ? data.GetProperty("focus").GetInt32() : null;
            pinned = focus.HasValue;
            var items = data.GetProperty("items");
            if (items.GetArrayLength() > 0)
            {
                empty.Visibility = Visibility.Collapsed;
                listing.Visibility = Visibility.Visible;
            }
            else if (data.GetProperty("filterError").GetString() is string error)
                ShowEmpty("Check the filter pattern", error);
            else if (folders.Count == 0) ShowStart();
            else if (busy) ShowEmpty("Searching…", "Results appear as the index is searched.");
            else if (searched == 0) ShowEmpty("Nothing indexed", "Review the scan issues and index rules in Folders.");
            else ShowEmpty("No matching paths", "Try fewer letters, choose All items or clear the filters.");
            Render(items, focus);
            if (busy) poll.Start();
        }
        catch (Exception error)
        {
            if (requestVersion != version || hostClosing) return;
            ShowScanActions(false);
            status.Text = error.Message;
            ToolTipService.SetToolTip(status, error.Message);
            if (matches.Items.Count == 0) ShowEmpty("Search unavailable", "Check your folders and search filters.");
            scanning.Visibility = Visibility.Collapsed;
            throw;
        }
    }

    private static Grid MatchLine(string rank, FrameworkElement content, string root, bool header = false)
    {
        var index = RustyUi.Cell(rank, numeric: true, muted: true);
        var source = RustyUi.Cell(root, numeric: true, muted: true);
        index.Width = source.Width = 38;
        var row = Row(index, content, source);
        row.Padding = new Thickness(4, header ? 4 : 6, 12, 6);
        if (header) content.Margin = new Thickness(26, 0, 0, 0);
        return row;
    }

    private static TextBlock MarkedPath(JsonElement item, string relative)
    {
        var text = Caption("");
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
            int rank = page * pageSize + i + 1;
            var title = RustyUi.Cell(hit.Name);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var name = new StackPanel { Spacing = 2, Children = { title, MarkedPath(rows[i], hit.Relative) } };
            var content = Row(new FontIcon { Glyph = hit.Folder ? "\uE8B7" : "\uE8A5", FontSize = 16 }, name, new Grid());
            var row = new ListViewItem
            {
                Tag = hit, Content = MatchLine($"{rank:N0}", content, $"#{hit.RootNumber}"),
                Style = StyleFor("ResultItem"), Padding = new Thickness(0)
            };
            ToolTipService.SetToolTip(row, hit.Path);
            AutomationProperties.SetName(row, $"Rank {rank}, {hit.Path}, root {hit.RootNumber}");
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
        FitResults();
        sample.Text = hit?.Folder == true ? "Use Reveal in Explorer to locate this folder." : "";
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
