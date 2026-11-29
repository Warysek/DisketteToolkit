using System;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using AtariFloppy.Core;
using AtariFloppy.Core.Analysis;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Gui.Dialogs;

/// <summary>
/// Read-only look inside an image: one sector at a time as hex and text (with the owner of the sector and its
/// next sector in the file), a search over the whole image, a map of all sectors by owner and the readable
/// text strings found in the image.
/// </summary>
internal sealed class SectorViewDialog : DialogBase
{
    private const int BytesPerRow = 16;
    private const int HexColumn = 6;   // "0000  " in front of the first byte

    private readonly DiskImage _image;
    private readonly SectorOwnerMap _owners;
    private long _lba;
    private bool _updatingControls;
    private long _lastHitOffset = -1;
    private bool _wrapNext;   // the last search reached the end of the image, so the next one starts from the beginning

    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly NumericUpDown _track = new() { Width = 60 };
    private readonly NumericUpDown _side = new() { Width = 45 };
    private readonly NumericUpDown _sector = new() { Width = 55 };
    private readonly NumericUpDown _lbaBox = new() { Width = 70 };
    private readonly Label _owner = new() { AutoSize = true, MaximumSize = new Size(820, 0), Margin = new Padding(0, 4, 0, 4) };
    private readonly Button _nextOfFile = new() { Text = Tr.T("Další sektor souboru"), AutoSize = true, FlatStyle = FlatStyle.Flat };
    private readonly Font _hexFont = new("Consolas", 9.5f);
    private readonly TextBox _hex = new()
    {
        Multiline = true, ReadOnly = true, HideSelection = false, WordWrap = false, ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill, BackColor = Theme.Panel,
    };
    private readonly TextBox _searchBox = new() { Width = 260 };
    private readonly RadioButton _searchText = new() { Text = Tr.T("Text"), Checked = true, AutoSize = true };
    private readonly RadioButton _searchHex = new() { Text = Tr.T("Bajty (hex)"), AutoSize = true };
    private readonly Label _searchStatus = new() { AutoSize = true, ForeColor = Theme.TextDim, Margin = new Padding(8, 6, 0, 0) };
    private readonly SectorMapControl _map = new() { Dock = DockStyle.Fill };
    private readonly Label _mapHover = new() { Dock = DockStyle.Bottom, Height = 24, ForeColor = Theme.TextDim };
    private readonly ListView _strings = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, HeaderStyle = ColumnHeaderStyle.Nonclickable };
    private readonly TabPage _hexPage = new(Tr.T("Sektor"));
    private readonly TabPage _mapPage = new(Tr.T("Mapa"));
    private readonly TabPage _stringsPage = new(Tr.T("Čitelný text"));
    private readonly Label _stringsNote = new() { Dock = DockStyle.Bottom, Height = 22, ForeColor = Theme.Warn };
    private bool _stringsFilled;

    /// <param name="highlightedPath">File to light up in the map (null = none), e.g. the one selected in the image window.</param>
    /// <param name="startLba">Sector to show first (null = the first sector of the highlighted file, else sector 0).</param>
    public SectorViewDialog(DiskImage image, string imageName, string? highlightedPath, long? startLba = null)
        : base(Tr.F("Sektory — {0}", imageName), new Size(900, 790))
    {
        _image = image;
        _owners = SectorOwnerMap.Build(image);
        var geometry = image.Geometry;

        _track.Maximum = geometry.Tracks - 1;
        _side.Maximum = geometry.Sides - 1;
        _sector.Minimum = 1;
        _sector.Maximum = geometry.SectorsPerTrack;
        _lbaBox.Maximum = geometry.TotalSectors - 1;

        _hex.Font = _hexFont;
        _hexPage.Controls.Add(_hex);
        _hexPage.Controls.Add(BuildNavigation());
        _mapPage.Controls.Add(_map);
        _mapPage.Controls.Add(BuildLegend());
        _mapPage.Controls.Add(_mapHover);
        _stringsPage.Controls.Add(_strings);
        _stringsPage.Controls.Add(_stringsNote);
        _tabs.TabPages.AddRange(new[] { _hexPage, _mapPage, _stringsPage });
        Body.Controls.Add(_tabs);
        Body.Padding = new Padding(10, 10, 10, 4);

        _strings.Columns.Add(Tr.T("Sektor"), 70, HorizontalAlignment.Right);
        _strings.Columns.Add(Tr.T("Posun"), 60, HorizontalAlignment.Right);
        _strings.Columns.Add(Tr.T("Text"), 480);
        _strings.Columns.Add(Tr.T("Patří k"), 220);
        _strings.DoubleClick += (_, _) => JumpToSelectedString();
        _tabs.SelectedIndexChanged += (_, _) => FillStringsOnce();

        _track.ValueChanged += (_, _) => GoToTrackSideSector();
        _side.ValueChanged += (_, _) => GoToTrackSideSector();
        _sector.ValueChanged += (_, _) => GoToTrackSideSector();
        _lbaBox.ValueChanged += (_, _) => { if (!_updatingControls) { GoTo((long)_lbaBox.Value); } };

        _map.ShowOwners(_owners);
        _map.SectorHovered += ShowHover;
        _map.SectorClicked += lba =>
        {
            // clicking a file's cell lights up the whole file and jumps the hex view to that sector
            if (_owners.PathOf(lba) is { } path && _owners.KindOf(lba) != SectorKind.CrossLinked)
            {
                _map.Highlight(_owners.SectorsOf(path));
            }
            GoTo(lba);
            _tabs.SelectedTab = _hexPage;
        };
        if (highlightedPath != null)
        {
            _map.Highlight(_owners.SectorsOf(highlightedPath));
            if (_owners.SectorsOf(highlightedPath).Count > 0)
            {
                _lba = _owners.SectorsOf(highlightedPath)[0];
            }
        }

        if (startLba is { } start && start >= 0 && start < geometry.TotalSectors)
        {
            _lba = start;
        }

        AddButton(Tr.T("Zavřít"), DialogResult.Cancel);
        Finish();
        GoTo(_lba);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hexFont.Dispose();
        }
        base.Dispose(disposing);
    }

    // ------------------------------------------------------------------ layout

    private Control BuildNavigation()
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, FlowDirection = FlowDirection.LeftToRight };

        Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(8, 6, 2, 0) };
        Button Action(string text, Action click)
        {
            var button = new Button { Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat };
            button.Click += (_, _) => click();
            return button;
        }

        panel.Controls.Add(Action("◀", () => GoTo(_lba - 1)));
        panel.Controls.Add(Action("▶", () => GoTo(_lba + 1)));
        panel.Controls.Add(Caption(Tr.T("Stopa")));
        panel.Controls.Add(_track);
        panel.Controls.Add(Caption(Tr.T("Strana")));
        panel.Controls.Add(_side);
        panel.Controls.Add(Caption(Tr.T("Sektor")));
        panel.Controls.Add(_sector);
        panel.Controls.Add(Caption("LBA"));
        panel.Controls.Add(_lbaBox);
        _nextOfFile.Click += (_, _) => GoToNextSectorOfFile();
        panel.Controls.Add(_nextOfFile);
        panel.SetFlowBreak(_nextOfFile, true);

        panel.Controls.Add(_searchBox);
        panel.Controls.Add(_searchText);
        panel.Controls.Add(_searchHex);
        panel.Controls.Add(Action(Tr.T("Najít další"), FindNext));
        panel.Controls.Add(_searchStatus);
        panel.SetFlowBreak(_searchStatus, true);
        _searchBox.TextChanged += (_, _) => ResetSearch();
        _searchText.CheckedChanged += (_, _) => ResetSearch();
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                FindNext();
            }
        };

        panel.Controls.Add(_owner);
        return panel;
    }

    private Control BuildLegend()
    {
        var legend = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        void Entry(Color color, string text)
        {
            legend.Controls.Add(new Panel { BackColor = color, Size = new Size(12, 12), Margin = new Padding(8, 5, 2, 0) });
            legend.Controls.Add(new Label { Text = text, AutoSize = true, Margin = new Padding(0, 3, 4, 0) });
        }
        if (_owners.HasFileSystem)
        {
            Entry(SectorMapControl.ColorOf(SectorKind.Free), KindText(SectorKind.Free));
            Entry(SectorMapControl.ColorOf(SectorKind.File), KindText(SectorKind.File));
            Entry(SectorMapControl.ColorOf(SectorKind.Directory), KindText(SectorKind.Directory));
            Entry(SectorMapControl.ColorOf(SectorKind.Fat), Tr.T("systém (boot, FAT, kořenový adresář)"));
            Entry(SectorMapControl.ColorOf(SectorKind.Bad), KindText(SectorKind.Bad));
            Entry(SectorMapControl.ColorOf(SectorKind.CrossLinked), KindText(SectorKind.CrossLinked));
            Entry(SectorMapControl.ColorOf(SectorKind.Unclaimed), KindText(SectorKind.Unclaimed));
            Entry(SectorMapControl.HighlightColor, Tr.T("vybraný soubor"));
        }
        else
        {
            Entry(SectorMapControl.ColorOf(SectorKind.Unknown), KindText(SectorKind.Unknown));
        }
        return legend;
    }

    // ------------------------------------------------------------------ owner texts

    private static string KindText(SectorKind kind) => kind switch
    {
        SectorKind.Boot => Tr.T("BOOT (zaváděcí sektor)"),
        SectorKind.Fat => "FAT",
        SectorKind.RootDirectory => Tr.T("kořenový adresář"),
        SectorKind.File => Tr.T("soubor"),
        SectorKind.Directory => Tr.T("složka"),
        SectorKind.Free => Tr.T("volné"),
        SectorKind.Bad => Tr.T("vadný cluster"),
        SectorKind.CrossLinked => Tr.T("propojené soubory (cross-linked)"),
        SectorKind.Unclaimed => Tr.T("využité, ale žádný soubor ho nemá"),
        _ => Tr.T("neznámé (souborový systém nepoznán)"),
    };

    private string OwnerText(long lba)
    {
        var kind = _owners.KindOf(lba);
        string? path = _owners.PathOf(lba);
        return path != null ? KindText(kind) + ": " + path : KindText(kind);
    }

    private void ShowHover(long lba)
    {
        _mapHover.Text = lba < 0 ? "" : Tr.F("Sektor {0}: {1}", lba, OwnerText(lba));
    }

    // ------------------------------------------------------------------ navigation

    private void GoToTrackSideSector()
    {
        if (!_updatingControls)
        {
            GoTo(_image.Geometry.Lba((int)_track.Value, (int)_side.Value, (int)_sector.Value - 1));
        }
    }

    /// <summary>Shows a sector (clamped to the image) and updates every control that mentions it.</summary>
    private void GoTo(long lba)
    {
        _lba = Math.Max(0, Math.Min(lba, _image.Geometry.TotalSectors - 1));
        var (track, side, sector) = _image.Geometry.Chs(_lba);
        _updatingControls = true;
        _track.Value = track;
        _side.Value = side;
        _sector.Value = sector + 1;
        _lbaBox.Value = _lba;
        _updatingControls = false;

        _owner.Text = Tr.T("Patří k") + ": " + OwnerText(_lba);
        _nextOfFile.Enabled = _owners.NextSectorOfFile(_lba) >= 0;
        _map.SetCurrent(_lba);
        _hex.Text = FormatSector(_lba);
    }

    private void GoToNextSectorOfFile()
    {
        long next = _owners.NextSectorOfFile(_lba);
        if (next >= 0)
        {
            GoTo(next);
        }
    }

    // ------------------------------------------------------------------ hex view

    private string FormatSector(long lba)
    {
        int size = _image.Geometry.BytesPerSector;
        long start = lba * size;
        var text = new StringBuilder();
        for (int row = 0; row < size; row += BytesPerRow)
        {
            text.Append(row.ToString("X4")).Append("  ");
            var ascii = new StringBuilder();
            for (int column = 0; column < BytesPerRow; column++)
            {
                byte value = _image.Data[start + row + column];
                text.Append(value.ToString("X2")).Append(' ');
                if (column == 7)
                {
                    text.Append(' ');
                }
                ascii.Append(value >= 0x20 && value < 0x7F ? (char)value : '.');
            }
            text.Append(' ').Append(ascii).Append("\r\n");
        }
        return text.ToString();
    }

    /// <summary>Position of the first hex digit of a byte (row, column) in the text of <see cref="FormatSector"/>.</summary>
    private int HexCharIndex(int row, int column)
    {
        int rowLength = HexColumn + BytesPerRow * 3 + 1 + 1 + BytesPerRow + 2;
        return row * rowLength + HexColumn + column * 3 + (column >= 8 ? 1 : 0);
    }

    /// <summary>Selects a run of bytes of the shown sector (cut at the end of the sector), also across rows.</summary>
    private void SelectBytes(int offsetInSector, int length)
    {
        int lastOffset = Math.Min(offsetInSector + length, _image.Geometry.BytesPerSector) - 1;
        int start = HexCharIndex(offsetInSector / BytesPerRow, offsetInSector % BytesPerRow);
        int end = HexCharIndex(lastOffset / BytesPerRow, lastOffset % BytesPerRow) + 2;
        _hex.Select(start, end - start);
    }

    // ------------------------------------------------------------------ search

    private void FindNext()
    {
        bool hex = _searchHex.Checked;
        byte[]? pattern = hex ? ImageSearch.HexPattern(_searchBox.Text) : ImageSearch.TextPattern(_searchBox.Text);
        if (pattern == null)
        {
            SetSearchStatus(_searchBox.Text.Length == 0 ? Tr.T("Napiš, co hledat.")
                : hex ? Tr.T("Bajty piš hexadecimálně, třeba 4E 71.") : Tr.T("Hledat jde jen text v ASCII."), Theme.Warn);
            return;
        }
        int sectorSize = _image.Geometry.BytesPerSector;
        long sectorStart = _lba * sectorSize;
        bool lastHitIsHere = _lastHitOffset >= sectorStart && _lastHitOffset < sectorStart + sectorSize;
        long from = _wrapNext ? 0 : lastHitIsHere ? _lastHitOffset + 1 : sectorStart;
        long found = ImageSearch.Find(_image.Data, pattern, from, ignoreCase: !hex);
        if (found < 0)
        {
            // the next "Find next" starts again from the beginning of the image
            _lastHitOffset = -1;
            _wrapNext = !_wrapNext;
            SetSearchStatus(_wrapNext ? Tr.T("Dál už to na disketě není — další „Najít další“ začne od začátku.")
                                      : Tr.T("Hledaný text ani bajty na disketě nejsou."), Theme.Warn);
            return;
        }
        string wrapped = _wrapNext ? Tr.T("Hledání se vrátilo na začátek disku.") + " " : "";
        _wrapNext = false;
        _lastHitOffset = found;
        GoTo(found / sectorSize);
        _tabs.SelectedTab = _hexPage;
        SelectBytes((int)(found % sectorSize), pattern.Length);
        SetSearchStatus(wrapped + Tr.F("Nalezeno v sektoru {0}, na pozici {1}.", found / sectorSize, found % sectorSize), Theme.Ok);
    }

    private void ResetSearch()
    {
        _lastHitOffset = -1;
        _wrapNext = false;
    }

    private void SetSearchStatus(string text, Color color)
    {
        _searchStatus.Text = text;
        _searchStatus.ForeColor = color;
    }

    // ------------------------------------------------------------------ readable text

    private void FillStringsOnce()
    {
        if (_tabs.SelectedTab != _stringsPage || _stringsFilled)
        {
            return;
        }
        _stringsFilled = true;
        int sectorSize = _image.Geometry.BytesPerSector;
        _strings.BeginUpdate();
        var hits = ImageSearch.ReadableStrings(_image.Data);
        foreach (var hit in hits)
        {
            long lba = hit.Offset / sectorSize;
            string shown = hit.Text.Length > 120 ? hit.Text.Substring(0, 120) + "…" : hit.Text;
            var item = new ListViewItem(lba.ToString()) { Tag = hit };
            item.SubItems.Add((hit.Offset % sectorSize).ToString());
            item.SubItems.Add(shown);
            item.SubItems.Add(OwnerText(lba));
            _strings.Items.Add(item);
        }
        if (_strings.Items.Count == 0)
        {
            _strings.Items.Add(new ListViewItem(Tr.T("(v obrazu není žádný čitelný text)")) { ForeColor = Theme.TextDim });
        }
        _strings.EndUpdate();
        if (hits.Count >= ImageSearch.MaxStrings)
        {
            _stringsNote.Text = Tr.F("Seznam je zkrácený na prvních {0} řetězců.", ImageSearch.MaxStrings.ToString("N0"));
        }
    }

    private void JumpToSelectedString()
    {
        if (_strings.SelectedItems.Count != 1 || _strings.SelectedItems[0].Tag is not TextHit hit)
        {
            return;
        }
        long offset = hit.Offset;
        int sectorSize = _image.Geometry.BytesPerSector;
        GoTo(offset / sectorSize);
        _tabs.SelectedTab = _hexPage;
        SelectBytes((int)(offset % sectorSize), hit.Text.Length);
    }
}
