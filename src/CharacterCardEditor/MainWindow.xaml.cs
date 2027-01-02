using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using CharacterCardEditor.Card;

namespace CharacterCardEditor;

public partial class MainWindow : Window
{
    private CardDocument? _doc;
    private FieldDef? _currentField;
    // Find|Replace bar (Firefox-style, docked under the edit pane)
    private FrHighlightRenderer? _frRenderer;
    private System.Windows.Threading.DispatcherTimer? _frHighlightTimer;
    private bool _dirty;
    private JsonNode? _originalRoot; // load-time snapshot — what Revert field edit restores
    private JsonNode? _savedRoot;    // last saved state — what "unsaved changes" is measured against
    private bool _suppressDirty; // true while we set editor text programmatically
    private bool _htmlMode;      // Creator Notes pane showing rendered HTML
    private bool _guardMode;     // provenance field pane unlocked for editing
    private string? _lastFieldKey; // field whose Edit/Display choice we keep while navigating
    private string _lastLoadedText = ""; // editor text as last loaded — pane-dirty detector
    private bool _webviewReady;  // WebView2 core initialised
    private bool _webviewBroken; // WebView2 unavailable -> simplified render

    // Greeting navigation state (for Alternate Greetings / Group-Only Greetings)
    private List<string> _greetings = new();
    private int _greetingIndex;
    private bool _greetingMode;

    /// <summary>Set so the app-level crash handlers can flush pending edits.</summary>
    public static MainWindow? Current { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
        Current = this;
        PendingEdits.MigrateLegacyStore();
        Editor.Document.TextChanged += (_, _) => { if (!_suppressDirty) MarkDirty(); };

        // Find|Replace bar: register the 'Highlight All' background renderer,
        // plus the placeholder and live-refresh hooks.
        _frRenderer = new FrHighlightRenderer(Editor.TextArea.TextView);
        Editor.TextArea.TextView.BackgroundRenderers.Add(_frRenderer);
        FrFindBox.TextChanged += (_, _) => { FrSyncPlaceholder(FrFindBox, FrFindPlaceholder); FrUpdateHighlights(); };
        FrReplaceBox.TextChanged += (_, _) => FrSyncPlaceholder(FrReplaceBox, FrReplacePlaceholder);
        Editor.Document.TextChanged += (_, _) => { if (FindReplaceBar.Visibility == Visibility.Visible) ScheduleFrHighlightRefresh(); };
        _frHighlightTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _frHighlightTimer.Tick += (_, _) => { _frHighlightTimer.Stop(); FrUpdateHighlights(); };
        RebuildRecentMenu();

        // Crash resilience: while the card has uncommitted edits, flush them to
        // the pending-edits store every 10 seconds so a hard kill loses at most
        // a few keystrokes.
        var autosave = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        autosave.Tick += (_, _) => { if (_dirty) FlushPendingEdits(); };
        autosave.Start();
        _searchDebounce.Tick += (_, _) => { _searchDebounce.Stop(); ApplySearch(); };

        // Open a card passed on the command line; otherwise launch straight into
        // Selection mode so the user can pick a card from the gallery.
        var args = Environment.GetCommandLineArgs();
        if (args.Length > 1 && File.Exists(args[1]))
            Loaded += (_, _) => OpenCard(args[1]);
        else
            Loaded += (_, _) => SetMode(EditorMode.Selection);
    }

    private void MarkDirty() => UpdateStatus();

    private void UpdateStatus()
    {
        // "unsaved" means the working copy differs from the last saved state —
        // recomputed so reverting edits clears it again.
        // Unsaved = pane has text that hasn't been committed yet, OR the committed
        // working copy differs from the last saved state.
        // Before any field is selected the pane holds no user text, so it must
        // not count as an edit (a freshly opened card is not "uncommitted").
        var paneText = _currentField?.Key == "Name" ? NameBox.Text : Editor.Text;
        var paneDirty = _doc is not null && _currentField is not null && paneText != _lastLoadedText;
        _dirty = paneDirty ||
                 (_doc is not null && _savedRoot is not null && !JsonNode.DeepEquals(_doc.Root, _savedRoot));
        // The pending store is a write-behind mirror; the in-memory state is the
        // truth. If the open card is clean, any stored entry for it is stale by
        // definition (e.g. flushed while a stray keystroke was in the pane and
        // later undone) — drop it so the mirror can never contradict the card.
        if (_doc is not null && !_dirty && _doc.SourcePath is string cleanPath && PendingEdits.Has(cleanPath))
            PendingEdits.Remove(cleanPath);
        CardPathText.Text = _doc?.SourcePath ?? "";
        CardPathText.ToolTip = _doc?.SourcePath; // full path on hover even when trimmed
        if (_doc is null)
        {
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = "Open a card to begin (File → Open, Ctrl+O)";
            return;
        }
        SetStateStatus(null);
    }

    /// <summary>The persistent status-bar state: matches the file, or has
    /// uncommitted edits (with the Revert Card hint).</summary>
    private string StateLine()
    {
        // The card name and spec already live in the left column next to the
        // preview, so the status bar only carries the save-state sentence.
        return _dirty
            ? "App version has uncommitted edits - Save card to commit changes, or Revert Card to start fresh with the original data"
            : "App version in sync with file on disk";
    }

