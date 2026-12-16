using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace HomeAvServer.Controls
{
    public partial class AvItem : UserControl
    {
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string AvId { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string AvName { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string ImageStr { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int AvDBId { get; set; }
        public Panel Panel
        {
            get
            {
                return AvItemBottomPanel;
            }
        }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public long AvLength { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string AvFilePath { get; set; }

        public delegate void AvItemClickHandle(object sender, EventArgs e);
        public event AvItemClickHandle AvItemClicked;

        public AvItem()
        {
            InitializeComponent();
        }

        public AvItem(string name, string img, string id, int avDbId)
        {
            InitializeComponent();

            AvItemLabel.Text = name;
            AvName = name;
            ImageStr = img;
            AvId = id;
            AvDBId = avDbId;
        }

        public AvItem(string name, string img, string id, int avDbId, long avLength, string avFilePath)
        {
            InitializeComponent();

            AvItemLabel.Text = string.IsNullOrEmpty(id) ? name : id + " " + name;
            AvName = name;
            ImageStr = img;
            AvId = id;
            AvDBId = avDbId;
            AvLength = avLength;
            AvFilePath = avFilePath;
        }

        private async Task ShowImage()
        {
            if (string.IsNullOrEmpty(this.ImageStr))
            {
                return;
            }

            try
            {
                var img = await CoverCache.GetAsync(this.ImageStr);
                if (img == null)
                {
                    return;
                }

                if (!this.IsDisposed)
                {
                    AvItemPictureBox.Image?.Dispose();
                    AvItemPictureBox.Image = img;
                }
                else
                {
                    img.Dispose();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AvItem.ShowImage] {ex.Message}");
            }
        }

        private void AvItem_Load_1(object sender, EventArgs e)
        {
            _ = ShowImage();
        }

        private void AvItemPictureBox_Click(object sender, EventArgs e)
        {
            AvItemClicked?.Invoke(sender, new EventArgs());
        }
    }
}
