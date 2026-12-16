using Managers;
using Managers.Settings;

namespace HomeAvServer;

public partial class Main
{
    private bool _openClashTabInitialized;
    private static string OpenClashGroupName => AppSetting.OpenClashGroupName;
    // Dynamically resolved from the group's All list
    private string _openClashFastNodeActual = "最快路线";
    private string _openClashDirectNodeActual = AppSetting.OpenClashDirectNode;

    private async Task OpenClashTabLoad()
    {
        try
        {
            OpenClashStatusLabel.Text = "Loading...";
            OpenClashRefreshBtn.Enabled = false;

            var proxies = await Backend.GetProxiesAsync();

            OpenClashTreeView.BeginUpdate();
            OpenClashTreeView.Nodes.Clear();

            // Only show groups that have selectable children (Selector, URLTest, Fallback, LoadBalance)
            var groups = proxies
                .Where(p => p.Value.IsSwitchable && p.Value.All is { Count: > 0 })
                .OrderBy(p => p.Key)
                .ToList();

            foreach (var (_, group) in groups)
            {
                var groupNode = new TreeNode
                {
                    Text = $"{group.Name}  [{group.Type}]",
                    Tag = group
                };

                foreach (var proxyName in group.All)
                {
                    var isCurrent = proxyName == group.Now;
                    var childNode = new TreeNode
                    {
                        Text = isCurrent ? $"✓ {proxyName}" : $"  {proxyName}",
                        Tag = new OpenClashNodeTag
                        {
                            GroupName = group.Name,
                            ProxyName = proxyName,
                            IsCurrent = isCurrent
                        }
                    };

                    if (isCurrent)
                    {
                        childNode.ForeColor = Color.Green;
                        childNode.NodeFont = new Font(OpenClashTreeView.Font, FontStyle.Bold);
                    }

                    groupNode.Nodes.Add(childNode);
                }

                OpenClashTreeView.Nodes.Add(groupNode);
            }

            OpenClashTreeView.EndUpdate();
            OpenClashStatusLabel.Text = $"Loaded {groups.Count} groups — {DateTime.Now:HH:mm:ss}";

            // Sync toggle button state based on current "漏网之鱼" selection
            UpdateDirectToggleButton(proxies);
        }
        catch (Exception ex)
        {
            OpenClashStatusLabel.Text = $"Error: {ex.Message}";
            MessageBox.Show(ex.ToString(), "OpenClash Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            OpenClashRefreshBtn.Enabled = true;
        }
    }

    private async void OpenClashRefreshBtn_Click(object sender, EventArgs e)
    {
        try
        {
            await OpenClashTabLoad();
        }
        catch (Exception ex)
        {
            OpenClashStatusLabel.Text = $"Error: {ex.Message}";
            MessageBox.Show(ex.ToString(), "OpenClash Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void OpenClashTreeView_NodeMouseClick(object sender, TreeNodeMouseClickEventArgs e)
    {
        try
        {
            // Only handle clicks on child nodes (actual proxy nodes)
            if (e.Node.Tag is OpenClashNodeTag tag && !tag.IsCurrent)
            {
            var result = MessageBox.Show(
                $"Switch [{tag.GroupName}] to:\n\n{tag.ProxyName}?",
                "Switch Proxy",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (result == DialogResult.Yes)
            {
                OpenClashStatusLabel.Text = $"Switching [{tag.GroupName}] → {tag.ProxyName}...";
                OpenClashRefreshBtn.Enabled = false;

                var success = await Backend.SwitchProxyAsync(tag.GroupName, tag.ProxyName);

                if (success)
                {
                    OpenClashStatusLabel.Text = $"Switched [{tag.GroupName}] → {tag.ProxyName}  ({DateTime.Now:HH:mm:ss})";
                }
                else
                {
                    OpenClashStatusLabel.Text = $"Failed to switch [{tag.GroupName}]";
                    MessageBox.Show($"Failed to switch proxy.\nGroup: {tag.GroupName}\nProxy: {tag.ProxyName}",
                        "Switch Failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }

                // Refresh to show updated state
                await OpenClashTabLoad();
            }
        }

        // Update detail panel for any node click
        if (e.Node.Tag is ClashProxyGroup group)
        {
            UpdateOpenClashDetail(group);
        }
        else if (e.Node.Tag is OpenClashNodeTag nodeTag)
        {
            UpdateOpenClashDetail(nodeTag);
        }
        }
        catch (Exception ex)
        {
            OpenClashStatusLabel.Text = $"Error: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[OpenClash.NodeClick] {ex}");
        }
    }

    private async void OpenClashTreeView_NodeMouseDoubleClick(object sender, TreeNodeMouseClickEventArgs e)
    {
        try
        {
            // Double-click on a node: test latency
            if (e.Node.Tag is OpenClashNodeTag tag)
            {
                e.Node.Text = $"⏳ {tag.ProxyName}";
                e.Node.ForeColor = Color.DarkOrange;

                var delay = await Backend.TestDelayAsync(tag.ProxyName);

                var delayStr = delay >= 0 ? $"{delay}ms" : "ERR";
                var prefix = tag.IsCurrent ? "✓" : " ";
                e.Node.Text = $"{prefix} {tag.ProxyName}  [{delayStr}]";

                if (delay >= 0 && delay < 100)
                    e.Node.ForeColor = Color.Green;
                else if (delay >= 100 && delay < 300)
                    e.Node.ForeColor = Color.DarkOrange;
                else
                    e.Node.ForeColor = Color.Red;

                UpdateOpenClashDetail(tag, delay);
            }
        }
        catch (Exception ex)
        {
            OpenClashStatusLabel.Text = $"Error: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[OpenClash.NodeDoubleClick] {ex}");
        }
    }

    private void UpdateOpenClashDetail(ClashProxyGroup group)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"📁 Group: {group.Name}");
        sb.AppendLine($"   Type: {group.Type}");
        if (!string.IsNullOrEmpty(group.Now))
            sb.AppendLine($"   Current: {group.Now}");
        if (group.All.Count > 0)
            sb.AppendLine($"   Nodes: {group.All.Count}");
        if (group.History is { Count: > 0 })
        {
            var last = group.History[^1];
            sb.AppendLine($"   Last Delay: {last.Delay}ms");
        }
        OpenClashDetailLabel.Text = sb.ToString();
    }

    private void UpdateOpenClashDetail(OpenClashNodeTag tag, int delay = -1)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"🔹 Proxy: {tag.ProxyName}");
        sb.AppendLine($"   Group: {tag.GroupName}");
        sb.AppendLine($"   Status: {(tag.IsCurrent ? "Active ✓" : "Inactive")}");
        if (delay >= 0)
            sb.AppendLine($"   Latency: {delay}ms");
        OpenClashDetailLabel.Text = sb.ToString();
    }

    /// <summary>
    /// Resolve actual node names from the group's All list.
    /// Matches DIRECT by exact name, and 最快 node by containing "最快".
    /// </summary>
    private void ResolveToggleNodes(ClashProxyGroup group)
    {
        (_openClashDirectNodeActual, _openClashFastNodeActual) = OpenClashManager.ResolveDirectAndFastNodes(group);
    }

    private void UpdateDirectToggleButton(Dictionary<string, ClashProxyGroup> proxies)
    {
        if (proxies.TryGetValue(OpenClashGroupName, out var group))
        {
            // Resolve actual node names from the API response
            ResolveToggleNodes(group);

            // Button shows current node display: DIRECT if direct, otherwise 最快路线
            OpenClashDirectToggleBtn.Text = group.Now == _openClashDirectNodeActual
                ? "DIRECT"
                : "最快路线";
        }
    }

    private async void OpenClashDirectToggleBtn_Click(object sender, EventArgs e)
    {
        try
        {
            // Determine target using actual resolved node names
            var targetProxy = OpenClashDirectToggleBtn.Text == "DIRECT"
                ? _openClashFastNodeActual
                : _openClashDirectNodeActual;

            var displayName = OpenClashDirectToggleBtn.Text == "DIRECT" ? "最快路线" : "DIRECT";

            OpenClashStatusLabel.Text = $"Switching [{OpenClashGroupName}] → {targetProxy}...";
            OpenClashRefreshBtn.Enabled = false;
            OpenClashDirectToggleBtn.Enabled = false;

            var success = await Backend.SwitchProxyAsync(OpenClashGroupName, targetProxy);

            if (success)
            {
                // Button now shows the new current display name
                OpenClashDirectToggleBtn.Text = displayName;
                OpenClashStatusLabel.Text = $"Switched [{OpenClashGroupName}] → {targetProxy}  ({DateTime.Now:HH:mm:ss})";
            }
            else
            {
                OpenClashStatusLabel.Text = $"Failed to switch [{OpenClashGroupName}]";
                MessageBox.Show($"Failed to switch proxy.\nGroup: {OpenClashGroupName}\nProxy: {targetProxy}",
                    "Switch Failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            // Refresh to update tree
            await OpenClashTabLoad();
        }
        catch (Exception ex)
        {
            OpenClashStatusLabel.Text = $"Error: {ex.Message}";
        }
        finally
        {
            OpenClashDirectToggleBtn.Enabled = true;
        }
    }
}

/// <summary>
/// Tag object for TreeView child nodes representing individual proxy nodes.
/// </summary>
public class OpenClashNodeTag
{
    public string GroupName { get; set; } = string.Empty;
    public string ProxyName { get; set; } = string.Empty;
    public bool IsCurrent { get; set; }
}
