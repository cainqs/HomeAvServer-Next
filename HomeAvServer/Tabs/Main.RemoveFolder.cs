using Managers;
using Managers.Helper;
using Managers.Settings;

namespace HomeAvServer;

public partial class Main
{
    private void RemoveFolderDirText_Click(object sender, EventArgs e)
    {
        Helper.Helper.OperFolderBroswer((Control)sender, FolderBroswer);
    }

    private async void RemoveFolderBtn_Click(object sender, EventArgs e)
    {
        var path = Helper.Helper.GetInputPath(RemoveFolderDirText);

        Progress<(int total, int current, string info)> progress = new();
        progress.ProgressChanged += RemoveFolderLog;

        if (path.valid)
        {
            try
            {
                await Backend.RemoveFolders(path.path, ManagementSetting.RemoveFolderSizeGB, progress);
            }
            catch (Exception ee)
            {
                MessageBox.Show(ee.ToString(), "Exception", MessageBoxButtons.OK);
            }
        }
    }

    private void RemoveFolderLog(object sender, (int total, int current, string info) e)
    {
        RemoveFolderPb.Maximum = e.total;
        RemoveFolderPb.Value = e.current;
        RemoveFolderInfoText.AppendText(e.info + Environment.NewLine);
    }
}
