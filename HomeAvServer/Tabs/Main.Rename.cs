using Managers;
using Managers.Helper;

namespace HomeAvServer;

public partial class Main
{
    private void RenameDirText_Click(object sender, EventArgs e)
    {
        Helper.Helper.OperFolderBroswer((Control)sender, FolderBroswer);
    }

    private async void RenameBtn_Click(object sender, EventArgs e)
    {
        var path = Helper.Helper.GetInputPath(RenameDirText);

        Progress<(int total, int current, string info)> progress = new();
        progress.ProgressChanged += RenameFolderLog;

        if (path.valid)
        {
            try
            {
                await Backend.RenameAvs(path.path, progress);
            }
            catch (Exception ee)
            {
                MessageBox.Show(ee.ToString(), "Exception", MessageBoxButtons.OK);
            }
        }
    }

    private void RenameFolderLog(object sender, (int total, int current, string info) e)
    {
        RenamePb.Maximum = e.total;
        RenamePb.Value = e.current;
        RenameInfoText.AppendText(e.info + Environment.NewLine);
    }
}
