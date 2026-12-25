using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SwordBox;

internal sealed class SettingsForm : SizedDialog
{
    private readonly CheckBox startup;
    private bool initialStartup;
    private readonly TrackBar transparency;
    private readonly int initialOpacity;
    private readonly Action<int> saveOpacity;

    public SettingsForm(bool allowStartupChanges, Icon? icon, int opacity, Action<int> saveOpacity,
        Action<int>? previewOpacity = null) : base("设置", "确定", 3)
    {
        initialOpacity = Math.Clamp(opacity, Configuration.MinimumOpacity, 100);
        this.saveOpacity = saveOpacity;
        if (icon != null) Icon = icon;
        initialStartup = allowStartupChanges && StartupSetting.IsEnabled();
        startup = new CheckBox
        {
            Text = "开机自启",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 18),
            Checked = initialStartup,
            Enabled = allowStartupChanges
        };
        var transparencyLabel = new Label { Text = "收纳盒透明度", AutoSize = true, Margin = Padding.Empty };
        transparency = new TrackBar
        {
            AccessibleName = transparencyLabel.Text,
            Dock = DockStyle.Top, Margin = new Padding(0, 6, 0, 12),
            MinimumSize = new Size(272, 0),
            Maximum = 100 - Configuration.MinimumOpacity,
            Value = 100 - initialOpacity,
            TickFrequency = 10,
            LargeChange = 10
        };
        var value = new Label
        {
            Text = $"{transparency.Value}%", AutoSize = true, Anchor = AnchorStyles.Right,
            Margin = Padding.Empty, MinimumSize = new Size(46, 0), TextAlign = ContentAlignment.MiddleRight
        };
        transparency.ValueChanged += (_, _) =>
        {
            value.Text = $"{transparency.Value}%";
            previewOpacity?.Invoke(100 - transparency.Value);
        };
        Confirm.Click += async (_, _) => await SaveAndClose();
        Cancel.Click += (_, _) => Close();
        Body.Controls.Add(startup, 0, 0);
        Body.Controls.Add(transparencyLabel, 0, 1);
        Body.Controls.Add(value, 1, 1);
        Body.Controls.Add(transparency, 0, 2);
        Body.SetColumnSpan(transparency, 2);
        ResumeLayout(true);
    }

    private async Task SaveAndClose()
    {
        Enabled = false;
        try
        {
            if (startup.Checked != initialStartup)
            {
                await StartupSetting.SetAsync(startup.Checked);
                initialStartup = startup.Checked;
            }
            int opacity = 100 - transparency.Value;
            if (opacity != initialOpacity) saveOpacity(opacity);
            Close();
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                Enabled = true;
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
