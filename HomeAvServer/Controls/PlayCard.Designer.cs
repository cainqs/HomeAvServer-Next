using System.Drawing;

namespace HomeAvServer.Controls
{
    partial class PlayCard
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { PlayCardPictureBox.Image?.Dispose(); } catch { }
                PlayCardPictureBox.Image = null;

                if (components != null)
                {
                    components.Dispose();
                }
            }
            base.Dispose(disposing);
        }

        #region Component Designer generated code

        private void InitializeComponent()
        {
            this.PlayCardPictureBox = new System.Windows.Forms.PictureBox();
            this.PlayCountLabel = new System.Windows.Forms.Label();
            this.PlayCardBottomPanel = new System.Windows.Forms.Panel();
            this.PlayCardLabel = new System.Windows.Forms.Label();
            ((System.ComponentModel.ISupportInitialize)(this.PlayCardPictureBox)).BeginInit();
            this.PlayCardBottomPanel.SuspendLayout();
            this.SuspendLayout();
            //
            // PlayCardPictureBox
            //
            this.PlayCardPictureBox.Dock = System.Windows.Forms.DockStyle.Fill;
            this.PlayCardPictureBox.Location = new System.Drawing.Point(0, 0);
            this.PlayCardPictureBox.Name = "PlayCardPictureBox";
            this.PlayCardPictureBox.Size = new System.Drawing.Size(280, 187);
            this.PlayCardPictureBox.BackColor = System.Drawing.Color.FromArgb(30, 30, 30);
            this.PlayCardPictureBox.SizeMode = System.Windows.Forms.PictureBoxSizeMode.Zoom;
            this.PlayCardPictureBox.TabIndex = 0;
            this.PlayCardPictureBox.TabStop = false;
            //
            // PlayCountLabel
            //
            this.PlayCountLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            this.PlayCountLabel.BackColor = System.Drawing.Color.FromArgb(180, 0, 0);
            this.PlayCountLabel.Font = new System.Drawing.Font("Microsoft YaHei UI", 9F, System.Drawing.FontStyle.Bold);
            this.PlayCountLabel.ForeColor = System.Drawing.Color.White;
            this.PlayCountLabel.Location = new System.Drawing.Point(240, 4);
            this.PlayCountLabel.Name = "PlayCountLabel";
            this.PlayCountLabel.Size = new System.Drawing.Size(36, 22);
            this.PlayCountLabel.TabIndex = 1;
            this.PlayCountLabel.TextAlign = System.Drawing.ContentAlignment.MiddleCenter;
            this.PlayCountLabel.Text = "";
            this.PlayCountLabel.Visible = false;
            //
            // PlayCardBottomPanel — overlay at bottom of image
            //
            this.PlayCardBottomPanel.Controls.Add(this.PlayCardLabel);
            this.PlayCardBottomPanel.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            this.PlayCardBottomPanel.BackColor = System.Drawing.Color.FromArgb(160, 0, 0, 0);
            this.PlayCardBottomPanel.Location = new System.Drawing.Point(0, 152);
            this.PlayCardBottomPanel.Name = "PlayCardBottomPanel";
            this.PlayCardBottomPanel.Size = new System.Drawing.Size(280, 35);
            this.PlayCardBottomPanel.TabIndex = 0;
            //
            // PlayCardLabel
            //
            this.PlayCardLabel.Dock = System.Windows.Forms.DockStyle.Fill;
            this.PlayCardLabel.ForeColor = System.Drawing.Color.White;
            this.PlayCardLabel.Location = new System.Drawing.Point(0, 0);
            this.PlayCardLabel.Name = "PlayCardLabel";
            this.PlayCardLabel.Size = new System.Drawing.Size(280, 35);
            this.PlayCardLabel.TabIndex = 0;
            this.PlayCardLabel.TextAlign = System.Drawing.ContentAlignment.MiddleCenter;
            this.PlayCardLabel.Text = "";
            //
            // PlayCard
            //
            this.AutoScaleDimensions = new System.Drawing.SizeF(9F, 20F);
            this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            this.Controls.Add(this.PlayCardPictureBox);
            this.Controls.Add(this.PlayCardBottomPanel);
            this.Controls.Add(this.PlayCountLabel);
            this.Margin = new System.Windows.Forms.Padding(6);
            this.Name = "PlayCard";
            this.Size = new System.Drawing.Size(280, 187);
            ((System.ComponentModel.ISupportInitialize)(this.PlayCardPictureBox)).EndInit();
            this.PlayCardBottomPanel.ResumeLayout(false);
            this.ResumeLayout(false);
        }

        #endregion

        private PictureBox PlayCardPictureBox;
        private Label PlayCountLabel;
        private Panel PlayCardBottomPanel;
        private Label PlayCardLabel;
    }
}
