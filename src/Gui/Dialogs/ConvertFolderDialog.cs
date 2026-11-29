using System.Drawing;
using System.IO;
using System.Windows.Forms;
using AtariFloppy.Core.App;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Gui.Dialogs;

/// <summary>Batch convert: source folder, target format and output folder (by default a new "converted" folder next to the source).</summary>
internal sealed class ConvertFolderDialog : DialogBase
{
    private readonly TextBox _source = new() { Width = 380 };
    private readonly TextBox _output = new() { Width = 380 };
    private readonly ComboBox _format = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
    private bool _outputEdited;

    public string Source => _source.Text.Trim();
    public string Output => _output.Text.Trim();
    public string Extension => (string)_format.SelectedItem;

    public ConvertFolderDialog(string initialSource)
        : base(Tr.T("Převést složku obrazů"), new Size(600, 400))
    {
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        flow.Controls.Add(Note(Tr.T("Převede všechny obrazy ve složce (i v podsložkách a v archivech .zip) do jednoho formátu. Cesty zůstanou stejné, nic se nepřepisuje — existující soubor dostane ke jménu „ (2)“."), Theme.Text, 540));

        flow.Controls.Add(new Label { Text = Tr.T("Složka s obrazy:"), AutoSize = true });
        flow.Controls.Add(Row(_source, Browse(() =>
        {
            using var f = new FolderBrowserDialog { SelectedPath = _source.Text };
            if (f.ShowDialog(this) == DialogResult.OK) _source.Text = f.SelectedPath;
        })));

        flow.Controls.Add(new Label { Text = Tr.T("Cílový formát:"), AutoSize = true });
        _format.Items.AddRange(FolderConvert.TargetExtensions);
        _format.SelectedIndex = 0;
        flow.Controls.Add(Row(_format));

        flow.Controls.Add(new Label { Text = Tr.T("Kam uložit (prázdné = nová složka „converted“ vedle zdrojové):"), AutoSize = true });
        flow.Controls.Add(Row(_output, Browse(() =>
        {
            using var f = new FolderBrowserDialog { SelectedPath = _output.Text };
            if (f.ShowDialog(this) == DialogResult.OK) _output.Text = f.SelectedPath;
        })));
        _output.TextChanged += (_, _) => _outputEdited = true;
        _source.TextChanged += (_, _) => SuggestOutput();
        _source.Text = initialSource;

        Body.Controls.Add(flow);
        AddCancel();
        var ok = AddButton(Tr.T("Převést"), DialogResult.OK, primary: true);
        ok.Click += (_, e) =>
        {
            if (!Directory.Exists(Source))
            {
                MessageBox.Show(this, Tr.T("Vyber existující složku s obrazy."), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
            }
        };
        Finish();
    }

    /// <summary>Until the user types an output folder, it follows the source folder.</summary>
    private void SuggestOutput()
    {
        if (_outputEdited && _output.Text.Length > 0) return;
        if (!Directory.Exists(Source)) return;
        _output.Text = FolderConvert.DefaultOutput(Source);
        _outputEdited = false;
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 8) };
        row.Controls.AddRange(controls);
        return row;
    }

    private static Button Browse(System.Action onClick)
    {
        var button = new Button { Text = Tr.T("Procházet…"), AutoSize = true, FlatStyle = FlatStyle.Flat };
        button.Click += (_, _) => onClick();
        return button;
    }
}
