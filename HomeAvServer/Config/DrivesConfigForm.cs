using HomeAvServer.AvPlayer;
using Managers.Settings;

namespace HomeAvServer.Config;

/// <summary>
/// 本地文件夹配置窗体：编辑「盘符 + 挂载路径 + 盘内要搜索的子文件夹」。
/// 与 headless 的 drives-config.json 同一份结构（Managers.Settings.DriveConfigStore）。
/// 保存时写入 DriveConfigStore；本地模式下触发重扫，remote 模式无 scanner（不重扫，FileManager 直读 GetScanFolders）。
/// </summary>
public class DrivesConfigForm : Form
{
    private readonly List<ManagedDrive> _working;
    private readonly TreeView _tree = new();
    private readonly Label _hint = new();
    private readonly Button _addDriveBtn = new();
    private readonly Button _addFolderBtn = new();
    private readonly Button _removeBtn = new();
    private readonly Button _saveBtn = new();
    private readonly Button _cancelBtn = new();

    public DrivesConfigForm()
    {
        _working = DriveConfigStore.Drives
            .Select(d => new ManagedDrive { Letter = d.Letter, MountPath = d.MountPath, Folders = new List<string>(d.Folders) })
            .ToList();

        BuildUi();
        RebuildTree();
        UiTheme.Apply(this);
    }

    private void BuildUi()
    {
        Text = "本地文件夹配置";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(660, 520);
        MinimumSize = new Size(500, 360);
        Font = new Font("Microsoft YaHei UI", 9F);

        _hint.Text = "配置要扫描的本地盘符与文件夹（子文件夹为盘内顶层目录名，如 fin / keep）。\r\n挂载路径需真实存在；保存后本地模式会重新扫描。";
        _hint.Dock = DockStyle.Top;
        _hint.Height = 52;
        _hint.Padding = new Padding(8, 8, 8, 0);

        _tree.Dock = DockStyle.Fill;
        _tree.HideSelection = false;
        _tree.FullRowSelect = true;
        _tree.PathSeparator = "\\";

        var panel = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(8, 6, 8, 6), WrapContents = false };

        _addDriveBtn.Text = "添加盘符";
        _addFolderBtn.Text = "添加文件夹";
        _removeBtn.Text = "删除";
        _saveBtn.Text = "保存";
        _cancelBtn.Text = "取消";

        _addDriveBtn.Click += (_, _) => AddDrive();
        _addFolderBtn.Click += (_, _) => AddFolder();
        _removeBtn.Click += (_, _) => RemoveSelected();
        _saveBtn.Click += (_, _) => SaveAndClose();
        _cancelBtn.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        _saveBtn.Anchor = AnchorStyles.Right;

        panel.Controls.Add(_addDriveBtn);
        panel.Controls.Add(_addFolderBtn);
        panel.Controls.Add(_removeBtn);
        panel.Controls.Add(_saveBtn);
        panel.Controls.Add(_cancelBtn);

        Controls.Add(_tree);
        Controls.Add(_hint);
        Controls.Add(panel);
    }

    private void RebuildTree()
    {
        _tree.BeginUpdate();
        _tree.Nodes.Clear();

        foreach (var drive in _working)
        {
            var node = new TreeNode($"{drive.Letter}   {drive.MountPath}") { Tag = drive };
            foreach (var folder in drive.Folders)
            {
                node.Nodes.Add(new TreeNode(folder) { Tag = folder });
            }
            node.Expand();
            _tree.Nodes.Add(node);
        }

        _tree.EndUpdate();
    }

    private ManagedDrive GetSelectedDrive()
    {
        var node = _tree.SelectedNode;
        if (node == null) return null;
        while (node.Parent != null) node = node.Parent;
        return node.Tag as ManagedDrive;
    }

    private void AddDrive()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择盘符的挂载目录（例如 G: 对应的挂载点）",
            UseDescriptionForTitle = true
        };

        if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath))
            return;

        var mount = dlg.SelectedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var letter = Path.GetFileName(mount);
        if (string.IsNullOrEmpty(letter)) letter = mount;

        _working.Add(new ManagedDrive { Letter = letter, MountPath = mount, Folders = new List<string>() });
        RebuildTree();
    }

    private void AddFolder()
    {
        var drive = GetSelectedDrive();
        if (drive == null)
        {
            MessageBox.Show(this, "请先选择一个盘符节点，再添加文件夹。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var dlg = new FolderBrowserDialog
        {
            Description = $"选择 {drive.Letter} 盘内要搜索的子文件夹",
            UseDescriptionForTitle = true,
            SelectedPath = drive.MountPath
        };

        if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath))
            return;

        // 只取盘内顶层子目录名（与 ManagedDrive.Folders 语义一致，非完整路径）。
        var folder = Path.GetFileName(dlg.SelectedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(folder) || drive.Folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
            return;

        drive.Folders.Add(folder);
        RebuildTree();
    }

    private void RemoveSelected()
    {
        var node = _tree.SelectedNode;
        if (node == null) return;

        if (node.Parent == null)
        {
            // 盘符节点：从工作副本删除该盘符
            var drive = node.Tag as ManagedDrive;
            if (drive != null) _working.Remove(drive);
        }
        else
        {
            // 文件夹节点：从所属盘符的 Folders 移除
            var drive = node.Parent.Tag as ManagedDrive;
            var folder = node.Tag as string;
            if (drive != null && folder != null) drive.Folders.Remove(folder);
        }

        RebuildTree();
    }

    private void SaveAndClose()
    {
        foreach (var drive in _working)
        {
            if (string.IsNullOrWhiteSpace(drive.MountPath) || !Directory.Exists(drive.MountPath))
            {
                MessageBox.Show(this, $"挂载路径不存在：{drive.MountPath}", "校验失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        DriveConfigStore.Save(_working);

        // 本地模式触发重扫；remote 模式无 scanner，跳过（FileManager 直读 GetScanFolders）。
        var scanner = AvPlayerService.CurrentScanner;
        if (scanner != null)
        {
            _ = scanner.ScanAsync();
        }

        DialogResult = DialogResult.OK;
        Close();
    }
}
