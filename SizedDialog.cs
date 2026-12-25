using System;
using System.Drawing;
using System.Windows.Forms;

namespace SwordBox;

internal abstract class SizedDialog : Form
{
    protected readonly TableLayoutPanel Body;
    protected readonly Button Confirm;
    protected readonly Button Cancel;

    protected SizedDialog(string caption, string action, int rows)
    {
        SuspendLayout();
        Text = caption;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont!;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = MinimizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = rows + 1, Padding = new Padding(22, 20, 22, 18),
            MinimumSize = new Size(376, 0)
        };
        Body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Body.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var actions = new FlowLayoutPanel
        {
            Anchor = AnchorStyles.Right, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, Margin = Padding.Empty, TabIndex = rows + 1
        };
        Confirm = new Button { Text = action, AutoSize = true, MinimumSize = new Size(88, 32), Margin = new Padding(0, 0, 10, 0) };
        Cancel = new Button { Text = "取消", AutoSize = true, MinimumSize = Confirm.MinimumSize, Margin = Padding.Empty, DialogResult = DialogResult.Cancel };
        AcceptButton = Confirm;
        CancelButton = Cancel;
        actions.Controls.AddRange(new Control[] { Confirm, Cancel });
        Body.Controls.Add(actions, 0, rows);
        Body.SetColumnSpan(actions, 2);
        Controls.Add(Body);
    }
}

internal sealed class NameDialog : SizedDialog
{
    private readonly TextBox input;
    public string InputName => input.Text;

    public NameDialog(string caption, string action, string name, int maxLength, int selectionLength)
        : base(caption, action, 1)
    {
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        input = new TextBox
        {
            Text = name, AccessibleName = "名称", MaxLength = maxLength, Dock = DockStyle.Top,
            Margin = new Padding(0, 2, 0, 20), MinimumSize = new Size(332, 0), TabIndex = 0
        };
        Body.Controls.Add(input, 0, 0);
        Body.SetColumnSpan(input, 2);
        Confirm.DialogResult = DialogResult.OK;
        Shown += (_, _) => { input.Focus(); input.Select(0, selectionLength); };
        ResumeLayout(true);
    }
}
