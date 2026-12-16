using Managers.Settings;

namespace HomeAvServer;

/// <summary>
/// 启动时弹出选择「本地 HTTP 服务」还是「远程 API」的模态框。
/// 选择结果写回 <see cref="ApiSetting.Mode"/> 与 <see cref="ApiSetting.RemoteUrl"/>。
/// </summary>
public class StartupModeDialog : Form
{
    private RadioButton _localRadio;
    private RadioButton _remoteRadio;
    private TextBox _urlTextBox;

    public StartupModeDialog()
    {
        Text = "启动模式";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(480, 210);

        var isRemote = !ApiSetting.IsLocal;

        _localRadio = new RadioButton
        {
            Text = "本地 HTTP 服务（自托管 kernel）",
            Location = new Point(24, 24),
            AutoSize = true,
            Checked = !isRemote
        };

        _remoteRadio = new RadioButton
        {
            Text = "远程 API",
            Location = new Point(24, 58),
            AutoSize = true,
            Checked = isRemote
        };

        var urlLabel = new Label
        {
            Text = "远程 API 地址:",
            Location = new Point(44, 88),
            AutoSize = true
        };

        _urlTextBox = new TextBox
        {
            Location = new Point(44, 112),
            Width = 310,
            Text = ApiSetting.RemoteUrl ?? ""
        };

        _remoteRadio.CheckedChanged += (s, e) =>
        {
            _urlTextBox.Enabled = _remoteRadio.Checked;
        };

        var okBtn = new Button
        {
            Text = "确定",
            DialogResult = DialogResult.OK,
            Location = new Point(296, 162),
            Size = new Size(80, 30)
        };
        AcceptButton = okBtn;

        var cancelBtn = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Location = new Point(386, 162),
            Size = new Size(80, 30)
        };
        CancelButton = cancelBtn;

        Controls.AddRange(new Control[] { _localRadio, _remoteRadio, urlLabel, _urlTextBox, okBtn, cancelBtn });

        _urlTextBox.Enabled = isRemote;
        UiTheme.Apply(this);
    }

    private string SelectedUrl => (_urlTextBox.Text ?? "").Trim();

    /// <summary>
    /// 弹出选择框；用户取消时返回 false（调用方退出程序），确定时写回配置并返回 true。
    /// </summary>
    public static bool ChooseMode()
    {
        using var dialog = new StartupModeDialog();
        if (dialog.ShowDialog() != DialogResult.OK)
        {
            return false;
        }

        if (dialog._remoteRadio.Checked)
        {
            ApiSetting.Mode = "remote";
            ApiSetting.RemoteUrl = dialog.SelectedUrl;
        }
        else
        {
            ApiSetting.Mode = "local";
        }

        // 记住本次选择，下次启动弹窗自动预填上次的 remote 地址
        ApiConfigStore.Save(ApiSetting.Mode, ApiSetting.RemoteUrl);

        return true;
    }
}
