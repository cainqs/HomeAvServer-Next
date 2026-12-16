namespace HomeAvServer
{
    partial class Thumbnail
    {
        /// <summary>
        /// Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        /// Clean up any resources being used.
        /// </summary>
        /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        /// <summary>
        /// Required method for Designer support - do not modify
        /// the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
            this.ThumbnailPanel = new System.Windows.Forms.Panel();
            this.SuspendLayout();
            // 
            // ThumbnailPanel
            // 
            this.ThumbnailPanel.Dock = System.Windows.Forms.DockStyle.Fill;
            this.ThumbnailPanel.Location = new System.Drawing.Point(0, 0);
            this.ThumbnailPanel.Name = "ThumbnailPanel";
            this.ThumbnailPanel.Size = new System.Drawing.Size(800, 450);
            this.ThumbnailPanel.TabIndex = 0;
            // 
            // Thumbnail
            // 
            this.AutoScaleDimensions = new System.Drawing.SizeF(11F, 24F);
            this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            this.ClientSize = new System.Drawing.Size(800, 450);
            this.Controls.Add(this.ThumbnailPanel);
            this.Name = "Thumbnail";
            this.StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            this.Text = "Thumbnail";
            this.Load += new System.EventHandler(this.Thumbnail_Load);
            this.ResumeLayout(false);

        }

        #endregion

        private Panel ThumbnailPanel;
    }
}