    private static readonly System.Windows.Media.Brush StatusOkBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x90, 0xEE, 0x90));
    private static readonly System.Windows.Media.Brush StatusDirtyBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD7, 0x00));
    private static readonly System.Windows.Media.Brush StatusDefaultBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8F, 0x96, 0xAD));

    /// <summary>Shows the persistent save-state sentence (colored green/yellow),
    /// optionally preceded by a transient result line.</summary>
    private void SetStateStatus(string? prefix)
    {
        var phrase = StateLine();
        StatusText.Foreground = StatusDefaultBrush; StatusText.Text = string.IsNullOrEmpty(prefix) ? phrase : $"{prefix} — {phrase}";
        StatusText.Foreground = _dirty ? StatusDirtyBrush : StatusOkBrush;
        StatusText.ToolTip = StatusText.Text;
    }

    /// <summary>Short spec tag for the left column: "CC v3" / "CC v2";
    /// flat v1 cards carry no spec string and read as "CC v1"; anything else "CC ?".</summary>
    private static string SpecShortLabel(CardDocument doc)
    {
        string spec = doc.Spec ?? "";
        if (spec.Contains("v3", StringComparison.OrdinalIgnoreCase)) return "CC v3";
        if (spec.Contains("v2", StringComparison.OrdinalIgnoreCase)) return "CC v2";
        return spec.Length > 0 ? "CC ?" : "CC v1";
    }

    /// <summary>
    /// Writes the uncommitted working copy (committed root + uncommitted pane
    /// text + which field was showing) to the pending-edits store so it
    /// survives the app closing or crashing. Best effort; never throws.
    /// </summary>
    public void FlushPendingEdits()
    {
        if (_doc?.SourcePath is null || !_dirty) return;
        try
        {
            var pane = _currentField?.Key == "Name" ? NameBox.Text : Editor.Text;
            PendingEdits.Set(_doc.SourcePath, _doc.Root.DeepClone(), pane, _currentField?.Key ?? "");
        }
        catch
        {
            // best effort
        }
    }

    // ================= File =================

    private void OpenCard_Click(object sender, RoutedEventArgs e) => OpenCard();

    private void OpenCard(string? path = null)
    {
        path ??= AskOpenPath();
        if (path is null) return;
        try
        {
            // Commit and persist the outgoing card first: switching cards (or
            // fields) must not lose uncommitted edits to the 10s autosave race.
            if (_doc is not null)
            {
                CommitCurrentField();
                FlushPendingEdits();
            }
            var doc = CardFile.Load(path);
            _doc = doc;
            _originalRoot = _savedRoot = doc.Root.DeepClone();
            // Restore uncommitted edits from a previous session, if any.
            var pending = PendingEdits.Get(path);
            if (pending?["root"] is JsonNode pendingRoot && !JsonNode.DeepEquals(pendingRoot, doc.Root))
                _doc.Root = pendingRoot.DeepClone();
            _lastFieldKey = null; // a freshly opened card always starts in Edit / Plain Text
            LoadPreview(doc);
            SpecLabel.Text = SpecShortLabel(doc);
            NameLabel.Text = doc.DisplayName;
            BuildFieldButtons();
            SelectField(null);
            // If the pending entry records which field was showing (with pane text
            // still uncommitted), reopen on that field with the text intact.
            if (pending?["pane"] is JsonNode pendingPane && pending?["field"] is JsonNode pendingField)
            {
                string paneText = pendingPane.GetValue<string>();
                string fieldKey = pendingField.GetValue<string>();
                if (FieldModel.Visible(_doc).FirstOrDefault(x => x.Key == fieldKey) is FieldDef pf)
                {
                    SelectField(pf);
                    if (pf.Key == "Name") NameBox.Text = paneText;
                    else Editor.Text = paneText; // fires TextChanged -> dirty
                    _lastLoadedText = paneText; // restored pane text is not an edit
                }
            }
            UpdateStatus();
            AppSettings.AddRecent(path);
            RebuildRecentMenu();
            MaybeOfferStLocation();
            RefreshSelectionGalleryIfVisible(); // live dirty source changed; borders/filter stay accurate
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open card:\n{ex.Message}", "Open failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RebuildRecentMenu()
    {
        RecentMenu.Items.Clear();
        foreach (var p in AppSettings.RecentFiles)
        {
            var mi = new MenuItem
            {
                Header = Path.GetFileName(p),
                ToolTip = p,
                Tag = p,
            };
            mi.Click += RecentItem_Click;
            RecentMenu.Items.Add(mi);
        }
        bool any = AppSettings.RecentFiles.Count > 0;
        RecentMenu.IsEnabled = any;
        ClearRecentItem.IsEnabled = any;
    }

    private void RecentItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.Tag is not string path) return;
        if (!File.Exists(path))
        {
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"Recent file no longer exists: {path}";
            return;
        }
        OpenCard(path);
    }

    private void ClearRecent_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.ClearRecent();
        RebuildRecentMenu();
        StatusText.Foreground = StatusDefaultBrush; StatusText.Text = "Recent history cleared.";
    }

    private string? AskOpenPath()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open character card",
            Filter = string.Join("|", CardFile.OpenFilters),
            InitialDirectory = _doc is null ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                                            : Path.GetDirectoryName(_doc.SourcePath),
        };
        return dlg.ShowDialog(this) == true ? dlg.FileName : null;
    }

    private void SaveCard_Click(object sender, RoutedEventArgs e) => SaveCard();

    /// <summary>True when <paramref name="path"/> sits inside the ST character cache
    /// (data/&lt;user&gt;/characters) that ST serves to the browser. An open ST page keeps
    /// card data in memory and only re-fetches at page load, so anything written there
    /// goes stale in ST until the page is reloaded.</summary>
    private bool IsInStWorkingDirectory(string? path)
    {
        if (path is null || AppSettings.StLocation is null) return false;
        var dataDir = Path.Combine(AppSettings.StLocation, "data");
        var stDir = AppSettings.StUser is null
            ? dataDir
            : Path.Combine(dataDir, AppSettings.StUser, "characters");
        try
        {
            return Path.GetFullPath(path)
                .StartsWith(Path.GetFullPath(stDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>After a save that landed inside the ST working directory, remind the
    /// user to reload any open ST page so it re-reads the card from disk.</summary>
    private void NotifyStReloadIfNeeded(string path, bool localized)
    {
        if (!IsInStWorkingDirectory(path)) return;
        var name = Path.GetFileName(path);
        MessageBox.Show(this,
            (localized
                ? $"{name} was localized and saved over the original."
                : $"{name} successfully saved over the original.") +
            "\n\nThis save is within the ST working directory — reload the ST browser " +
            "window to reflect the new data within ST.",
            "Card saved", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void SaveCard()
    {
        if (_doc is null) return;
        if (!CommitCurrentField()) return;

        var (errors, warnings) = ValidateCard(_doc);
        if (errors.Count > 0)
        {
            MessageBox.Show(this,
                "This card is not a valid character card and will not be saved:\n\n" +
                string.Join("\n", errors),
                "Save blocked — invalid card", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var confirm = MessageBox.Show(this,
            $"Overwrite the original card?\n\n{_doc.SourcePath}\n\n" +
            "The card as currently defined will replace the file that was loaded. " +
            "This cannot be undone from within the app." +
            (warnings.Count > 0
                ? $"\n\nValidation also noted {warnings.Count} warning(s), e.g. \"{warnings[0]}\"."
                : ""),
            "Save card", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            WriteDoc(_doc, _doc.SourcePath);
            _savedRoot = _doc.Root.DeepClone();
            PendingEdits.Remove(_doc.SourcePath); // committed — no pending copy needed
            // The save may have mutated Root (spec defaults, legacy-mirror sync);
            // reload the pane from it so the pane, _lastLoadedText and Root agree.
            // Without this the next commit (field switch, close) would re-parse a
            // STALE pane and roll the working copy back to the pre-save content.
            if (_currentField is not null) LoadFieldIntoEditor(_currentField);
            UpdateStatus();
            SetStateStatus($"Saved {_doc.SourcePath}");
            RefreshSelectionGalleryIfVisible(); // pending entry gone — drop the yellow border in place
            NotifyStReloadIfNeeded(_doc.SourcePath, localized: false);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Save failed:\n{ex.Message}", "Save failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExportCard_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null) return;
        if (!CommitCurrentField()) return;
        var dlg = new SaveFileDialog
        {
            Title = "Export card as…",
            Filter = string.Join("|", CardFile.SaveFilters),
            FilterIndex = _doc.Format switch
            {
                CardFormat.Png => 1,
                CardFormat.Charx => 2,
                _ => 3,
            },
            FileName = Path.GetFileNameWithoutExtension(_doc.SourcePath) + "_export",
            InitialDirectory = Path.GetDirectoryName(_doc.SourcePath),
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            WriteDoc(_doc, dlg.FileName);
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"Exported to {dlg.FileName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Export failed:\n{ex.Message}", "Export failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>File → Export JSON as… — writes the card as plain JSON (the
    /// other card format every frontend also accepts) with no PNG image.
    /// Same validation gate as Save: broken structure blocks the write.</summary>
    private void ExportJson_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null) return;
        if (!CommitCurrentField()) return;

        var (errors, warnings) = ValidateCard(_doc);
        if (errors.Count > 0)
        {
            MessageBox.Show(this,
                "This card is not a valid character card and will not be exported:\n\n" +
                string.Join("\n", errors),
                "Export blocked — invalid card", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var name = _doc.DisplayName is string dn && dn.Length > 0
            ? dn
            : Path.GetFileNameWithoutExtension(_doc.SourcePath);
        var dlg = new SaveFileDialog
        {
            Title = "Export JSON as…",
            Filter = CardFile.SaveFilters[2],
            FileName = SanitizePrefix(name) + ".json",
            InitialDirectory = Path.GetDirectoryName(_doc.SourcePath),
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            WriteDoc(_doc, dlg.FileName);
            StatusText.Foreground = StatusDefaultBrush;
            StatusText.Text = $"Exported JSON to {dlg.FileName}" +
                (warnings.Count > 0 ? $" ({warnings.Count} validation warning(s))" : "");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Export failed:\n{ex.Message}", "Export failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void WriteDoc(CardDocument doc, string path)
    {
        // Hybrid cards: keep the v1-era top-level mirrors in step with data{}
        // so ST never sees two disagreeing layers (mismatch warnings), and
        // fill spec-mandatory text fields the card is missing entirely so ST's
        // v2 loader doesn't log 'data missing' lines for them either.
        CardFile.SyncLegacyMirrors(doc.Root);
        CardFile.EnsureRequiredTextFields(doc.Root);
        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            CardFile.SavePng(doc, path, backfill: doc.IsV3);
        else if (path.EndsWith(".charx", StringComparison.OrdinalIgnoreCase))
            CardFile.SaveCharx(doc, path);
        else
            CardFile.SaveJson(doc, path);
    }

    // ================= File → New Character Card =================

    private enum NewCardSpec { V2, V3, Cancel }

    /// <summary>File → New Character Card: pick a spec version, a name, an
    /// avatar PNG and a save location, then the card exists as a minimal
    /// v2/v3 PNG card (name filled, everything else empty) and opens in Edit
    /// mode for filling in. Any Cancel aborts the whole flow.</summary>
    private void NewCard_Click(object sender, RoutedEventArgs e)
    {
        var spec = AskNewCardVersion();
        if (spec == NewCardSpec.Cancel) return;

        string? name = AskNewCardName();
        if (name is null) return;

        string? avatar = AskAvatarPath();
        if (avatar is null) return;

        // Avatar pick is IMAGE-ONLY: any plain PNG works, card data not required.
        // The JSON side is generated from the chosen spec version below.
        List<PngChunk> imageChunks;
        try
        {
            imageChunks = CardFile.ReadImageChunks(avatar);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not read the character PNG:\n{ex.Message}",
                "New Character Card", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var sfd = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save new character card as",
            Filter = string.Join("|", CardFile.SaveFilters),
            FilterIndex = 1,
            FileName = SanitizePrefix(name) + ".png",
            InitialDirectory = Path.GetDirectoryName(avatar) ?? "",
        };
        if (sfd.ShowDialog(this) != true) return;

        // The avatar becomes the card image: SavePng writes the IHDR/IDAT
        // chunks ahead of the freshly generated card chunk.
        var doc = new CardDocument
        {
            Format = CardFormat.Png,
            Root = CardFile.NewCardRoot(spec == NewCardSpec.V3, name),
        };
        doc.AllChunks.AddRange(imageChunks);
        try
        {
            WriteDoc(doc, sfd.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Saving the new card failed:\n{ex.Message}",
                "New Character Card", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        OpenCard(sfd.FileName);
    }

    private NewCardSpec AskNewCardVersion()
    {
        var result = NewCardSpec.Cancel;
        var dlg = new Window
        {
            Title = "New Character Card",
            Width = 560, Height = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Theme.Bg,
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = "Create a new character card (avatar image, name filled, " +
                   "everything else empty — fill the rest in afterwards).",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Margin = new Thickness(0, 8, 0, 0),
            Text = "v2 — supported by every roleplay frontend (recommended).\n" +
                   "v3 — latest spec: group-only greetings, assets, multilingual notes.\n" +
                   "Cancel — abort.",
            TextWrapping = TextWrapping.Wrap,
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var v2Btn = new Button { Content = "v2 Card", IsDefault = true, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 6, 0) };
        var v3Btn = new Button { Content = "v3 Card", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 6, 0) };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 4, 14, 4) };
        v2Btn.Click += (_, _) => { result = NewCardSpec.V2; dlg.DialogResult = true; };
        v3Btn.Click += (_, _) => { result = NewCardSpec.V3; dlg.DialogResult = true; };
        buttons.Children.Add(v2Btn);
        buttons.Children.Add(v3Btn);
        buttons.Children.Add(cancelBtn);
        panel.Children.Add(buttons);
        dlg.Content = panel;
        DarkTitleBar(dlg);
        return dlg.ShowDialog() == true ? result : NewCardSpec.Cancel;
    }

    /// <summary>Ask for the card name; OK stays disabled until it is non-empty.</summary>
    private string? AskNewCardName()
    {
        string? result = null;
        var dlg = new Window
        {
            Title = "New Character Card",
            Width = 440, Height = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Theme.Bg,
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = "Card name (goes into the name field and drives {{char}} substitution):",
        });
        var box = new TextBox
        {
            Margin = new Thickness(0, 8, 0, 12),
            FontSize = 14,
            Padding = new Thickness(4),
        };
        panel.Children.Add(box);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var ok = new Button { Content = "OK", Width = 80, IsDefault = true, Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };
        var cancel = new Button { Content = "Cancel", Width = 80, IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        dlg.Content = panel;
        box.TextChanged += (_, _) => ok.IsEnabled = !string.IsNullOrWhiteSpace(box.Text);
        ok.Click += (_, _) => { result = box.Text.Trim(); dlg.Close(); };
        DarkTitleBar(dlg);
        dlg.ShowDialog();
        return result;
    }

    private string? AskAvatarPath()
    {
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose the character PNG",
            Filter = "PNG images (*.png)|*.png|All files (*.*)|*.*",
        };
        return ofd.ShowDialog(this) == true ? ofd.FileName : null;
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    // ================= Preview =================

    private void LoadPreview(CardDocument doc)
    {
        PreviewImage.Source = null;
        if (doc.Format != CardFormat.Png || !doc.HasImage)
            return;
        try
        {
            var img = new BitmapImage();
            using var ms = new MemoryStream(CardFile.BuildPreviewPng(doc));
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();
            PreviewImage.Source = img;
        }
        catch (Exception ex)
        {
            PreviewImage.Source = null;
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = "Preview failed: " + ex.Message;
        }
    }

    // ================= Field buttons =================

    private bool _suppressList;

    private void BuildFieldButtons()
    {
        _suppressList = true;
        FieldList.ItemsSource = _doc is null ? null : FieldModel.Visible(_doc);
        FieldList.SelectedItem = null;
        _suppressList = false;
    }

    private void FieldList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressList) return;
        if (FieldList.SelectedItem is not FieldDef f) return;
        if (!CommitCurrentField())
        {
            // Keep the previous field selected when the outgoing edit is invalid.
            _suppressList = true;
            FieldList.SelectedItem = _currentField;
            _suppressList = false;
            return;
        }
        SelectField(f);
    }

    private void SelectField(FieldDef? f)
    {
        if (_doc is null) return;
        f ??= FieldModel.Fields.First(x => x.Key == "Raw JSON");
        _currentField = f;
        _suppressList = true;
        FieldList.SelectedItem = f;
        _suppressList = false;
        _greetingMode = f.Key is "Alternate Greetings" or "Group-Only Greetings";
        // Reorder mode only applies to alternate greetings; switching anywhere else
        // discards the in-progress shuffle (nothing was written until 'Save New Order').
        if (_reorderMode && f.Key != "Alternate Greetings") ExitReorderUi();
        LoadFieldIntoEditor(f);
        UpdateInfoBar(f);
    }

    private void LoadFieldIntoEditor(FieldDef f, bool undoable = false)
    {
        if (_doc is null) return;
        _suppressDirty = true;

        bool nameField = f.Key == "Name";
        NamePane.Visibility = nameField ? Visibility.Visible : Visibility.Collapsed;
        Editor.Visibility = nameField ? Visibility.Collapsed : Visibility.Visible;
        if (nameField)
        {
            // The Name field edits a single line, not the big pane.
            NameBox.Text = _doc.Data["name"] is JsonNode nn ? CardDocument.Text(nn) : "";
            _lastLoadedText = NameBox.Text;
            _greetingMode = false;
            GreetingNav.Visibility = Visibility.Collapsed;
            ReorderNav.Visibility = Visibility.Collapsed;
            HtmlToggle.Visibility = Visibility.Collapsed;
            GuardToggle.Visibility = Visibility.Collapsed;
            _lastFieldKey = f.Key;
            FrSyncReplaceEnabled();
            NameBox.Focus();
            return;
        }
        try
        {
        if (_greetingMode)
        {
            var arr = GetGreetingArray(f);
            _greetings = arr.Select(n => CardDocument.Text(n)).ToList();
            GreetingNav.Visibility = Visibility.Visible;
            if (_greetings.Count == 0)
            {
                // Empty list (e.g. after deleting the last greeting): the pane shows
                // a blank editor and typing here creates the first entry.
                SetEditorText("", undoable);
                _greetingIndex = 0;
                GreetingIndex.Text = "0/0";
                GreetingUp.IsEnabled = false;
                GreetingDown.IsEnabled = false;
            }
            else
            {
                _greetingIndex = Math.Min(_greetingIndex, _greetings.Count - 1);
                GreetingIndex.Text = $"{_greetingIndex + 1}/{_greetings.Count}";
                SetEditorText(_greetings[_greetingIndex], undoable);
                // ▲ = next, ▼ = previous; disable at the ends of the list
                GreetingUp.IsEnabled = _greetingIndex < _greetings.Count - 1;
                GreetingDown.IsEnabled = _greetingIndex > 0;
            }
            GreetingDeleteBtn.IsEnabled = _greetingIndex < _greetings.Count;
        }
        else
        {
            GreetingNav.Visibility = Visibility.Collapsed;
            SetEditorText(FieldModel.ValueText(_doc, f), undoable);
        }
        _lastLoadedText = Editor.Text;
        // Keep the Edit/Display (or Plain/HTML) choice while navigating within the
        // same field — e.g. cycling through Alternate Greetings with ▲/▼ — but reset
        // to the default (Edit / Plain Text, View for provenance fields) whenever
        // the selected field changes.
        bool fieldChanged = _lastFieldKey != f.Key;
        if (fieldChanged) { _htmlMode = false; _guardMode = false; }
        GuardToggle.Visibility = f.Guarded ? Visibility.Visible : Visibility.Collapsed;
        // Non-guarded fields must unlock the pane explicitly: ApplyGuardUi only
        // manages guarded fields, so without this the read-only state left by a
        // guarded field's View mode would stick to every field after it.
        Editor.IsReadOnly = f.Guarded && !_guardMode;
        ApplyGuardUi();
        bool isNotes = f.Key == "Creator Notes";
        bool isMessage = f.Key is "First Message" or "Alternate Greetings" or "Group-Only Greetings";
        HtmlToggle.Visibility = (isNotes || isMessage) ? Visibility.Visible : Visibility.Collapsed;
        ReorderBtn.Visibility = f.Key == "Alternate Greetings" ? Visibility.Visible : Visibility.Collapsed;
        HtmlPlainBtn.Content = isNotes ? "Plain Text" : "Edit";
        HtmlRenderedBtn.Content = isNotes ? "HTML" : "Display";
        HtmlPlainBtn.ToolTip = isNotes
            ? "Show the raw field text (editable)"
            : "Edit mode (default): plain markdown source";
        HtmlRenderedBtn.ToolTip = isNotes
            ? "Render this field's HTML (read-only preview)"
            : "Preview how SillyTavern renders this message, images included (read-only)";
        _lastFieldKey = f.Key;
        ApplyHtmlMode();
        if (_htmlMode) _ = ShowHtmlViewAsync(); // same field reloaded: re-render the new text
        FrSyncReplaceEnabled();
        Editor.Focus();
        }
        finally { _suppressDirty = false; }
    }

    /// <summary>Sets the pane text. undoable=true routes through Document.Replace so the
    /// change lands on the editor's undo stack as a single step (used by Revert field edit,
    /// which the user undoes with Ctrl+Z).</summary>
    private void SetEditorText(string text, bool undoable)
    {
        // Assigning identical text would push a no-op entry onto the undo stack
        // (e.g. leaving the reorder view when the pane already shows that greeting),
        // which would later swallow the real Ctrl+Z.
        if (Editor.Text == text) return;
        if (!undoable) { Editor.Text = text; return; }
        var doc = Editor.Document;
        doc.Replace(0, doc.TextLength, text);
    }

    private JsonArray GetGreetingArray(FieldDef f)
    {
        var real = f.Key == "Alternate Greetings" ? "alternate_greetings" : "group_only_greetings";
        return _doc!.Data[real] as JsonArray ?? new JsonArray();
    }

    private bool CommitCurrentField()
    {
        if (_doc is null || _currentField is null) return true;
        if (_currentField.Key == "Name")
        {
            var cur = _doc.Data["name"] is JsonNode nn ? CardDocument.Text(nn) : "";
            if (NameBox.Text != cur)
            {
                _doc.Data["name"] = NameBox.Text;
                NameLabel.Text = _doc.DisplayName;
                _lastLoadedText = NameBox.Text;
                UpdateStatus();
                FlushPendingEdits();
            }
            return true;
        }
        // Truth rule: commit only what the user actually changed. If the pane
        // still holds exactly the text we loaded, there is nothing to write
        // back — merely browsing fields must never dirty a card. (Without this
        // a field whose node is missing renders as "" and committing would
        // CREATE the key — e.g. 'Avatar / Misc' on a card without one — and
        // the card would show pending edits with no user change at all.)
        if (_lastLoadedText is not null && Editor.Text == _lastLoadedText) return true;
        var f = _currentField;
        try
        {
            if (_greetingMode)
            {
                var real = f.Key == "Alternate Greetings" ? "alternate_greetings" : "group_only_greetings";
                var arr = _doc.Data[real] as JsonArray ?? new JsonArray();
                if (_greetings.Count == 0)
                {
                    // Empty list: typing in the blank pane creates the first entry.
                    if (Editor.Text.Length > 0) arr.Add(Editor.Text);
                    _doc.Data[real] = arr;
                    _greetings = arr.Select(n => CardDocument.Text(n)).ToList();
                    _greetingIndex = 0;
                }
                else
                {
                    // keep list size stable; replace edited slot
                    while (arr.Count < _greetings.Count) arr.Add("");
                    arr[_greetingIndex] = Editor.Text;
                    _greetings = arr.Select(n => CardDocument.Text(n)).ToList();
                    _doc.Data[real] = arr;
                }
            }
            else
            {
                var specBefore = _doc.Spec;
                FieldModel.SetValue(_doc, f, Editor.Text);
                if (f.Key == "Raw JSON" && specBefore != _doc.Spec)
                {
                    SpecLabel.Text = SpecShortLabel(_doc);
                    BuildFieldButtons();
                }
            }
            NameLabel.Text = _doc.DisplayName;
            UpdateStatus();
            FlushPendingEdits(); // persist on every field/card shift, not just the autosave tick
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                $"Field '{f.Label}' could not be applied:\n{ex.Message}\n\n" +
                "Fix the text above, or use Edit → Revert field edit to discard this field's edit and continue.",
                "Invalid content", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>Reverts the current field to the value it had when the card was loaded
    /// (Edit → Revert field edit). Only that field is restored; other fields keep their
    /// edits. For Raw JSON the whole card returns to its load-time state.</summary>
    private void RevertCurrentField()
    {
        if (_doc is null || _currentField is null || _originalRoot is null) return;
        var f = _currentField;
        var snap = new CardDocument { Root = _originalRoot.DeepClone() };
        if (f.Key == "Raw JSON")
        {
            _doc.Root = _originalRoot.DeepClone();
        }
        else if (_greetingMode)
        {
            var real = f.Key == "Alternate Greetings" ? "alternate_greetings" : "group_only_greetings";
            _doc.Data[real] = (snap.Data[real] as JsonArray)?.DeepClone() ?? new JsonArray();
            _greetingIndex = 0;
        }
        else
        {
            FieldModel.SetValue(_doc, f, FieldModel.ValueText(snap, f));
        }
        SpecLabel.Text = SpecShortLabel(_doc);
        NameLabel.Text = _doc.DisplayName;
        if (f.Key == "Raw JSON") BuildFieldButtons();
        LoadFieldIntoEditor(f, undoable: true); // Ctrl+Z restores the discarded edit
        UpdateStatus();
        StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"Reverted '{f.Label}' to its value at load.";
        RefreshSelectionGalleryIfVisible(); // a pane-only dirty card must leave the filter view immediately
    }

    /// <summary>Revert Card: fresh start — whole card back to its load-time state and the
    /// editor's edit history erased. Asks for confirmation first.</summary>
    private void RevertCard_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _originalRoot is null) return;
        var r = MessageBox.Show(this,
            "Revert the card to its state when it was loaded?\n\n" +
            "Every edit made in this session is discarded and the edit history is erased.\n" +
            "The file on disk is not touched — nothing is written until you Save.",
            "Revert card", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return;

        _doc.Root = _originalRoot.DeepClone();
        PendingEdits.Remove(_doc.SourcePath); // fresh start — discard any pending copy
        Editor.Document.UndoStack.ClearAll();
        _greetingIndex = 0;
        _lastFieldKey = null;
        _htmlMode = false;
        SpecLabel.Text = SpecShortLabel(_doc);
        NameLabel.Text = _doc.DisplayName;
        BuildFieldButtons();
        SelectField(null);
        UpdateStatus();
        SetStateStatus("Card reverted to its loaded state; edit history cleared");
        RefreshSelectionGalleryIfVisible(); // card no longer pending — drop it from the filter view now
    }

    /// <summary>Re-render the Selection-mode gallery in place after the pending
    /// store changes (save, discard) while the gallery is on screen, so yellow
    /// borders never lag behind reality.</summary>
    private void RefreshSelectionGalleryIfVisible()
    {
        // Pending state changed: any engine-mapped fuzzy list is stale — re-derive.
        _searchMapped = false;
        if (_mode == EditorMode.Selection) _ = RenderSelectionPageAsync();
    }

    /// <summary>Code-only Yes/Cancel confirmation for Discard ALL pending edits
    /// (a plain MessageBox would render Yes/No instead of Yes/Cancel).</summary>
    private bool AskDiscardAll(int n)
    {
        var result = false;
        var dlg = new Window
        {
            Title = "Discard ALL pending edits",
            Width = 560, Height = 210,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Theme.Bg,
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = $"Warning - You currently have pending edits on {n} card(s).  " +
                   "Discarding all pending edits is not recoverable.  " +
                   "Press Yes to discard, or press Cancel to keep the current pending edits.",
            TextWrapping = TextWrapping.Wrap,
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        var yesBtn = new Button { Content = "Yes", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 6, 0) };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 4, 16, 4) };
        yesBtn.Click += (_, _) => { result = true; dlg.DialogResult = true; };
        buttons.Children.Add(yesBtn);
        buttons.Children.Add(cancelBtn);
        panel.Children.Add(buttons);
        dlg.Content = panel;
        DarkTitleBar(dlg);
        return dlg.ShowDialog() == true && result;
    }

    /// <summary>Edit → Discard ALL pending edits: deletes every stored working
    /// copy at once. The open card is reverted to its load-time state too when it
    /// carries edits (stored or still in the pane), so the discarded edits can't
    /// be re-flushed by the autosave timer. Irreversible by design.</summary>
    private void DiscardAllPending_Click(object sender, RoutedEventArgs e)
    {
        // Count the same list the gallery renders (store entries + live open-card
        // edits), so the confirmation can never disagree with what the user sees.
        int n = PendingCardEntries().Count();
        if (!AskDiscardAll(n)) return;

        bool openCarriesEdits = _doc?.SourcePath is not null &&
            (PendingEdits.Get(_doc.SourcePath) is not null || _dirty);
        PendingEdits.ClearAll();

        if (_doc is not null && _originalRoot is not null && openCarriesEdits)
        {
            _doc.Root = _originalRoot.DeepClone();
            Editor.Document.UndoStack.ClearAll();
            _greetingIndex = 0;
            _lastFieldKey = null;
            _htmlMode = false;
            SpecLabel.Text = SpecShortLabel(_doc);
            NameLabel.Text = _doc.DisplayName;
            BuildFieldButtons();
            SelectField(null);
            UpdateStatus();
        }

        SetStateStatus($"All pending edits discarded ({n} card(s))");
        RefreshSelectionGalleryIfVisible(); // borders must drop in place, not on mode revisit
    }

    private void UpdateInfoBar(FieldDef f)
    {
        InfoTitle.Text = f.Label;
        InfoBody.Text = f.Guarded
            ? "This field holds provenance metadata and is not meant to be edited by users. " + f.Info +
              " Edit this field at your own risk."
            : f.Info;
        var text = Editor.Text;
        InfoStats.Text = $"{text.Length:N0} chars  ·  ~{FieldModel.EstimateTokens(text):N0} tokens (estimate)";
    }

    // ================= Provenance fields: View / Edit guard =================

    private void GuardView_Click(object sender, RoutedEventArgs e) { _guardMode = false; ApplyGuardUi(); }

    private void GuardEdit_Click(object sender, RoutedEventArgs e)
    {
        _guardMode = true;
        ApplyGuardUi();
        Editor.Focus();
    }

    /// <summary>Applies the View/Edit lock state of a provenance field: read-only
    /// pane plus highlighted active button. No-op for non-guarded fields.</summary>
    private void ApplyGuardUi()
    {
        if (_currentField?.Guarded != true) return;
        Editor.IsReadOnly = !_guardMode;
        GuardViewBtn.Background = _guardMode ? Theme.Transparent : Theme.Tint;
        GuardViewBtn.Foreground = _guardMode ? Theme.Muted : Theme.Accent;
        GuardViewBtn.BorderBrush = _guardMode ? Theme.Line : Theme.Accent;
        GuardViewBtn.FontWeight = _guardMode ? FontWeights.Normal : FontWeights.SemiBold;
        GuardEditBtn.Background = _guardMode ? Theme.Tint : Theme.Transparent;
        GuardEditBtn.Foreground = _guardMode ? Theme.Accent : Theme.Muted;
        GuardEditBtn.BorderBrush = _guardMode ? Theme.Accent : Theme.Line;
        GuardEditBtn.FontWeight = _guardMode ? FontWeights.SemiBold : FontWeights.Normal;
        FrSyncReplaceEnabled();
    }

    // ================= Creator Notes: Plain Text / HTML toggle =================

    private void HtmlPlain_Click(object sender, RoutedEventArgs e)
    {
        _htmlMode = false;
        ApplyHtmlMode();
    }

    private void HtmlRendered_Click(object sender, RoutedEventArgs e) => _ = ShowHtmlViewAsync();

    /// <summary>Renders the current field text: full WebView2 when available,
    /// simplified MiniHtml FlowDocument as fallback.</summary>
    private async Task ShowHtmlViewAsync()
    {
        var html = Editor.Text;
        _htmlMode = true;
        ApplyHtmlMode();
        await EnsureWebViewAsync();
        if (_webviewBroken)
        {
            ShowMiniHtml(html);
            return;
        }
        try
        {
            // Local links (/img/...) resolve only against an ST server origin, so they
            // are mapped to the virtual host for both Creator Notes HTML and messages.
            string page = _currentField?.Key == "Creator Notes"
                ? WrapHtml(STRenderer.RewriteLocalUrls(html, MapLocalUrl))
                : STRenderer.BuildPage(STRenderer.RewriteLocalUrls(html, MapLocalUrl),
                    _doc?.DisplayName ?? "Character");
            HtmlWeb.NavigateToString(page);
        }
        catch (Exception ex)
        {
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"WebView2 render failed: {ex.Message} — using simplified view.";
            _webviewBroken = true;
            ShowMiniHtml(html);
        }
        ApplyHtmlMode();
    }

    private void ShowMiniHtml(string html)
    {
        try
        {
            HtmlViewer.Document = MiniHtml.ToFlowDocument(html, 13,
                new SolidColorBrush(Color.FromRgb(0xDD, 0xDD, 0xDD)));
        }
        catch (Exception ex)
        {
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"HTML render failed: {ex.Message}";
            _htmlMode = false;
        }
    }

    private async Task EnsureWebViewAsync()
    {
        if (_webviewReady || _webviewBroken) return;
        try
        {
            // Per-launch user-data folder: orphaned msedgewebview2 child processes from
            // a killed instance would otherwise hold a shared folder lock and hang init.
            var userData = Path.Combine(Path.GetTempPath(), "CharacterCardEditor.WebView2",
                $"{Environment.ProcessId}_{Guid.NewGuid():N}"[..20]);
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            var init = HtmlWeb.EnsureCoreWebView2Async(env);
            var done = await Task.WhenAny(init, Task.Delay(TimeSpan.FromSeconds(10)));
            if (done != init)
                throw new TimeoutException("WebView2 did not start within 10 seconds");
            await init; // propagate real errors
            HtmlWeb.CoreWebView2.Settings.AreDevToolsEnabled = false;
            HtmlWeb.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            _webviewReady = true;
            ApplyMapping(HtmlWeb.CoreWebView2);
        }
        catch (Exception ex)
        {
            _webviewBroken = true;
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"WebView2 unavailable ({ex.Message.Split('\n')[0]}) — HTML shows a simplified render.";
        }
    }

    /// <summary>Guarantees a UTF-8 document wrapper without breaking cards that ship their own &lt;html&gt;.</summary>
    private static string WrapHtml(string html)
    {
        if (html.Contains("<meta charset", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("<meta http-equiv", StringComparison.OrdinalIgnoreCase))
            return html;
        if (html.Contains("<head>", StringComparison.OrdinalIgnoreCase))
        {
            int idx = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
            return html.Insert(idx + "<head>".Length, "<meta charset=\"utf-8\">");
        }
        return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>" + html + "</body></html>";
    }

    private void ApplyHtmlMode()
    {
        bool web = _htmlMode && !_webviewBroken;
        bool mini = _htmlMode && _webviewBroken;
        if (_reorderMode)
        {
            // The reorder list takes over the whole pane while reordering.
            Editor.Visibility = Visibility.Collapsed;
            HtmlViewer.Visibility = Visibility.Collapsed;
            HtmlWeb.Visibility = Visibility.Collapsed;
            OrderList.Visibility = Visibility.Visible;
        }
        else
        {
            Editor.Visibility = _htmlMode ? Visibility.Collapsed : Visibility.Visible;
            HtmlViewer.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
            HtmlWeb.Visibility = web ? Visibility.Visible : Visibility.Collapsed;
            OrderList.Visibility = Visibility.Collapsed;
        }

        HtmlPlainBtn.Background = _htmlMode ? Theme.Transparent : Theme.Tint;
        HtmlPlainBtn.Foreground = _htmlMode ? Theme.Muted : Theme.Accent;
        HtmlPlainBtn.BorderBrush = _htmlMode ? Theme.Line : Theme.Accent;
        HtmlPlainBtn.FontWeight = _htmlMode ? FontWeights.Normal : FontWeights.SemiBold;
        HtmlRenderedBtn.Background = _htmlMode ? Theme.Tint : Theme.Transparent;
        HtmlRenderedBtn.Foreground = _htmlMode ? Theme.Accent : Theme.Muted;
        HtmlRenderedBtn.BorderBrush = _htmlMode ? Theme.Accent : Theme.Line;
        HtmlRenderedBtn.FontWeight = _htmlMode ? FontWeights.SemiBold : FontWeights.Normal;
        FrSyncReplaceEnabled();
    }

    // ================= Greeting navigator =================

    private void GreetingUp_Click(object sender, RoutedEventArgs e) => CycleGreeting(+1);   // ▲ next
    private void GreetingDown_Click(object sender, RoutedEventArgs e) => CycleGreeting(-1);  // ▼ previous

    private void CycleGreeting(int delta)
    {
        if (!_greetingMode || _currentField is null) return;
        if (!CommitCurrentField()) return;
        var next = _greetingIndex + delta;
        if (next < 0 || next >= _greetings.Count) return;
        _greetingIndex = next;
        LoadFieldIntoEditor(_currentField);
    }

    /// <summary>Structural card change (adding/deleting a greeting) recorded as ONE
    /// undo unit on AvalonEdit's stack, so a single Ctrl+Z / Edit-Undo removes or
    /// restores the whole list change including the pane.</summary>
    // ------------------------------------------------- greeting reorder mode

    private bool _reorderMode;
    private System.Text.Json.Nodes.JsonNode? _reorderOriginal; // order when the mode opened
    private List<string> _reorderItems = new();
    private List<int> _orderOrig = new(); // 1-based slot each row came from, travels with the row
    private Point _orderDragStart;
    private bool _orderDragArmed;
    private bool _orderDragging;
    private int _orderDragCurrent;

    /// <summary>Toggles the drag-to-reorder view for the alternate greetings.
    /// Nothing touches the card (not even pending edits) until 'Save New Order';
    /// toggling off or switching fields discards the shuffle.</summary>
    private void ReorderToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_reorderMode)
        {
            ExitReorderUi();
            if (_currentField is not null) LoadFieldIntoEditor(_currentField);
            return;
        }
        if (_doc is null || _currentField?.Key != "Alternate Greetings") return;
        var arr = GetGreetingArray(_currentField);
        _reorderOriginal = arr.DeepClone();
        _reorderItems = arr.Select(n => CardDocument.Text(n)).ToList();
        _orderOrig = Enumerable.Range(1, _reorderItems.Count).ToList();
        _reorderMode = true;
        GreetingNav.Visibility = Visibility.Collapsed;
        ReorderNav.Visibility = Visibility.Visible;
        ReorderBtn.Background = Theme.Tint;
        ReorderBtn.Foreground = Theme.Accent;
        ReorderBtn.BorderBrush = Theme.Accent;
        BuildOrderList();
        ApplyHtmlMode();
    }

    /// <summary>Leaves the reorder view without applying anything; the caller decides
    /// whether the normal pane should be reloaded.</summary>
    private void ExitReorderUi()
    {
        _reorderMode = false;
        ReorderNav.Visibility = Visibility.Collapsed;
        OrderList.Visibility = Visibility.Collapsed;
        ReorderBtn.ClearValue(BackgroundProperty);
        ReorderBtn.ClearValue(ForegroundProperty);
        ReorderBtn.ClearValue(BorderBrushProperty);
    }

    /// <summary>Rebuilds the drag list: position badge (where this greeting will land),
    /// its original slot number (which greeting it is), a one-line preview, char count.
    /// A thin visual-only separator is placed after every 10th position.</summary>
    private void BuildOrderList()
    {
        OrderList.Items.Clear();
        var badgeFg = Theme.Accent;
        var textFg = Theme.Text;
        var dimFg = Theme.Muted;
        // Same color as the row text so the group marker actually reads as a line.
        var sepBrush = Theme.Text;
        for (int i = 0; i < _reorderItems.Count; i++)
        {
            var s = _reorderItems[i];
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var badge = new TextBlock
            {
                Text = (i + 1).ToString(),
                Foreground = badgeFg,
                FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            var orig = new TextBlock
            {
                Text = _orderOrig[i].ToString(),
                Foreground = dimFg,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            var snip = new TextBlock
            {
                Text = s.Length == 0 ? "(empty greeting)" : CollapseWhitespace(s),
                Foreground = s.Length == 0 ? dimFg : textFg,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // Capped tooltip: ~a quarter of the default window (320x200), only as much
            // text as fits — a reminder of the content, not the whole message.
            var tip = new TextBlock
            {
                Text = TruncateForTip(s),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 640,
                MaxHeight = 220,
            };
            snip.ToolTip = tip;
            var cnt = new TextBlock
            {
                Text = s.Length + " ch",
                Foreground = dimFg,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 4, 0),
            };
            Grid.SetColumn(badge, 0);
            Grid.SetColumn(orig, 1);
            Grid.SetColumn(snip, 2);
            Grid.SetColumn(cnt, 3);
            row.Children.Add(badge);
            row.Children.Add(orig);
            row.Children.Add(snip);
            row.Children.Add(cnt);
            // Visual group marker every 10 positions: a 2px line in the row-text
            // color centered in the gap between rows (space above and below equal),
            // so it reads as a separator and not an underline on the row above.
            UIElement rowContent = row;
            bool sep = (i + 1) % 10 == 0 && (i + 1) < _reorderItems.Count;
            if (sep)
            {
                row.Margin = new Thickness(0, 0, 0, 10); // balance the gap so the line reads centered between rows
                rowContent = new Border
                {
                    BorderBrush = sepBrush,
                    BorderThickness = new Thickness(0, 0, 0, 2),
                    Child = row,
                };
            }
            OrderList.Items.Add(new ListBoxItem
            {
                Content = rowContent,
                Tag = i,
                // separator row drops its bottom padding so the line sits centered
                Padding = sep ? new Thickness(8, 5, 8, 0) : new Thickness(8, 5, 8, 5),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
            });
        }
    }

    /// <summary>Tooltip text: collapse whitespace (no length cap - the box caps itself)
    /// so the whole greeting shows, clipped by MaxHeight when very long.</summary>
    private static string TruncateForTip(string s)
    {
        if (s.Length == 0) return "(empty greeting)";
        var t = s.Replace("\r", " ").Replace("\n", " ");
        while (t.Contains("  ")) t = t.Replace("  ", " ");
        return t.Length > 4000 ? t.Substring(0, 4000) + "…" : t;
    }

    private static string CollapseWhitespace(string s)
    {
        var t = s.Replace("\r", " ").Replace("\n", " ");
        while (t.Contains("  ")) t = t.Replace("  ", " ");
        return t.Length > 110 ? t.Substring(0, 110) + "…" : t;
    }

    /// <summary>Index (into _reorderItems) of the row under a point, or -1. Separator
    /// markers are not hit-testable and resolve to -1, so drops over them are ignored.</summary>
    private int OrderListIndexAt(Point p)
    {
        var dep = OrderList.InputHitTest(p) as DependencyObject;
        while (dep is not null and not ListBoxItem) dep = VisualTreeHelper.GetParent(dep);
        return dep is ListBoxItem item && item.Tag is int i ? i : -1;
    }

    private void OrderList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _orderDragStart = e.GetPosition(OrderList);
        _orderDragArmed = true;
        _orderDragging = false;
    }

    // Manual capture-based drag: WPF's OLE DragDrop.DoDragDrop does not reliably
    // receive synthetic mouse input, so the row is moved live as the cursor crosses
    // other rows while the list holds mouse capture.
    private void OrderList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_orderDragArmed) return;
        var pos = e.GetPosition(OrderList);
        if (!_orderDragging)
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            if (Math.Abs(pos.X - _orderDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _orderDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            int from = OrderListIndexAt(_orderDragStart);
            if (from < 0 || from >= _reorderItems.Count) return;
            _orderDragging = true;
            _orderDragCurrent = from;
            OrderList.CaptureMouse();
            e.Handled = true;
            return;
        }
        if (e.LeftButton != MouseButtonState.Pressed) return;
        int idx = OrderListIndexAt(pos);
        if (idx < 0 || idx == _orderDragCurrent || idx >= _reorderItems.Count) return;
        var s = _reorderItems[_orderDragCurrent];
        var o = _orderOrig[_orderDragCurrent];
        _reorderItems.RemoveAt(_orderDragCurrent);
        _reorderItems.Insert(idx, s);
        _orderOrig.RemoveAt(_orderDragCurrent);
        _orderOrig.Insert(idx, o); // the slot number travels with the row
        _orderDragCurrent = idx;
        BuildOrderList(); // badges renumber live; capture lives on the List, survives rebuild
        e.Handled = true;
    }

    private void OrderList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_orderDragging)
        {
            _orderDragging = false;
            OrderList.ReleaseMouseCapture();
            e.Handled = true;
        }
        _orderDragArmed = false;
    }

    /// <summary>Restores the order the mode opened with. Touches nothing on the card.</summary>
    private void ResetOrder_Click(object sender, RoutedEventArgs e)
    {
        if (_reorderOriginal is null) return;
        _reorderItems = (_reorderOriginal as JsonArray ?? new JsonArray())
            .Select(n => CardDocument.Text(n)).ToList();
        _orderOrig = Enumerable.Range(1, _reorderItems.Count).ToList();
        BuildOrderList();
    }

    /// <summary>Applies the dragged order as one undoable unit (same mechanism as
    /// add/delete): the structural op and the pane switch share a single Ctrl+Z.</summary>
    private void SaveNewOrder_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || _currentField?.Key != "Alternate Greetings") return;
        var real = "alternate_greetings";
        var before = (_reorderOriginal ?? new JsonArray()).DeepClone();
        var arr = new JsonArray();
        foreach (var s in _reorderItems) arr.Add(JsonValue.Create(s));
        _doc.Data[real] = arr;
        var stack = Editor.Document.UndoStack;
        stack.StartUndoGroup();
        stack.Push(new GreetingListOp(this, real, 0, before, arr.DeepClone()));
        ExitReorderUi();
        LoadFieldIntoEditor(_currentField, undoable: true);
        stack.EndUndoGroup();
        _greetingIndex = 0;
        UpdateStatus();
        SetStateStatus($"Greeting order saved ({_reorderItems.Count} greetings) — Save the card to write it to disk");
    }

    private sealed class GreetingListOp : ICSharpCode.AvalonEdit.Document.IUndoableOperation
    {
        private readonly MainWindow _w;
        private readonly string _real;
        private readonly int _index;
        private readonly System.Text.Json.Nodes.JsonNode _before;
        private readonly System.Text.Json.Nodes.JsonNode _after;
        public GreetingListOp(MainWindow w, string real, int index,
            System.Text.Json.Nodes.JsonNode before, System.Text.Json.Nodes.JsonNode after)
        {
            _w = w; _real = real; _index = index; _before = before; _after = after;
        }
        // Document changes are forbidden inside undo/redo traversal, so the op swaps
        // only the card's greeting array + the navigator; the pane text is restored by
        // the grouped document change recorded alongside this op.
        public void Undo() => _w.ApplyGreetingSnapshot(_real, _before, _index);
        public void Redo() => _w.ApplyGreetingSnapshot(_real, _after, _index);
    }

    /// <summary>Swaps the greeting array and refreshes the navigator WITHOUT touching
    /// the editor document — safe to call from inside an undo/redo traversal, where
    /// AvalonEdit forbids document changes. The pane text is restored by the grouped
    /// document change recorded alongside the operation.</summary>
    private void ApplyGreetingSnapshot(string real, System.Text.Json.Nodes.JsonNode snapshot, int index)
    {
        if (_doc is null || _currentField is null) return;
        // An undo/redo of a reorder that happened while the reorder view was open must
        // leave it; visibility changes are safe inside undo traversal (no document edits).
        if (_reorderMode)
        {
            _reorderMode = false;
            ReorderNav.Visibility = Visibility.Collapsed;
            GreetingNav.Visibility = Visibility.Visible;
            ReorderBtn.ClearValue(BackgroundProperty);
            ReorderBtn.ClearValue(ForegroundProperty);
        }
        _doc.Data[real] = snapshot.DeepClone();
        _greetings = (_doc.Data[real] as JsonArray ?? new JsonArray()).Select(n => CardDocument.Text(n)).ToList();
        _greetingIndex = Math.Min(index, Math.Max(0, _greetings.Count - 1));
        GreetingIndex.Text = _greetings.Count == 0 ? "0/0" : $"{_greetingIndex + 1}/{_greetings.Count}";
        GreetingUp.IsEnabled = _greetingIndex < _greetings.Count - 1;
        GreetingDown.IsEnabled = _greetingIndex > 0;
        GreetingDeleteBtn.IsEnabled = _greetingIndex < _greetings.Count;
        UpdateStatus();
    }

    /// <summary>Appends a blank greeting to the end of the currently shown list and
    /// jumps to it, so the user can type straight into the new slot.</summary>
    private void GreetingAdd_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || !_greetingMode || _currentField is null) return;
        if (!CommitCurrentField()) return;
        var real = _currentField.Key == "Alternate Greetings" ? "alternate_greetings" : "group_only_greetings";
        var arr = _doc.Data[real] as JsonArray ?? new JsonArray();
        var before = arr.DeepClone();
        arr.Add("");
        _doc.Data[real] = arr;
        _greetingIndex = arr.Count - 1;
        // One Ctrl+Z must remove the whole add, pane included: the structural op and
        // the pane refresh are recorded as ONE undo group.
        var stack = Editor.Document.UndoStack;
        stack.StartUndoGroup();
        stack.Push(new GreetingListOp(this, real, _greetingIndex, before, arr.DeepClone()));
        // undoable:true routes the pane refresh through Document.Replace, a normal
        // recorded document change — the TextEditor.Text setter would crash inside an
        // open undo group (its ClearAll throws), leaving the group stuck open.
        LoadFieldIntoEditor(_currentField, undoable: true);
        stack.EndUndoGroup();
        UpdateStatus();
    }

    /// <summary>Deletes the greeting currently shown after confirmation. The list is
    /// an array, so later entries shift down automatically (renumbering is free).</summary>
    private void GreetingDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null || !_greetingMode || _currentField is null) return;
        if (!CommitCurrentField()) return;
        if (!AskDeleteGreeting()) return;
        var real = _currentField.Key == "Alternate Greetings" ? "alternate_greetings" : "group_only_greetings";
        var arr = _doc.Data[real] as JsonArray ?? new JsonArray();
        var before = arr.DeepClone();
        if (_greetingIndex >= 0 && _greetingIndex < arr.Count) arr.RemoveAt(_greetingIndex);
        _doc.Data[real] = arr;
        // Clamp when the last entry was removed; otherwise the same index now
        // shows the entry that shifted into its place.
        _greetingIndex = Math.Min(_greetingIndex, Math.Max(0, arr.Count - 1));
        // One Ctrl+Z must bring the deleted greeting back, pane included: the
        // structural op and the pane refresh are recorded as ONE undo group.
        var stack = Editor.Document.UndoStack;
        stack.StartUndoGroup();
        stack.Push(new GreetingListOp(this, real, _greetingIndex, before, arr.DeepClone()));
        LoadFieldIntoEditor(_currentField, undoable: true); // recorded, group-safe
        stack.EndUndoGroup();
        UpdateStatus();
    }

    private bool AskDeleteGreeting()
    {
        var result = false;
        var dlg = new Window
        {
            Title = "Delete greeting",
            Width = 480, Height = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Theme.Bg,
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = "This action deletes the current greeting. Are you sure?",
            TextWrapping = TextWrapping.Wrap,
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        var deleteBtn = new Button { Content = "Delete", Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 6, 0) };
        var cancelBtn = new Button { Content = "Cancel", IsDefault = true, IsCancel = true, Padding = new Thickness(16, 4, 16, 4) };
        deleteBtn.Click += (_, _) => { result = true; dlg.DialogResult = true; };
        buttons.Children.Add(deleteBtn);
        buttons.Children.Add(cancelBtn);
        panel.Children.Add(buttons);
        dlg.Content = panel;
        DarkTitleBar(dlg);
        return dlg.ShowDialog() == true && result;
    }

    // ================= Extraction mode =================

    private enum EditorMode { Edit, Extraction, Selection }
    private EditorMode _mode = EditorMode.Edit;
    private bool _mediaWebReady;
    private bool _mediaWebBroken;
    private List<MediaScanner.Item> _scanItems = new(); // last scan, for Batch Save
    private string _scanWhere = "";                     // "messages" or "creator notes" (for refresh)

    private void EditMode_Click(object sender, RoutedEventArgs e) => SetMode(EditorMode.Edit);
    private void ExtractionMode_Click(object sender, RoutedEventArgs e) => SetMode(EditorMode.Extraction);
    private void SelectionMode_Click(object sender, RoutedEventArgs e) => SetMode(EditorMode.Selection);

    /// <summary>Swaps the panes between the normal editing UI, the read-only media
    /// gallery (Extraction), and the full-area card browser (Selection).</summary>
    private void SetMode(EditorMode mode)
    {
        _mode = mode;
        bool extraction = mode == EditorMode.Extraction;
        bool sel = mode == EditorMode.Selection;
        EditModeItem.IsChecked = mode == EditorMode.Edit;
        ExtractionModeItem.IsChecked = extraction;
        SelectionModeItem.IsChecked = sel;
        // Revert acts on the loaded card and its visible fields — only meaningful in Edit mode.
        RevertFieldItem.IsEnabled = mode == EditorMode.Edit;
        RevertCardItem.IsEnabled = mode == EditorMode.Edit;

        EditBody.Visibility = sel ? Visibility.Collapsed : Visibility.Visible;
        SelectionPane.Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
        StatusBarBar.Height = sel ? 34 : double.NaN;
        SelNavLeft.Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
        SelPageNav.Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
        SelDirText.Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
        // The idle 'N cards total' readout belongs to Selection mode only.
        CardPathText.Visibility = sel ? Visibility.Collapsed : Visibility.Visible;
        // Selection mode navigates by double-click/right-click; the generic
        // status line is not meaningful there.
        StatusText.Visibility = sel ? Visibility.Collapsed : Visibility.Visible;
        // Recompute state (and drop any stale mirror entry for a clean open card)
        // before the gallery renders, so borders can never lag the truth.
        UpdateStatus();
        FieldList.Visibility = extraction ? Visibility.Collapsed : Visibility.Visible;
        ExtractionButtons.Visibility = extraction ? Visibility.Visible : Visibility.Collapsed;
        EditPane.Visibility = extraction ? Visibility.Collapsed : Visibility.Visible;
        ExtractionPane.Visibility = extraction ? Visibility.Visible : Visibility.Collapsed;
        if (extraction)
        {
            MediaWeb.Visibility = Visibility.Collapsed;
            MediaList.Visibility = Visibility.Collapsed;
            ExtractionNote.Text = _doc is null
                ? "Open a card first (File → Open)."
                : "Press 'Message Media Extraction' or 'Creator's Notes Media Extraction' " +
                  "to scan for linked media.";
            ExtractionNote.Visibility = Visibility.Visible;
        }
        if (sel) _ = EnterSelectionAsync();
        else UpdateSearchStats(); // leaving Selection hides the idle total readout
    }

    private async void ExtractMedia_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null) { StatusText.Text = "Open a card first (File → Open)."; return; }

        // Messages in designation order: First Message = 01, then each Alternate Greeting.
        var messages = new List<string> { CardDocument.Text(_doc.Data["first_mes"]) };
        if (_doc.Data["alternate_greetings"] is JsonArray alt)
            messages.AddRange(alt.Select(n => CardDocument.Text(n)));

        var items = MediaScanner.Scan(messages);
        _scanItems = items;
        _scanWhere = "messages";
        ExtractionInfoText.Text = items.Count == 0
            ? "Displaying media items in all messages sequentially."
            : $"Displaying media items in all messages sequentially — {items.Count} item(s) scanned.";
        StatusText.Foreground = StatusDefaultBrush; StatusText.Text = items.Count == 0
            ? "No linked media found in First Message / Alternate Greetings."
            : $"{items.Count} media item(s) found in {messages.Count} message(s).";
        await ShowScanResultsAsync(items);
    }

    private async void ExtractCnMedia_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null) { StatusText.Text = "Open a card first (File → Open)."; return; }

        var items = MediaScanner.ScanCreatorNotes(CardDocument.Text(_doc.Data["creator_notes"]));
        _scanItems = items;
        _scanWhere = "creator notes";
        ExtractionInfoText.Text = items.Count == 0
            ? "Displaying media items in Creator's Notes."
            : $"Displaying media items in Creator's Notes — {items.Count} item(s) scanned.";
        StatusText.Foreground = StatusDefaultBrush; StatusText.Text = items.Count == 0
            ? "No linked media found in Creator's Notes."
            : $"{items.Count} media item(s) found in Creator's Notes.";
        await ShowScanResultsAsync(items);
    }

    /// <summary>Renders the scan results (gallery, fallback list, or 'No media found').</summary>
    private async Task ShowScanResultsAsync(List<MediaScanner.Item> items)
    {
        if (items.Count == 0)
        {
            ExtractionNote.Text = "No media found";
            ExtractionNote.Visibility = Visibility.Visible;
            MediaList.Visibility = Visibility.Collapsed;
            MediaWeb.Visibility = Visibility.Collapsed;
            return;
        }

        ExtractionNote.Visibility = Visibility.Collapsed;
        await EnsureMediaWebAsync();
        if (_mediaWebBroken)
        {
            // No WebView2 runtime: at least list what was found.
            MediaList.Text = string.Join("\n", items.Select(i => $"{i.Designation}  [{i.Kind}]  {i.Url}"));
            MediaList.Visibility = Visibility.Visible;
            MediaWeb.Visibility = Visibility.Collapsed;
            return;
        }
        MediaList.Visibility = Visibility.Collapsed;
        MediaWeb.Visibility = Visibility.Visible;
        MediaWeb.NavigateToString(MediaScanner.BuildGalleryPage(items, MapLocalUrl));
    }

    private async Task EnsureMediaWebAsync()
    {
        if (_mediaWebReady || _mediaWebBroken) return;
        try
        {
            var userData = Path.Combine(Path.GetTempPath(), "CharacterCardEditor.WebView2Media",
                $"{Environment.ProcessId}_{Guid.NewGuid():N}"[..20]);
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            var init = MediaWeb.EnsureCoreWebView2Async(env);
            var done = await Task.WhenAny(init, Task.Delay(TimeSpan.FromSeconds(10)));
            if (done != init)
                throw new TimeoutException("WebView2 did not start within 10 seconds");
            await init; // propagate real errors
            MediaWeb.CoreWebView2.Settings.AreDevToolsEnabled = false;
            _mediaWebReady = true;
            ApplyMapping(MediaWeb.CoreWebView2);
        }
        catch (Exception ex)
        {
            _mediaWebBroken = true;
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"WebView2 unavailable ({ex.Message.Split('\n')[0]}) — media listed as links.";
        }
    }

    // ================= Selection mode =================

    private string? _selDir;
    private string? _selScannedDir;
    private List<CardScanner.CardEntry> _selCards = new();
    private List<CardScanner.CardEntry> _visible = new();
    private readonly System.Windows.Threading.DispatcherTimer _searchDebounce =
        new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _selPage = 1;
    private bool _selPendingOnly; // 'Pending Changes Cards' filter is active
    private Dictionary<string, string> _pendHosts = new(StringComparer.OrdinalIgnoreCase);   // desired pend host -> dir
    private Dictionary<string, string> _pendApplied = new(StringComparer.OrdinalIgnoreCase); // last applied (for diffs)
    private Dictionary<string, CardScanner.CardEntry> _pendingLookup = new(StringComparer.OrdinalIgnoreCase); // fuzzy-result mapping
    private bool _searchMapped; // true while _visible holds engine-mapped fuzzy results (render must not re-derive them)
    private string? _fuzzyTerm; // term whose engine results are currently displayed (loop-break guard)
    private int _searchSourceCount; // candidates the current search ranked over (folder scan or pending list)
    private int _selPerPage = 50;
    private bool _selWebReady;
    private bool _selWebBroken;
    private bool _selMsgHooked;
    private Dictionary<string, CardScanner.CardEntry> _selByPath =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _fuzzyReady;      // gallery page's fuse.js engine is indexed
    private bool _fuzzyBusy;       // a __doSearch round-trip is in flight
    private bool _injecting;       // a record-push round is in flight

    private const string CardVirtualHost = "cardassets.local";

    private async Task EnterSelectionAsync()
    {
        if (_selDir is null && AppSettings.LastSelectionDir is { } remembered && Directory.Exists(remembered))
            _selDir = remembered;
        SortCombo.SelectedIndex = AppSettings.SelSort switch
            { "Z-A" => 1, "Newest" => 2, "Oldest" => 3, _ => 0 };
        UpdateSelDirText();

        if (_selDir is null)
        {
            SelectionNote.Text = "Set a card directory (top right) or use the ST Working Directory button to browse cards.";
            SelectionNote.Visibility = Visibility.Visible;
            SelectionList.Visibility = Visibility.Collapsed;
            SelectionWeb.Visibility = Visibility.Collapsed;
            return;
        }
        await EnsureSelectionWebAsync();
        if (_selScannedDir == _selDir) await RenderSelectionPageAsync();
        else await ScanSelectionDirectoryAsync();
    }

    private async Task ScanSelectionDirectoryAsync()
    {
        string dir = _selDir!;
        SelectionNote.Text = "Scanning for character cards…";
        SelectionNote.Visibility = Visibility.Visible;
        SelectionList.Visibility = Visibility.Collapsed;
        SelectionWeb.Visibility = Visibility.Collapsed;
        List<CardScanner.CardEntry> cards;
        try
        {
            cards = await Task.Run(() => CardScanner.Scan(dir));
        }
        catch (Exception ex)
        {
            SelectionNote.Text = $"Scan failed: {ex.Message}";
            SelectionNote.Visibility = Visibility.Visible;
            return;
        }
        _selCards = cards;
        _selByPath = cards.ToDictionary(c => c.Path, c => c, StringComparer.OrdinalIgnoreCase);
        _selScannedDir = dir;
        _selPage = 1;
        _fuzzyReady = false;
        RecomputeVisible();
        await RenderSelectionPageAsync();
    }

    private async Task RenderSelectionPageAsync()
    {
        if (_selDir is null && !_selPendingOnly) return;
        // Every render re-derives _visible from the source state (store + live
        // dirty) so a save/revert/discard can never leave a stale tile on screen —
        // unless the current list is engine-mapped fuzzy results, which the render
        // must not overwrite with the substring name ranking.
        if (!_searchMapped) RecomputeVisible();
        if (_selCards.Count == 0 && !_selPendingOnly)
        {
            SelectionNote.Text = "No Character Cards found";
            SelectionNote.Visibility = Visibility.Visible;
            SelectionList.Visibility = Visibility.Collapsed;
            SelectionWeb.Visibility = Visibility.Collapsed;
            PageNavText.Text = "Page 1 / 1";
            return;
        }
        if (_visible.Count == 0)
        {
            SelectionNote.Text = _selPendingOnly ? "No Character Cards found" : "No cards match the search.";
            SelectionNote.Visibility = Visibility.Visible;
            SelectionList.Visibility = Visibility.Collapsed;
            SelectionWeb.Visibility = Visibility.Collapsed;
            PageNavText.Text = "Page 1 / 1";
            return;
        }
        int totalPages = Math.Max(1, (int)Math.Ceiling(_visible.Count / (double)_selPerPage));
        _selPage = Math.Clamp(_selPage, 1, totalPages);
        var slice = _visible.Skip((_selPage - 1) * _selPerPage).Take(_selPerPage)
                            .Select(c => c.Path).ToList();
        PageNavText.Text = $"Page {_selPage} / {totalPages}";
        UpdateSelDirText();

        if (_selWebBroken)
        {
            SelectionList.Text = string.Join("\n", slice);
            SelectionList.Visibility = Visibility.Visible;
            SelectionWeb.Visibility = Visibility.Collapsed;
            SelectionNote.Visibility = Visibility.Collapsed;
            return;
        }
        await EnsureSelectionWebAsync();
        if (_selWebBroken)
        {
            SelectionList.Text = string.Join("\n", slice);
            SelectionList.Visibility = Visibility.Visible;
            SelectionWeb.Visibility = Visibility.Collapsed;
            SelectionNote.Visibility = Visibility.Collapsed;
            return;
        }
        SelectionNote.Visibility = Visibility.Collapsed;
        SelectionList.Visibility = Visibility.Collapsed;
        SelectionWeb.Visibility = Visibility.Visible;
        // Cards with uncommitted pending edits get a yellow border in the gallery.
        // IsPendingPath covers both the store and the open card's live in-memory
        // dirty state, so borders never lag a save/discard/typing event. In the
        // pending view every visible card is pending by construction.
        var pending = new HashSet<string>(_selPendingOnly
            ? _visible.Select(c => c.Path)
            : _visible.Where(c => IsPendingPath(c.Path)).Select(c => c.Path),
            StringComparer.OrdinalIgnoreCase);
        // Thumbnails for cards outside the browsed folder ride their own
        // virtual-host mapping so the pending view can span directories.
        var dirToHost = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var desired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string normSel = _selDir is null ? "" : Path.GetFullPath(_selDir).TrimEnd('\\', '/');
        var legacyNames = new Dictionary<string, string>();
        foreach (var c in _visible)
        {
            if (c.Path.Length == 0) { legacyNames[""] = c.Name; continue; }
            string dir = Path.GetFullPath(Path.GetDirectoryName(c.Path) ?? "").TrimEnd('\\', '/');
            if (dir == normSel || !Directory.Exists(dir)) continue;
            desired[HostForDir(dir)] = dir;
        }
        foreach (var (h, d) in desired) dirToHost[d] = h;
        _pendHosts = desired;
        ApplyMappingToViews();
        SelectionWeb.NavigateToString(CardGallery.BuildPage(slice, pending, dirToHost, legacyNames));
        // Record injection rides the NavigationCompleted hook (every navigation
        // recreates the page, so the engine must be re-fed after each one).
    }

    /// <summary>Pushes every scanned card's searchable fields into the gallery page
    /// (chunked, ~512 KB per ExecuteScriptAsync call) and indexes them with fuse.js.
    /// Until the 'fuzzyready' message arrives, searches fall back to the substring
    /// name match.</summary>
    private async Task InjectSearchRecordsAsync()
    {
        if (_injecting || !_selWebReady || _selWebBroken) return;
        _injecting = true;
        try
        {
            // The engine normally indexes the browsed folder; in the pending view it
            // also indexes out-of-folder cards so fuzzy search covers them too.
            List<CardScanner.CardEntry> recs = _selCards;
            if (_selPendingOnly)
                recs = recs.Concat(PendingCardEntries().Where(e => !_selByPath.ContainsKey(e.Path))).ToList();
            const int chunkLimit = 512 * 1024;
            int chunks = 0;
            var sb = new StringBuilder("[");
            bool first = true;
            foreach (var c in recs)
            {
                if (!first && sb.Length + c.SearchJson.Length + 1 > chunkLimit)
                {
                    sb.Append(']');
                    await SelectionWeb.CoreWebView2.ExecuteScriptAsync(
                        $"window.__addRecs({System.Text.Json.JsonSerializer.Serialize(sb.ToString())});");
                    chunks++;
                    sb = new StringBuilder("[");
                    first = true;
                }
                sb.Append(first ? c.SearchJson : "," + c.SearchJson);
                first = false;
            }
            sb.Append(']');
            await SelectionWeb.CoreWebView2.ExecuteScriptAsync(
                $"window.__addRecs({System.Text.Json.JsonSerializer.Serialize(sb.ToString())});");
            chunks++;
            await SelectionWeb.CoreWebView2.ExecuteScriptAsync("window.__buildFuse();");
        }
        catch
        {
            _fuzzyReady = false; // substring fallback stays in charge
        }
        finally { _injecting = false; }
    }

    /// <summary>Relevance search via the page's fuse.js engine (ST's fuzzy_search
    /// configuration); results arrive pre-sorted best-first, exactly as ST orders
    /// them.</summary>
    private async Task RunFuzzySearchAsync(string term)
    {
        if (_fuzzyBusy || !_selWebReady || _selWebBroken) return;
        _fuzzyBusy = true;
        try
        {
            string raw = await SelectionWeb.CoreWebView2.ExecuteScriptAsync(
                $"window.__doSearch({System.Text.Json.JsonSerializer.Serialize(term)});");
            using var doc = System.Text.Json.JsonDocument.Parse(
                System.Text.Json.JsonSerializer.Deserialize<string>(raw) ?? "{}");
            bool ready = !doc.RootElement.TryGetProperty("ready", out var rEl) || rEl.GetBoolean();
            if (ready)
            {
                var mapped = new List<CardScanner.CardEntry>();
                if (doc.RootElement.TryGetProperty("paths", out var arr))
                    foreach (var el in arr.EnumerateArray())
                    {
                        var p = el.GetString() ?? "";
                        if (_selPendingOnly)
                        {
                            // Filter active: only pending cards may surface, even
                            // though the engine index also holds the browsed
                            // folder's records.
                            if (_pendingLookup.TryGetValue(p, out var pe)) mapped.Add(pe);
                        }
                        else if (_selByPath.TryGetValue(p, out var e)) mapped.Add(e);
                    }
                _visible = mapped;
                _searchMapped = true;
                _fuzzyTerm = term;
            }
            else
            {
                _fuzzyTerm = null; // allow the next fuzzyready to run this term
                RecomputeVisible(); // page not indexed yet — substring fallback
            }
            UpdateSearchStats();
            _selPage = 1;
            await RenderSelectionPageAsync();
        }
        catch
        {
            /* keep the last visible list; substring fallback covers the rest */
        }
        finally { _fuzzyBusy = false; }
    }

    private void UpdateSelDirText()
    {
        if (_selPendingOnly)
        {
            SelDirText.Text = "All cards with pending changes";
            SelDirText.Foreground = new SolidColorBrush(Color.FromRgb(0x90, 0xEE, 0x90));
            SelDirText.ToolTip = null;
            return;
        }
        bool stWorking = IsStWorkingDir();
        SelDirText.Text = stWorking
            ? "ST Working Directory"
            : _selDir is null
                ? "No card directory set."
                : $"{_selDir} — {_selCards.Count} card(s)";
        SelDirText.Foreground = stWorking
            ? Brushes.Yellow
            : new SolidColorBrush(Color.FromRgb(0xBB, 0xBB, 0xBB));
        SelDirText.ToolTip = stWorking
            ? "Currently working in the ST user card cache.  Committing edits to these cards " +
              "WILL change the card you access on ST.  Proceed with caution."
            : null;
    }

    /// <summary>True when the browsed directory is the ST working character
    /// cache (data\&lt;user&gt;\characters of the remembered ST user).</summary>
    private bool IsStWorkingDir()
    {
        if (_selDir is null || AppSettings.StLocation is null || AppSettings.StUser is null)
            return false;
        try
        {
            string expected = Path.GetFullPath(
                Path.Combine(AppSettings.StLocation, "data", AppSettings.StUser, "characters"));
            return string.Equals(Path.GetFullPath(_selDir), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ---- Selection mode: sort + search ----

    /// <summary>Folds a string the way SillyTavern's search does: NFD-normalize,
    /// strip combining diacritics (U+0300–U+036F), lowercase.</summary>
    private static string SearchFold(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormD))
            if (ch < '\u0300' || ch > '\u036F') sb.Append(ch);
        return sb.ToString().ToLowerInvariant();
    }

    /// <summary>0 = name starts with the term, 1 = a word starts with it,
    /// 2 = plain substring. Lower sorts first.</summary>
    private static int SearchScore(string foldedName, string foldedTerm)
    {
        if (foldedName.StartsWith(foldedTerm, StringComparison.Ordinal)) return 0;
        foreach (var token in foldedName.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (token.StartsWith(foldedTerm, StringComparison.Ordinal)) return 1;
        return 2;
    }

    /// <summary>ST-style filter: case- and accent-insensitive substring match on the
    /// card name, most relevant first.</summary>
    private static List<CardScanner.CardEntry> ApplySearchRank(List<CardScanner.CardEntry> all, string term)
    {
        string foldedTerm = SearchFold(term);
        return all
            .Select(e => (e, Folded: SearchFold(e.Name)))
            .Where(x => x.Folded.Contains(foldedTerm, StringComparison.Ordinal))
            .OrderBy(x => SearchScore(x.Folded, foldedTerm))
            .ThenBy(x => x.Folded, StringComparer.Ordinal)
            .Select(x => x.e)
            .ToList();
    }

    private static List<CardScanner.CardEntry> ApplySort(List<CardScanner.CardEntry> all, string method)
    {
        if (method == "Newest" || method == "Oldest")
        {
            var byAdded = all.OrderByDescending(e => e.AddedUtc)
                             .ThenBy(e => SearchFold(e.Name), StringComparer.Ordinal)
                             .ToList();
            if (method == "Oldest") byAdded.Reverse(); // Oldest is exactly Newest inverted
            return byAdded;
        }
        return method switch
        {
            "Z-A" => all.OrderByDescending(e => SearchFold(e.Name), StringComparer.Ordinal).ToList(),
            _     => all.OrderBy(e => SearchFold(e.Name), StringComparer.Ordinal).ToList(),
        };
    }

    private void RecomputeVisible()
    {
        // Pending-only lists EVERY card with a pending edit in any directory —
        // the filter is app-wide, not scoped to the browsed folder.
        List<CardScanner.CardEntry> source = _selPendingOnly
            ? PendingCardEntries()
            : _selCards;
        _searchSourceCount = source.Count;
        _visible = string.IsNullOrEmpty(SearchBox.Text)
            ? ApplySort(source, AppSettings.SelSort)
            : ApplySearchRank(source, SearchBox.Text);
        UpdateSearchStats();
    }

    /// <summary>Stable virtual-host name for a directory outside the browsed
    /// folder, so thumbnails of pending cards from other directories resolve.</summary>
    private static string HostForDir(string dir) =>
        "pend" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(dir)))[..8].ToLowerInvariant() + ".local";

    /// <summary>The 'Pending Changes Cards' source list: every card with a stored
    /// pending edit in ANY directory, plus the open card's live dirty state even
    /// before its first flush.</summary>
    private List<CardScanner.CardEntry> PendingCardEntries()
    {
        var list = new List<CardScanner.CardEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, name, root) in PendingEdits.ListAll())
        {
            // Same truth rule as IsPendingPath: an open clean card's stale mirror
            // entry never joins the pending list.
            if (_doc?.SourcePath is string op && !_dirty &&
                string.Equals(op, path, StringComparison.OrdinalIgnoreCase)) continue;
            if (seen.Add(path)) list.Add(PendingEntryFor(path, name, root));
        }
        if (_doc?.SourcePath is string open && _dirty && seen.Add(open))
            list.Add(PendingEntryFor(open, _doc.DisplayName, null));
        _pendingLookup = new Dictionary<string, CardScanner.CardEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in list) _pendingLookup[e.Path] = e;
        return list;
    }

    private CardScanner.CardEntry PendingEntryFor(string path, string name, JsonNode? root)
    {
        // Scanned entries (in the browsed folder) carry search records; others are
        // synthesized from the stored card JSON — the store keeps the full root, so
        // name, dates and the fuzzy-search record all come from the entry itself.
        if (_selByPath.TryGetValue(path, out var sc)) return sc;
        string nm = string.IsNullOrEmpty(name) ? Path.GetFileNameWithoutExtension(path) : name;
        DateTime added = DateTime.MinValue;
        try { if (File.Exists(path)) added = File.GetCreationTimeUtc(path); } catch { }
        string record = "";
        if (root is not null)
        {
            string json;
            try { json = root.ToJsonString(); } catch { json = ""; }
            if (json.Length > 0)
            {
                if (CardScanner.ParseCreateDate(json) is DateTime c) added = c;
                record = CardScanner.BuildRecordJson(path, nm, json);
            }
        }
        return new CardScanner.CardEntry(path, nm, added, record);
    }

    /// <summary>True when a card path carries uncommitted pending edits — either a
    /// stored working copy or the open card's live in-memory dirty state. Single
    /// predicate behind both the yellow borders and the 'Pending Changes Cards'
    /// filter, so the two can never disagree.</summary>
    private bool IsPendingPath(string path)
    {
        // The open card's in-memory state is the truth: a clean open card can
        // never count as pending, no matter what a stale mirror entry claims.
        if (_doc?.SourcePath is string open &&
            string.Equals(open, path, StringComparison.OrdinalIgnoreCase) && !_dirty)
            return false;
        return PendingEdits.Has(path) ||
               (_doc?.SourcePath is string open2 && _dirty &&
                string.Equals(open2, path, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Toggles the pending-only gallery filter. Event-driven: the view is
    /// recomputed and re-rendered synchronously here, and every later save/revert/
    /// discard re-renders again via RefreshSelectionGalleryIfVisible.</summary>
    private void PendingOnly_Click(object sender, RoutedEventArgs e)
    {
        _selPendingOnly = !_selPendingOnly;
        if (_selPendingOnly)
        {
            PendingOnlyBtn.Background = Theme.Tint;
            PendingOnlyBtn.Foreground = Theme.Accent;
            PendingOnlyBtn.BorderBrush = Theme.Accent;
        }
        else
        {
            PendingOnlyBtn.ClearValue(BackgroundProperty);
            PendingOnlyBtn.ClearValue(ForegroundProperty);
            PendingOnlyBtn.ClearValue(BorderBrushProperty);
        }
        _selPage = 1;
        RecomputeVisible();
        UpdateSelDirText();
        _ = RenderSelectionPageAsync();
    }

    /// <summary>Bottom-bar readout shown only while a search is active:
    /// "N results | M Cards Hidden" just right of the page navigator.</summary>
    private void UpdateSearchStats()
    {
        bool searching = _mode == EditorMode.Selection && !string.IsNullOrEmpty(SearchBox.Text);
        if (searching)
        {
            SelSearchStats.Text = $"{_visible.Count} results | {Math.Max(0, _searchSourceCount - _visible.Count)} Cards Hidden";
            SelSearchStats.Visibility = Visibility.Visible;
        }
        else
        {
            // Idle readout: how many cards the current pool actually holds.
            int total = _selPendingOnly
                ? PendingCardEntries().Count()
                : (_selDir is not null ? _selCards.Count : 0);
            if (_mode == EditorMode.Selection && total > 0)
            {
                SelSearchStats.Text = $"{total} cards total";
                SelSearchStats.Visibility = Visibility.Visible;
            }
            else
            {
                SelSearchStats.Visibility = Visibility.Collapsed;
                return;
            }
        }

        SelSearchStats.UpdateLayout(); // measure the readout's real width first
        // A center-aligned element with left margin L puts its left edge at
        // L + (W - L - s)/2; solving for "gap right of the navigator's right edge"
        // (W/2 + navW/2 + gap) gives L = navW + 2*gap + s.
        const double gap = 12;
        SelSearchStats.Margin = new Thickness(
            SelPageNav.ActualWidth + 2 * gap + SelSearchStats.ActualWidth, 0, 0, 0);
    }

    private void SelPageNav_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSearchStats();

    /// <summary>Right-click on the status-bar path: reveal the card file
    /// (selected) in Windows Explorer.</summary>
    private void CardPathOpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (_doc?.SourcePath is not string path) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"Could not open Explorer: {ex.Message}";
            return;
        }
        // Explorer's /select has a long-standing quirk: the file gets selected but
        // the view can stop a page short of it. Nudge the selection into view from
        // a background STA thread so the UI never blocks.
        var th = new System.Threading.Thread(() => ScrollExplorerSelection(path)) { IsBackground = true };
        th.SetApartmentState(System.Threading.ApartmentState.STA);
        th.Start();
    }

    /// <summary>Scrolls the /select'd file into view in its Explorer window
    /// (UI Automation; silent no-op if the window/item can't be found).</summary>
    private static void ScrollExplorerSelection(string path)
    {
        var root = System.Windows.Automation.AutomationElement.RootElement;
        string folder = Path.GetDirectoryName(path) ?? "";
        string fileName = Path.GetFileName(path);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            System.Threading.Thread.Sleep(300);
            System.Windows.Automation.AutomationElement? win = null;
            foreach (System.Windows.Automation.AutomationElement w in
                     root.FindAll(System.Windows.Automation.TreeScope.Children,
                         System.Windows.Automation.Condition.TrueCondition))
            {
                string n = w.Current.Name ?? "";
                if (n.EndsWith(" - File Explorer") &&
                    n.StartsWith(folder, System.StringComparison.OrdinalIgnoreCase)) { win = w; break; }
            }
            if (win is null) continue;
            try
            {
                var items = win.FindAll(System.Windows.Automation.TreeScope.Descendants,
                    new System.Windows.Automation.PropertyCondition(
                        System.Windows.Automation.AutomationElement.ControlTypeProperty,
                        System.Windows.Automation.ControlType.ListItem));
                foreach (System.Windows.Automation.AutomationElement it in items)
                {
                    if (it.Current.Name == fileName)
                    {
                        ((System.Windows.Automation.ScrollItemPattern)it.GetCurrentPattern(
                            System.Windows.Automation.ScrollItemPattern.Pattern)).ScrollIntoView();
                        return;
                    }
                }
            }
            catch { return; }
        }
    }

    private void SortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_mode != EditorMode.Selection) return;
        if (SortCombo.SelectedItem is not ComboBoxItem item) return;
        AppSettings.SetSelSort(item.Content?.ToString() ?? "A-Z");
        if (_selCards.Count > 0)
        {
            RecomputeVisible();
            _selPage = 1;
            _ = RenderSelectionPageAsync();
        }
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_mode != EditorMode.Selection) return;
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void ApplySearch()
    {
        // Sorting is suspended while a search is active; the list is relevance-ordered.
        SortCombo.IsEnabled = string.IsNullOrEmpty(SearchBox.Text);
        string term = SearchBox.Text;
        if (string.IsNullOrEmpty(term))
        {
            _searchMapped = false;
            _fuzzyTerm = null;
            if (_selCards.Count > 0)
            {
                RecomputeVisible();
                _selPage = 1;
                _ = RenderSelectionPageAsync();
            }
            return;
        }
        if (_selWebReady && !_selWebBroken && _fuzzyReady)
        {
            _ = RunFuzzySearchAsync(term);
        }
        else if (_selCards.Count > 0)
        {
            RecomputeVisible(); // substring fallback until the fuzzy engine is ready
            _selPage = 1;
            _ = RenderSelectionPageAsync();
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) => SearchBox.Clear();

    private void SelPageUp_Click(object sender, RoutedEventArgs e)
    { if (_mode != EditorMode.Selection) return; _selPage++; _ = RenderSelectionPageAsync(); }

    private void SelPageDown_Click(object sender, RoutedEventArgs e)
    { if (_mode != EditorMode.Selection) return; _selPage--; _ = RenderSelectionPageAsync(); }

    private void PerPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_mode != EditorMode.Selection) return;
        if (PerPageCombo.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse(item.Content?.ToString(), out int n) && n > 0) _selPerPage = n;
        _selPage = 1;
        _ = RenderSelectionPageAsync();
    }

    private void SetCardDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select a card directory to browse",
            InitialDirectory = Directory.Exists(_selDir) ? _selDir
                : _doc is null ? null : Path.GetDirectoryName(_doc.SourcePath),
        };
        if (dlg.ShowDialog(this) != true) return;
        SetSelectionDirectory(dlg.FolderName);
    }

    private void StWorkingDir_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureStLocationForSelection()) return;
        string dataDir = Path.Combine(AppSettings.StLocation!, "data");
        // Underscore-prefixed folders (_cache, _storage, …) are ST internal state,
        // not users — some of them happen to contain a characters folder too.
        var users = Directory.GetDirectories(dataDir)
            .Where(d => !Path.GetFileName(d).StartsWith("_", StringComparison.Ordinal) &&
                        Directory.Exists(Path.Combine(d, "characters")))
            .Select(d => Path.GetFileName(d)!)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (users.Count == 0)
        {
            MessageBox.Show(this, $"No user card caches found in {dataDir}.",
                "ST Working Directory", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string? user = AppSettings.StUser;
        if (user is null || !users.Contains(user, StringComparer.OrdinalIgnoreCase))
        {
            if (users.Count == 1) user = users[0];
            else user = AskStUser(users);
            if (user is null) return;
            AppSettings.SetStUser(user);
        }
        SetSelectionDirectory(Path.Combine(dataDir, user, "characters"));
    }

    /// <summary>Selection mode needs an ST location; offer to set one, and report
    /// 'No ST installation set' when that doesn't happen.</summary>
    private bool EnsureStLocationForSelection()
    {
        if (AppSettings.StLocation is not null) return true;
        var r = MessageBox.Show(this,
            "A SillyTavern installation location is not set, so its working card cache can't be used.\n\n" +
            "Set it now?",
            "ST Working Directory", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes)
        {
            MessageBox.Show(this, "No ST installation set", "ST Working Directory",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!SetStLocationFlow())
        {
            MessageBox.Show(this, "No ST installation set", "ST Working Directory",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        return true;
    }

    private string? AskStUser(List<string> users)
    {
        var dlg = new Window
        {
            Title = "Select user card cache",
            Width = 460, Height = 230,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this, ResizeMode = ResizeMode.NoResize,
            Background = Theme.Bg,
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = "Multiple SillyTavern users were found. Which user's character cache should Selection mode browse?",
            TextWrapping = TextWrapping.Wrap,
        });
        var combo = new ComboBox { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var u in users) combo.Items.Add(u);
        combo.SelectedIndex = 0;
        panel.Children.Add(combo);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        var ok = new Button { Content = "OK", IsDefault = true, Padding = new Thickness(18, 4, 18, 4), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(18, 4, 18, 4) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        dlg.Content = panel;
        ok.Click += (_, _) => dlg.DialogResult = true;
        DarkTitleBar(dlg);
        return dlg.ShowDialog() == true ? combo.SelectedItem as string : null;
    }

    private void SetSelectionDirectory(string path)
    {
        _selDir = path;
        _selScannedDir = null;
        // Picking a different folder starts a fresh browse: the pending-only
        // filter is not a light switch that stays on across directory changes.
        if (_selPendingOnly)
        {
            _selPendingOnly = false;
            PendingOnlyBtn.ClearValue(BackgroundProperty);
        }
        AppSettings.SetLastSelectionDir(path);
        UpdateSelDirText();
        ApplyMappingToViews();
        _ = ScanSelectionDirectoryAsync();
    }

    private async Task EnsureSelectionWebAsync()
    {
        if (_selWebReady || _selWebBroken) return;
        try
        {
            var userData = Path.Combine(Path.GetTempPath(), "CharacterCardEditor.WebView2Sel",
                $"{Environment.ProcessId}_{Guid.NewGuid():N}"[..20]);
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            var init = SelectionWeb.EnsureCoreWebView2Async(env);
            var done = await Task.WhenAny(init, Task.Delay(TimeSpan.FromSeconds(10)));
            if (done != init)
                throw new TimeoutException("WebView2 did not start within 10 seconds");
            await init; // propagate real errors
            SelectionWeb.CoreWebView2.Settings.AreDevToolsEnabled = false;
            SelectionWeb.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false; // custom menu below
            if (!_selMsgHooked)
            {
                _selMsgHooked = true;
                SelectionWeb.CoreWebView2.WebMessageReceived += OnSelectionWebMessage;
                // Each navigation rebuilds the page; re-push records + rebuild the
                // fuse index afterwards so search keeps working across pages.
                SelectionWeb.CoreWebView2.NavigationCompleted += (_, _) => _ = InjectSearchRecordsAsync();
            }
            _selWebReady = true;
            ApplyMapping(SelectionWeb.CoreWebView2);
        }
        catch (Exception ex)
        {
            _selWebBroken = true;
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"WebView2 unavailable ({ex.Message.Split('\n')[0]}) — cards listed as paths.";
        }
    }

    private void OnSelectionWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(e.WebMessageAsJson);
            if (!json.RootElement.TryGetProperty("a", out var act)) return;
            string action = act.GetString() ?? "";
            if (action == "fuzzyready")
            {
                _fuzzyReady = true;
                // Re-run the active search on a fresh index — but NOT when the
                // displayed results already are this term's: re-running would
                // render, re-navigate, re-build and re-fire forever (the gallery
                // 'flashing' loop).
                if (!string.IsNullOrEmpty(SearchBox.Text) &&
                    !(_searchMapped && _fuzzyTerm == SearchBox.Text))
                    _ = RunFuzzySearchAsync(SearchBox.Text);
                return;
            }
            if (action == "fuzzyerr") return; // engine build failed — substring fallback stays in charge
            string path = json.RootElement.TryGetProperty("p", out var p) ? p.GetString() ?? "" : "";
            if (path.Length == 0 || !File.Exists(path)) return;
            if (path.Length == 0) return; // legacy working-copy tile is inert
            if (action == "open") { OpenCard(path); SetMode(EditorMode.Edit); }
            else if (action == "ctx") ShowSelectionContextMenu(path);
        }
        catch { /* ignore malformed messages */ }
    }

    private void ShowSelectionContextMenu(string path)
    {
        var cm = new ContextMenu();
        var edit = new MenuItem { Header = "Edit" };
        edit.Click += (_, _) => { OpenCard(path); SetMode(EditorMode.Edit); };
        var extract = new MenuItem { Header = "Extract Media" };
        extract.Click += (_, _) => { OpenCard(path); SetMode(EditorMode.Extraction); };
        cm.Items.Add(edit);
        cm.Items.Add(extract);
        cm.Placement = System.Windows.Controls.Primitives.PlacementMode.Relative;
        cm.PlacementTarget = SelectionWeb;
        if (GetCursorPos(out var pt))
        {
            var origin = SelectionWeb.PointToScreen(new Point(0, 0));
            cm.PlacementRectangle = new Rect(pt.X - origin.X, pt.Y - origin.Y, 0, 0);
        }
        cm.IsOpen = true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINTLP pt);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINTLP { public int X; public int Y; }

    // ================= SillyTavern location =================

    private const string StVirtualHost = "stassets.local";

    private static string? StPublicDir =>
        AppSettings.StLocation is null ? null : Path.Combine(AppSettings.StLocation, "public");

    /// <summary>Maps local (root-relative / relative) link targets onto the
    /// WebView2 virtual host that is mapped to &lt;ST&gt;\public.</summary>
    private string MapLocalUrl(string url)
    {
        if (StPublicDir is null) return url;
        // Absolute / data / protocol-relative URLs are not local — leave them alone
        // (prefixing them with the virtual host breaks them).
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("//", StringComparison.Ordinal) ||
            url.StartsWith("#", StringComparison.Ordinal)) return url;
        return $"https://{StVirtualHost}/" + url.TrimStart('/', '\\').Replace('\\', '/');
    }

    private string? ResolveLocalPath(string url)
    {
        if (StPublicDir is null) return null;
        string full = Path.GetFullPath(Path.Combine(StPublicDir, url.TrimStart('/', '\\').Replace('\\', '/')));
        return full.StartsWith(Path.GetFullPath(StPublicDir), StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private void ApplyMappingToViews()
    {
        if (HtmlWeb.CoreWebView2 is not null) ApplyMapping(HtmlWeb.CoreWebView2);
        if (MediaWeb.CoreWebView2 is not null) ApplyMapping(MediaWeb.CoreWebView2);
        if (SelectionWeb.CoreWebView2 is not null) ApplyMapping(SelectionWeb.CoreWebView2);
    }

    private void ApplyMapping(CoreWebView2 core)
    {
        try
        {
            if (StPublicDir is null) core.ClearVirtualHostNameToFolderMapping(StVirtualHost);
            else core.SetVirtualHostNameToFolderMapping(StVirtualHost, StPublicDir,
                CoreWebView2HostResourceAccessKind.Allow);

            if (_selDir is not null && Directory.Exists(_selDir))
                core.SetVirtualHostNameToFolderMapping(CardVirtualHost, _selDir,
                    CoreWebView2HostResourceAccessKind.Allow);
            else
                core.ClearVirtualHostNameToFolderMapping(CardVirtualHost);

            // Virtual hosts for folders outside the browsed one (pending view).
            foreach (var h in _pendApplied.Keys)
                if (!_pendHosts.ContainsKey(h)) core.ClearVirtualHostNameToFolderMapping(h);
            foreach (var (h, d) in _pendHosts)
                core.SetVirtualHostNameToFolderMapping(h, d, CoreWebView2HostResourceAccessKind.Allow);
            _pendApplied = new Dictionary<string, string>(_pendHosts);
        }
        catch (Exception ex)
        {
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"Media mapping failed: {ex.Message.Split('\n')[0]}";
        }
    }

    private void SetStLocation_Click(object sender, RoutedEventArgs e) => SetStLocationFlow();

    /// <summary>Folder picker + validation; shared by the menu item and the
    /// localized-card prompt. Returns true when a location is now set.</summary>
    private bool SetStLocationFlow()
    {
        var dlg = new OpenFolderDialog { Title = "Select your SillyTavern installation folder" };
        if (AppSettings.StLocation is not null && Directory.Exists(AppSettings.StLocation))
            dlg.InitialDirectory = AppSettings.StLocation;
        if (dlg.ShowDialog(this) != true) return false;
        var (ok, reason) = AppSettings.ValidateStLocation(dlg.FolderName);
        if (!ok)
        {
            MessageBox.Show(this, $"That folder is not a valid SillyTavern install.\n\n{reason}.",
                "Invalid SillyTavern folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        AppSettings.SetStLocation(dlg.FolderName);
        StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"SillyTavern location set: {dlg.FolderName}";
        ApplyMappingToViews();
        RefreshLocalMediaViews();
        return true;
    }

    private void RemoveStLocation_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmRemoveStLocation()) return;
        AppSettings.RemoveStLocation(); // also clears the remembered ST user cache
        StatusText.Foreground = StatusDefaultBrush; StatusText.Text = "SillyTavern location removed — localized cards' media will no longer resolve.";
        ApplyMappingToViews();
        RefreshLocalMediaViews();
    }

    /// <summary>Confirmation popup with Remove / Cancel buttons (as specified).</summary>
    private bool ConfirmRemoveStLocation()
    {
        var dlg = new Window
        {
            Title = "Remove ST Location",
            Width = 480, Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Theme.Bg,
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = "This will remove the reference location for SillyTavern for this app.  " +
                   "This will break media for localized cards.",
            TextWrapping = TextWrapping.Wrap,
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };
        var remove = new Button { Content = "Remove", IsDefault = true, Padding = new Thickness(18, 4, 18, 4), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(18, 4, 18, 4) };
        buttons.Children.Add(remove);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        dlg.Content = panel;
        remove.Click += (_, _) => dlg.DialogResult = true;
        DarkTitleBar(dlg);
        return dlg.ShowDialog() == true;
    }

    /// <summary>Offer to set the ST location when a localized card is opened
    /// and no location is set yet.</summary>
    private void MaybeOfferStLocation()
    {
        if (_doc is null || AppSettings.StLocation is not null) return;
        var messages = new List<string> { CardDocument.Text(_doc.Data["first_mes"]) };
        if (_doc.Data["alternate_greetings"] is JsonArray alt)
            foreach (var n in alt) messages.Add(CardDocument.Text(n));
        if (!MediaScanner.Scan(messages).Any(it => it.IsLocal)) return;
        var r = MessageBox.Show(this,
            "This card references local media files (links that resolve against your SillyTavern installation).\n\n" +
            "If no SillyTavern location is set, images and other media will be broken links in the Display view.\n\n" +
            "Set your SillyTavern installation location now?",
            "Localized card", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r == MessageBoxResult.Yes) SetStLocationFlow();
    }

    /// <summary>After the ST location changes, refresh whatever view shows media.</summary>
    private void RefreshLocalMediaViews()
    {
        if (_htmlMode) _ = ShowHtmlViewAsync();
        else if (_mode == EditorMode.Extraction && _scanItems.Count > 0)
        {
            if (_scanWhere == "creator notes") ExtractCnMedia_Click(this, new RoutedEventArgs());
            else ExtractMedia_Click(this, new RoutedEventArgs());
        }
    }

    // ================= Batch Save =================

    private static readonly HttpClient MediaHttp = CreateMediaHttp();

    private static HttpClient CreateMediaHttp()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        // Some image hosts 403 requests without a User-Agent.
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            "CharacterCardEditor/0.1 (+https://github.com/Stalwart-Turtle/Character-Card-Editor)");
        return c;
    }

    private async void BatchSave_Click(object sender, RoutedEventArgs e)
    {
        if (_scanItems.Count == 0)
        {
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = "Run 'Message Media Extraction' or 'Creator's Notes Media Extraction' first — nothing scanned yet.";
            return;
        }
        var ask = AskBatchSave();
        if (ask is null) return;
        BatchSaveBtn.IsEnabled = false;
        try { await BatchSaveAsync(ask.Value.Folder, ask.Value.Prefix); }
        finally { BatchSaveBtn.IsEnabled = true; }
    }

    /// <summary>Save-As-style dialog that asks for a destination folder and a file
    /// prefix instead of a single file name.</summary>
    private (string Folder, string Prefix)? AskBatchSave()
    {
        string? chosenFolder = null, chosenPrefix = null;
        var dlg = new Window
        {
            Title = "Batch Save media",
            Width = 520, Height = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Theme.Bg,
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        var prefixBox = new TextBox { Text = _doc?.DisplayName ?? "Media" };
        var example = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void UpdateBatchExample()
        {
            var ex = SanitizePrefix(prefixBox.Text);
            if (ex.Length == 0) ex = "Media";
            example.Text = $"Save all {_scanItems.Count} scanned media item(s) at original resolution, " +
                           $"named (prefix)-(designation).<ext> — e.g. {ex}-01-01.png, {ex}-02-01.png";
        }
        UpdateBatchExample();
        prefixBox.TextChanged += (_, _) => UpdateBatchExample();
        panel.Children.Add(example);

        var folderRow = new DockPanel { Margin = new Thickness(0, 10, 0, 6) };
        var browse = new Button
        {
            Content = "Browse…", Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(6, 0, 0, 0),
        };
        DockPanel.SetDock(browse, Dock.Right);
        var folderBox = new TextBox { ToolTip = "Destination folder" };
        folderRow.Children.Add(browse);
        folderRow.Children.Add(folderBox);
        panel.Children.Add(folderRow);

        var prefixRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        prefixRow.Children.Add(new TextBlock
        {
            Text = "Prefix:", Width = 46, VerticalAlignment = VerticalAlignment.Center,
        });
        prefixRow.Children.Add(prefixBox);
        panel.Children.Add(prefixRow);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var save = new Button { Content = "Save", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 4, 16, 4) };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        dlg.Content = panel;

        browse.Click += (_, _) =>
        {
            var ofd = new OpenFolderDialog { Title = "Choose a folder for the media" };
            if (Directory.Exists(folderBox.Text)) ofd.InitialDirectory = folderBox.Text;
            if (ofd.ShowDialog() == true) folderBox.Text = ofd.FolderName;
        };
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(folderBox.Text))
            {
                MessageBox.Show(dlg, "Choose a destination folder.", "Batch Save",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(prefixBox.Text))
            {
                MessageBox.Show(dlg, "Enter a file prefix.", "Batch Save",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            // Strip characters that are invalid in Windows file names.
            chosenPrefix = SanitizePrefix(prefixBox.Text);
            chosenFolder = folderBox.Text.Trim();
            dlg.DialogResult = true;
        };
        DarkTitleBar(dlg);
        return dlg.ShowDialog() == true && chosenFolder is not null
            ? (chosenFolder, chosenPrefix ?? "Media")
            : null;
    }

    private async Task BatchSaveAsync(string folder, string prefix)
    {
        var (saved, fail) = await SaveItemsAsync(_scanItems, folder, prefix, m => StatusText.Text = m);
        StatusText.Foreground = StatusDefaultBrush; StatusText.Text = fail == 0
            ? $"Batch Save: {saved.Count} file(s) saved to {folder}"
            : $"Batch Save: {saved.Count} saved, {fail} failed — see status log above.";
    }

    /// <summary>Downloads (or copies, for local items) every item into <paramref name="folder"/>
    /// as (prefix)-(designation)&lt;ext&gt;. Returns the saved (item, fileName) pairs and the
    /// failure count. Shared by Batch Save and Localize.</summary>
    private async Task<(List<(MediaScanner.Item Item, string FileName)> Saved, int Failed)> SaveItemsAsync(
        IReadOnlyList<MediaScanner.Item> items, string folder, string prefix, Action<string> onStatus)
    {
        Directory.CreateDirectory(folder);
        var saved = new List<(MediaScanner.Item, string)>();
        int fail = 0;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            onStatus($"Batch Save {i + 1}/{items.Count}: {it.Designation} ({it.Kind})…");
            try
            {
                string fileName;
                if (it.IsLocal)
                {
                    // Localized card: copy straight out of the ST install.
                    var src = ResolveLocalPath(it.Url);
                    if (src is null || !File.Exists(src))
                    {
                        fail++;
                        onStatus($"Batch Save: {it.Designation} failed — local file not found ({it.Url})");
                        continue;
                    }
                    fileName = $"{prefix}-{it.Designation}{Path.GetExtension(src)}";
                    await File.WriteAllBytesAsync(
                        Path.Combine(folder, fileName), await File.ReadAllBytesAsync(src));
                }
                else
                {
                    using var resp = await MediaHttp.GetAsync(it.Url, HttpCompletionOption.ResponseHeadersRead);
                    if (!resp.IsSuccessStatusCode)
                    {
                        fail++;
                        onStatus($"Batch Save: {it.Designation} failed — HTTP {(int)resp.StatusCode}");
                        continue;
                    }
                    var bytes = await resp.Content.ReadAsByteArrayAsync();
                    fileName = $"{prefix}-{it.Designation}" +
                               DetectExtension(bytes, resp.Content.Headers.ContentType?.MediaType, it.Url);
                    await File.WriteAllBytesAsync(Path.Combine(folder, fileName), bytes);
                }
                saved.Add((it, fileName));
            }
            catch (Exception ex)
            {
                fail++;
                onStatus($"Batch Save: {it.Designation} failed — {ex.Message.Split('\n')[0]}");
            }
            await Task.Delay(1); // keep the UI responsive between items
        }
        return (saved, fail);
    }

    // ================= Localize this card =================

    /// <summary>
    /// Localize flow: require an ST location, ask in-place vs export-copy, pick a folder
    /// inside ST's public directory (retry on invalid), pick a prefix, save every message
    /// and Creator's Notes media item, then rewrite the media links — in the loaded card
    /// (in-place) or in a behind-the-scenes copy that is exported.
    /// </summary>
    private async void LocalizeCard_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null) { StatusText.Text = "Open a card first (File → Open)."; return; }
        if (!CommitCurrentField()) return;

        // 1. A SillyTavern install is a hard requirement.
        if (AppSettings.StLocation is null)
        {
            var r = MessageBox.Show(this,
                "A card cannot be localized without a SillyTavern installation designated.\n\n" +
                "Set your SillyTavern installation location now?",
                "SillyTavern location required", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
            if (!SetStLocationFlow()) return; // cancelled or rejected
        }

        // 2. In place, or export a localized copy?
        var mode = AskLocalizeMode();
        if (mode == LocalizeMode.Cancel) return;
        bool inPlace = mode == LocalizeMode.InPlace;

        // 3. Pick a folder that exists inside ST's public directory.
        string folder;
        while (true)
        {
            var ofd = new OpenFolderDialog
            {
                Title = "Select a folder inside SillyTavern\\public (new folders can be created here)",
            };
            if (Directory.Exists(StPublicDir)) ofd.InitialDirectory = StPublicDir;
            if (ofd.ShowDialog(this) != true) return;
            if (!IsInsidePublic(ofd.FolderName))
            {
                var r = MessageBox.Show(this,
                    "Invalid Folder\n\nThat folder is not inside the SillyTavern public directory " +
                    "(...\\public).\n\nYes — choose another folder\nNo — cancel localization",
                    "Invalid Folder", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (r != MessageBoxResult.Yes) return;
                continue;
            }
            folder = ofd.FolderName;
            break;
        }

        // 4. Prefix for the saved media files.
        var prefix = AskLocalizePrefix();
        if (prefix is null) return;

        // 5. Scan both scopes and save everything.
        var msgs = new List<string> { CardDocument.Text(_doc.Data["first_mes"]) };
        if (_doc.Data["alternate_greetings"] is JsonArray alt)
            foreach (var n in alt) msgs.Add(CardDocument.Text(n));
        var msgItems = MediaScanner.Scan(msgs);
        var cnItems = MediaScanner.ScanCreatorNotes(CardDocument.Text(_doc.Data["creator_notes"]));
        var all = msgItems.Concat(cnItems).ToList();
        if (all.Count == 0)
        {
            MessageBox.Show(this, "No linked media found in this card — nothing to localize.",
                "Localize card", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"Localizing: saving {all.Count} media file(s)…";
        var (saved, fail) = await SaveItemsAsync(all, folder, prefix, m => StatusText.Text = m);
        if (saved.Count == 0)
        {
            MessageBox.Show(this,
                $"No media could be saved into {folder}.\n\nThe card was not localized.",
                "Localize failed", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = "Localize: nothing saved.";
            return;
        }

        // 6. url -> root-relative link inside ST, per scope.
        string pub = Path.GetFullPath(StPublicDir!);
        string RelLink(string fn) => "/" +
            Path.GetRelativePath(pub, Path.GetFullPath(Path.Combine(folder, fn))).Replace('\\', '/');
        var msgMap = new Dictionary<string, string>();
        var cnMap = new Dictionary<string, string>();
        foreach (var (it, fn) in saved)
            (it.Designation.StartsWith("CN-", StringComparison.Ordinal) ? cnMap : msgMap)[it.Url] = RelLink(fn);

        void RewriteArray(JsonArray arr, Dictionary<string, string> map)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                {
                    string t = v.GetValue<string>();
                    bool changed = false;
                    foreach (var kv in map) if (t.Contains(kv.Key, StringComparison.Ordinal)) { t = t.Replace(kv.Key, kv.Value); changed = true; }
                    if (changed) arr[i] = JsonValue.Create(t);
                }
            }
        }
        void RewriteField(JsonObject obj, string key, Dictionary<string, string> map)
        {
            if (obj[key] is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return;
            string t = v.GetValue<string>();
            bool changed = false;
            foreach (var kv in map) if (t.Contains(kv.Key, StringComparison.Ordinal)) { t = t.Replace(kv.Key, kv.Value); changed = true; }
            if (changed) obj[key] = JsonValue.Create(t);
        }
        void RewriteAll(CardDocument doc)
        {
            var d = doc.Data;
            RewriteField(d, "first_mes", msgMap);
            if (d["alternate_greetings"] is JsonArray ga) RewriteArray(ga, msgMap);
            RewriteField(d, "creator_notes", cnMap);
        }

        if (inPlace)
        {
            RewriteAll(_doc);
            try
            {
                // "In place" means on disk, right now — not just in the working copy.
                // Sync spec-mandated fields into the working copy first so the pane
                // refresh below shows exactly what was written (otherwise the pane
                // would hold a stale snapshot that a later field commit — notably a
                // Raw JSON commit, which replaces the root — could write back).
                CardFile.EnsureV3Mandatory(_doc);
                WriteDoc(_doc, _doc.SourcePath);
                if (_currentField is not null) LoadFieldIntoEditor(_currentField); // refresh the pane
                _savedRoot = _doc.Root.DeepClone();
                PendingEdits.Remove(_doc.SourcePath); // committed — no pending copy needed
                UpdateStatus();
                StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"Localized in place and saved: {saved.Count} file(s) saved to {folder}." +
                                  (fail > 0 ? $" ({fail} failed)" : "");
                NotifyStReloadIfNeeded(_doc.SourcePath, localized: true);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Saving the localized card failed:\n{ex.Message}",
                    "Save failed", MessageBoxButton.OK, MessageBoxImage.Error);
                UpdateStatus();
            }
        }
        else
        {
            // Behind-the-scenes copy; the loaded card stays untouched.
            var clone = new CardDocument
            {
                Format = _doc.Format,
                Root = _doc.Root.DeepClone(),
                ImageData = _doc.ImageData,
                Chunks = _doc.Chunks,
                AllChunks = _doc.AllChunks,
                SourcePath = _doc.SourcePath,
            };
            RewriteAll(clone);
            var dlg = new SaveFileDialog
            {
                Title = "Export localized card as…",
                Filter = string.Join("|", CardFile.SaveFilters),
                FilterIndex = _doc.Format switch
                {
                    CardFormat.Png => 1,
                    CardFormat.Charx => 2,
                    _ => 3,
                },
                FileName = string.Concat((_doc.DisplayName + " (localized)")
                    .Select(c => "<>:\\/?*|".Contains(c) ? '-' : c)),
                InitialDirectory = Path.GetDirectoryName(_doc.SourcePath),
            };
            if (dlg.ShowDialog(this) != true) { StatusText.Text = "Localized copy not saved."; return; }
            try
            {
                WriteDoc(clone, dlg.FileName);
                StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"Localized copy exported to {dlg.FileName} " +
                                  $"({saved.Count} file(s) saved to {folder}).";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Export failed:\n{ex.Message}", "Export failed",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    /// <summary>True when <paramref name="path"/> lies inside (or is) ST's public directory.</summary>
    private static bool IsInsidePublic(string path)
    {
        if (StPublicDir is null) return false;
        string full = Path.GetFullPath(path);
        string pub = Path.GetFullPath(StPublicDir);
        return full.Equals(pub, StringComparison.OrdinalIgnoreCase) ||
               full.StartsWith(pub + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Small dialog asking only for the media file prefix.</summary>
    private enum LocalizeMode { InPlace, Export, Cancel }

    /// <summary>Mode picker for localization. A plain Yes/No/Cancel box would
    /// force redefining what the "No" button means, so the buttons are named
    /// after what they actually do.</summary>
    private LocalizeMode AskLocalizeMode()
    {
        var result = LocalizeMode.Cancel;
        var dlg = new Window
        {
            Title = "Localize card",
            Width = 520, Height = 230,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Theme.Bg,
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = "Localize the loaded card in place (its media links get rewritten), " +
                   "or leave it as-is and export a localized copy?",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Margin = new Thickness(0, 8, 0, 0),
            Text = "In Place — rewrite this card and save it over the original.\n" +
                   "Export — save a localized copy to a new file, leaving this card as-is.\n" +
                   "Cancel — abort localization.",
            TextWrapping = TextWrapping.Wrap,
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var inPlaceBtn = new Button { Content = "In Place", IsDefault = true, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 6, 0) };
        var exportBtn = new Button { Content = "Export", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 6, 0) };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 4, 14, 4) };
        inPlaceBtn.Click += (_, _) => { result = LocalizeMode.InPlace; dlg.DialogResult = true; };
        exportBtn.Click += (_, _) => { result = LocalizeMode.Export; dlg.DialogResult = true; };
        buttons.Children.Add(inPlaceBtn);
        buttons.Children.Add(exportBtn);
        buttons.Children.Add(cancelBtn);
        panel.Children.Add(buttons);
        dlg.Content = panel;
        DarkTitleBar(dlg);
        return dlg.ShowDialog() == true ? result : LocalizeMode.Cancel;
    }

    private string? AskLocalizePrefix()
    {
        string? result = null;
        var dlg = new Window
        {
            Title = "Localize media",
            Width = 520, Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Theme.Bg,
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        var prefixBox = new TextBox { Text = _doc?.DisplayName ?? "Media" };
        var example = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void UpdateLocalizeExample()
        {
            var ex = SanitizePrefix(prefixBox.Text);
            if (ex.Length == 0) ex = "Media";
            example.Text = $"File name prefix for the saved media, e.g. '{ex}' " +
                           $"yields {ex}-01-01.png … and {ex}-CN-01.png …";
        }
        UpdateLocalizeExample();
        prefixBox.TextChanged += (_, _) => UpdateLocalizeExample();
        panel.Children.Add(example);
        var row = new DockPanel { Margin = new Thickness(0, 12, 0, 12) };
        row.Children.Add(new TextBlock
        {
            Text = "Prefix:", Width = 46, VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(prefixBox);
        panel.Children.Add(row);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var save = new Button { Content = "Save", IsDefault = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 4, 16, 4) };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        dlg.Content = panel;
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(prefixBox.Text))
            {
                MessageBox.Show(dlg, "Enter a file prefix.", "Localize media",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            result = SanitizePrefix(prefixBox.Text);
            dlg.DialogResult = true;
        };
        DarkTitleBar(dlg);
        return dlg.ShowDialog() == true ? result : null;
    }

    /// <summary>Strips characters invalid in Windows file names; shared by the
    /// prefix dialogs so the live example always matches what gets saved.</summary>
    private static string SanitizePrefix(string text) =>
        string.Concat(text.Trim().Select(c => "<>:\\/?*|".Contains(c) ? '-' : c));

    /// <summary>File extension from magic bytes first (most reliable), then
    /// Content-Type, then the URL's own extension.</summary>
    private static string DetectExtension(byte[] b, string? contentType, string url)
    {
        if (b.Length >= 12)
        {
            if (b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G') return ".png";
            if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
            if (b[0] == 'G' && b[1] == 'I' && b[2] == 'F') return ".gif";
            if (b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F')
            {
                if (b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return ".webp";
                if (b[8] == 'W' && b[9] == 'A' && b[10] == 'V' && b[11] == 'E') return ".wav";
            }
            if (b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3) return ".webm";
            if (b[0] == 'f' && b[1] == 'L' && b[2] == 'a' && b[3] == 'C') return ".flac";
            if (b[0] == 'O' && b[1] == 'g' && b[2] == 'g' && b[3] == 'S') return ".ogg";
            if (b[0] == 'I' && b[1] == 'D' && b[2] == '3') return ".mp3";
            if (b[0] == 0xFF && (b[1] & 0xE0) == 0xE0) return ".mp3";
            if (b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p')
            {
                string brand = System.Text.Encoding.ASCII.GetString(b, 8, 4);
                if (brand.StartsWith("M4A") || brand.StartsWith("M4B")) return ".m4a";
                if (brand.StartsWith("qt")) return ".mov";
                return ".mp4";
            }
        }
        if (contentType is not null)
        {
            switch (contentType.ToLowerInvariant())
            {
                case "image/png": return ".png";
                case "image/jpeg": return ".jpg";
                case "image/gif": return ".gif";
                case "image/webp": return ".webp";
                case "video/mp4": return ".mp4";
                case "video/webm": return ".webm";
                case "audio/mpeg": return ".mp3";
                case "audio/ogg": return ".ogg";
                case "audio/wav": return ".wav";
                case "audio/flac": return ".flac";
            }
        }
        string ext = Path.GetExtension(url).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".gif" or ".webp" or ".mp4" or ".webm"
            or ".mp3" or ".ogg" or ".wav" ? ext : ".dat";
    }

    // ================= Rename dialog =================

    private void ApplyName_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null) return;
        var cur = _doc.Data["name"] is JsonNode nn ? CardDocument.Text(nn) : "";
        if (NameBox.Text == cur) return;
        _doc.Data["name"] = NameBox.Text;
        NameLabel.Text = _doc.DisplayName;
        _lastLoadedText = NameBox.Text;
        MarkDirty();
        FlushPendingEdits();
    }

    // ================= Edit menu =================

    private void Undo_Click(object sender, RoutedEventArgs e) => Editor.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => Editor.Redo();
    private void Cut_Click(object sender, RoutedEventArgs e) => Editor.Cut();
    private void Copy_Click(object sender, RoutedEventArgs e) => Editor.Copy();
    private void Paste_Click(object sender, RoutedEventArgs e) => Editor.Paste();
    private void SelectAll_Click(object sender, RoutedEventArgs e) { Editor.SelectAll(); Editor.Focus(); }

    // ================= Find|Replace bar =================
    // Firefox-style bar docked under the edit pane (see FindReplaceBar in the
    // XAML): it pushes the pane up instead of floating over content. All
    // search logic runs against the AvalonEdit pane's document; 'Highlight
    // All' uses AvalonEdit's own SearchResultBackgroundRenderer.

    private void FindReplaceBar_Click(object sender, RoutedEventArgs e) => FrOpen();

    private void FrOpen()
    {
        if (_doc is null || _mode != EditorMode.Edit) return;
        FindReplaceBar.Visibility = Visibility.Visible;
        // pre-fill from the current selection when it's a simple term
        var sel = Editor.SelectedText;
        if (sel.Length > 0 && !sel.Contains('\n')) FrFindBox.Text = sel;
        FrSyncReplaceEnabled();
        FrUpdateHighlights();
        FrFindBox.Focus();
        FrFindBox.SelectAll();
    }

    private void FrClose_Click(object sender, RoutedEventArgs e) => FrClose();

    private void FrClose()
    {
        FindReplaceBar.Visibility = Visibility.Collapsed;
        FrUpdateHighlights(); // clears, because the bar is hidden
        if (Editor.IsVisible && !Editor.IsReadOnly) Editor.Focus();
    }

    private static void FrSyncPlaceholder(TextBox box, TextBlock placeholder) =>
        placeholder.Visibility = string.IsNullOrEmpty(box.Text) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>True when the right pane currently shows editable text. The
    /// replace controls only apply there; Display/HTML views, the reorder
    /// list, the Name pane and guarded View mode grey them out. State-based
    /// (not Editor.IsVisible) because IsVisible lags a same-tick Visibility
    /// change.</summary>
    private bool FrPaneEditable()
    {
        if (_currentField is null) return false;
        if (_currentField.Key == "Name") return false;
        if (_reorderMode) return false;
        if (_htmlMode) return false;
        if (_currentField.Guarded && !_guardMode) return false;
        return true;
    }

    /// <summary>Replace controls only apply where the pane is editable text;
    /// Display/HTML views, the reorder list and guarded View mode grey them out.</summary>
    private void FrSyncReplaceEnabled()
    {
        bool editable = FrPaneEditable();
        FrReplaceBox.IsEnabled = editable;
        FrReplaceBtn.IsEnabled = editable;
        FrReplaceAllBtn.IsEnabled = editable;
    }

    private void FrOptions_Changed(object sender, RoutedEventArgs e) => FrUpdateHighlights();

    private void FindBar_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { FrClose(); e.Handled = true; }
        else if (e.Key == Key.Enter && ReferenceEquals(e.OriginalSource, FrFindBox))
        {
            FrFindStep(forward: (Keyboard.Modifiers & ModifierKeys.Shift) == 0);
            e.Handled = true;
        }
    }

    private void ScheduleFrHighlightRefresh()
    {
        if (_frHighlightTimer is null) return;
        _frHighlightTimer.Stop();
        _frHighlightTimer.Start();
    }

    /// <summary>Rebuilds the 'Highlight All' marker set from the current
    /// search term. Runs against the live document; debounced while typing.</summary>
    private void FrUpdateHighlights()
    {
        var segments = new List<(int Start, int Length)>();
        if (FindReplaceBar.Visibility == Visibility.Visible && FrHighlightAll.IsChecked == true)
        {
            var term = FrFindBox.Text;
            if (term.Length > 0)
            {
                var text = Editor.Document.Text;
                var options = FrMatchCase.IsChecked == true
                    ? System.Text.RegularExpressions.RegexOptions.None
                    : System.Text.RegularExpressions.RegexOptions.IgnoreCase;
                int added = 0;
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                             text, System.Text.RegularExpressions.Regex.Escape(term), options))
                {
                    segments.Add((m.Index, m.Length));
                    if (++added >= 20000) break; // safety cap for pathological documents
                }
            }
        }
        _frRenderer?.SetSegments(segments);
    }

    private void FrPrev_Click(object sender, RoutedEventArgs e) => FrFindStep(forward: false);
    private void FrNext_Click(object sender, RoutedEventArgs e) => FrFindStep(forward: true);

    /// <summary>▲/▼ navigation: selects the next/previous occurrence (wrapping)
    /// and vertically centers it in the pane, Firefox-style.</summary>
    private void FrFindStep(bool forward)
    {
        var term = FrFindBox.Text;
        if (term.Length == 0)
        {
            StatusText.Foreground = StatusDefaultBrush;
            StatusText.Text = "Type a search term in the Find|Replace bar.";
            return;
        }
        var doc = Editor.Document;
        var text = doc.Text;
        var cmp = FrMatchCase.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int found = -1;
        if (forward)
        {
            int start = Math.Max(Editor.CaretOffset, 0);
            // if the current selection already equals the term, skip past it
            if (Editor.SelectionLength == term.Length &&
                Editor.SelectionStart + term.Length <= text.Length &&
                string.Equals(text.Substring(Editor.SelectionStart, term.Length), term, cmp))
                start += term.Length;
            found = text.IndexOf(term, Math.Min(start, text.Length), cmp);
            if (found < 0 && start > 0) found = text.IndexOf(term, 0, cmp); // wrap
        }
        else
        {
            int limit = Math.Min(Editor.SelectionStart, text.Length);
            if (limit > 0) found = text.Substring(0, limit).LastIndexOf(term, cmp);
            if (found < 0) found = text.LastIndexOf(term, cmp); // wrap
        }
        if (found < 0)
        {
            StatusText.Foreground = StatusDefaultBrush;
            StatusText.Text = $"No matches for \"{term}\"";
            return;
        }
        Editor.Select(found, term.Length);
        // vertically center the matched line in the pane (Firefox-style)
        int line = doc.GetLineByOffset(found).LineNumber;
        double lineTop = Editor.TextArea.TextView.GetVisualTopByDocumentLine(line);
        double target = lineTop - Editor.ViewportHeight / 2.0
                        + Editor.TextArea.TextView.DefaultLineHeight / 2.0;
        Editor.ScrollToVerticalOffset(Math.Max(0, target));
        FrUpdateHighlights();
    }

    /// <summary>'Replace' acts ONLY on the occurrence browsed to with ▲/▼ —
    /// the current selection must equal the search term — then jumps to the
    /// next occurrence (Firefox behaviour).</summary>
    private void FrReplace_Click(object sender, RoutedEventArgs e)
    {
        if (!FrPaneEditable()) return;
        var term = FrFindBox.Text;
        if (term.Length == 0) return;
        var doc = Editor.Document;
        var text = doc.Text;
        var cmp = FrMatchCase.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (Editor.SelectionLength != term.Length ||
            Editor.SelectionStart + term.Length > text.Length ||
            !string.Equals(text.Substring(Editor.SelectionStart, term.Length), term, cmp))
        {
            StatusText.Foreground = StatusDefaultBrush;
            StatusText.Text = "Browse to an occurrence with \u25B2/\u25BC first, then Replace.";
            return;
        }
        int sel = Editor.SelectionStart;
        var repl = FrReplaceBox.Text;
        doc.Replace(sel, term.Length, repl);
        Editor.CaretOffset = sel + repl.Length;
        MarkDirty();
        UpdateInfoBar(_currentField ?? FieldModel.Fields[0]);
        StatusText.Foreground = StatusDefaultBrush;
        StatusText.Text = $"Replaced 1 occurrence of \"{term}\"";
        FrFindStep(forward: true); // jump to the next occurrence after the replacement
    }

    /// <summary>'Replace All' replaces every instance as a single undo step.</summary>
    private void FrReplaceAll_Click(object sender, RoutedEventArgs e)
    {
        if (!FrPaneEditable()) return;
        var term = FrFindBox.Text;
        if (term.Length == 0) return;
        var doc = Editor.Document;
        var cmp = FrMatchCase.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var repl = FrReplaceBox.Text;
        int count = 0;
        var stack = doc.UndoStack;
        stack.StartUndoGroup();
        try
        {
            var text = doc.Text;
            int idx = 0;
            while ((idx = text.IndexOf(term, idx, cmp)) >= 0)
            {
                doc.Replace(idx, term.Length, repl);
                idx += repl.Length;
                count++;
                text = doc.Text;
            }
        }
        finally { stack.EndUndoGroup(); }
        if (count > 0)
        {
            MarkDirty();
            UpdateInfoBar(_currentField ?? FieldModel.Fields[0]);
        }
        StatusText.Foreground = StatusDefaultBrush;
        StatusText.Text = count > 0
            ? $"Replaced {count} occurrence(s) of \"{term}\""
            : $"No matches for \"{term}\"";
        FrUpdateHighlights();
    }

    private void RevertField_Click(object sender, RoutedEventArgs e) => RevertCurrentField();

    /// <summary>Draws translucent lavender markers behind every occurrence of
    /// the current search term ('Highlight All'). AvalonEdit's own
    /// SearchResultBackgroundRenderer is internal, so this is a small
    /// public-API equivalent: segments are document offsets, drawn
    /// line-span by line-span with GetVisualPosition.</summary>
    private sealed class FrHighlightRenderer : ICSharpCode.AvalonEdit.Rendering.IBackgroundRenderer
    {
        private readonly ICSharpCode.AvalonEdit.Rendering.TextView _textView;
        private readonly List<(int Start, int Length)> _segments = new();
        private readonly System.Windows.Media.Brush _brush;

        public FrHighlightRenderer(ICSharpCode.AvalonEdit.Rendering.TextView textView)
        {
            _textView = textView;
            _brush = new SolidColorBrush(Color.FromArgb(0x59, 0xB5, 0xA5, 0xFF));
            _brush.Freeze();
        }

        public ICSharpCode.AvalonEdit.Rendering.KnownLayer Layer =>
            ICSharpCode.AvalonEdit.Rendering.KnownLayer.Background;

        public void SetSegments(List<(int Start, int Length)> segments)
        {
            _segments.Clear();
            _segments.AddRange(segments);
            _textView.InvalidateVisual();
        }

        public void Draw(ICSharpCode.AvalonEdit.Rendering.TextView textView, System.Windows.Media.DrawingContext dc)
        {
            if (_segments.Count == 0) return;
            var doc = textView.Document;
            foreach (var (start, length) in _segments)
            {
                int end = start + length;
                int offset = start;
                while (offset < end)
                {
                    var line = doc.GetLineByOffset(offset);
                    int segStart = Math.Max(offset, line.Offset);
                    int segEnd = Math.Min(end, line.EndOffset);
                    if (segEnd > segStart)
                    {
                        var topLeft = textView.GetVisualPosition(
                            new ICSharpCode.AvalonEdit.TextViewPosition(line.LineNumber, segStart - line.Offset),
                            ICSharpCode.AvalonEdit.Rendering.VisualYPosition.LineTop);
                        var bottomRight = textView.GetVisualPosition(
                            new ICSharpCode.AvalonEdit.TextViewPosition(line.LineNumber, segEnd - line.Offset),
                            ICSharpCode.AvalonEdit.Rendering.VisualYPosition.LineBottom);
                        dc.DrawRectangle(_brush, null, new System.Windows.Rect(topLeft, bottomRight));
                    }
                    offset = line.EndOffset;
                }
            }
        }
    }

    // ================= Card menu =================

    private void NewV2_Click(object sender, RoutedEventArgs e) => ConvertTo(v2: true);
    private void NewV3_Click(object sender, RoutedEventArgs e) => ConvertTo(v2: false);
    private void ConvertV2_Click(object sender, RoutedEventArgs e) => ConvertTo(v2: true);
    private void ConvertV3_Click(object sender, RoutedEventArgs e) => ConvertTo(v2: false);

    private void ConvertTo(bool v2)
    {
        if (_doc is null) return;
        if (!CommitCurrentField()) return;
        try
        {
            var data = _doc.Data;
            if (v2)
            {
                if (_doc.IsV3)
                {
                    // stash v3-only fields under extensions.ccv3, retarget spec
                    var v3only = new[] { "assets", "nickname", "creator_notes_multilingual", "source",
                                         "group_only_greetings", "creation_date", "modification_date" };
                    var stash = new JsonObject();
                    foreach (var k in v3only)
                        if (data[k] is not null) { stash[k] = data[k]!.DeepClone(); data[k] = null; }
                    if (stash.Count > 0)
                    {
                        var ext = data["extensions"] as JsonObject ?? new JsonObject();
                        data["extensions"] = ext;
                        ext["ccv3"] = stash;
                    }
                }
                _doc.Root["spec"] = "chara_card_v2";
                _doc.Root["spec_version"] = "2.0";
            }
            else
            {
                // restore stashed v3 fields if present
                if (_doc.Data["extensions"] is JsonObject ext && ext["ccv3"] is JsonObject stash)
                {
                    foreach (var kv in stash)
                        if (kv.Value is not null) _doc.Data[kv.Key] = kv.Value!.DeepClone();
                    ext.Remove("ccv3");
                }
                if (_doc.Data["group_only_greetings"] is null) _doc.Data["group_only_greetings"] = new JsonArray();
                _doc.Root["spec"] = "chara_card_v3";
                _doc.Root["spec_version"] = "3.0";
            }
            RebuildAfterConversion();
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"Converted to {(v2 ? "v2" : "v3")} (unsaved — use Save or Export As)";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Conversion failed:\n{ex.Message}", "Convert failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RebuildAfterConversion()
    {
        if (_doc is null) return;
        SpecLabel.Text = SpecShortLabel(_doc);
        BuildFieldButtons();
        SelectField(_currentField is { Key: var k } && FieldModel.Fields.Any(x => x.Key == k)
            ? FieldModel.Fields.First(x => x.Key == k)
            : null);
        UpdateStatus();
    }

    private void Revalidate_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is null) { StatusText.Text = "Nothing loaded."; return; }
        if (!CommitCurrentField()) return;
        var (errors, warnings) = ValidateCard(_doc);
        if (errors.Count == 0 && warnings.Count == 0)
        {
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = "Validation passed — no issues found.";
        }
        else
        {
            var all = errors.Select(e => "ERROR: " + e).Concat(warnings).ToList();
            StatusText.Foreground = StatusDefaultBrush; StatusText.Text = $"Validation: {errors.Count} error(s), {warnings.Count} warning(s) — " +
                              string.Join("; ", all.Take(3)) + (all.Count > 3 ? " …" : "");
        }
    }

    /// <summary>Card sanity check. Errors block Save (the card would be broken for
    /// SillyTavern); warnings are advisory (the card still works, e.g. a flat v1 card).</summary>
    private static (List<string> Errors, List<string> Warnings) ValidateCard(CardDocument doc)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (doc.Root is not JsonObject)
        {
            errors.Add("card root is not a JSON object");
            return (errors, warnings);
        }
        var envelope = doc.Root["spec"] is not null;
        if (envelope && doc.Root["data"] is not JsonObject)
        {
            errors.Add("'data' object is missing or not an object");
            return (errors, warnings);
        }
        if (!envelope) warnings.Add("missing 'spec' (flat v1 card — SillyTavern still loads it)");
        var data = doc.Data;
        if (doc.IsV3)
        {
            // Spec violations that SillyTavern still tolerates are warnings; only
            // structures that would break ST block the save.
            if (data["group_only_greetings"] is not JsonArray)
                warnings.Add("v3 group_only_greetings missing or not an array (spec violation, ST tolerates)");
            if (data["source"] is not null and not JsonArray)
                warnings.Add("source is not an array (spec violation, ST tolerates)");
        }
        if (data["alternate_greetings"] is not null and not JsonArray)
            errors.Add("alternate_greetings must be an array");
        if (data["character_book"] is not null and not JsonObject)
            errors.Add("character_book must be an object");
        if (data["name"] is null) warnings.Add("no name");
        var psi = CardDocument.Text(data["post_history_instructions"]);
        if (!string.IsNullOrEmpty(psi) && !psi.Contains("{{original}}", StringComparison.OrdinalIgnoreCase))
            warnings.Add("post_history_instructions lacks {{original}}");
        var sp = CardDocument.Text(data["system_prompt"]);
        if (!string.IsNullOrEmpty(sp) && !sp.Contains("{{original}}", StringComparison.OrdinalIgnoreCase))
            warnings.Add("system_prompt lacks {{original}}");
        return (errors, warnings);
    }

    private void About_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this,
            "CardWork\n\n" +
            "Edits TavernCardV2 / CharacterCardV3 PNG, CHARX and JSON cards.\n" +
            "All changes apply on Save. PNG image data and unknown chunks are preserved.\n\n" +
            "Specs:\n" +
            "  github.com/malfoyslastname/character-card-spec-v2\n" +
            "  github.com/kwaroran/character-card-spec-v3",
            "About", MessageBoxButton.OK, MessageBoxImage.Information);

    // ================= Window events =================

    // ================= Dark title bar =================

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // Attach the dark caption bar to a code-built dialog (matches the main window).
    internal static void DarkTitleBar(Window w)
    {
        w.SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            int on = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref on, 4) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref on, 4);
        };
    }

    /// <summary>Switches the native caption bar (icon + title + min/max/close)
    /// to dark mode so it stops clashing with the Midnight Lavender UI.
    /// Attribute 20 is DWMWA_USE_IMMERSIVE_DARK_MODE on Windows 10 20H1+;
    /// 19 is the same attribute on older Win10 builds.</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        int use = 1;
        if (DwmSetWindowAttribute(hwnd, 20, ref use, 4) != 0)
            DwmSetWindowAttribute(hwnd, 19, ref use, 4);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // No save prompt: uncommitted edits are persisted as pending edits and
        // restored the next time the card is opened, so closing is always safe.
        CommitCurrentField();
        FlushPendingEdits();
        base.OnClosing(e);
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        // Ctrl+O / Ctrl+S / Ctrl+Shift+S handled here; AvalonEdit owns the rest.
        if (e.Key == System.Windows.Input.Key.O && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        { OpenCard(); e.Handled = true; }
        else if (e.Key == System.Windows.Input.Key.S && (Keyboard.Modifiers & ModifierKeys.Control) != 0 &&
                 (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        { SaveCard(); e.Handled = true; }
        else if (e.Key == System.Windows.Input.Key.S && (Keyboard.Modifiers & ModifierKeys.Control) != 0 &&
                 (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        { ExportCard_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == System.Windows.Input.Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        { FindReplaceBar_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == System.Windows.Input.Key.H && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        { FindReplaceBar_Click(this, new RoutedEventArgs()); e.Handled = true; }
        base.OnKeyDown(e);
    }
}