using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace HomeAvServer.Helper
{
    public class Helper
    {
        public static (bool valid, string path) GetInputPath(TextBox textBox)
        {
            if (textBox != null && !string.IsNullOrEmpty(textBox.Text))
            {
                return (true, textBox.Text);
            }

            return (false, "");
        }

        public static void OperFolderBroswer(Control control, FolderBrowserDialog dialog)
        {
            var res = dialog.ShowDialog();

            if (res == DialogResult.Yes || res == DialogResult.OK)
            {
                control.Text = dialog.SelectedPath;
            }
        }

        public static string CreateFolder(string folder)
        {
            if (!Directory.Exists(folder))
            {
                return Directory.CreateDirectory(folder).FullName;
            }
            else
            {
                return folder;
            }
        }
    }
}
