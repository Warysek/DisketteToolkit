using System.Drawing;
using System.Windows.Forms;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Gui.Dialogs;

/// <summary>Asks for the first letter of a deleted file's name (deleting overwrites it with the 0xE5 marker).</summary>
internal sealed class FirstLetterDialog : DialogBase
{
    private readonly TextBox _letter = new() { MaxLength = 1, Width = 40, CharacterCasing = CharacterCasing.Upper };

    public char Letter => _letter.Text.Length > 0 ? _letter.Text[0] : '\0';

    public FirstLetterDialog(string deletedName)
        : base(Tr.T("Obnovit v obrazu"), new Size(520, 230))
    {
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        flow.Controls.Add(Note(Tr.F("Při smazání se ztratilo první písmeno jména {0}. Jaké bylo?", deletedName), Theme.Text, 470));
        flow.Controls.Add(_letter);
        Body.Controls.Add(flow);
        AddCancel();
        AddButton(Tr.T("Obnovit soubor"), DialogResult.OK, primary: true);
        Finish();
    }

    protected override void OnShown(System.EventArgs e)
    {
        base.OnShown(e);
        _letter.Focus();
    }
}
