using Managers;
using Managers.Models;
using System.Windows.Forms;

namespace HomeAvServer;

/// <summary>
/// Duplicate / GlobalDuplication 双子 tab 共用逻辑（§2.3-8）。
/// 封装重复文件 TreeView 的展示与交互：建树、勾选/改名/删除标记、数据收集、计数。
/// 行为与抽离前完全一致——两个 tab 各持一份本类实例，绑定各自的 TreeView 与右键菜单。
/// </summary>
public class DuplicateTreePresenter
{
    private readonly TreeView _treeView;
    private readonly ContextMenuStrip _nodeMenu;

    public DuplicateTreePresenter(TreeView treeView, ContextMenuStrip nodeMenu)
    {
        _treeView = treeView;
        _nodeMenu = nodeMenu;
    }

    /// <summary>把「番号 → 文件列表」建成树：根节点 = 番号，叶子 = 文件；展开 + 预勾选删除。</summary>
    public void ShowTree(Dictionary<string, List<MyFileInfoWin>> entity)
    {
        _treeView.BeginUpdate();

        foreach (var group in entity)
        {
            TreeNode tempRoot = new(group.Key);

            foreach (var item in group.Value)
            {
                tempRoot.Nodes.Add(new TreeNode()
                {
                    Text = item.LengthStr + " " + item.FullName,
                    Tag = item
                });
            }

            tempRoot.Expand();
            _treeView.Nodes.Add(tempRoot);

            // Pre-check: auto-select files for deletion
            PreCheckDuplicateGroup(tempRoot);
        }

        _treeView.EndUpdate();
    }

    /// <summary>收集树中所有顶层组的文件列表（番号 → 文件）。</summary>
    public Dictionary<string, List<MyFileInfoWin>> CollectData()
    {
        Dictionary<string, List<MyFileInfoWin>> data = new();

        foreach (TreeNode tr in _treeView.Nodes)
        {
            if (tr.Level == 0)
            {
                var tempList = new List<MyFileInfoWin>();

                foreach (TreeNode subTr in tr.Nodes)
                {
                    tempList.Add((MyFileInfoWin)subTr.Tag);
                }

                data.Add(tr.Text, tempList);
            }
        }

        return data;
    }

    /// <summary>收集待合并文件（番号 → 文件名列表），用于生成合并文件。</summary>
    public Dictionary<string, List<string>> CollectCombineFiles()
    {
        Dictionary<string, List<string>> data = new();

        foreach (TreeNode tr in _treeView.Nodes)
        {
            if (tr.Level == 0)
            {
                var tempList = new List<string>();

                foreach (TreeNode subTr in tr.Nodes)
                {
                    tempList.Add(((MyFileInfoWin)subTr.Tag).FullName);
                }

                data.Add(tr.Text, tempList);
            }
        }

        return data;
    }

    /// <summary>统计待重命名 / 待删除数量与删除大小。</summary>
    public static (int renameCount, int deleteCount, long deleteSize) CountSelections(Dictionary<string, List<MyFileInfoWin>> data)
    {
        int deleteCount = 0;
        int renameCount = 0;
        long deleteSize = 0;

        foreach (var d in data)
        {
            foreach (var i in d.Value)
            {
                if (i.ChangeName)
                {
                    renameCount++;
                }

                if (i.IsDelete)
                {
                    deleteCount++;
                    deleteSize += i.Length;
                }
            }
        }

        return (renameCount, deleteCount, deleteSize);
    }

    /// <summary>节点标签编辑完成：按新名设置 NewFullName / ChangeName 与显示状态。</summary>
    public void AfterLabelEdit(NodeLabelEditEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.Label))
        {
            MyFileInfoWin currentTag = (MyFileInfoWin)e.Node.Tag;

            if (!currentTag.FullName.Equals(e.Label.Replace(currentTag.LengthStr, "").Trim(), StringComparison.OrdinalIgnoreCase))
            {
                currentTag.NewFullName = e.Label.Replace(currentTag.LengthStr, "").Trim();
                currentTag.ChangeName = true;
                e.Node.Text = currentTag.LengthStr + " " + currentTag.NewFullName;
                e.Node.BackColor = Color.Green;
            }
            else
            {
                currentTag.ChangeName = false;
                e.Node.BackColor = Color.White;
            }
        }
    }

    /// <summary>右键点击顶层组：弹右键菜单。</summary>
    public void NodeMouseClick(TreeNodeMouseClickEventArgs e)
    {
        if (e.Button == MouseButtons.Right && e.Clicks == 1 && e.Node.Level == 0)
        {
            _nodeMenu.Show(Control.MousePosition.X, Control.MousePosition.Y);
        }
    }

    /// <summary>双击节点：进入标签编辑。</summary>
    public void NodeMouseDoubleClick(TreeNodeMouseClickEventArgs e)
    {
        e.Node.BeginEdit();
    }

    /// <summary>勾选变更：同步 IsDelete 标记 + 自动去后缀改名。</summary>
    public void AfterCheck(TreeViewEventArgs e)
    {
        if (e.Action == TreeViewAction.ByMouse && e.Node.Parent == null)
        {
            e.Node.Checked = false;
            return;
        }

        if (e.Action == TreeViewAction.ByMouse)
        {
            var currentTag = (MyFileInfoWin)e.Node.Tag;

            if (e.Node.Checked)
            {
                currentTag.IsDelete = true;
            }
            else
            {
                currentTag.IsDelete = false;
            }

            // Auto-rename: if only 1 unchecked file remains in group and it has -x suffix, remove -x
            AutoRenameDashSuffix(e.Node.Parent);
        }
    }

    /// <summary>组内只剩 1 个未勾选文件且有 -x 后缀时自动去后缀改名。</summary>
    private void AutoRenameDashSuffix(TreeNode parent)
    {
        if (parent == null) return;

        // 逻辑统一到 Managers.FileManager.AutoRenameDashSuffix（含 <code>-<code> 前缀去重 + -<整数> 后缀去重）。
        var files = parent.Nodes.Cast<TreeNode>().Select(n => (MyFileInfoWin)n.Tag).ToList();
        FileManager.AutoRenameDashSuffix(files, parent.Text);

        foreach (TreeNode child in parent.Nodes)
        {
            var tag = (MyFileInfoWin)child.Tag;
            if (tag.ChangeName && !string.IsNullOrEmpty(tag.NewFullName))
            {
                child.Text = tag.LengthStr + " " + tag.NewFullName;
                child.BackColor = Color.Green;
            }
        }
    }

    /// <summary>预勾选：按评分标记删除 + 后缀改名，反映到节点 Checked / 文本颜色。</summary>
    private void PreCheckDuplicateGroup(TreeNode root)
    {
        if (root.Nodes.Count < 2) return;

        // 逻辑统一到 Managers.FileManager.PreCheckDuplicateGroup（评分排序 + 删除标记 + 后缀去重改名）。
        var files = root.Nodes.Cast<TreeNode>().Select(n => (MyFileInfoWin)n.Tag).ToList();
        FileManager.PreCheckDuplicateGroup(files, root.Text);

        // 把结果反映到树节点：IsDelete → Checked；ChangeName → 文本变绿。
        foreach (TreeNode child in root.Nodes)
        {
            var tag = (MyFileInfoWin)child.Tag;
            child.Checked = tag.IsDelete;
            if (tag.ChangeName && !string.IsNullOrEmpty(tag.NewFullName))
            {
                child.Text = tag.LengthStr + " " + tag.NewFullName;
                child.BackColor = Color.Green;
            }
        }
    }
}
