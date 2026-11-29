using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using AtariFloppy.Core.Analysis;

namespace AtariFloppy.Gui.Dialogs;

/// <summary>
/// Grid with one small square per sector of an image, coloured by what owns the sector (free, file, bad, cross-linked, system).
/// Sectors of a highlighted file are yellow, the sector shown in the hex view has a dark frame.
/// </summary>
internal sealed class SectorMapControl : Control
{
    private const int MinCellSize = 3;
    private const int MaxCellSize = 14;

    private int _cellSize = MaxCellSize;   // square plus a one pixel gap; chosen so that every sector fits
    private int _columns = 1;
    private readonly Dictionary<Color, SolidBrush> _brushes = new();
    private SectorOwnerMap? _owners;
    private HashSet<long> _highlighted = new();
    private long _current;
    private long _hovered = -1;

    /// <summary>Mouse is over this sector (-1 = left the grid).</summary>
    public event Action<long>? SectorHovered;
    public event Action<long>? SectorClicked;

    public static readonly Color HighlightColor = Color.FromArgb(0xFF, 0xD3, 0x3D);

    public SectorMapControl()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Theme.Panel;
    }

    public void ShowOwners(SectorOwnerMap owners)
    {
        _owners = owners;
        ArrangeCells();
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        ArrangeCells();
    }

    /// <summary>Picks the largest cell size (and the matching column count) at which all sectors fit in the control.</summary>
    private void ArrangeCells()
    {
        int count = _owners?.SectorCount ?? 0;
        if (count == 0 || Width <= 0 || Height <= 0)
        {
            return;
        }
        int size = Math.Max(MinCellSize, Math.Min(MaxCellSize, (int)Math.Sqrt((double)Width * Height / count)));
        while (size > MinCellSize && ((count + Width / size - 1) / Math.Max(1, Width / size)) * size > Height)
        {
            size--;
        }
        _cellSize = size;
        _columns = Math.Max(1, Width / size);
    }

    private SolidBrush BrushOf(Color color)
    {
        if (!_brushes.TryGetValue(color, out var brush))
        {
            _brushes[color] = brush = new SolidBrush(color);
        }
        return brush;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var brush in _brushes.Values)
            {
                brush.Dispose();
            }
            _brushes.Clear();
        }
        base.Dispose(disposing);
    }

    public void Highlight(IEnumerable<long> sectors)
    {
        _highlighted = new HashSet<long>(sectors);
        Invalidate();
    }

    public void SetCurrent(long lba)
    {
        _current = lba;
        Invalidate();
    }

    public static Color ColorOf(SectorKind kind) => kind switch
    {
        SectorKind.Boot or SectorKind.Fat or SectorKind.RootDirectory => Color.FromArgb(0x82, 0x50, 0xDF),
        SectorKind.File => Color.FromArgb(0x1F, 0x6F, 0xEB),
        SectorKind.Directory => Color.FromArgb(0x39, 0xA5, 0xB5),
        SectorKind.Free => Color.FromArgb(0xE3, 0xE7, 0xEB),
        SectorKind.Bad => Theme.Danger,
        SectorKind.CrossLinked => Color.FromArgb(0xE0, 0x7B, 0x00),
        SectorKind.Unclaimed => Color.FromArgb(0x6E, 0x76, 0x81),
        _ => Color.FromArgb(0xB8, 0xBE, 0xC6),
    };

    private Rectangle CellRectangle(long lba)
    {
        int columns = _columns;
        return new Rectangle((int)(lba % columns) * _cellSize, (int)(lba / columns) * _cellSize, _cellSize - 1, _cellSize - 1);
    }

    private long SectorAt(Point point)
    {
        if (_owners == null || point.X < 0 || point.Y < 0)
        {
            return -1;
        }
        long lba = (long)(point.Y / _cellSize) * _columns + point.X / _cellSize;
        return point.X / _cellSize < _columns && lba < _owners.SectorCount ? lba : -1;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_owners == null)
        {
            return;
        }
        for (long lba = 0; lba < _owners.SectorCount; lba++)
        {
            var cell = CellRectangle(lba);
            var brush = BrushOf(_highlighted.Contains(lba) ? HighlightColor : ColorOf(_owners.KindOf(lba)));
            e.Graphics.FillRectangle(brush, cell);
        }
        using var currentPen = new Pen(Theme.Text, 2);
        var current = CellRectangle(_current);
        current.Inflate(1, 1);
        e.Graphics.DrawRectangle(currentPen, current);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        long lba = SectorAt(e.Location);
        if (lba != _hovered)
        {
            _hovered = lba;
            SectorHovered?.Invoke(lba);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = -1;
        SectorHovered?.Invoke(-1);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        long lba = SectorAt(e.Location);
        if (lba >= 0)
        {
            SectorClicked?.Invoke(lba);
        }
    }
}
