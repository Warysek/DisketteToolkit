using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using AtariFloppy.Core;
using AtariFloppy.Core.Analysis;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Gui.Dialogs;

/// <summary>
/// Result of comparing two images, or a disk with an image: verdict, differing sectors with the files that own
/// them in each image, and the list of affected files. Double-clicking a sector opens it in the sector viewer
/// (of the first image).
/// </summary>
internal sealed class ComparisonDialog : DialogBase
{
    private readonly ImageComparison _comparison;
    private readonly DiskImage _firstImage;
    private readonly ListView _list = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, HeaderStyle = ColumnHeaderStyle.Nonclickable };

    public ComparisonDialog(ImageComparison comparison, DiskImage firstImage)
        : base(comparison.SecondIsDisk ? Tr.T("Ověření diskety proti obrazu") : Tr.T("Porovnání obrazů"), new Size(900, 640))
    {
        _comparison = comparison;
        _firstImage = firstImage;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var top = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill };
        var lines = comparison.SummaryLines();
        top.Controls.Add(Heading(lines[0]));
        foreach (string line in lines.Skip(1))
        {
            top.Controls.Add(Note(line, null, 820));
        }
        if (comparison.Differences.Count > 0)
        {
            top.Controls.Add(Note(Tr.T("Dvojklik na sektor ho otevře v prohlížeči sektorů."), Theme.TextDim, 820));
        }
        layout.Controls.Add(top, 0, 0);

        _list.Columns.Add(Tr.T("Stopa"), 60, HorizontalAlignment.Right);
        _list.Columns.Add(Tr.T("Strana"), 55, HorizontalAlignment.Right);
        _list.Columns.Add(Tr.T("Sektor"), 55, HorizontalAlignment.Right);
        _list.Columns.Add("LBA", 60, HorizontalAlignment.Right);
        _list.Columns.Add(Tr.T("Stav"), 170);
        _list.Columns.Add(Tr.F("Soubor — {0}", comparison.FirstName), 230);
        _list.Columns.Add(Tr.F("Soubor — {0}", comparison.SecondName), 230);
        foreach (var difference in comparison.Differences)
        {
            var item = new ListViewItem(difference.Track.ToString()) { Tag = difference };
            item.SubItems.Add(difference.Side.ToString());
            item.SubItems.Add(difference.Sector.ToString());
            item.SubItems.Add(difference.FirstLba.ToString());
            item.SubItems.Add(comparison.KindText(difference.Kind));
            item.SubItems.Add(difference.FirstOwner ?? "");
            item.SubItems.Add(difference.SecondOwner ?? "");
            _list.Items.Add(item);
        }
        _list.DoubleClick += (_, _) => OpenSelectedSector();
        layout.Controls.Add(_list, 0, 1);

        if (comparison.AffectedFiles.Count > 0)
        {
            var files = new Label { AutoSize = true, MaximumSize = new Size(820, 0), Margin = new Padding(0, 8, 0, 0), ForeColor = Theme.Text };
            files.Text = Tr.F("Dotčené soubory ({0}): {1}", comparison.AffectedFiles.Count, string.Join(", ", comparison.AffectedFiles));
            layout.Controls.Add(files, 0, 2);
        }
        else if (comparison.Differences.Count > 0)
        {
            layout.Controls.Add(Note(Tr.T("Žádný soubor to není — sektory patří systémové oblasti, volnému místu, nebo obraz nemá rozpoznaný souborový systém."), Theme.TextDim, 820), 0, 2);
        }
        Body.Controls.Add(layout);

        AddButton(Tr.T("Zavřít"), DialogResult.Cancel);
        Finish();
    }

    private void OpenSelectedSector()
    {
        if (_list.SelectedItems.Count != 1 || _list.SelectedItems[0].Tag is not SectorDifference difference)
        {
            return;
        }
        using var viewer = new SectorViewDialog(_firstImage, _comparison.FirstName, null, difference.FirstLba);
        viewer.ShowDialog(this);
    }
}
